using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Unified background telemetry snapshot delivered once per cadence tick to all subscribed UI pages and monitors.
/// </summary>
public sealed record TelemetryFrame(
    DateTime TimestampUtc,
    bool IsServiceConnected,
    HardwareCapabilitiesDto? Capabilities,
    ServiceStateDto? ServiceState,
    ChargeControlStatusDto? ChargeStatus,
    VitalsSnapshot Vitals,
    IReadOnlyList<DgpuProcessDto> DgpuProcesses);

/// <summary>
/// Thread-safe snapshot of the 60-sample rolling telemetry ring buffers.
/// </summary>
public sealed record TelemetryHistorySnapshot(
    double[] CpuTempHistory,
    double[] CpuLoadHistory,
    double[] GpuTempHistory,
    double[] GpuPowerHistory,
    double[] Fan1RpmHistory,
    double[] Fan2RpmHistory);

public sealed record MetricStats(double? Min, double? Avg, double? Max);

/// <summary>
/// Session-wide Min / Avg / Max telemetry summary.
/// </summary>
public sealed record SessionTelemetryStats(
    int SampleCount,
    DateTime StartedUtc,
    MetricStats CpuTempC,
    MetricStats GpuTempC,
    MetricStats CpuPackagePowerW,
    MetricStats GpuPowerW,
    MetricStats Fan1Rpm,
    MetricStats Fan2Rpm);

/// <summary>
/// Centralizes all UI telemetry polling into a single adaptive loop (1s visible, 5s tray-hidden),
/// maintains 60s rolling history, tracks session Min/Avg/Max stats, records CSV logs,
/// and forwards user-session fullscreen/idle state to the Session 0 control service.
/// </summary>
public sealed class TelemetryHubService : IDisposable
{
    public const int MaxHistorySamples = 60;

    private const uint MonitorDefaultToNearest = 2;
    private const uint QunsBusy = 2;
    private const uint QunsRunningD3dFullScreen = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    private struct StatAccumulator
    {
        private int _count;
        private double _min;
        private double _max;
        private double _sum;

        public void Add(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return;
            }

            if (_count == 0)
            {
                _min = value;
                _max = value;
            }
            else
            {
                if (value < _min) _min = value;
                if (value > _max) _max = value;
            }

            _sum += value;
            _count++;
        }

        public void Reset()
        {
            _count = 0;
            _min = 0;
            _max = 0;
            _sum = 0;
        }

        public readonly MetricStats ToStats(int decimals = 1)
        {
            if (_count == 0)
            {
                return new MetricStats(null, null, null);
            }

            return new MetricStats(
                Math.Round(_min, decimals),
                Math.Round(_sum / _count, decimals),
                Math.Round(_max, decimals));
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out uint pquns);

