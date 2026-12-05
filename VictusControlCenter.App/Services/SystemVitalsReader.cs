using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.App.Services;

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
    public double? DiscreteGpuPowerW { get; set; }
    public uint? DiscreteGpuClockCoreMhz { get; set; }
    public uint? DiscreteGpuClockMemoryMhz { get; set; }
    public double? DiscreteGpuVramUsedGb { get; set; }
    public double? DiscreteGpuVramTotalGb { get; set; }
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
public sealed class SystemVitalsReader : IDisposable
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

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint gpu;
        public uint memory;
    }

    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2", ExactSpelling = true)]
    private static extern int NvmlInit();

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2", ExactSpelling = true)]
    private static extern int NvmlDeviceGetHandleByIndex(uint index, out IntPtr device);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature", ExactSpelling = true)]
    private static extern int NvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetUtilizationRates", ExactSpelling = true)]
    private static extern int NvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization util);

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong total;
        public ulong free;
        public ulong used;
    }

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerUsage", ExactSpelling = true)]
    private static extern int NvmlDeviceGetPowerUsage(IntPtr device, out uint powerMw);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetClockInfo", ExactSpelling = true)]
    private static extern int NvmlDeviceGetClockInfo(IntPtr device, int clockType, out uint clockMhz);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo", ExactSpelling = true)]
    private static extern int NvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

    [DllImport("nvml.dll", EntryPoint = "nvmlShutdown", ExactSpelling = true)]
    private static extern int NvmlShutdown();

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfTable2Ex(int level, out IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(IntPtr memory);

    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;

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

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCloseQuery(IntPtr hQuery);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public uint LuidLowPart;
        public int LuidHighPart;
        public uint Flags;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumAdapters();
        void MakeWindowAssociation();
        void GetWindowAssociation();
        void CreateSwapChain();
        void CreateSoftwareAdapter();
        [PreserveSig]
        int EnumAdapters1(uint adapter, out IDXGIAdapter1 ppAdapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumOutputs();
        void GetDesc();
        void CheckInterfaceSupport();
        [PreserveSig]
        int GetDesc1(out DXGI_ADAPTER_DESC1 pDesc);
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IDXGIFactory1 ppFactory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(
        uint firmwareTableProviderSignature,
        uint firmwareTableId,
        byte[]? pFirmwareTableBuffer,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out long totalMemoryInKilobytes);

    private readonly string _cpuName;
    private readonly string _discreteGpuName;
    private readonly string _integratedGpuName;
    private readonly bool _isAmdDiscrete;
    private readonly object _drivesLock = new();
    private List<StorageDriveInfo> _cachedDrives;
    private DateTime _lastDrivesRefreshUtc;
    private readonly string? _dgpuLuidPrefix;
    private readonly string? _igpuLuidPrefix;
    private readonly object _sampleLock = new();
    private bool _disposed;

    private bool _nvidiaAttempted;
    private bool _nvidiaReady;
    private bool _nvmlAttempted;
    private bool _nvmlReady;
    private IntPtr _nvmlDevice;
    private bool _intelAttempted;
    private bool _intelReady;
    private bool _perfCounterBroken;
    private bool _pdhGpuAttempted;
    private bool _pdhGpuPrimed;
    private IntPtr _pdhGpuQuery;
    private IntPtr _pdhGpuCounter;

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasPrevCpuTimes;

    private ulong _prevNetBytesSent;
    private ulong _prevNetBytesRecv;
    private DateTime _prevNetSampleUtc = DateTime.MinValue;

    static SystemVitalsReader()
    {
        EnsureNativeResolver();
    }

    public SystemVitalsReader()
    {
        _cpuName = ReadCpuNameFromRegistry();
        (_discreteGpuName, _integratedGpuName, _isAmdDiscrete) = ReadGpuNamesFromRegistry();
        (_dgpuLuidPrefix, _igpuLuidPrefix) = DiscoverGpuLuids(_isAmdDiscrete);
        _cachedDrives = ReadDrivesSnapshot();
        _lastDrivesRefreshUtc = DateTime.UtcNow;
    }

    public IReadOnlyList<StorageDriveInfo> GetDrivesSnapshot(bool forceRefresh = false)
    {
        lock (_drivesLock)
        {
            if (forceRefresh || (DateTime.UtcNow - _lastDrivesRefreshUtc).TotalSeconds >= 30)
            {
                _cachedDrives = ReadDrivesSnapshot();
                _lastDrivesRefreshUtc = DateTime.UtcNow;
            }

            return new List<StorageDriveInfo>(_cachedDrives);
        }
    }

    public IReadOnlyList<StorageDriveInfo> GetStartupDrives() => GetDrivesSnapshot(forceRefresh: false);

    public sealed class SystemHardwareInfoSnapshot
    {
        public string DeviceName { get; init; } = string.Empty;
        public string ModelSummary { get; init; } = string.Empty;
        public string SystemSku { get; init; } = string.Empty;
        public string ProcessorName { get; init; } = string.Empty;
        public string ProcessorSub { get; init; } = string.Empty;
        public string RamSummary { get; init; } = string.Empty;
        public string RamSub { get; init; } = string.Empty;
        public string GraphicsSummary { get; init; } = string.Empty;
        public string GraphicsSub { get; init; } = string.Empty;
        public string GraphicsDetail { get; init; } = string.Empty;
        public string StorageSummary { get; init; } = string.Empty;
        public string StorageSub { get; init; } = string.Empty;
        public string BiosVersion { get; init; } = string.Empty;
        public string OsVersion { get; init; } = string.Empty;
        public string AppVersion { get; init; } = "1.4.7.0";
    }

    public SystemHardwareInfoSnapshot GetHardwareInfoSnapshot(VitalsSnapshot? liveVitals, HardwareCapabilitiesDto? caps)
    {
        string deviceName = Environment.MachineName;
        var (localSku, localModel) = MainWindow.ReadLocalBiosIdentity();
        string modelName = !string.IsNullOrWhiteSpace(caps?.SystemModel)
            ? caps.SystemModel
            : (!string.IsNullOrWhiteSpace(localModel) ? localModel : caps?.ModelName ?? "HP Victus / OMEN");
        string sku = !string.IsNullOrWhiteSpace(caps?.SystemSku) ? caps.SystemSku : localSku;
        string modelSummary = string.IsNullOrWhiteSpace(sku) || string.Equals(modelName, sku, StringComparison.OrdinalIgnoreCase)
            ? modelName
            : $"{modelName} ({sku})";

        var (cpuName, baseGhz, logicalCores) = ReadCpuDetailsFromRegistry();
        string cpuFullName = !string.IsNullOrWhiteSpace(caps?.CpuName) ? caps.CpuName : cpuName;
        string cpuSub = baseGhz > 0
            ? $"{baseGhz:0.00} GHz · {logicalCores} Threads"
            : $"{logicalCores} Threads";

        var (installedGb, usableGb, speedMt) = ReadMemoryHardwareDetails();
        string ramSummary = installedGb > 0 ? $"{installedGb:0.#} GB" : $"{usableGb:0.#} GB";
        string ramSub = speedMt > 0
            ? $"{usableGb:0.#} GB usable · {speedMt} MT/s"
            : $"{usableGb:0.#} GB usable";

        var (dgpuVramGb, igpuVramGb) = ReadDxgiAdapterVramGb(_isAmdDiscrete);
        double resolvedDgpuVram = liveVitals?.DiscreteGpuVramTotalGb ?? dgpuVramGb;
        string dgpuName = !string.IsNullOrWhiteSpace(liveVitals?.DiscreteGpuName) ? liveVitals.DiscreteGpuName : _discreteGpuName;
        string igpuName = !string.IsNullOrWhiteSpace(liveVitals?.IntegratedGpuName) ? liveVitals.IntegratedGpuName : _integratedGpuName;
        string graphicsSummary = resolvedDgpuVram > 0
            ? $"{resolvedDgpuVram:0.#} GB"
            : (!string.IsNullOrWhiteSpace(dgpuName) ? dgpuName : igpuName);
        string graphicsSub = !string.IsNullOrWhiteSpace(dgpuName) && !string.IsNullOrWhiteSpace(igpuName)
            ? "Multiple GPUs installed"
            : dgpuName;
        string graphicsDetail = BuildGraphicsDetail(dgpuName, resolvedDgpuVram, igpuName, igpuVramGb);

        IReadOnlyList<StorageDriveInfo> drives = liveVitals?.Drives is { Count: > 0 } ? liveVitals.Drives : GetDrivesSnapshot();
        double totalStorageBytes = drives.Sum(d => d.TotalBytes);
        double usedStorageBytes = drives.Sum(d => Math.Max(0, d.TotalBytes - d.FreeBytes));
        string storageSummary = totalStorageBytes > 0 ? FormatStorageCapacity(totalStorageBytes) : "--";
        string storageSub = totalStorageBytes > 0
            ? $"{FormatStorageCapacity(usedStorageBytes)} of {FormatStorageCapacity(totalStorageBytes)} used"
            : string.Empty;

        string biosVersion = ReadBiosVersionFromRegistry();
        string osVersion = ReadWindowsVersionFromRegistry();
        string appVersion = typeof(SystemVitalsReader).Assembly.GetName().Version?.ToString(4) ?? "1.4.7.0";

        return new SystemHardwareInfoSnapshot
        {
            DeviceName = deviceName,
            ModelSummary = modelSummary,
            SystemSku = sku,
            ProcessorName = cpuFullName,
            ProcessorSub = cpuSub,
            RamSummary = ramSummary,
            RamSub = ramSub,
            GraphicsSummary = graphicsSummary,
            GraphicsSub = graphicsSub,
            GraphicsDetail = graphicsDetail,
            StorageSummary = storageSummary,
            StorageSub = storageSub,
            BiosVersion = biosVersion,
            OsVersion = osVersion,
            AppVersion = appVersion
        };
    }

    private static string BuildGraphicsDetail(string dgpuName, double dgpuVramGb, string igpuName, double igpuVramGb)
    {
        List<string> lines = [];
        if (!string.IsNullOrWhiteSpace(dgpuName))
        {
            lines.Add(dgpuVramGb > 0 ? $"{dgpuName} ({dgpuVramGb:0.#} GB)" : dgpuName);
        }
        if (!string.IsNullOrWhiteSpace(igpuName) && !string.Equals(igpuName, dgpuName, StringComparison.OrdinalIgnoreCase))
        {
            lines.Add(igpuVramGb > 0 ? $"{igpuName} ({FormatVramMbOrGb(igpuVramGb)})" : igpuName);
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string FormatVramMbOrGb(double gb)
    {
        double mb = gb * 1024.0;
        return mb < 1024.0 ? $"{Math.Round(mb):0} MB" : $"{gb:0.#} GB";
    }

    private static string FormatStorageCapacity(double bytes)
    {
        const double oneGiB = 1024.0 * 1024.0 * 1024.0;
        const double oneTiB = oneGiB * 1024.0;
        if (bytes >= oneTiB)
        {
            return $"{bytes / oneTiB:0.##} TB";
        }
        return $"{bytes / oneGiB:0.#} GB";
    }

    private static (string Name, double BaseGhz, int LogicalCores) ReadCpuDetailsFromRegistry()
    {
        string name = ReadCpuNameFromRegistry();
        double baseGhz = 0;
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("~MHz") is int mhz && mhz > 0)
            {
                baseGhz = mhz / 1000.0;
            }
        }
        catch
        {
            // Ignore registry clock read errors.
        }
        return (name, baseGhz, Environment.ProcessorCount);
    }

    private static (double InstalledGb, double UsableGb, int SpeedMt) ReadMemoryHardwareDetails()
    {
        double usableGb = 0;
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem) && mem.ullTotalPhys > 0)
        {
            usableGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
        }

        double installedGb = usableGb;
        try
        {
            if (GetPhysicallyInstalledSystemMemory(out long kb) && kb > 0)
            {
                installedGb = kb / (1024.0 * 1024.0);
            }
        }
        catch
        {
            // Fall back to GlobalMemoryStatusEx total.
        }

        int speedMt = ReadMemorySpeedMtFromSmbios();
        return (installedGb, usableGb, speedMt);
    }

    private static int ReadMemorySpeedMtFromSmbios()
    {
        try
        {
            const uint rsmbSig = 0x52534D42; // 'RSMB'
            uint needed = GetSystemFirmwareTable(rsmbSig, 0, null, 0);
            if (needed < 16 || needed > 1024 * 1024)
            {
                return 0;
            }

            byte[] buf = new byte[needed];
            uint written = GetSystemFirmwareTable(rsmbSig, 0, buf, needed);
            if (written < 16)
            {
                return 0;
            }

            int pos = 8;
            int maxSpeed = 0;
            while (pos + 4 <= buf.Length)
            {
                byte type = buf[pos];
                byte len = buf[pos + 1];
                if (len < 4 || pos + len > buf.Length)
                {
                    break;
                }

                if (type == 17 && len >= 0x22)
                {
                    ushort sizeField = BitConverter.ToUInt16(buf, pos + 0x0C);
                    if (sizeField > 0 && sizeField != 0xFFFF)
                    {
                        int speed = BitConverter.ToUInt16(buf, pos + 0x15);
                        if (len >= 0x56)
                        {
                            int configured = BitConverter.ToUInt16(buf, pos + 0x54);
                            if (configured is >= 800 and <= 12800)
                            {
                                speed = configured;
                            }
                        }

                        if (speed is >= 800 and <= 12800 && speed > maxSpeed)
                        {
                            maxSpeed = speed;
                        }
                    }
                }

                int next = pos + len;
                while (next + 1 < buf.Length && !(buf[next] == 0 && buf[next + 1] == 0))
                {
                    next++;
                }
                pos = next + 2;
                if (type == 127)
                {
                    break;
                }
            }

            return maxSpeed;
        }
        catch
        {
            return 0;
        }
    }

    private static (double DgpuVramGb, double IgpuVramGb) ReadDxgiAdapterVramGb(bool isAmdDiscrete)
    {
        double dgpuGb = 0;
        double igpuGb = 0;
        IDXGIFactory1? factory = null;
        try
        {
            Guid iid = new("770aae78-f26f-4dba-a829-253c83d1b387");
            if (CreateDXGIFactory1(ref iid, out factory) != 0 || factory is null)
            {
                return (0, 0);
            }

            for (uint i = 0; i < 12; i++)
            {
                IDXGIAdapter1? adapter = null;
                try
                {
                    if (factory.EnumAdapters1(i, out adapter) != 0 || adapter is null)
                    {
                        break;
                    }

                    if (adapter.GetDesc1(out DXGI_ADAPTER_DESC1 desc) != 0 || (desc.Flags & 2) != 0 || desc.VendorId == 0x1414)
                    {
                        continue;
                    }

                    double vramGb = desc.DedicatedVideoMemory.ToUInt64() / (1024.0 * 1024.0 * 1024.0);
                    if (desc.VendorId == 0x10DE || (desc.VendorId == 0x1002 && isAmdDiscrete && desc.Description.Contains("RX ", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (vramGb > dgpuGb) dgpuGb = vramGb;
                    }
                    else if (desc.VendorId is 0x8086 or 0x1002)
                    {
                        if (vramGb > igpuGb) igpuGb = vramGb;
                    }
                }
                finally
                {
                    if (adapter is not null && Marshal.IsComObject(adapter))
                    {
                        Marshal.FinalReleaseComObject(adapter);
                    }
                }
            }
        }
        catch
        {
            // Ignore DXGI errors.
        }
        finally
        {
            if (factory is not null && Marshal.IsComObject(factory))
            {
                Marshal.FinalReleaseComObject(factory);
            }
        }

        return (dgpuGb, igpuGb);
    }

    private static string ReadBiosVersionFromRegistry()
    {
        try
        {
            using RegistryKey? biosKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            string ver = (biosKey?.GetValue("BIOSVersion")?.ToString() ?? string.Empty).Trim();
            string date = (biosKey?.GetValue("BIOSReleaseDate")?.ToString() ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(ver) && !string.IsNullOrEmpty(date))
            {
                return $"{ver} ({date})";
            }
            return string.IsNullOrEmpty(ver) ? "--" : ver;
        }
        catch
        {
            return "--";
        }
    }

    private static string ReadWindowsVersionFromRegistry()
    {
        try
        {
            using RegistryKey? cv = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (cv is not null)
            {
                string displayVer = (cv.GetValue("DisplayVersion")?.ToString() ?? string.Empty).Trim();
                string build = (cv.GetValue("CurrentBuild")?.ToString() ?? string.Empty).Trim();
                object? ubr = cv.GetValue("UBR");
                string buildFull = ubr is int u && !string.IsNullOrEmpty(build) ? $"{build}.{u}" : build;
                string winName = int.TryParse(build, out int bNum) && bNum >= 22000 ? "Windows 11" : "Windows 10";
                return string.IsNullOrEmpty(displayVer)
                    ? $"{winName} (Build {buildFull})"
                    : $"{winName} {displayVer} (Build {buildFull})";
            }
        }
        catch
        {
            // Ignore registry lookup errors.
        }

        return Environment.OSVersion.VersionString;
    }

    public VitalsSnapshot Sample(
        double? serviceCpuTempC = null,
        double? serviceIgpuTempC = null,
        double? serviceIgpuLoad = null,
        double? serviceDgpuLoad = null)
    {
        lock (_sampleLock)
        {
            if (_disposed)
            {
                return new VitalsSnapshot
                {
                    CpuName = _cpuName,
                    DiscreteGpuName = _discreteGpuName,
                    IntegratedGpuName = _integratedGpuName
                };
            }

            var snapshot = new VitalsSnapshot
            {
                CpuName = _cpuName,
                CpuTempC = serviceCpuTempC,
                DiscreteGpuName = _discreteGpuName,
                IntegratedGpuName = _integratedGpuName,
                Drives = [.. GetDrivesSnapshot(forceRefresh: false)]
            };

            snapshot.CpuUsagePercent = ReadCpuUsagePercent();
            SampleMemory(snapshot);
            SamplePdhGpuLoads(out double dgpuPdhLoad, out double igpuPdhLoad);
            SampleDiscreteGpu(snapshot, dgpuPdhLoad, serviceDgpuLoad);
            SampleIntegratedGpu(snapshot, igpuPdhLoad, serviceIgpuTempC ?? serviceCpuTempC, serviceIgpuLoad);
            SampleNetwork(snapshot);
            return snapshot;
        }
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

    private void SampleDiscreteGpu(VitalsSnapshot snapshot, double dgpuPdhLoad, double? serviceDgpuLoad)
    {
        double bestLoad = Math.Max(dgpuPdhLoad, serviceDgpuLoad ?? 0);

        if (_isAmdDiscrete && _discreteGpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                int temp = GetAmdGpuTemperature();
                int util = GetAmdGpuUsage();
                if (temp > 0 || util > 0 || bestLoad > 0)
                {
                    snapshot.DiscreteGpuActive = true;
                    snapshot.DiscreteGpuTempC = temp > 0 ? temp : null;
                    snapshot.DiscreteGpuUsagePercent = Math.Clamp(Math.Max(util, bestLoad), 0, 100);
                    return;
                }
            }
            catch
            {
                // Fall through to NVIDIA probe or mark inactive.
            }
        }

        // Prevent waking a sleeping NVIDIA dGPU (D3cold) on Hybrid/Optimus laptops.
        if (!GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake())
        {
            snapshot.DiscreteGpuActive = false;
            snapshot.DiscreteGpuTempC = null;
            snapshot.DiscreteGpuUsagePercent = 0;
            snapshot.DiscreteGpuPowerW = null;
            snapshot.DiscreteGpuClockCoreMhz = null;
            snapshot.DiscreteGpuClockMemoryMhz = null;
            snapshot.DiscreteGpuVramUsedGb = null;
            snapshot.DiscreteGpuVramTotalGb = null;
            return;
        }

        int tempC = 0;
        int utilPct = 0;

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

            if (_nvidiaReady)
            {
                tempC = NvidiaApiGetGpuTemperature();
                utilPct = NvidiaApiGetGpuUtilization();
            }
        }
        catch
        {
            _nvidiaReady = false;
        }

        // Fallback/supplement via NVML (System32\nvml.dll)
        try
        {
            if (!_nvmlAttempted)
            {
                _nvmlAttempted = true;
                if (NvmlInit() == 0 && NvmlDeviceGetHandleByIndex(0, out _nvmlDevice) == 0 && _nvmlDevice != IntPtr.Zero)
                {
                    _nvmlReady = true;
                }
            }

            if (_nvmlReady && _nvmlDevice != IntPtr.Zero)
            {
                if (tempC <= 0 && NvmlDeviceGetTemperature(_nvmlDevice, 0, out uint nvmlTemp) == 0 && nvmlTemp is > 10 and < 120)
                {
                    tempC = (int)nvmlTemp;
                }
                if (NvmlDeviceGetUtilizationRates(_nvmlDevice, out NvmlUtilization nvmlUtil) == 0 && nvmlUtil.gpu <= 100)
                {
                    utilPct = Math.Max(utilPct, (int)nvmlUtil.gpu);
                }

                if (NvmlDeviceGetPowerUsage(_nvmlDevice, out uint powerMw) == 0 && powerMw is > 0 and < 500_000)
                {
                    snapshot.DiscreteGpuPowerW = Math.Round(powerMw / 1000.0, 1);
                }

                if (NvmlDeviceGetClockInfo(_nvmlDevice, 0, out uint coreMhz) == 0 && coreMhz > 0)
                {
                    snapshot.DiscreteGpuClockCoreMhz = coreMhz;
                }

                if (NvmlDeviceGetClockInfo(_nvmlDevice, 2, out uint memMhz) == 0 && memMhz > 0)
                {
                    snapshot.DiscreteGpuClockMemoryMhz = memMhz;
                }

                if (NvmlDeviceGetMemoryInfo(_nvmlDevice, out NvmlMemory memInfo) == 0 && memInfo.total > 0)
                {
                    const double OneGb = 1024.0 * 1024.0 * 1024.0;
                    snapshot.DiscreteGpuVramTotalGb = Math.Round(memInfo.total / OneGb, 1);
                    snapshot.DiscreteGpuVramUsedGb = Math.Round(memInfo.used / OneGb, 2);
                }
            }
        }
        catch
        {
            _nvmlReady = false;
        }

        double finalLoad = Math.Clamp(Math.Max(utilPct, bestLoad), 0.0, 100.0);
        if (tempC <= 0 && finalLoad <= 0)
        {
            snapshot.DiscreteGpuActive = false;
            snapshot.DiscreteGpuTempC = null;
            snapshot.DiscreteGpuUsagePercent = 0;
            return;
        }

        snapshot.DiscreteGpuActive = tempC > 0 || finalLoad > 0;
        snapshot.DiscreteGpuTempC = tempC > 0 ? tempC : null;
        snapshot.DiscreteGpuUsagePercent = Math.Round(finalLoad, 0);
    }

    private void SampleIntegratedGpu(
        VitalsSnapshot snapshot,
        double igpuPdhLoad,
        double? fallbackIgpuTempC,
        double? serviceIgpuLoad)
    {
        double bestLoad = Math.Max(igpuPdhLoad, serviceIgpuLoad ?? 0);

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
                    if (QueryIntelGpuInfoAll(ref info) == 0 &&
                        !double.IsNaN(info.GpuLoadCore) &&
                        info.GpuLoadCore is >= 0 and <= 100)
                    {
                        bestLoad = Math.Max(bestLoad, info.GpuLoadCore);
                        double igpuTemp = !double.IsNaN(info.GpuTempGpu) && info.GpuTempGpu is > 10 and < 120
                            ? info.GpuTempGpu
                            : (!double.IsNaN(info.GpuTempCore) && info.GpuTempCore is > 10 and < 120 ? info.GpuTempCore : 0);
                        if (igpuTemp > 0)
                        {
                            snapshot.IntegratedGpuTempC = Math.Round(igpuTemp, 1);
                        }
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
                if (usage is >= 0 and <= 100)
                {
                    bestLoad = Math.Max(bestLoad, usage);
                }
            }
            catch
            {
                // Optional SDK unavailable.
            }
        }

        snapshot.IntegratedGpuUsagePercent = Math.Clamp(Math.Round(bestLoad, 0), 0.0, 100.0);
        if (snapshot.IntegratedGpuTempC is null && fallbackIgpuTempC is > 10 and < 120)
        {
            snapshot.IntegratedGpuTempC = Math.Round(fallbackIgpuTempC.Value, 1);
        }
    }

    private void SamplePdhGpuLoads(out double dgpuLoad, out double igpuLoad)
    {
        dgpuLoad = 0;
        igpuLoad = 0;
        try
        {
            if (!_pdhGpuAttempted)
            {
                _pdhGpuAttempted = true;
                if (PdhOpenQueryW(null, IntPtr.Zero, out _pdhGpuQuery) == 0 && _pdhGpuQuery != IntPtr.Zero)
                {
                    if (PdhAddEnglishCounterW(_pdhGpuQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _pdhGpuCounter) == 0)
                    {
                        _ = PdhCollectQueryData(_pdhGpuQuery);
                    }
                    else
                    {
                        PdhCloseQuery(_pdhGpuQuery);
                        _pdhGpuQuery = IntPtr.Zero;
                        _pdhGpuCounter = IntPtr.Zero;
                    }
                }
            }

            if (_pdhGpuQuery == IntPtr.Zero || _pdhGpuCounter == IntPtr.Zero)
            {
                return;
            }

            if (PdhCollectQueryData(_pdhGpuQuery) != 0)
            {
                return;
            }

            if (!_pdhGpuPrimed)
            {
                _pdhGpuPrimed = true;
                return;
            }

            uint bufSize = 0;
            uint status = PdhGetFormattedCounterArrayW(_pdhGpuCounter, PdhFmtDouble, ref bufSize, out uint count, IntPtr.Zero);
            if (status != PdhMoreData || bufSize == 0)
            {
                return;
            }

            IntPtr buf = Marshal.AllocHGlobal((int)bufSize);
            try
            {
                if (PdhGetFormattedCounterArrayW(_pdhGpuCounter, PdhFmtDouble, ref bufSize, out count, buf) != 0 || count == 0)
                {
                    return;
                }

                var sumByEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                int stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_DOUBLE>();
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_DOUBLE>(IntPtr.Add(buf, i * stride));
                    if (item.FmtValue.CStatus != 0 || item.FmtValue.DoubleValue <= 0.01)
                    {
                        continue;
                    }

                    string? inst = Marshal.PtrToStringUni(item.szName);
                    if (string.IsNullOrEmpty(inst))
                    {
                        continue;
                    }

                    int luidIdx = inst.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
                    if (luidIdx < 0)
                    {
                        continue;
                    }

                    string engineKey = inst[luidIdx..];
                    sumByEngine.TryGetValue(engineKey, out double prev);
                    sumByEngine[engineKey] = prev + item.FmtValue.DoubleValue;
                }

                foreach (var kv in sumByEngine)
                {
                    if (_dgpuLuidPrefix is not null && kv.Key.StartsWith(_dgpuLuidPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        if (kv.Value > dgpuLoad)
                        {
                            dgpuLoad = kv.Value;
                        }
                    }
                    else if (_igpuLuidPrefix is not null && kv.Key.StartsWith(_igpuLuidPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        if (kv.Value > igpuLoad)
                        {
                            igpuLoad = kv.Value;
                        }
                    }
                }

                dgpuLoad = Math.Clamp(dgpuLoad, 0.0, 100.0);
                igpuLoad = Math.Clamp(igpuLoad, 0.0, 100.0);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch
        {
            // Ignore transient PDH counter errors.
        }
    }

    private static (string? DgpuLuidPrefix, string? IgpuLuidPrefix) DiscoverGpuLuids(bool isAmdDiscrete)
    {
        string? dgpu = null;
        string? igpu = null;
        IDXGIFactory1? factory = null;
        try
        {
            Guid iid = new("770aae78-f26f-4dba-a829-253c83d1b387");
            if (CreateDXGIFactory1(ref iid, out factory) != 0 || factory is null)
            {
                return (null, null);
            }

            for (uint i = 0; i < 12; i++)
            {
                IDXGIAdapter1? adapter = null;
                try
                {
                    if (factory.EnumAdapters1(i, out adapter) != 0 || adapter is null)
                    {
                        break;
                    }

                    if (adapter.GetDesc1(out DXGI_ADAPTER_DESC1 desc) != 0)
                    {
                        continue;
                    }

                    // Skip software renderers (Microsoft Basic Render Driver, Flags & 2)
                    if ((desc.Flags & 2) != 0 || desc.VendorId == 0x1414)
                    {
                        continue;
                    }

                    string luidPrefix = $"luid_0x{desc.LuidHighPart:X8}_0x{desc.LuidLowPart:X8}";
                    if (desc.VendorId == 0x10DE)
                    {
                        dgpu ??= luidPrefix;
                    }
                    else if (desc.VendorId == 0x8086)
                    {
                        igpu ??= luidPrefix;
                    }
                    else if (desc.VendorId == 0x1002)
                    {
                        if (isAmdDiscrete && desc.Description.Contains("RX ", StringComparison.OrdinalIgnoreCase))
                        {
                            dgpu ??= luidPrefix;
                        }
                        else
                        {
                            igpu ??= luidPrefix;
                        }
                    }
                }
                finally
                {
                    if (adapter is not null && Marshal.IsComObject(adapter))
                    {
                        Marshal.FinalReleaseComObject(adapter);
                    }
                }
            }
        }
        catch
        {
            // Ignore DXGI enumeration failure.
        }
        finally
        {
            if (factory is not null && Marshal.IsComObject(factory))
            {
                Marshal.FinalReleaseComObject(factory);
            }
        }

        return (dgpu, igpu);
    }

    private static List<StorageDriveInfo> ReadDrivesSnapshot()
    {
        var drives = new List<StorageDriveInfo>();
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady || drive.TotalSize <= 0)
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
        IntPtr table = IntPtr.Zero;
        try
        {
            // MibIfTableNormal (0) omits stacked NDIS filter rows; stride = sizeof(MIB_IF_ROW2) = 1352 on x64.
            if (GetIfTable2Ex(0, out table) != 0 || table == IntPtr.Zero)
            {
                snapshot.NetworkUploadMbps = 0;
                snapshot.NetworkDownloadMbps = 0;
                return;
            }

            const int RowStride = 1352;
            const int OffsetType = 1128;
            const int OffsetFlags = 1152;
            const int OffsetOperStatus = 1156;
            const int OffsetInOctets = 1208;
            const int OffsetOutOctets = 1280;

            uint numEntries = unchecked((uint)Marshal.ReadInt32(table, 0));
            ulong sent = 0;
            ulong recv = 0;

            for (uint i = 0; i < numEntries; i++)
            {
                IntPtr row = IntPtr.Add(table, 8 + (int)i * RowStride);
                uint ifType = unchecked((uint)Marshal.ReadInt32(row, OffsetType));
                if (ifType is 24 or 131) // IF_TYPE_SOFTWARE_LOOPBACK / IF_TYPE_TUNNEL
                {
                    continue;
                }

                byte flags = Marshal.ReadByte(row, OffsetFlags);
                if ((flags & 0x02) != 0) // FilterInterface
                {
                    continue;
                }

                uint operStatus = unchecked((uint)Marshal.ReadInt32(row, OffsetOperStatus));
                if (operStatus != 1) // IfOperStatusUp
                {
                    continue;
                }

                recv += unchecked((ulong)Marshal.ReadInt64(row, OffsetInOctets));
                sent += unchecked((ulong)Marshal.ReadInt64(row, OffsetOutOctets));
            }

            DateTime now = DateTime.UtcNow;
            if (_prevNetSampleUtc != DateTime.MinValue)
            {
                double secs = (now - _prevNetSampleUtc).TotalSeconds;
                if (secs > 0.1)
                {
                    ulong dSent = sent >= _prevNetBytesSent ? sent - _prevNetBytesSent : 0;
                    ulong dRecv = recv >= _prevNetBytesRecv ? recv - _prevNetBytesRecv : 0;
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
        finally
        {
            if (table != IntPtr.Zero)
            {
                FreeMibTable(table);
            }
        }
    }

    public void Dispose()
    {
        lock (_sampleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_pdhGpuQuery != IntPtr.Zero)
            {
                try
                {
                    PdhCloseQuery(_pdhGpuQuery);
                }
                catch
                {
                    // Ignore PDH cleanup error.
                }

                _pdhGpuQuery = IntPtr.Zero;
                _pdhGpuCounter = IntPtr.Zero;
            }

            if (_nvmlReady)
            {
                try
                {
                    NvmlShutdown();
                }
                catch
                {
                    // Ignore NVML cleanup error.
                }

                _nvmlReady = false;
                _nvmlDevice = IntPtr.Zero;
            }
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
