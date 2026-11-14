using System.IO;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace OmenControlCenter.App.Services;

/// <summary>
/// Per-drive storage usage metrics for System Vitals.
/// </summary>
public sealed class StorageDriveInfo
{
    public string Name { get; set; } = string.Empty;
    public double FreeBytes { get; set; }
    public double TotalBytes { get; set; }
    public string FreeText { get; set; } = string.Empty;
    public string TotalText { get; set; } = string.Empty;
    public double UsagePercent { get; set; }
}

/// <summary>
/// Point-in-time hardware telemetry snapshot for System Vitals UI.
/// </summary>
public sealed class VitalsSnapshot
{
    public double CpuUsagePercent { get; set; }
    public double? CpuTempC { get; set; }
    public string CpuName { get; set; } = string.Empty;
    public bool DiscreteGpuActive { get; set; }
    public string DiscreteGpuName { get; set; } = string.Empty;
    public double? DiscreteGpuTempC { get; set; }
    public double DiscreteGpuUsagePercent { get; set; }
    public string IntegratedGpuName { get; set; } = string.Empty;
    public double IntegratedGpuUsagePercent { get; set; }
    public double? IntegratedGpuTempC { get; set; }
    public double RamUsedGb { get; set; }
    public double RamTotalGb { get; set; }
    public double RamUsagePercent { get; set; }
    public List<StorageDriveInfo> Drives { get; set; } = [];
    public double NetworkUploadMbps { get; set; }
    public double NetworkDownloadMbps { get; set; }
}

