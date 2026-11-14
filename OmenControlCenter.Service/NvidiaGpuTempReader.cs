using System.Runtime.InteropServices;

namespace OmenControlCenter.Service;

/// <summary>
/// Optional NVIDIA GPU temperature reader via NvidiaApi.dll for FanReferenceTemp.Gpu control.
/// </summary>
public sealed class NvidiaGpuTempReader
{
    private static int _resolverRegistered;
    private bool _initAttempted;
    private bool _ready;

    [DllImport("NvidiaApi.dll", EntryPoint = "NvidiaAPI_Initialize", CallingConvention = CallingConvention.Winapi)]
    private static extern int NvidiaApiInitialize();

    [DllImport("NvidiaApi.dll", EntryPoint = "NvidiaAPI_EnumPhysicalGPUs", CallingConvention = CallingConvention.Winapi)]
    private static extern int NvidiaApiEnumPhysicalGpus(IntPtr handlesPtr, ref uint gpuCount);

    [DllImport("NvidiaApi.dll", EntryPoint = "NvidiaAPI_GetGPUTemperature", CallingConvention = CallingConvention.Winapi)]
    private static extern int NvidiaApiGetGpuTemperature();

    static NvidiaGpuTempReader()
    {
        EnsureResolver();
    }

    public double? ReadGpuTempC()
    {
        try
        {
            if (!_initAttempted)
            {
                _initAttempted = true;
                if (NvidiaApiInitialize() == 0)
                {
                    IntPtr buffer = Marshal.AllocHGlobal(64 * IntPtr.Size);
                    try
                    {
                        uint count = 0;
                        NvidiaApiEnumPhysicalGpus(buffer, ref count);
                        _ready = count > 0;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
            }

            if (!_ready)
            {
                return null;
            }

            int temp = NvidiaApiGetGpuTemperature();
            return temp > 0 && temp < 120 ? temp : null;
        }
        catch
        {
            return null;
        }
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
}