    private readonly object _stateLock = new();
    private readonly object _csvLock = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);

    private readonly Queue<double> _cpuTempHistory = new(MaxHistorySamples);
    private readonly Queue<double> _cpuLoadHistory = new(MaxHistorySamples);
    private readonly Queue<double> _gpuTempHistory = new(MaxHistorySamples);
    private readonly Queue<double> _gpuPowerHistory = new(MaxHistorySamples);
    private readonly Queue<double> _fan1RpmHistory = new(MaxHistorySamples);
    private readonly Queue<double> _fan2RpmHistory = new(MaxHistorySamples);

    private int _sampleCount;
    private DateTime _statsStartedUtc = DateTime.UtcNow;
    private StatAccumulator _cpuTempStat;
    private StatAccumulator _gpuTempStat;
    private StatAccumulator _cpuPowerStat;
    private StatAccumulator _gpuPowerStat;
    private StatAccumulator _fan1Stat;
    private StatAccumulator _fan2Stat;

    private HardwareCapabilitiesDto? _cachedCapabilities;
    private TelemetryFrame? _latestFrame;
    private IReadOnlyList<DgpuProcessDto> _latestDgpuProcesses = [];

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private volatile bool _isWindowVisible = true;
    private volatile bool _started;
    private bool _disposed;

    private StreamWriter? _csvWriter;
    private string? _csvPath;
    private int _csvFlushCounter;

    private bool _lastSentFullscreen;
    private bool _lastSentIdle;
    private bool _hasSentSessionState;
    private DateTime _lastSessionReportUtc = DateTime.MinValue;
    private int _tickCounter;

    public event Action<TelemetryFrame>? TelemetryUpdated;

    public TelemetryFrame? LatestFrame
    {
        get
        {
            lock (_stateLock)
            {
                return _latestFrame;
            }
        }
    }

    public HardwareCapabilitiesDto? Capabilities
    {
        get
        {
            lock (_stateLock)
            {
                return _cachedCapabilities;
            }
        }
    }

    public bool IsRecordingCsv
    {
        get
        {
            lock (_csvLock)
            {
                return _csvWriter is not null;
            }
        }
    }

    public string? CurrentCsvPath
    {
        get
        {
            lock (_csvLock)
            {
                return _csvPath;
            }
        }
    }

    public void Start()
    {
        if (_disposed || _started)
        {
            return;
        }

        _started = true;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token), _cts.Token);
    }

    public void SetWindowVisible(bool visible)
    {
        bool changed = _isWindowVisible != visible;
        _isWindowVisible = visible;
        if (visible && changed)
        {
            TriggerImmediatePoll();
        }
    }

    public void TriggerImmediatePoll()
    {
        if (_disposed || !_started)
        {
            return;
        }

        try
        {
            if (!_disposed && _wakeSignal.CurrentCount == 0)
            {
                _wakeSignal.Release();
            }
        }
        catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
        {
            // Already signaled or shutting down.
        }
    }

    public async Task<HardwareCapabilitiesDto?> RefreshCapabilitiesAsync(CancellationToken ct = default)
    {
        HardwareCapabilitiesDto? caps = await AppServiceLocator.PipeClient.GetCapabilitiesAsync(ct).ConfigureAwait(false);
        if (caps is not null)
        {
            lock (_stateLock)
            {
                _cachedCapabilities = caps;
            }
        }

        return caps;
    }

    public TelemetryHistorySnapshot GetHistorySnapshot()
    {
        lock (_stateLock)
        {
            return new TelemetryHistorySnapshot(
                [.. _cpuTempHistory],
                [.. _cpuLoadHistory],
                [.. _gpuTempHistory],
                [.. _gpuPowerHistory],
                [.. _fan1RpmHistory],
                [.. _fan2RpmHistory]);
        }
    }

    public SessionTelemetryStats GetSessionStats()
    {
        lock (_stateLock)
        {
            return new SessionTelemetryStats(
                _sampleCount,
                _statsStartedUtc,
                _cpuTempStat.ToStats(1),
                _gpuTempStat.ToStats(1),
                _cpuPowerStat.ToStats(1),
                _gpuPowerStat.ToStats(1),
                _fan1Stat.ToStats(0),
                _fan2Stat.ToStats(0));
        }
    }

    public void ResetSessionStats()
    {
        lock (_stateLock)
        {
            _sampleCount = 0;
            _statsStartedUtc = DateTime.UtcNow;
            _cpuTempStat.Reset();
            _gpuTempStat.Reset();
            _cpuPowerStat.Reset();
            _gpuPowerStat.Reset();
            _fan1Stat.Reset();
            _fan2Stat.Reset();
        }
    }

    public string StartCsvRecording(string? customDirectory = null)
    {
        lock (_csvLock)
        {
            if (_csvWriter is not null && !string.IsNullOrWhiteSpace(_csvPath))
            {
                return _csvPath;
            }

            string baseDir = !string.IsNullOrWhiteSpace(customDirectory)
                ? customDirectory
                : ResolveDefaultCsvDirectory();
            Directory.CreateDirectory(baseDir);

            string fileName = $"victus_telemetry_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
            string fullPath = Path.Combine(baseDir, fileName);

            _csvWriter = new StreamWriter(fullPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            _csvWriter.WriteLine(
                "TimestampUtc,CpuTempC,CpuLoadPct,CpuPowerW,CpuClockMaxMhz,GpuTempC,GpuLoadPct,GpuPowerW,Fan1Rpm,Fan2Rpm,RamUsedGb,BatteryPct,PowerMode,ThermalMode,ThrottleFlags");
            _csvWriter.Flush();
            _csvPath = fullPath;
            _csvFlushCounter = 0;
            return fullPath;
        }
    }

    public string? StopCsvRecording()
    {
        lock (_csvLock)
        {
            string? path = _csvPath;
            if (_csvWriter is not null)
            {
                try
                {
                    _csvWriter.Flush();
                    _csvWriter.Dispose();
                }
                catch
                {
                    // Ignore flush/close errors on stop.
                }
                _csvWriter = null;
            }

            _csvPath = null;
            return path;
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        bool wasConnected = false;

        // First poll immediately on startup so dashboards populate without waiting 1s.
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SampleOnceAsync(wasConnected, ct).ConfigureAwait(false);
                wasConnected = AppServiceLocator.PipeClient.IsConnected;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep telemetry loop resilient across transient WMI/pipe hiccups.
            }

            int delayMs = _isWindowVisible ? 1000 : 5000;
            try
            {
                await _wakeSignal.WaitAsync(delayMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task SampleOnceAsync(bool wasConnected, CancellationToken ct)
    {
        _tickCounter++;

        DashboardSnapshotDto? snapshot = await AppServiceLocator.PipeClient.GetDashboardSnapshotAsync(ct).ConfigureAwait(false);
        ServiceStateDto? state = snapshot?.State;
        ChargeControlStatusDto? charge = snapshot?.Charge;
        bool isConnected = snapshot is not null && AppServiceLocator.PipeClient.IsConnected;

        HardwareCapabilitiesDto? caps;
        lock (_stateLock)
        {
            caps = _cachedCapabilities;
        }

        if (isConnected && (caps is null || !wasConnected))
        {
            HardwareCapabilitiesDto? fetched = await AppServiceLocator.PipeClient.GetCapabilitiesAsync(ct).ConfigureAwait(false);
            if (fetched is not null)
            {
                caps = fetched;
                lock (_stateLock)
                {
                    _cachedCapabilities = fetched;
                }
            }
        }

        VitalsSnapshot vitals = AppServiceLocator.VitalsReader.Sample(
            state?.CpuTempC,
            state?.IgpuTempC,
            state?.IgpuLoadPercent,
            state?.DgpuLoadPercent);

        IReadOnlyList<DgpuProcessDto> dgpuProcs = _latestDgpuProcesses;
        if (!isConnected || !GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake())
        {
            dgpuProcs = [];
            _latestDgpuProcesses = dgpuProcs;
        }
        else if (_isWindowVisible && _tickCounter % 2 == 0)
        {
            List<DgpuProcessDto>? fetchedProcs = await AppServiceLocator.PipeClient.GetDgpuProcessesAsync(ct).ConfigureAwait(false);
            dgpuProcs = fetchedProcs is not null ? fetchedProcs : [];
            _latestDgpuProcesses = dgpuProcs;
        }

        if (isConnected)
        {
            await ForwardUserSessionStateIfNeededAsync(ct).ConfigureAwait(false);
        }

        DateTime nowUtc = DateTime.UtcNow;
        var frame = new TelemetryFrame(
            nowUtc,
            isConnected,
            caps,
            state,
            charge,
            vitals,
            dgpuProcs);

        UpdateHistoryAndStats(frame);
        AppendCsvRowIfRecording(frame);

        if (state is not null)
        {
            AppServiceLocator.DisplayRefreshRate.SetQuietHoursActive(state.QuietHoursActive && state.QuietHours.ForceQuietFanMode);
        }

        TelemetryUpdated?.Invoke(frame);
    }

    private async Task ForwardUserSessionStateIfNeededAsync(CancellationToken ct)
    {
        bool isFullscreen = DetectForegroundFullscreen();
        bool isIdle = DetectUserIdle();
        DateTime now = DateTime.UtcNow;

        bool changed = !_hasSentSessionState || isFullscreen != _lastSentFullscreen || isIdle != _lastSentIdle;
        bool heartbeatDue = (now - _lastSessionReportUtc).TotalSeconds >= 15;
        if (!changed && !heartbeatDue)
        {
            return;
        }

        var (ok, _) = await AppServiceLocator.PipeClient.SetUserSessionStateAsync(isFullscreen, isIdle, ct).ConfigureAwait(false);
        if (ok)
        {
            _hasSentSessionState = true;
            _lastSentFullscreen = isFullscreen;
            _lastSentIdle = isIdle;
            _lastSessionReportUtc = now;
        }
    }

    private void UpdateHistoryAndStats(TelemetryFrame frame)
    {
        double cpuTemp = frame.ServiceState?.CpuTempC ?? frame.Vitals.CpuTempC ?? 0.0;
        double cpuLoad = frame.Vitals.CpuUsagePercent;
        double gpuTemp = frame.Vitals.DiscreteGpuTempC ?? frame.ServiceState?.GpuTempC ?? frame.Vitals.IntegratedGpuTempC ?? 0.0;
        double gpuPower = frame.Vitals.DiscreteGpuPowerW ?? 0.0;
        int fan1Rpm = frame.ServiceState?.CurrentFanRpms is { Count: > 0 } rpms1 ? rpms1[0] : 0;
        int fan2Rpm = frame.ServiceState?.CurrentFanRpms is { Count: > 1 } rpms2 ? rpms2[1] : fan1Rpm;

        lock (_stateLock)
        {
            _latestFrame = frame;

            EnqueueBounded(_cpuTempHistory, cpuTemp);
            EnqueueBounded(_cpuLoadHistory, cpuLoad);
            EnqueueBounded(_gpuTempHistory, gpuTemp);
            EnqueueBounded(_gpuPowerHistory, gpuPower);
            EnqueueBounded(_fan1RpmHistory, fan1Rpm);
            EnqueueBounded(_fan2RpmHistory, fan2Rpm);

            _sampleCount++;
            if (cpuTemp > 0) _cpuTempStat.Add(cpuTemp);
            if (gpuTemp > 0) _gpuTempStat.Add(gpuTemp);
            if (frame.ServiceState?.CpuPackagePowerW is { } cpuW and > 0) _cpuPowerStat.Add(cpuW);
            if (frame.Vitals.DiscreteGpuPowerW is { } gpuW and >= 0) _gpuPowerStat.Add(gpuW);
            _fan1Stat.Add(fan1Rpm);
            _fan2Stat.Add(fan2Rpm);
        }
    }

    private void AppendCsvRowIfRecording(TelemetryFrame frame)
    {
        lock (_csvLock)
        {
            if (_csvWriter is null)
            {
                return;
            }

            try
            {
                double? cpuTemp = frame.ServiceState?.CpuTempC ?? frame.Vitals.CpuTempC;
                double? cpuW = frame.ServiceState?.CpuPackagePowerW;
                double? cpuClk = frame.ServiceState?.CpuCoreClockMaxMhz;
                double? gpuTemp = frame.Vitals.DiscreteGpuTempC ?? frame.ServiceState?.GpuTempC;
                double gpuLoad = frame.Vitals.DiscreteGpuActive
                    ? frame.Vitals.DiscreteGpuUsagePercent
                    : frame.Vitals.IntegratedGpuUsagePercent;
                double? gpuW = frame.Vitals.DiscreteGpuPowerW;
                int fan1 = frame.ServiceState?.CurrentFanRpms is { Count: > 0 } r1 ? r1[0] : 0;
                int fan2 = frame.ServiceState?.CurrentFanRpms is { Count: > 1 } r2 ? r2[1] : fan1;
                string battPct = frame.ChargeStatus is { } ch
                    ? ch.CapacityPercent.ToString(CultureInfo.InvariantCulture)
                    : string.Empty;
                string powerMode = frame.ServiceState?.PowerMode.ToString() ?? string.Empty;
                string thermalMode = frame.ServiceState?.ThermalMode.ToString() ?? string.Empty;
                string throttleFlags = frame.ServiceState?.CpuThrottleFlags.ToString() ?? string.Empty;

                _csvWriter.WriteLine(string.Join(',',
                    frame.TimestampUtc.ToString("O", CultureInfo.InvariantCulture),
                    FormatNullable(cpuTemp, "0.0"),
                    frame.Vitals.CpuUsagePercent.ToString("0.0", CultureInfo.InvariantCulture),
                    FormatNullable(cpuW, "0.0"),
                    FormatNullable(cpuClk, "0"),
                    FormatNullable(gpuTemp, "0.0"),
                    gpuLoad.ToString("0.0", CultureInfo.InvariantCulture),
                    FormatNullable(gpuW, "0.0"),
                    fan1.ToString(CultureInfo.InvariantCulture),
                    fan2.ToString(CultureInfo.InvariantCulture),
                    frame.Vitals.RamUsedGb.ToString("0.00", CultureInfo.InvariantCulture),
                    battPct,
                    powerMode,
                    thermalMode,
                    throttleFlags));

                if (++_csvFlushCounter >= 5)
                {
                    _csvFlushCounter = 0;
                    _csvWriter.Flush();
                }
            }
            catch
            {
                // Ignore transient disk write failures during recording.
            }
        }
    }

    private static string FormatNullable(double? value, string format)
        => value.HasValue ? value.Value.ToString(format, CultureInfo.InvariantCulture) : string.Empty;

    private static void EnqueueBounded(Queue<double> queue, double value)
    {
        while (queue.Count >= MaxHistorySamples)
        {
            queue.Dequeue();
        }
        queue.Enqueue(value);
    }

    private static bool DetectForegroundFullscreen()
    {
        try
        {
            if (SHQueryUserNotificationState(out uint state) == 0 &&
                (state == QunsBusy || state == QunsRunningD3dFullScreen))
            {
                return true;
            }
        }
        catch
        {
            // Ignore shell notification query failures.
        }

        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            {
                return false;
            }

            char[] classBuf = new char[64];
            int len = GetClassNameW(hwnd, classBuf, classBuf.Length);
            if (len > 0)
            {
                string className = new(classBuf, 0, len);
                if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                {
                    return false;
                }
            }

            if (!GetWindowRect(hwnd, out RECT rect))
            {
                return false;
            }

            IntPtr hMonitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (hMonitor == IntPtr.Zero)
            {
                return false;
            }

            MONITORINFO mi = new() { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfoW(hMonitor, ref mi))
            {
                return false;
            }

            return rect.Left <= mi.rcMonitor.Left &&
                   rect.Top <= mi.rcMonitor.Top &&
                   rect.Right >= mi.rcMonitor.Right &&
                   rect.Bottom >= mi.rcMonitor.Bottom;
        }
        catch
        {
            return false;
        }
    }

    private static bool DetectUserIdle()
    {
        try
        {
            LASTINPUTINFO lii = new() { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref lii))
            {
                return false;
            }

            int configuredTimeout = AppServiceLocator.Preferences.KeyboardBacklightTimeoutSeconds;
            int thresholdSec = configuredTimeout > 0 ? Math.Max(60, configuredTimeout) : 120;
            uint elapsedMs = unchecked(GetTickCount() - lii.dwTime);
            return elapsedMs >= (uint)thresholdSec * 1000u;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveDefaultCsvDirectory()
    {
        try
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrWhiteSpace(docs))
            {
                return Path.Combine(docs, "VictusControlCenter");
            }
        }
        catch
        {
            // Fallback below.
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VictusControlCenter",
            "Logs");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _cts?.Cancel();
            if (_wakeSignal.CurrentCount == 0)
            {
                _wakeSignal.Release();
            }
            _loopTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore task shutdown exceptions.
        }

        StopCsvRecording();
        _cts?.Dispose();
        _wakeSignal.Dispose();
    }
}
