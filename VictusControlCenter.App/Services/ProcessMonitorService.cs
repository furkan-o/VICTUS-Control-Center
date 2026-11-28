using System.Diagnostics;
using System.Runtime.InteropServices;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Process resource usage row displayed in System Vitals Top Processes.
/// </summary>
public sealed class ProcessMetricItem
{
    public int Pid { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public double CpuPercent { get; set; }
    public double GpuPercent { get; set; }
    public double RamMb { get; set; }
    public bool IsUsingDgpu { get; set; }
    public double DgpuVramMb { get; set; }
}

/// <summary>
/// Samples top running processes by CPU, RAM, dGPU VRAM, and 3D GPU engine utilization via NtQuerySystemInformation + PDH.
/// </summary>
public sealed class ProcessMonitorService : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const string GpuEngineCounterPath = @"\GPU Engine(*engtype_3D*)\Utilization Percentage";

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        IntPtr systemInformation,
        int systemInformationLength,
        out int returnLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_DOUBLE
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM_DOUBLE
    {
        public IntPtr szName;
        public PDH_FMT_COUNTERVALUE_DOUBLE FmtValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(
        IntPtr hCounter,
        uint dwFormat,
        ref uint lpdwBufferSize,
        out uint lpdwItemCount,
        IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);

    private readonly object _sync = new();
    private readonly Dictionary<int, long> _prevCpuTicks = [];
    private readonly Dictionary<int, string> _descriptionCache = [];
    private DateTime _prevSampleUtc = DateTime.MinValue;

    private IntPtr _sysInfoBuffer;
    private int _sysInfoBufferSize;
    private IntPtr _pdhQuery;
    private IntPtr _pdhGpuCounter;
    private bool _pdhInitialized;
    private bool _pdhPrimed;
    private bool _disposed;

    public Task<List<ProcessMetricItem>> GetTopProcessesAsync(int maxCount = 12, CancellationToken ct = default)
        => Task.Run(() => SampleTopProcesses(maxCount, null, ct), ct);

    public Task<List<ProcessMetricItem>> GetTopProcessesAsync(
        int maxCount,
        IReadOnlyList<DgpuProcessDto>? dgpuProcesses,
        CancellationToken ct = default)
        => Task.Run(() => SampleTopProcesses(maxCount, dgpuProcesses, ct), ct);

    public bool KillProcess(int pid, out string? error)
    {
        error = null;
        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: false);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void OpenTaskManager()
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell failure.
        }
    }

    public List<ProcessMetricItem> SampleTopProcesses(
        int maxCount,
        IReadOnlyList<DgpuProcessDto>? dgpuProcesses = null,
        CancellationToken ct = default)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return [];
            }

            Dictionary<int, double> gpuByPid = SampleGpuUtilizationByPid();
            Dictionary<int, double>? dgpuVramByPid = null;
            if (dgpuProcesses is { Count: > 0 })
            {
                dgpuVramByPid = new Dictionary<int, double>(dgpuProcesses.Count);
                foreach (DgpuProcessDto d in dgpuProcesses)
                {
                    if (d.Pid > 0)
                    {
                        dgpuVramByPid[d.Pid] = dgpuVramByPid.GetValueOrDefault(d.Pid) + d.VramMb;
                    }
                }
            }

            if (!EnsureAndQuerySystemProcesses())
            {
                return [];
            }

            DateTime now = DateTime.UtcNow;
            double wall100Ns = _prevSampleUtc == DateTime.MinValue
                ? 0
                : (now - _prevSampleUtc).TotalMilliseconds * 10_000.0;
            int coreCount = Math.Max(1, Environment.ProcessorCount);

            var nextCpuTicks = new Dictionary<int, long>(256);
            var livePids = new HashSet<int>(256);
            var items = new List<ProcessMetricItem>(256);

            // Verified x64 SYSTEM_PROCESS_INFORMATION offsets (Windows SDK winternl.h).
            const int OffsetNextEntry = 0x00;
            const int OffsetUserTime = 0x28;
            const int OffsetKernelTime = 0x30;
            const int OffsetImageNameLen = 0x38;
            const int OffsetImageNameBuf = 0x40;
            const int OffsetUniquePid = 0x50;
            const int OffsetWorkingSet = 0x90;

            int offset = 0;
            while (offset >= 0 && offset + 0x98 <= _sysInfoBufferSize)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                IntPtr entry = IntPtr.Add(_sysInfoBuffer, offset);
                uint nextOffset = unchecked((uint)Marshal.ReadInt32(entry, OffsetNextEntry));
                int pid = unchecked((int)Marshal.ReadIntPtr(entry, OffsetUniquePid).ToInt64());

                if (pid > 4)
                {
                    livePids.Add(pid);
                    long totalTicks = Marshal.ReadInt64(entry, OffsetUserTime) + Marshal.ReadInt64(entry, OffsetKernelTime);
                    nextCpuTicks[pid] = totalTicks;

                    double cpuPct = 0;
                    if (wall100Ns > 1_000_000 && _prevCpuTicks.TryGetValue(pid, out long prevTicks))
                    {
                        long deltaTicks = totalTicks - prevTicks;
                        if (deltaTicks > 0)
                        {
                            cpuPct = Math.Clamp(deltaTicks / (wall100Ns * coreCount) * 100.0, 0.0, 100.0);
                        }
                    }

                    ushort nameLenBytes = unchecked((ushort)Marshal.ReadInt16(entry, OffsetImageNameLen));
                    IntPtr nameBufPtr = Marshal.ReadIntPtr(entry, OffsetImageNameBuf);
                    string rawName = (nameLenBytes > 0 && nameBufPtr != IntPtr.Zero)
                        ? (Marshal.PtrToStringUni(nameBufPtr, nameLenBytes / 2) ?? string.Empty)
                        : string.Empty;
                    string procName = rawName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? rawName[..^4]
                        : rawName;
                    if (string.IsNullOrWhiteSpace(procName))
                    {
                        procName = $"pid_{pid}";
                    }

                    long workingSetBytes = Marshal.ReadIntPtr(entry, OffsetWorkingSet).ToInt64();
                    double ramMb = workingSetBytes > 0 ? workingSetBytes / (1024.0 * 1024.0) : 0.0;
                    gpuByPid.TryGetValue(pid, out double gpuPct);

                    bool isDgpu = false;
                    double dgpuVramMb = 0;
                    if (dgpuVramByPid is not null && dgpuVramByPid.TryGetValue(pid, out double vram))
                    {
                        isDgpu = true;
                        dgpuVramMb = vram;
                    }

                    items.Add(new ProcessMetricItem
                    {
                        Pid = pid,
                        Name = procName,
                        Description = procName,
                        CpuPercent = Math.Round(cpuPct, 1),
                        GpuPercent = Math.Round(Math.Clamp(gpuPct, 0.0, 100.0), 1),
                        RamMb = Math.Round(ramMb, 1),
                        IsUsingDgpu = isDgpu,
                        DgpuVramMb = Math.Round(dgpuVramMb, 0)
                    });
                }

                if (nextOffset == 0 || nextOffset > (uint)(_sysInfoBufferSize - offset))
                {
                    break;
                }

                offset += (int)nextOffset;
            }

            _prevCpuTicks.Clear();
            foreach (var kv in nextCpuTicks)
            {
                _prevCpuTicks[kv.Key] = kv.Value;
            }
            _prevSampleUtc = now;

            // Prune only exited PIDs so active processes keep their cached file descriptions.
            if (_descriptionCache.Count > livePids.Count)
            {
                var stalePids = new List<int>();
                foreach (int cachedPid in _descriptionCache.Keys)
                {
                    if (!livePids.Contains(cachedPid))
                    {
                        stalePids.Add(cachedPid);
                    }
                }
                foreach (int stalePid in stalePids)
                {
                    _descriptionCache.Remove(stalePid);
                }
            }

            List<ProcessMetricItem> top = items
                .OrderByDescending(p => p.CpuPercent)
                .ThenByDescending(p => p.GpuPercent)
                .ThenByDescending(p => p.IsUsingDgpu)
                .ThenByDescending(p => p.DgpuVramMb)
                .ThenByDescending(p => p.RamMb)
                .Take(Math.Max(1, maxCount))
                .ToList();

            // Resolve rich file descriptions lazily ONLY for the returned top rows.
            foreach (ProcessMetricItem item in top)
            {
                if (!_descriptionCache.TryGetValue(item.Pid, out string? desc))
                {
                    desc = TryReadDescriptionByPid(item.Pid, item.Name);
                    _descriptionCache[item.Pid] = desc;
                }

                item.Description = desc;
            }

            return top;
        }
    }

    private bool EnsureAndQuerySystemProcesses()
    {
        if (_sysInfoBuffer == IntPtr.Zero)
        {
            _sysInfoBufferSize = 512 * 1024;
            _sysInfoBuffer = Marshal.AllocHGlobal(_sysInfoBufferSize);
        }

        const int MaxBufferSize = 16 * 1024 * 1024;
        while (true)
        {
            int status = NtQuerySystemInformation(SystemProcessInformation, _sysInfoBuffer, _sysInfoBufferSize, out int needed);
            if (status == 0)
            {
                return true;
            }

            if (status != StatusInfoLengthMismatch)
            {
                return false;
            }

            int nextSize = Math.Max(_sysInfoBufferSize * 2, needed + 65536);
            if (nextSize > MaxBufferSize)
            {
                return false;
            }

            Marshal.FreeHGlobal(_sysInfoBuffer);
            _sysInfoBuffer = IntPtr.Zero;
            _sysInfoBufferSize = 0;
            _sysInfoBuffer = Marshal.AllocHGlobal(nextSize);
            _sysInfoBufferSize = nextSize;
        }
    }

    private static string TryReadDescriptionByPid(int pid, string fallbackName)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            string? desc = proc.MainModule?.FileVersionInfo.FileDescription;
            return string.IsNullOrWhiteSpace(desc) ? fallbackName : desc.Trim();
        }
        catch
        {
            return fallbackName;
        }
    }

    private Dictionary<int, double> SampleGpuUtilizationByPid()
    {
        var result = new Dictionary<int, double>();
        try
        {
            EnsurePdhInitialized();
            if (_pdhQuery == IntPtr.Zero || _pdhGpuCounter == IntPtr.Zero)
            {
                return result;
            }

            if (PdhCollectQueryData(_pdhQuery) != 0)
            {
                return result;
            }

            if (!_pdhPrimed)
            {
                _pdhPrimed = true;
                return result;
            }

            uint bufferSize = 0;
            uint status = PdhGetFormattedCounterArrayW(_pdhGpuCounter, PdhFmtDouble, ref bufferSize, out uint itemCount, IntPtr.Zero);
            if (status != PdhMoreData || bufferSize == 0)
            {
                return result;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                status = PdhGetFormattedCounterArrayW(_pdhGpuCounter, PdhFmtDouble, ref bufferSize, out itemCount, buffer);
                if (status != 0 || itemCount == 0)
                {
                    return result;
                }

                int stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_DOUBLE>();
                for (int i = 0; i < itemCount; i++)
                {
                    IntPtr itemPtr = IntPtr.Add(buffer, i * stride);
                    var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_DOUBLE>(itemPtr);
                    if (item.szName == IntPtr.Zero || item.FmtValue.CStatus != 0)
                    {
                        continue;
                    }

                    string? instanceName = Marshal.PtrToStringUni(item.szName);
                    if (TryExtractPid(instanceName, out int pid))
                    {
                        result[pid] = result.GetValueOrDefault(pid) + item.FmtValue.DoubleValue;
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            // PDH GPU counters are unavailable on some drivers/headless sessions.
        }

        return result;
    }

    private void EnsurePdhInitialized()
    {
        if (_pdhInitialized)
        {
            return;
        }

        _pdhInitialized = true;
        if (PdhOpenQueryW(null, IntPtr.Zero, out IntPtr query) == 0 &&
            PdhAddEnglishCounterW(query, GpuEngineCounterPath, IntPtr.Zero, out IntPtr counter) == 0)
        {
            _pdhQuery = query;
            _pdhGpuCounter = counter;
            PdhCollectQueryData(_pdhQuery);
        }
        else if (query != IntPtr.Zero)
        {
            PdhCloseQuery(query);
        }
    }

    private static bool TryExtractPid(string? instanceName, out int pid)
    {
        pid = 0;
        if (string.IsNullOrEmpty(instanceName))
        {
            return false;
        }

        const string marker = "pid_";
        int idx = instanceName.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return false;
        }

        int start = idx + marker.Length;
        int end = start;
        while (end < instanceName.Length && char.IsDigit(instanceName[end]))
        {
            end++;
        }

        return end > start && int.TryParse(instanceName.AsSpan(start, end - start), out pid);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_pdhQuery != IntPtr.Zero)
            {
                PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
                _pdhGpuCounter = IntPtr.Zero;
            }

            if (_sysInfoBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_sysInfoBuffer);
                _sysInfoBuffer = IntPtr.Zero;
                _sysInfoBufferSize = 0;
            }
        }
    }
}
