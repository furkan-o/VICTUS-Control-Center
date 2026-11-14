using System.IO.MemoryMappedFiles;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OmenControlCenter.Service;

/// <summary>
/// Multi-source CPU temperature reader with prioritized fallback chain:
/// (1) PawnIO MSR driver (IA32_PACKAGE_THERM_STATUS / IA32_THERM_STATUS),
/// (2) HWiNFO64 Shared Memory (Global\HWiNFO_SENS_SM2),
/// (3) LibreHardwareMonitor / OpenHardwareMonitor WMI provider,
/// (4) Higher of HP BIOS WMI 0x20008/0x23 Sensor ID 1 (EC CPU/Board thermal sensor) and HP BIOS WMI 0x20009/0x01 Data[1],
/// (5) root\wmi MSAcpi_ThermalZoneTemperature & Windows PDH \Thermal Zone Information(*)\Temperature (excluding static dummy zones).
/// Never falls back to BIOS Sensor ID 0 (IR sensor) or unimplemented IDs 3..15 (which alias to ID 0 on Victus 8BBE).
/// </summary>
public sealed class CpuTempFallbackReader : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;

    // PawnIO device ioctl constants
    private const uint FILE_DEVICE_UNKNOWN = 0x00000022;
    private const uint METHOD_BUFFERED = 0;
    private const uint FILE_ANY_ACCESS = 0;
    private const uint IOCTL_PIO_READ_MSR = (FILE_DEVICE_UNKNOWN << 16) | (FILE_ANY_ACCESS << 14) | (0x801 << 2) | METHOD_BUFFERED;
    private const uint IA32_THERM_STATUS = 0x19C;
    private const uint IA32_PACKAGE_THERM_STATUS = 0x1B1;
    private const uint IA32_TEMPERATURE_TARGET = 0x1A2;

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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref uint lpInBuffer,
        uint nInBufferSize,
        out ulong lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    private readonly BiosWmiClient _bios;
    private readonly object _pdhLock = new();
    private IntPtr _pdhQuery;
    private readonly List<(string Path, IntPtr Handle)> _pdhCounters = [];
    private bool _pdhInitAttempted;
    private bool _disposed;

    public CpuTempFallbackReader(BiosWmiClient bios)
    {
        _bios = bios;
    }

    public double? ReadCpuTempC(bool bypassIrSensor = false)
    {
        // Priority 1: PawnIO direct MSR (Intel Package / Core DTS)
        double? pawnTemp = ReadViaPawnIo();
        if (IsPlausibleCelsius(pawnTemp))
        {
            return pawnTemp;
        }

        // Priority 2: HWiNFO64 Shared Memory (CPU Package / Core Max DTS if HWiNFO is running)
        double? hwInfoTemp = ReadViaHwInfoSharedMemory();
        if (IsPlausibleCelsius(hwInfoTemp))
        {
            return hwInfoTemp;
        }

        // Priority 3: LibreHardwareMonitor / OpenHardwareMonitor WMI provider
        double? wmiHwMon = ReadViaWmiHardwareMonitor();
        if (IsPlausibleCelsius(wmiHwMon))
        {
            return wmiHwMon;
        }

        // Priority 4: HP BIOS WMI CPU/EC sensors.
        // Sensor ID 1 (0x20008/0x23 id=1) is the EC CPU/board thermal sensor (e.g. 54-57°C on Victus 8BBE),
        // whereas 0x20009/0x01 Data[1] often lags ~6-9°C behind (47-48°C). Take the higher valid reading.
        // Never query ID 0 (IR sensor) or IDs 3..15 (which alias to ID 0 in Victus 8BBE DSDT).
        double? s1 = _bios.GetSensorValue(1);
        double? hpWmi = _bios.ReadHpWmiCpuTempC(out _);
        bool s1Valid = IsPlausibleCelsius(s1) && s1!.Value >= 20.0;
        bool hpValid = IsPlausibleCelsius(hpWmi) && hpWmi!.Value >= 20.0;
        if (s1Valid && hpValid)
        {
            return Math.Max(s1!.Value, hpWmi!.Value);
        }
        if (s1Valid)
        {
            return s1!.Value;
        }
        if (hpValid)
        {
            return hpWmi!.Value;
        }

        // Priority 5: Non-static ACPI / PDH thermal zones
        double? acpiNonStatic = TryReadAcpiThermalZone(ignoreStatic3010: true);
        if (acpiNonStatic.HasValue)
        {
            return acpiNonStatic.Value;
        }

        double? pdhNonStatic = TryReadPdhThermalZone(ignoreStatic2785: true);
        if (pdhNonStatic.HasValue)
        {
            return pdhNonStatic.Value;
        }

        return null;
    }

    public string ProbeAllSources(bool bypassIrSensor = false)
    {
        var sb = new StringBuilder();
        double? pawn = ReadViaPawnIo();
        double? hwInfo = ReadViaHwInfoSharedMemory();
        sb.AppendLine($"[PawnIO MSR] TempC={(pawn.HasValue ? pawn.Value.ToString("0.0") : "null")}");
        sb.AppendLine($"[HWiNFO SM2] TempC={(hwInfo.HasValue ? hwInfo.Value.ToString("0.0") : "null")}");

        double? hpWmi = _bios.ReadHpWmiCpuTempC(out byte[]? hpRaw);
        string hpHex = hpRaw is { Length: > 0 } ? BitConverter.ToString(hpRaw).Replace("-", " ") : "(null)";
        sb.AppendLine($"[HPWMI 0x20009/0x01] TempC={(hpWmi.HasValue ? hpWmi.Value.ToString("0.0") : "null")} Raw=[{hpHex}]");

        sb.AppendLine("[MSAcpi_ThermalZoneTemperature]");
        try
        {
            using var searcher = new ManagementObjectSearcher(@"\\.\root\wmi", "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            int count = 0;
            foreach (ManagementObject obj in searcher.Get())
            {
                count++;
                string name = obj["InstanceName"]?.ToString() ?? "?";
                double dk = obj["CurrentTemperature"] is null ? 0 : Convert.ToDouble(obj["CurrentTemperature"]);
                double c = dk / 10.0 - 273.15;
                sb.AppendLine($"  {name}: {c:0.0} C (raw={dk:0} dK)");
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

    private static double? ReadViaPawnIo()
    {
        try
        {
            using SafeFileHandle handle = CreateFileW(
                @"\\.\PawnIO",
                0x80000000 | 0x40000000,
                0x00000001 | 0x00000002,
                IntPtr.Zero,
                3,
                0,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                return null;
            }

            double tjMax = 100.0;
            uint msrTarget = IA32_TEMPERATURE_TARGET;
            if (DeviceIoControl(handle, IOCTL_PIO_READ_MSR, ref msrTarget, sizeof(uint), out ulong targetVal, sizeof(ulong), out _, IntPtr.Zero))
            {
                ulong extractedTj = (targetVal >> 16) & 0xFF;
                if (extractedTj is >= 70 and <= 125)
                {
                    tjMax = extractedTj;
                }
            }

            uint msrPkg = IA32_PACKAGE_THERM_STATUS;
            if (DeviceIoControl(handle, IOCTL_PIO_READ_MSR, ref msrPkg, sizeof(uint), out ulong pkgVal, sizeof(ulong), out _, IntPtr.Zero))
            {
                if ((pkgVal & 0x80000000UL) != 0)
                {
                    ulong readout = (pkgVal >> 16) & 0x7F;
                    double temp = tjMax - readout;
                    if (IsPlausibleCelsius(temp))
                    {
                        return temp;
                    }
                }
            }

            uint msrTherm = IA32_THERM_STATUS;
            if (DeviceIoControl(handle, IOCTL_PIO_READ_MSR, ref msrTherm, sizeof(uint), out ulong thermVal, sizeof(ulong), out _, IntPtr.Zero))
            {
                if ((thermVal & 0x80000000UL) != 0)
                {
                    ulong readout = (thermVal >> 16) & 0x7F;
                    double temp = tjMax - readout;
                    if (IsPlausibleCelsius(temp))
                    {
                        return temp;
                    }
                }
            }
        }
        catch
        {
            // PawnIO not available
        }

        return null;
    }

    private static double? ReadViaHwInfoSharedMemory()
    {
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

                    if (label.Contains("CPU Package", StringComparison.OrdinalIgnoreCase))
                    {
                        packageTemp = Math.Max(packageTemp ?? 0, value);
                    }
                    else if (label.Contains("Core Max", StringComparison.OrdinalIgnoreCase) ||
                             label.Contains("Core Temperatures", StringComparison.OrdinalIgnoreCase))
                    {
                        coreMaxTemp = Math.Max(coreMaxTemp ?? 0, value);
                    }
                }

                double? best = packageTemp ?? coreMaxTemp;
                if (IsPlausibleCelsius(best))
                {
                    return Math.Round(best!.Value, 1);
                }
            }
            catch
            {
                // HWiNFO shared memory not active
            }
        }

        return null;
    }

    private static double? ReadViaWmiHardwareMonitor()
    {
        string[] namespaces = [@"\\.\root\LibreHardwareMonitor", @"\\.\root\OpenHardwareMonitor"];
        foreach (string ns in namespaces)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(ns, "SELECT Name, Value FROM Sensor WHERE SensorType='Temperature'");
                double? pkg = null;
                double? max = null;
                foreach (ManagementObject obj in searcher.Get())
                {
                    using (obj)
                    {
                        string name = obj["Name"]?.ToString() ?? string.Empty;
                        if (obj["Value"] is null) continue;
                        double val = Convert.ToDouble(obj["Value"]);
                        if (!IsPlausibleCelsius(val)) continue;

                        if (name.Contains("CPU Package", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Tdie", StringComparison.OrdinalIgnoreCase))
                        {
                            pkg = Math.Max(pkg ?? 0, val);
                        }
                        else if (name.Contains("Core Max", StringComparison.OrdinalIgnoreCase))
                        {
                            max = Math.Max(max ?? 0, val);
                        }
                    }
                }

                double? best = pkg ?? max;
                if (IsPlausibleCelsius(best))
                {
                    return Math.Round(best!.Value, 1);
                }
            }
            catch
            {
                // Namespace not present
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
            foreach (ManagementObject obj in searcher.Get())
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
        lock (_pdhLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_pdhQuery != IntPtr.Zero)
            {
                PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
            }
            _pdhCounters.Clear();
        }
    }
}
