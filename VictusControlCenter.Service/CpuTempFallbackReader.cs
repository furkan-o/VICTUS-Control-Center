using System.IO.MemoryMappedFiles;
using System.Management;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32.SafeHandles;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

/// <summary>
/// Multi-source CPU, per-core, and iGPU temperature reader with prioritized fallback chain:
/// (1) LibreHardwareMonitorLib via WHQL-signed PawnIO driver (CPU Package, per-core DTS, and iGPU),
/// (2) HWiNFO64 Shared Memory (Global\HWiNFO_SENS_SM2),
/// (3) Higher of HP BIOS WMI 0x20008/0x23 Sensor ID 1 (EC CPU/Board thermal sensor) and HP BIOS WMI 0x20009/0x01 Data[1],
/// (4) root\wmi MSAcpi_ThermalZoneTemperature & Windows PDH \Thermal Zone Information(*)\Temperature (excluding static dummy zones).
/// Never falls back to BIOS Sensor ID 0 (IR sensor) or unimplemented IDs 3..15 (which alias to ID 0 on Victus 8BBE).
/// </summary>
public sealed class CpuTempFallbackReader : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr hCounter, uint dwFormat, out uint lpdwType, out PDH_FMT_COUNTERVALUE pValue);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhExpandWildCardPathW(
        string? szDataSource,
        string szWildCardPath,
        char[]? mszExpandedPathList,
        ref uint pcchPathListLength,
        uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    private readonly BiosWmiClient _bios;
    private readonly object _readerLock = new();
    private readonly object _pdhLock = new();
    private IntPtr _pdhQuery;
    private readonly List<(string Path, IntPtr Handle)> _pdhCounters = [];
    private bool _pdhInitAttempted;
    private bool _disposed;

    private Computer? _lhmComputer;
    private bool _lhmInitFailed;
    private DateTime _lastLhmRetryUtc = DateTime.MinValue;
    private bool? _pawnIoAvailable;
    private DateTime _lastPawnIoCheckUtc = DateTime.MinValue;
    private DateTime _lastStoragePollUtc = DateTime.MinValue;

    public string ActiveSource { get; private set; } = "None";
    public List<CpuCoreTempDto> LatestCpuCoreTemps { get; private set; } = [];
    public double? LatestIgpuTempC { get; private set; }
    public double? LatestIgpuLoadPercent { get; private set; }
    public double? LatestDgpuLoadPercent { get; private set; }
    public double? LatestCpuPackagePowerW { get; private set; }
    public double? LatestCpuClockMaxMhz { get; private set; }
    public double? LatestCpuClockAvgMhz { get; private set; }
    public double? LatestDistanceToTjMaxC { get; private set; }
    public List<StorageHealthDto> LatestStorageHealth { get; private set; } = [];

    public CpuTempFallbackReader(BiosWmiClient bios)
    {
        _bios = bios;
    }

    public double? ReadCpuTempC(bool bypassIrSensor = false)
    {
        lock (_readerLock)
        {
            if (_disposed)
            {
                return null;
            }

            // Priority 1: LibreHardwareMonitorLib (uses WHQL-signed PawnIO driver + embedded IntelMSR/AMDFamily17 modules)
            if (IsPawnIoAvailable())
            {
                double? lhmTemp = ReadViaLibreHardwareMonitor(
                    out List<CpuCoreTempDto> lhmCores,
                    out double? lhmIgpu,
                    out double? lhmIgpuLoad,
                    out double? lhmDgpuLoad);
                if (lhmIgpuLoad.HasValue)
                {
                    LatestIgpuLoadPercent = lhmIgpuLoad;
                }
                if (lhmDgpuLoad.HasValue)
                {
                    LatestDgpuLoadPercent = lhmDgpuLoad;
                }
                else if (!GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake())
                {
                    LatestDgpuLoadPercent = 0;
                }

                if (IsPlausibleCelsius(lhmTemp))
                {
                    ActiveSource = "PawnIO (Intel/AMD MSR)";
                    LatestCpuCoreTemps = lhmCores;
                    LatestIgpuTempC = IsPlausibleCelsius(lhmIgpu) ? lhmIgpu : lhmTemp;
                    return lhmTemp;
                }
            }

            // Priority 2: HWiNFO64 Shared Memory (if user has HWiNFO running with Shared Memory enabled)
            double? hwInfoTemp = ReadViaHwInfoSharedMemory(out List<CpuCoreTempDto> hwCores, out double? hwIgpu);
            if (IsPlausibleCelsius(hwInfoTemp))
            {
                ActiveSource = "HWiNFO64 SM2";
                LatestCpuCoreTemps = hwCores;
                LatestIgpuTempC = IsPlausibleCelsius(hwIgpu) ? hwIgpu : hwInfoTemp;
                return hwInfoTemp;
            }

            // Priority 3: HP BIOS WMI CPU/EC sensors.
            // Sensor ID 1 (0x20008/0x23 id=1) is the EC CPU/Board thermal sensor, whereas 0x20009/0x01 Data[1]
            // often lags ~6-9°C behind. Take the higher valid reading. Never query ID 0 (IR) or IDs 3..15.
            LatestCpuCoreTemps = [];
            double? s1 = _bios.GetSensorValue(1);
            double? hpWmi = _bios.ReadHpWmiCpuTempC(out _);
            bool s1Valid = IsPlausibleCelsius(s1) && s1!.Value >= 20.0;
            bool hpValid = IsPlausibleCelsius(hpWmi) && hpWmi!.Value >= 20.0;
            if (s1Valid && hpValid)
            {
                ActiveSource = s1!.Value >= hpWmi!.Value ? "BIOS EC (0x20008/0x23 id=1)" : "BIOS WMI (0x20009/0x01)";
                double best = Math.Max(s1!.Value, hpWmi!.Value);
                LatestIgpuTempC = best;
                return best;
            }
            if (s1Valid)
            {
                ActiveSource = "BIOS EC (0x20008/0x23 id=1)";
                LatestIgpuTempC = s1!.Value;
                return s1!.Value;
            }
            if (hpValid)
            {
                ActiveSource = "BIOS WMI (0x20009/0x01)";
                LatestIgpuTempC = hpWmi!.Value;
                return hpWmi!.Value;
            }

            // Priority 4: Non-static ACPI / PDH thermal zones
            double? acpiNonStatic = TryReadAcpiThermalZone(ignoreStatic3010: true);
            if (acpiNonStatic.HasValue)
            {
                ActiveSource = "ACPI ThermalZone";
                LatestIgpuTempC = acpiNonStatic.Value;
                return acpiNonStatic.Value;
            }

            double? pdhNonStatic = TryReadPdhThermalZone(ignoreStatic2785: true);
            if (pdhNonStatic.HasValue)
            {
                ActiveSource = "PDH ThermalZone";
                LatestIgpuTempC = pdhNonStatic.Value;
                return pdhNonStatic.Value;
            }

            ActiveSource = "None";
            return null;
        }
    }

    public string ProbeAllSources(bool bypassIrSensor = false)
    {
        lock (_readerLock)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"[PawnIO Driver] Available={IsPawnIoAvailable()} ActiveSource={ActiveSource}");
            if (!_disposed && IsPawnIoAvailable())
            {
                double? lhm = ReadViaLibreHardwareMonitor(
                    out List<CpuCoreTempDto> cores,
                    out double? igpu,
                    out double? igpuLoad,
                    out double? dgpuLoad);
                sb.AppendLine($"[LHM+PawnIO] Package={(lhm.HasValue ? lhm.Value.ToString("0.0") : "null")} C, iGPU={(igpu.HasValue ? igpu.Value.ToString("0.0") : "null")} C (Load={(igpuLoad.HasValue ? igpuLoad.Value.ToString("0.0") : "null")}%), dGPU Load={(dgpuLoad.HasValue ? dgpuLoad.Value.ToString("0.0") : "null")}%, Cores={cores.Count}");
            }

            double? hwInfo = ReadViaHwInfoSharedMemory(out List<CpuCoreTempDto> hwCores, out double? hwIgpu);
            sb.AppendLine($"[HWiNFO SM2] Package={(hwInfo.HasValue ? hwInfo.Value.ToString("0.0") : "null")} C, iGPU={(hwIgpu.HasValue ? hwIgpu.Value.ToString("0.0") : "null")} C, Cores={hwCores.Count}");

            double? hpWmi = _bios.ReadHpWmiCpuTempC(out byte[]? hpRaw);
            string hpHex = hpRaw is { Length: > 0 } ? BitConverter.ToString(hpRaw).Replace("-", " ") : "(null)";
            sb.AppendLine($"[HPWMI 0x20009/0x01] TempC={(hpWmi.HasValue ? hpWmi.Value.ToString("0.0") : "null")} Raw=[{hpHex}]");

            sb.AppendLine("[MSAcpi_ThermalZoneTemperature]");
            try
            {
                using var searcher = new ManagementObjectSearcher(@"\\.\root\wmi", "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
                using ManagementObjectCollection results = searcher.Get();
                int count = 0;
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        count++;
                        string name = obj["InstanceName"]?.ToString() ?? "?";
                        double dk = obj["CurrentTemperature"] is null ? 0 : Convert.ToDouble(obj["CurrentTemperature"]);
                        double c = dk / 10.0 - 273.15;
                        sb.AppendLine($"  {name}: {c:0.0} C (raw={dk:0} dK)");
                    }
                }
                if (count == 0)
                {
                    sb.AppendLine("  (no instances)");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  error: {ex.Message}");
            }

            sb.AppendLine(@"[PDH \Thermal Zone Information(*)\Temperature]");
            lock (_pdhLock)
            {
                if (!_pdhInitAttempted)
                {
                    _pdhInitAttempted = true;
                    InitPdhCounters();
                }

                if (_pdhQuery != IntPtr.Zero && _pdhCounters.Count > 0 && PdhCollectQueryData(_pdhQuery) == 0)
                {
                    foreach ((string path, IntPtr counter) in _pdhCounters)
                    {
                        if (PdhGetFormattedCounterValue(counter, PdhFmtDouble, out _, out PDH_FMT_COUNTERVALUE val) == 0 && val.CStatus == 0)
                        {
                            double raw = val.DoubleValue;
                            double c = raw > 200.0 ? raw - 273.15 : raw;
                            sb.AppendLine($"  {path}: {c:0.0} C (raw={raw:0.0})");
                        }
                    }
                }
                else
                {
                    sb.AppendLine("  (no PDH thermal counters)");
                }
            }

            sb.AppendLine("[BIOS GetSensorValue 0x20008/0x23]");
            for (byte id = 0; id < 16; id++)
            {
                if (bypassIrSensor && id == 0)
                {
                    sb.AppendLine("  id=0: (skipped - BypassIrSensor=True)");
                    continue;
                }

                WmiCommandResult r = _bios.InvokeBios(BiosWmiClient.CommandPerformance, BiosWmiClient.SubGetSensorValue, [id, 0, 0, 0]);
                if (r.Success && r.Data.Length > 0)
                {
                    string hex = BitConverter.ToString(r.Data, 0, Math.Min(8, r.Data.Length)).Replace("-", " ");
                    sb.AppendLine($"  id={id}: byte0={r.Data[0]} raw=[{hex}]");
                }
                else if (!string.IsNullOrEmpty(r.Error))
                {
                    sb.AppendLine($"  id={id}: rc={r.ReturnCode} ({r.Error})");
                }
            }

            return sb.ToString().TrimEnd();
        }
    }

    private bool IsPawnIoAvailable()
    {
        if (_pawnIoAvailable == true)
        {
            return true;
        }

        if (_pawnIoAvailable == false && (DateTime.UtcNow - _lastPawnIoCheckUtc).TotalSeconds < 30)
        {
            return false;
        }

        _lastPawnIoCheckUtc = DateTime.UtcNow;
        bool available = ProbePawnIoOnce();
        _pawnIoAvailable = available;
        return available;
    }

    private static bool ProbePawnIoOnce()
    {
        try
        {
            using var sc = new ServiceController("PawnIO");
            if (sc.Status == ServiceControllerStatus.Running)
            {
                return true;
            }
        }
        catch
        {
            // Check device symlink fallback below
        }

        try
        {
            using SafeFileHandle handle = CreateFileW(
                @"\\.\PawnIO",
                0x80000000, // GENERIC_READ
                0x00000001 | 0x00000002,
                IntPtr.Zero,
                3, // OPEN_EXISTING
                0,
                IntPtr.Zero);
            return !handle.IsInvalid;
        }
        catch
        {
            return false;
        }
    }

    private double? ReadViaLibreHardwareMonitor(
        out List<CpuCoreTempDto> coreTemps,
        out double? igpuTemp,
        out double? igpuLoadPercent,
        out double? dgpuLoadPercent)
    {
        coreTemps = [];
        igpuTemp = null;
        igpuLoadPercent = null;
        dgpuLoadPercent = null;

        if (_lhmInitFailed && (DateTime.UtcNow - _lastLhmRetryUtc).TotalSeconds < 30)
        {
            return null;
        }

        try
        {
            if (_lhmComputer is null)
            {
                _lhmInitFailed = false;
                _lhmComputer = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsMemoryEnabled = false,
                    IsMotherboardEnabled = false,
                    IsControllerEnabled = false,
                    IsNetworkEnabled = false,
                    IsStorageEnabled = true
                };
                _lhmComputer.Open();
            }

            double? packageTemp = null;
            double? coreMaxTemp = null;
            double? maxCoreTemp = null;
            double? packagePower = null;
            double? minDistToTjMax = null;
            double clockSum = 0;
            int clockCount = 0;
            double? clockMax = null;

            bool pollNvidia = GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake();
            DateTime now = DateTime.UtcNow;
            bool pollStorage = (now - _lastStoragePollUtc).TotalSeconds >= 30;
            List<StorageHealthDto>? storageList = pollStorage ? [] : null;
            if (pollStorage)
            {
                _lastStoragePollUtc = now;
            }

            foreach (IHardware hw in _lhmComputer.Hardware)
            {
                if (hw.HardwareType == HardwareType.Cpu)
                {
                    hw.Update();
                    foreach (ISensor sensor in hw.Sensors)
                    {
                        if (sensor.Value is not float fVal || float.IsNaN(fVal))
                        {
                            continue;
                        }

                        string name = sensor.Name ?? string.Empty;
                        if (sensor.SensorType == SensorType.Power)
                        {
                            if (name.Contains("Package", StringComparison.OrdinalIgnoreCase) && fVal is >= 0 and < 500)
                            {
                                packagePower = Math.Round(fVal, 1);
                            }
                            continue;
                        }

                        if (sensor.SensorType == SensorType.Clock)
                        {
                            if (!name.Contains("Bus", StringComparison.OrdinalIgnoreCase) && fVal is > 100 and < 10000)
                            {
                                double mhz = Math.Round(fVal, 0);
                                clockSum += mhz;
                                clockCount++;
                                if (!clockMax.HasValue || mhz > clockMax.Value)
                                {
                                    clockMax = mhz;
                                }
                            }
                            continue;
                        }

                        if (sensor.SensorType != SensorType.Temperature)
                        {
                            continue;
                        }

                        double val = Math.Round(fVal, 1);
                        if (name.Contains("Distance", StringComparison.OrdinalIgnoreCase))
                        {
                            if (val is >= -10 and <= 115 && (!minDistToTjMax.HasValue || val < minDistToTjMax.Value))
                            {
                                minDistToTjMax = val;
                            }
                            continue;
                        }

                        if (!IsPlausibleCelsius(val) ||
                            name.Contains("TjMax", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Average", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Tdie", StringComparison.OrdinalIgnoreCase))
                        {
                            packageTemp = val;
                        }
                        else if (name.Contains("Core Max", StringComparison.OrdinalIgnoreCase))
                        {
                            coreMaxTemp = val;
                        }
                        else if (name.Contains("GT", StringComparison.OrdinalIgnoreCase) ||
                                 name.Contains("Graphics", StringComparison.OrdinalIgnoreCase))
                        {
                            igpuTemp ??= val;
                        }
                        else
                        {
                            coreTemps.Add(new CpuCoreTempDto(name, val));
                            if (maxCoreTemp is null || val > maxCoreTemp.Value)
                            {
                                maxCoreTemp = val;
                            }
                        }
                    }
                }
                else if (hw.HardwareType is HardwareType.GpuIntel or HardwareType.GpuAmd or HardwareType.GpuNvidia)
                {
                    string hwName = hw.Name ?? string.Empty;
                    bool isDiscrete = hw.HardwareType == HardwareType.GpuNvidia ||
                                      hwName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                                      hwName.Contains("RX ", StringComparison.OrdinalIgnoreCase);

                    // Skip polling sleeping NVIDIA GPU to avoid waking it from D3cold on Optimus laptops.
                    if (hw.HardwareType == HardwareType.GpuNvidia && !pollNvidia)
                    {
                        dgpuLoadPercent = 0;
                        continue;
                    }

                    hw.Update();
                    foreach (ISensor sensor in hw.Sensors)
                    {
                        if (sensor.SensorType == SensorType.Temperature &&
                            sensor.Value is float gVal &&
                            IsPlausibleCelsius(gVal))
                        {
                            if (!isDiscrete)
                            {
                                igpuTemp ??= Math.Round(gVal, 1);
                            }
                        }
                        else if (sensor.SensorType == SensorType.Load &&
                                 sensor.Value is float lVal &&
                                 !float.IsNaN(lVal) &&
                                 lVal >= 0f && lVal <= 100f)
                        {
                            string sName = sensor.Name ?? string.Empty;
                            if (sName.Contains("Memory", StringComparison.OrdinalIgnoreCase) ||
                                sName.Contains("FrameBuffer", StringComparison.OrdinalIgnoreCase) ||
                                sName.Contains("Bus", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            double roundedLoad = Math.Round(lVal, 1);
                            if (isDiscrete)
                            {
                                if (dgpuLoadPercent is null || roundedLoad > dgpuLoadPercent.Value)
                                {
                                    dgpuLoadPercent = roundedLoad;
                                }
                            }
                            else
                            {
                                if (igpuLoadPercent is null || roundedLoad > igpuLoadPercent.Value)
                                {
                                    igpuLoadPercent = roundedLoad;
                                }
                            }
                        }
                    }
                }
                else if (hw.HardwareType == HardwareType.Storage && storageList is not null)
                {
                    try
                    {
                        hw.Update();
                        double? driveTemp = null;
                        double? healthPct = null;
                        double? writtenTb = null;

                        foreach (ISensor sensor in hw.Sensors)
                        {
                            if (sensor.Value is not float sVal || float.IsNaN(sVal))
                            {
                                continue;
                            }

                            string sName = sensor.Name ?? string.Empty;
                            if (sensor.SensorType == SensorType.Temperature && sVal is >= 5 and <= 110)
                            {
                                driveTemp ??= Math.Round(sVal, 1);
                            }
                            else if (sensor.SensorType == SensorType.Level)
                            {
                                if (sName.Contains("Remaining Life", StringComparison.OrdinalIgnoreCase))
                                {
                                    healthPct = Math.Round(Math.Clamp(sVal, 0, 100), 0);
                                }
                                else if (sName.Contains("Percentage Used", StringComparison.OrdinalIgnoreCase))
                                {
                                    healthPct ??= Math.Round(Math.Clamp(100.0 - sVal, 0, 100), 0);
                                }
                                else if (sName.Contains("Available Spare", StringComparison.OrdinalIgnoreCase))
                                {
                                    healthPct ??= Math.Round(Math.Clamp(sVal, 0, 100), 0);
                                }
                            }
                            else if (sensor.SensorType == SensorType.Data &&
                                     sName.Contains("Data Written", StringComparison.OrdinalIgnoreCase) &&
                                     sVal >= 0)
                            {
                                writtenTb = Math.Round(sVal / 1000.0, 2);
                            }
                        }

                        if (driveTemp.HasValue || healthPct.HasValue || writtenTb.HasValue)
                        {
                            storageList.Add(new StorageHealthDto(hw.Name ?? "NVMe Drive", driveTemp, healthPct, writtenTb));
                        }
                    }
                    catch
                    {
                        // Ignore individual storage SMART errors.
                    }
                }
            }

            LatestCpuPackagePowerW = packagePower;
            LatestDistanceToTjMaxC = minDistToTjMax;
            LatestCpuClockMaxMhz = clockMax;
            LatestCpuClockAvgMhz = clockCount > 0 ? Math.Round(clockSum / clockCount, 0) : null;
            if (storageList is not null)
            {
                LatestStorageHealth = storageList;
            }

            double? resolvedCpuTemp = packageTemp ?? coreMaxTemp ?? maxCoreTemp;
            igpuTemp ??= resolvedCpuTemp;
            return resolvedCpuTemp;
        }
        catch
        {
            _lhmInitFailed = true;
            _pawnIoAvailable = null;
            _lastLhmRetryUtc = DateTime.UtcNow;
            try { _lhmComputer?.Close(); } catch { }
            _lhmComputer = null;
            return null;
        }
    }

    private static double? ReadViaHwInfoSharedMemory(out List<CpuCoreTempDto> coreTemps, out double? igpuTemp)
    {
        coreTemps = [];
        igpuTemp = null;

        string[] mapNames = [@"Global\HWiNFO_SENS_SM2", "HWiNFO_SENS_SM2"];
        foreach (string mapName in mapNames)
        {
            try
            {
                using var mmf = MemoryMappedFile.OpenExisting(mapName, MemoryMappedFileRights.Read);
                using var accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);

                uint sig = accessor.ReadUInt32(0);
                if (sig != 0x53695748) // 'HWiS'
                {
                    continue;
                }

                uint readingOffset = accessor.ReadUInt32(32);
                uint readingSize = accessor.ReadUInt32(36);
                uint readingCount = accessor.ReadUInt32(40);
                if (readingSize < 300 || readingCount == 0 || readingCount > 4096)
                {
                    continue;
                }

                double? packageTemp = null;
                double? coreMaxTemp = null;
                byte[] labelBuf = new byte[128];

                for (uint i = 0; i < readingCount; i++)
                {
                    long basePos = readingOffset + (long)i * readingSize;
                    int readingType = accessor.ReadInt32(basePos); // 1 = SENSOR_TYPE_TEMP
                    if (readingType != 1)
                    {
                        continue;
                    }

                    accessor.ReadArray(basePos + 12, labelBuf, 0, 128);
                    int nullIdx = Array.IndexOf(labelBuf, (byte)0);
                    string label = Encoding.ASCII.GetString(labelBuf, 0, nullIdx >= 0 ? nullIdx : 128);

                    double value = accessor.ReadDouble(basePos + 284);
                    if (!IsPlausibleCelsius(value))
                    {
                        continue;
                    }

                    double rounded = Math.Round(value, 1);
                    if (label.Contains("CPU Package", StringComparison.OrdinalIgnoreCase))
                    {
                        packageTemp = Math.Max(packageTemp ?? 0, rounded);
                    }
                    else if (label.Contains("Core Max", StringComparison.OrdinalIgnoreCase) ||
                             label.Contains("Core Temperatures", StringComparison.OrdinalIgnoreCase))
                    {
                        coreMaxTemp = Math.Max(coreMaxTemp ?? 0, rounded);
                    }
                    else if (label.Contains("CPU GT", StringComparison.OrdinalIgnoreCase) ||
                             label.Contains("iGPU", StringComparison.OrdinalIgnoreCase))
                    {
                        igpuTemp ??= rounded;
                    }
                    else if ((label.StartsWith("P-core", StringComparison.OrdinalIgnoreCase) ||
                              label.StartsWith("E-core", StringComparison.OrdinalIgnoreCase) ||
                              label.StartsWith("Core #", StringComparison.OrdinalIgnoreCase) ||
                              label.StartsWith("CPU Core", StringComparison.OrdinalIgnoreCase)) &&
                             !label.Contains("Distance", StringComparison.OrdinalIgnoreCase))
                    {
                        if (coreTemps.All(c => !string.Equals(c.Name, label, StringComparison.OrdinalIgnoreCase)))
                        {
                            coreTemps.Add(new CpuCoreTempDto(label, rounded));
                        }
                    }
                }

                double? best = packageTemp ?? coreMaxTemp;
                if (IsPlausibleCelsius(best))
                {
                    return best;
                }
            }
            catch
            {
                // HWiNFO shared memory not active
            }
        }

        return null;
    }

    private static double? TryReadAcpiThermalZone(bool ignoreStatic3010)
    {
        try
        {
            double? maxTemp = null;
            using var searcher = new ManagementObjectSearcher(@"\\.\root\wmi", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            using ManagementObjectCollection results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    if (obj["CurrentTemperature"] is null) continue;
                    double tenthsKelvin = Convert.ToDouble(obj["CurrentTemperature"]);
                    if (ignoreStatic3010 && Math.Abs(tenthsKelvin - 3010.0) < 5.0)
                    {
                        continue;
                    }

                    double celsius = tenthsKelvin / 10.0 - 273.15;
                    if (IsPlausibleCelsius(celsius) && celsius > 30.0)
                    {
                        maxTemp = maxTemp.HasValue ? Math.Max(maxTemp.Value, celsius) : celsius;
                    }
                }
            }

            return maxTemp.HasValue ? Math.Round(maxTemp.Value, 1) : null;
        }
        catch
        {
            return null;
        }
    }

    private double? TryReadPdhThermalZone(bool ignoreStatic2785)
    {
        lock (_pdhLock)
        {
            if (_disposed) return null;

            if (!_pdhInitAttempted)
            {
                _pdhInitAttempted = true;
                InitPdhCounters();
            }

            if (_pdhQuery == IntPtr.Zero || _pdhCounters.Count == 0)
            {
                return null;
            }

            if (PdhCollectQueryData(_pdhQuery) != 0)
            {
                return null;
            }

            double? maxTemp = null;
            foreach ((_, IntPtr counter) in _pdhCounters)
            {
                if (PdhGetFormattedCounterValue(counter, PdhFmtDouble, out _, out PDH_FMT_COUNTERVALUE value) == 0 &&
                    value.CStatus == 0)
                {
                    double raw = value.DoubleValue;
                    double celsius = raw > 200.0 ? raw - 273.15 : raw;
                    if (ignoreStatic2785 && Math.Abs(celsius - 27.85) < 0.5)
                    {
                        continue;
                    }

                    if (IsPlausibleCelsius(celsius) && celsius > 30.0)
                    {
                        maxTemp = maxTemp.HasValue ? Math.Max(maxTemp.Value, celsius) : celsius;
                    }
                }
            }

            return maxTemp.HasValue ? Math.Round(maxTemp.Value, 1) : null;
        }
    }

    private void InitPdhCounters()
    {
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _pdhQuery) != 0)
            {
                _pdhQuery = IntPtr.Zero;
                return;
            }

            uint bufLen = 0;
            uint expandRes = PdhExpandWildCardPathW(null, @"\Thermal Zone Information(*)\Temperature", null, ref bufLen, 0);
            if ((expandRes == PdhMoreData || expandRes == 0) && bufLen > 1)
            {
                char[] buffer = new char[bufLen];
                if (PdhExpandWildCardPathW(null, @"\Thermal Zone Information(*)\Temperature", buffer, ref bufLen, 0) == 0)
                {
                    string[] paths = new string(buffer, 0, (int)bufLen).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    foreach (string path in paths)
                    {
                        if (PdhAddEnglishCounterW(_pdhQuery, path, IntPtr.Zero, out IntPtr hCounter) == 0)
                        {
                            _pdhCounters.Add((path, hCounter));
                        }
                    }
                }
            }

            if (_pdhCounters.Count > 0)
            {
                PdhCollectQueryData(_pdhQuery);
            }
        }
        catch
        {
            if (_pdhQuery != IntPtr.Zero)
            {
                PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
            }
            _pdhCounters.Clear();
        }
    }

    private static bool IsPlausibleCelsius(double? value) =>
        value.HasValue && value.Value >= 15.0 && value.Value <= 115.0;

    public void Dispose()
    {
        lock (_readerLock)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _lhmComputer?.Close();
            }
            catch
            {
                // Ignore
            }
            _lhmComputer = null;

            lock (_pdhLock)
            {
                if (_pdhQuery != IntPtr.Zero)
                {
                    PdhCloseQuery(_pdhQuery);
                    _pdhQuery = IntPtr.Zero;
                }
                _pdhCounters.Clear();
            }
        }
    }
}