/// <summary>
/// Samples live CPU, GPU, RAM, storage, and network vitals using HP native SDKs with safe Win32 fallbacks.
/// </summary>
public sealed class SystemVitalsReader
{
    private static int _resolverRegistered;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;

        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct GpuInfo168
    {
        public double GpuClockCore;
        public double GpuClockMemory;
        public double GpuClockShader;
        public double GpuClockSoc;
        public double GpuTempGpu;
        public double GpuTempCore;
        public double GpuTempBoard;
        public double GpuTempMemory;
        public double GpuTempPowerSupply;
        public double GpuLoadCore;
        public double GpuLoadFramebuffer;
        public double GpuLoadVideoEng;
        public double GpuLoadBus;
        public double GpuLoadMemory;
        public double GpuPower;
        public double GpuMemoryUsed;
        public double GpuMemoryFree;
        public double GpuMemoryTotal;
        public double GpuMemoryUsage;
        public double GpuPcieRx;
        public double GpuPcieTx;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("HP.Omen.PerfCounterV2.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern int GetCpuUsageV2();

    [DllImport("NvidiaApi.dll", EntryPoint = "NvidiaAPI_Initialize", CallingConvention = CallingConvention.Winapi)]
    private static extern int NvidiaApiInitialize();

    [DllImport("NvidiaApi.dll", EntryPoint = "NvidiaAPI_EnumPhysicalGPUs", CallingConvention = CallingConvention.Winapi)]
    private static extern int NvidiaApiEnumPhysicalGpus(IntPtr handlesPtr, ref uint gpuCount);

    [DllImport("NvidiaApi.dll", EntryPoint = "NvidiaAPI_GetGPUTemperature", CallingConvention = CallingConvention.Winapi)]
    private static extern int NvidiaApiGetGpuTemperature();

    [DllImport("NvidiaApi.dll", EntryPoint = "NvidiaAPI_GetGPUUtilization", CallingConvention = CallingConvention.Winapi)]
    private static extern int NvidiaApiGetGpuUtilization();

    [DllImport("IntelApi.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern int InitialIntelGpu();

    [DllImport("IntelApi.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern int QueryIntelGpuInfoAll(ref GpuInfo168 gpuInfo);

    [DllImport("OMENFUNC.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern int GetAmdGpuUsage();

    [DllImport("OMENFUNC.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern int GetAmdGpuTemperature();

    private readonly string _cpuName;
    private readonly string _discreteGpuName;
    private readonly string _integratedGpuName;
    private readonly bool _isAmdDiscrete;
    private readonly List<StorageDriveInfo> _startupDrives;

    private bool _nvidiaAttempted;
    private bool _nvidiaReady;
    private bool _intelAttempted;
    private bool _intelReady;
    private bool _perfCounterBroken;

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasPrevCpuTimes;

    private long _prevNetBytesSent;
    private long _prevNetBytesRecv;
    private DateTime _prevNetSampleUtc = DateTime.MinValue;

    static SystemVitalsReader()
    {
        EnsureNativeResolver();
    }

    public SystemVitalsReader()
    {
        _cpuName = ReadCpuNameFromRegistry();
        (_discreteGpuName, _integratedGpuName, _isAmdDiscrete) = ReadGpuNamesFromRegistry();
        _startupDrives = ReadDrivesSnapshot();
    }

    public IReadOnlyList<StorageDriveInfo> GetStartupDrives() => _startupDrives;

    public VitalsSnapshot Sample(double? serviceCpuTempC = null)
    {
        var snapshot = new VitalsSnapshot
        {
            CpuName = _cpuName,
            CpuTempC = serviceCpuTempC,
            DiscreteGpuName = _discreteGpuName,
            IntegratedGpuName = _integratedGpuName,
            Drives = _startupDrives
        };

        snapshot.CpuUsagePercent = ReadCpuUsagePercent();
        SampleMemory(snapshot);
        SampleDiscreteGpu(snapshot);
        SampleIntegratedGpu(snapshot);
        SampleNetwork(snapshot);
        return snapshot;
    }

    private static void EnsureNativeResolver()
    {
        if (Interlocked.Exchange(ref _resolverRegistered, 1) != 0)
        {
            return;
        }

        NativeLibrary.SetDllImportResolver(typeof(SystemVitalsReader).Assembly, static (libraryName, assembly, searchPath) =>
        {
            if (!libraryName.Equals("NvidiaApi.dll", StringComparison.OrdinalIgnoreCase) &&
                !libraryName.Equals("IntelApi.dll", StringComparison.OrdinalIgnoreCase) &&
                !libraryName.Equals("OMENFUNC.dll", StringComparison.OrdinalIgnoreCase) &&
                !libraryName.Equals("HP.Omen.PerfCounterV2.dll", StringComparison.OrdinalIgnoreCase))
            {
                return IntPtr.Zero;
            }

            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            [
                Path.Combine(baseDir, libraryName),
                Path.Combine(baseDir, "NativeAssets", libraryName),
                Path.GetFullPath(Path.Combine(baseDir, "..", "NativeAssets", libraryName))
            ];

            foreach (string path in candidates)
            {
                if (File.Exists(path) && NativeLibrary.TryLoad(path, out nint handle))
                {
                    return handle;
                }
            }

            return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out nint fallback)
                ? fallback
                : IntPtr.Zero;
        });
    }

    private double ReadCpuUsagePercent()
    {
        if (!_perfCounterBroken)
        {
            try
            {
                int usage = GetCpuUsageV2();
                if (usage >= 0 && usage <= 100)
                {
                    // Still prime fallback timestamps so a later fallback has a baseline.
                    ReadGetSystemTimesDelta();
                    return usage;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException or BadImageFormatException)
            {
                _perfCounterBroken = true;
            }
            catch
            {
                // Transient error; use Win32 delta below.
            }
        }

        return ReadGetSystemTimesDelta();
    }

    private double ReadGetSystemTimesDelta()
    {
        if (!GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt))
        {
            return 0;
        }

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        if (!_hasPrevCpuTimes)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasPrevCpuTimes = true;
            return 0;
        }

        ulong dIdle = idle >= _prevIdle ? idle - _prevIdle : 0;
        ulong dKernel = kernel >= _prevKernel ? kernel - _prevKernel : 0;
        ulong dUser = user >= _prevUser ? user - _prevUser : 0;

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        ulong total = dKernel + dUser;
        if (total == 0)
        {
            return 0;
        }

        double busy = total > dIdle ? (double)(total - dIdle) / total * 100.0 : 0.0;
        return Math.Clamp(busy, 0.0, 100.0);
    }

    private void SampleMemory(VitalsSnapshot snapshot)
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref mem) || mem.ullTotalPhys == 0)
        {
            return;
        }

        const double bytesPerGb = 1024.0 * 1024.0 * 1024.0;
        ulong usedBytes = mem.ullTotalPhys > mem.ullAvailPhys ? mem.ullTotalPhys - mem.ullAvailPhys : 0;
        snapshot.RamTotalGb = mem.ullTotalPhys / bytesPerGb;
        snapshot.RamUsedGb = usedBytes / bytesPerGb;
        snapshot.RamUsagePercent = Math.Clamp((double)usedBytes / mem.ullTotalPhys * 100.0, 0.0, 100.0);
    }

    private void SampleDiscreteGpu(VitalsSnapshot snapshot)
    {
        if (_isAmdDiscrete && _discreteGpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                int temp = GetAmdGpuTemperature();
                int util = GetAmdGpuUsage();
                if (temp > 0 || util > 0)
                {
                    snapshot.DiscreteGpuActive = true;
                    snapshot.DiscreteGpuTempC = temp > 0 ? temp : null;
                    snapshot.DiscreteGpuUsagePercent = Math.Clamp(util, 0, 100);
                    return;
                }
            }
            catch
            {
                // Fall through to NVIDIA probe or mark inactive.
            }
        }

        try
        {
            if (!_nvidiaAttempted)
            {
                _nvidiaAttempted = true;
                int initRes = NvidiaApiInitialize();
                nint buf = Marshal.AllocHGlobal(512);
                try
                {
                    uint count = 0;
                    int enumRes = NvidiaApiEnumPhysicalGpus(buf, ref count);
                    _nvidiaReady = initRes == 0 && (enumRes == 0 || count > 0);
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }

            if (!_nvidiaReady)
            {
                snapshot.DiscreteGpuActive = false;
                return;
            }

            int tempC = NvidiaApiGetGpuTemperature();
            int utilPct = NvidiaApiGetGpuUtilization();

            if (tempC <= 0 && utilPct <= 0)
            {
                snapshot.DiscreteGpuActive = false;
                snapshot.DiscreteGpuTempC = null;
                snapshot.DiscreteGpuUsagePercent = 0;
                return;
            }

            snapshot.DiscreteGpuActive = tempC > 0 || utilPct > 0;
            snapshot.DiscreteGpuTempC = tempC > 0 ? tempC : null;
            snapshot.DiscreteGpuUsagePercent = utilPct >= 0 ? Math.Clamp(utilPct, 0, 100) : 0;
        }
        catch
        {
            snapshot.DiscreteGpuActive = false;
            snapshot.DiscreteGpuTempC = null;
            snapshot.DiscreteGpuUsagePercent = 0;
        }
    }

    private void SampleIntegratedGpu(VitalsSnapshot snapshot)
    {
        if (snapshot.IntegratedGpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (!_intelAttempted)
                {
                    _intelAttempted = true;
                    _intelReady = InitialIntelGpu() == 0;
                }

                if (_intelReady)
                {
                    GpuInfo168 info = default;
                    if (QueryIntelGpuInfoAll(ref info) == 0 && !double.IsNaN(info.GpuLoadCore))
                    {
                        snapshot.IntegratedGpuUsagePercent = Math.Clamp(info.GpuLoadCore, 0.0, 100.0);
                        double igpuTemp = !double.IsNaN(info.GpuTempGpu) && info.GpuTempGpu is > 10 and < 120
                            ? info.GpuTempGpu
                            : (!double.IsNaN(info.GpuTempCore) && info.GpuTempCore is > 10 and < 120 ? info.GpuTempCore : 0);
                        if (igpuTemp > 0)
                        {
                            snapshot.IntegratedGpuTempC = Math.Round(igpuTemp, 1);
                        }
                        return;
                    }
                }
            }
            catch
            {
                _intelReady = false;
            }
        }
        else if (snapshot.IntegratedGpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                int usage = GetAmdGpuUsage();
                if (usage >= 0)
                {
                    snapshot.IntegratedGpuUsagePercent = Math.Clamp(usage, 0, 100);
                }
            }
            catch
            {
                // Optional SDK unavailable.
            }
        }
    }

    private static List<StorageDriveInfo> ReadDrivesSnapshot()
    {
        var drives = new List<StorageDriveInfo>();
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed || drive.TotalSize <= 0)
                {
                    continue;
                }

                double totalBytes = drive.TotalSize;
                double freeBytes = drive.AvailableFreeSpace;
                double usedPct = Math.Clamp((totalBytes - freeBytes) / totalBytes * 100.0, 0.0, 100.0);
                string label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? drive.Name.TrimEnd('\\')
                    : $"{drive.Name.TrimEnd('\\')} ({drive.VolumeLabel})";

                drives.Add(new StorageDriveInfo
                {
                    Name = label,
                    FreeBytes = freeBytes,
                    TotalBytes = totalBytes,
                    FreeText = FormatBytes(freeBytes),
                    TotalText = FormatBytes(totalBytes),
                    UsagePercent = usedPct
                });
            }
        }
        catch
        {
            // Ignore transient drive enumeration errors.
        }

        return drives;
    }

