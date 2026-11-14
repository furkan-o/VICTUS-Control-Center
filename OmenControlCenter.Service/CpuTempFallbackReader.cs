using System.Management;
using System.Runtime.InteropServices;
using System.Text;

namespace OmenControlCenter.Service;

/// <summary>
/// Multi-source CPU temperature reader usable without HpReadHWData.sys:
/// (1) HP BIOS WMI 0x20009 / 0x01 Data[1] (GetCpuTempViaHPWMI),
/// (2) root\wmi MSAcpi_ThermalZoneTemperature (filtering known static 3010 dK dummy zone when real sources exist),
/// (3) Windows PDH \Thermal Zone Information(*)\Temperature,
/// (4) BIOS WMI 0x20008 / 0x23 GetSensorValue.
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
        double? hpWmi = _bios.ReadHpWmiCpuTempC(out _);
        if (IsPlausibleCelsius(hpWmi) && hpWmi!.Value >= 20.0)
        {
            return hpWmi.Value;
        }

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

        // Prefer dynamic EC/BIOS temperature sensors (skip id=0 when IR sensor is bypassed).
        foreach (byte id in new byte[] { 3, 1, 2, 4 })
        {
            double? s = _bios.GetSensorValue(id);
            if (IsPlausibleCelsius(s))
            {
                return s;
            }
        }

        if (!bypassIrSensor)
        {
            double? s0 = _bios.GetSensorValue(0);
            if (IsPlausibleCelsius(s0))
            {
                return s0;
            }
        }

        double? acpiAny = TryReadAcpiThermalZone(ignoreStatic3010: false);
        if (acpiAny.HasValue)
        {
            return acpiAny.Value;
        }

        return TryReadPdhThermalZone(ignoreStatic2785: false);
    }

    public string ProbeAllSources(bool bypassIrSensor = false)
    {
        var sb = new StringBuilder();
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

        sb.AppendLine("[PDH \\Thermal Zone Information(*)\\Temperature]");
        lock (_pdhLock)
        {
            if (!_pdhInitAttempted && !_disposed)
            {
                _pdhInitAttempted = true;
                InitPdhCounters();
            }

            if (_pdhQuery == IntPtr.Zero || _pdhCounters.Count == 0)
            {
                sb.AppendLine("  (no PDH thermal counters)");
            }
            else if (PdhCollectQueryData(_pdhQuery) == 0)
            {
                foreach ((string path, IntPtr handle) in _pdhCounters)
                {
                    if (PdhGetFormattedCounterValue(handle, PdhFmtDouble, out _, out PDH_FMT_COUNTERVALUE value) == 0 &&
                        value.CStatus == 0)
                    {
                        double raw = value.DoubleValue;
                        double c = raw > 200.0 ? raw - 273.15 : raw;
                        sb.AppendLine($"  {path}: {c:0.0} C (raw={raw:0.##})");
                    }
                    else
                    {
                        sb.AppendLine($"  {path}: (unreadable)");
                    }
                }
            }
        }

        sb.AppendLine("[BIOS GetSensorValue 0x20008/0x23]");
        for (byte id = 0; id <= 15; id++)
        {
            if (id == 0 && bypassIrSensor)
            {
                sb.AppendLine("  id=0: [SKIPPED: BypassIrSensor=true]");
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
                if (ignoreStatic3010 && Math.Abs(tenthsKelvin - 3010.0) < 0.5)
                {
                    continue;
                }

                double celsius = tenthsKelvin / 10.0 - 273.15;
                if (IsPlausibleCelsius(celsius))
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
                    if (ignoreStatic2785 && Math.Abs(celsius - 27.85) < 0.1)
                    {
                        continue;
                    }

                    if (IsPlausibleCelsius(celsius))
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
