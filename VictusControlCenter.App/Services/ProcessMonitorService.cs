using System.Diagnostics;
using System.Runtime.InteropServices;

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
}

/// <summary>
/// Samples top running processes by CPU, RAM, and 3D GPU engine utilization via PDH.
/// </summary>
public sealed class ProcessMonitorService : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private const string GpuEngineCounterPath = @"\GPU Engine(*engtype_3D*)\Utilization Percentage";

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
    private readonly Dictionary<int, TimeSpan> _prevCpuTimes = [];
    private readonly Dictionary<int, string> _descriptionCache = [];
    private DateTime _prevSampleUtc = DateTime.MinValue;

    private IntPtr _pdhQuery;
    private IntPtr _pdhGpuCounter;
    private bool _pdhInitialized;
    private bool _pdhPrimed;

    public Task<List<ProcessMetricItem>> GetTopProcessesAsync(int maxCount = 12, CancellationToken ct = default)
        => Task.Run(() => SampleTopProcesses(maxCount, ct), ct);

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
            Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell failure.
        }
    }

    private List<ProcessMetricItem> SampleTopProcesses(int maxCount, CancellationToken ct)
    {
        lock (_sync)
        {
            Dictionary<int, double> gpuByPid = SampleGpuUtilizationByPid();

            DateTime now = DateTime.UtcNow;
            double wallMs = _prevSampleUtc == DateTime.MinValue
                ? 0
                : (now - _prevSampleUtc).TotalMilliseconds;
            int coreCount = Math.Max(1, Environment.ProcessorCount);

            var nextCpuTimes = new Dictionary<int, TimeSpan>();
            var items = new List<ProcessMetricItem>();

            foreach (Process proc in Process.GetProcesses())
            {
                try
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    int pid = proc.Id;
                    if (pid <= 4)
                    {
                        continue;
                    }

                    TimeSpan totalCpu = proc.TotalProcessorTime;
                    nextCpuTimes[pid] = totalCpu;

                    double cpuPct = 0;
                    if (wallMs > 100 && _prevCpuTimes.TryGetValue(pid, out TimeSpan prevCpu))
                    {
                        double deltaMs = (totalCpu - prevCpu).TotalMilliseconds;
                        if (deltaMs > 0)
                        {
                            cpuPct = Math.Clamp(deltaMs / (wallMs * coreCount) * 100.0, 0.0, 100.0);
                        }
                    }

                    double ramMb = proc.WorkingSet64 / (1024.0 * 1024.0);
                    gpuByPid.TryGetValue(pid, out double gpuPct);

                    if (!_descriptionCache.TryGetValue(pid, out string? desc))
                    {
                        desc = TryReadDescription(proc);
                        _descriptionCache[pid] = desc;
                    }

                    items.Add(new ProcessMetricItem
                    {
                        Pid = pid,
                        Name = proc.ProcessName,
                        Description = desc,
                        CpuPercent = Math.Round(cpuPct, 1),
                        GpuPercent = Math.Round(Math.Clamp(gpuPct, 0.0, 100.0), 1),
                        RamMb = Math.Round(ramMb, 1)
                    });
                }
                catch
                {
                    // Protected/exited system processes throw Win32Exception or InvalidOperationException.
                }
                finally
                {
                    proc.Dispose();
                }
            }

            _prevCpuTimes.Clear();
            foreach (var kv in nextCpuTimes)
            {
                _prevCpuTimes[kv.Key] = kv.Value;
            }
            _prevSampleUtc = now;

            // Prune stale description cache entries periodically.
            if (_descriptionCache.Count > 512)
            {
                _descriptionCache.Clear();
            }

            return items
                .OrderByDescending(p => p.CpuPercent)
                .ThenByDescending(p => p.GpuPercent)
                .ThenByDescending(p => p.RamMb)
                .Take(Math.Max(1, maxCount))
                .ToList();
        }
    }

    private static string TryReadDescription(Process proc)
    {
        try
        {
            string? desc = proc.MainModule?.FileVersionInfo.FileDescription;
            return string.IsNullOrWhiteSpace(desc) ? proc.ProcessName : desc.Trim();
        }
        catch
        {
            return proc.ProcessName;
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
            if (_pdhQuery != IntPtr.Zero)
            {
                PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
                _pdhGpuCounter = IntPtr.Zero;
            }
        }
    }
}
