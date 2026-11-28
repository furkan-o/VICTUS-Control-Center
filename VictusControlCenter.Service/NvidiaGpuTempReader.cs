using System.Runtime.InteropServices;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

/// <summary>
/// NVIDIA GPU temperature reader via NvidiaApi.dll and System32\nvml.dll for FanReferenceTemp.Gpu control.
/// Checks PnP D-state via GpuPowerStateHelper so sleeping Optimus/Hybrid dGPUs are never woken on battery.
/// </summary>
public sealed class NvidiaGpuTempReader : IDisposable
{
    private static int _resolverRegistered;
    private readonly object _lock = new();
    private bool _disposed;
    private bool _nvidiaApiReady;
    private DateTime _lastNvidiaApiRetryUtc = DateTime.MinValue;
    private bool _nvmlReady;
    private IntPtr _nvmlDevice;
    private DateTime _lastNvmlRetryUtc = DateTime.MinValue;

    [DllImport("NvidiaApi.dll", EntryPoint = "NvidiaAPI_Initialize", CallingConvention = CallingConvention.Winapi)]
    private static extern int NvidiaApiInitialize();

    [DllImport("NvidiaApi.dll", EntryPoint = "NvidiaAPI_EnumPhysicalGPUs", CallingConvention = CallingConvention.Winapi)]
    private static extern int NvidiaApiEnumPhysicalGpus(IntPtr handlesPtr, ref uint gpuCount);

    [DllImport("NvidiaApi.dll", EntryPoint = "NvidiaAPI_GetGPUTemperature", CallingConvention = CallingConvention.Winapi)]
    private static extern int NvidiaApiGetGpuTemperature();

    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2", ExactSpelling = true)]
    private static extern int NvmlInit();

    [DllImport("nvml.dll", EntryPoint = "nvmlShutdown", ExactSpelling = true)]
    private static extern int NvmlShutdown();

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2", ExactSpelling = true)]
    private static extern int NvmlDeviceGetHandleByIndex(uint index, out IntPtr device);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature", ExactSpelling = true)]
    private static extern int NvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);

    static NvidiaGpuTempReader()
    {
        EnsureResolver();
    }

    public double? ReadGpuTempC()
    {
        if (!GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake())
        {
            return null;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return null;
            }

            // Primary: HP NvidiaApi.dll
            double? apiTemp = TryReadViaNvidiaApi();
            if (apiTemp is > 10 and < 120)
            {
                return apiTemp;
            }

            // Fallback: NVIDIA System32\nvml.dll
            double? nvmlTemp = TryReadViaNvml();
            if (nvmlTemp is > 10 and < 120)
            {
                return nvmlTemp;
            }

            return null;
        }
    }

    private double? TryReadViaNvidiaApi()
    {
        try
        {
            if (!_nvidiaApiReady)
            {
                if ((DateTime.UtcNow - _lastNvidiaApiRetryUtc).TotalSeconds < 10)
                {
                    return null;
                }

                _lastNvidiaApiRetryUtc = DateTime.UtcNow;
                if (NvidiaApiInitialize() == 0)
                {
                    IntPtr buffer = Marshal.AllocHGlobal(64 * IntPtr.Size);
                    try
                    {
                        uint count = 0;
                        int enumRes = NvidiaApiEnumPhysicalGpus(buffer, ref count);
                        _nvidiaApiReady = enumRes == 0 || count > 0;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
            }

            if (!_nvidiaApiReady)
            {
                return null;
            }

            int temp = NvidiaApiGetGpuTemperature();
            return temp > 10 && temp < 120 ? temp : null;
        }
        catch
        {
            _nvidiaApiReady = false;
            return null;
        }
    }

    private double? TryReadViaNvml()
    {
        try
        {
            if (!_nvmlReady)
            {
                if ((DateTime.UtcNow - _lastNvmlRetryUtc).TotalSeconds < 10)
                {
                    return null;
                }

                _lastNvmlRetryUtc = DateTime.UtcNow;
                if (NvmlInit() == 0)
                {
                    if (NvmlDeviceGetHandleByIndex(0, out _nvmlDevice) == 0 && _nvmlDevice != IntPtr.Zero)
                    {
                        _nvmlReady = true;
                    }
                    else
                    {
                        _nvmlDevice = IntPtr.Zero;
                        try { _ = NvmlShutdown(); } catch { }
                    }
                }
            }

            if (!_nvmlReady || _nvmlDevice == IntPtr.Zero)
            {
                return null;
            }

            if (NvmlDeviceGetTemperature(_nvmlDevice, 0, out uint temp) == 0 && temp is > 10 and < 120)
            {
                return temp;
            }
        }
        catch
        {
            _nvmlReady = false;
            _nvmlDevice = IntPtr.Zero;
        }

        return null;
    }

    private static void EnsureResolver()
    {
        if (Interlocked.Exchange(ref _resolverRegistered, 1) != 0)
        {
            return;
        }

        NativeLibrary.SetDllImportResolver(typeof(NvidiaGpuTempReader).Assembly, static (libraryName, _, _) =>
        {
            if (!libraryName.Equals("NvidiaApi.dll", StringComparison.OrdinalIgnoreCase))
            {
                return IntPtr.Zero;
            }

            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            [
                Path.Combine(baseDir, "NvidiaApi.dll"),
                Path.Combine(baseDir, "NativeAssets", "NvidiaApi.dll"),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "NativeAssets", "NvidiaApi.dll"))
            ];

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out IntPtr handle))
                {
                    return handle;
                }
            }

            return IntPtr.Zero;
        });
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            if (_nvmlReady)
            {
                _nvmlReady = false;
                _nvmlDevice = IntPtr.Zero;
                try
                {
                    _ = NvmlShutdown();
                }
                catch
                {
                    // Ignore shutdown failure on teardown.
                }
            }
        }
    }
}