    private void SampleNetwork(VitalsSnapshot snapshot)
    {
        try
        {
            long sent = 0;
            long recv = 0;
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                IPv4InterfaceStatistics stats = ni.GetIPv4Statistics();
                sent += stats.BytesSent;
                recv += stats.BytesReceived;
            }

            DateTime now = DateTime.UtcNow;
            if (_prevNetSampleUtc != DateTime.MinValue)
            {
                double secs = (now - _prevNetSampleUtc).TotalSeconds;
                if (secs > 0.1)
                {
                    long dSent = sent >= _prevNetBytesSent ? sent - _prevNetBytesSent : 0;
                    long dRecv = recv >= _prevNetBytesRecv ? recv - _prevNetBytesRecv : 0;
                    snapshot.NetworkUploadMbps = Math.Round(dSent * 8.0 / secs / 1_000_000.0, 2);
                    snapshot.NetworkDownloadMbps = Math.Round(dRecv * 8.0 / secs / 1_000_000.0, 2);
                }
            }

            _prevNetBytesSent = sent;
            _prevNetBytesRecv = recv;
            _prevNetSampleUtc = now;
        }
        catch
        {
            snapshot.NetworkUploadMbps = 0;
            snapshot.NetworkDownloadMbps = 0;
        }
    }

    public static string FormatBytes(double bytes)
    {
        const double gb = 1024.0 * 1024.0 * 1024.0;
        const double tb = gb * 1024.0;
        return bytes >= tb
            ? $"{bytes / tb:0.00} TB"
            : $"{bytes / gb:0} GB";
    }

    private static string ReadCpuNameFromRegistry()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? name = key?.GetValue("ProcessorNameString") as string;
            return string.IsNullOrWhiteSpace(name) ? "Unknown CPU" : name.Trim();
        }
        catch
        {
            return "Unknown CPU";
        }
    }

    private static (string Discrete, string Integrated, bool IsAmdDiscrete) ReadGpuNamesFromRegistry()
    {
        string discrete = "NVIDIA GeForce RTX";
        string integrated = "Intel Integrated Graphics";
        bool foundDiscrete = false;
        bool foundIntegrated = false;
        bool isAmdDiscrete = false;

        try
        {
            using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (classKey is not null)
            {
                foreach (string subName in classKey.GetSubKeyNames())
                {
                    if (subName.Length != 4 || !char.IsDigit(subName[0]))
                    {
                        continue;
                    }

                    using RegistryKey? sub = classKey.OpenSubKey(subName);
                    string? desc = sub?.GetValue("DriverDesc") as string;
                    if (string.IsNullOrWhiteSpace(desc))
                    {
                        continue;
                    }

                    if (!foundDiscrete && desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                    {
                        discrete = desc.Trim();
                        foundDiscrete = true;
                        isAmdDiscrete = false;
                    }
                    else if (!foundIntegrated && desc.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                    {
                        integrated = desc.Trim();
                        foundIntegrated = true;
                    }
                    else if (desc.Contains("AMD", StringComparison.OrdinalIgnoreCase) || desc.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
                    {
                        if (desc.Contains("RX ", StringComparison.OrdinalIgnoreCase) && !foundDiscrete)
                        {
                            discrete = desc.Trim();
                            foundDiscrete = true;
                            isAmdDiscrete = true;
                        }
                        else if (!foundIntegrated)
                        {
                            integrated = desc.Trim();
                            foundIntegrated = true;
                        }
                    }
                }
            }
        }
        catch
        {
            // Keep defaults.
        }

        return (discrete, integrated, isAmdDiscrete);
    }
}
