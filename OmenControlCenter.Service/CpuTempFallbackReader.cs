using System.Management;
using System.Runtime.InteropServices;

namespace OmenControlCenter.Service;

/// <summary>
/// Multi-fallback CPU temperature reader usable without HpReadHWData.sys:
/// (1) root\wmi MSAcpi_ThermalZoneTemperature,
/// (2) Windows PDH \Thermal Zone Information(*)\Temperature,
/// (3) BIOS WMI 0x20008 / 0x23 GetSensorValue.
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
    private readonly List<IntPtr> _pdhCounters = [];
    private bool _pdhInitAttempted;
    private bool _disposed;

    public CpuTempFallbackReader(BiosWmiClient bios)
    {
        _bios = bios;
    }

    public double? ReadCpuTempC()
    {
        double? acpi = TryReadAcpiThermalZone();
        if (acpi.HasValue)
        {
            return acpi.Value;
        }

        double? pdh = TryReadPdhThermalZone();
        if (pdh.HasValue)
        {
            return pdh.Value;
        }

        // Fallback to BIOS WMI GetSensorValue (0 = IR/Board, 1 = Ambient, 3 = VR).
        double? s0 = _bios.GetSensorValue(0);
        if (IsPlausibleCelsius(s0)) return s0;

        double? s3 = _bios.GetSensorValue(3);
        if (IsPlausibleCelsius(s3)) return s3;

        double? s1 = _bios.GetSensorValue(1);
        return IsPlausibleCelsius(s1) ? s1 : null;
    }

    private static double? TryReadAcpiThermalZone()
    {
        try
        {
            double? maxTemp = null;
            using var searcher = new ManagementObjectSearcher(@"\\.\root\wmi", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["CurrentTemperature"] is null) continue;
                double tenthsKelvin = Convert.ToDouble(obj["CurrentTemperature"]);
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

    private double? TryReadPdhThermalZone()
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
            foreach (IntPtr counter in _pdhCounters)
            {
                if (PdhGetFormattedCounterValue(counter, PdhFmtDouble, out _, out PDH_FMT_COUNTERVALUE value) == 0 &&
                    value.CStatus == 0)
                {
                    double raw = value.DoubleValue;
                    double celsius = raw > 200.0 ? raw - 273.15 : raw;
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
                            _pdhCounters.Add(hCounter);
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
