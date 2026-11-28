using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

/// <summary>
/// Dynamic NVML hardware controller for NVIDIA dGPU VF clock offsets, power limits, P-state/throttling,
/// and per-process dGPU wake-lock inspection without waking sleeping Optimus/Hybrid GPUs.
/// </summary>
public sealed class NvidiaGpuControlService : IDisposable
{
    private const int NvmlSuccess = 0;
    private const int NvmlErrorNotSupported = 3;
    private const int NvmlErrorNoPermission = 4;
    private const int NvmlErrorInsufficientSize = 7;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlInitDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlShutdownDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetHandleByIndexDelegate(uint index, out IntPtr device);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetNameDelegate(IntPtr device, byte[] name, uint length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPerformanceStateDelegate(IntPtr device, out int pState);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetUlongDelegate(IntPtr device, out ulong value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetUintDelegate(IntPtr device, out uint value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceSetUintDelegate(IntPtr device, uint value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetPowerConstraintsDelegate(IntPtr device, out uint minLimitMw, out uint maxLimitMw);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetIntDelegate(IntPtr device, out int value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceSetIntDelegate(IntPtr device, int value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetMinMaxIntDelegate(IntPtr device, out int minOffset, out int maxOffset);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvmlDeviceGetRunningProcessesDelegate(IntPtr device, ref uint infoCount, IntPtr infos);

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlProcessInfoV2
    {
        public uint Pid;
        public uint Padding;
        public ulong UsedGpuMemoryBytes;
        public uint GpuInstanceId;
        public uint ComputeInstanceId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlProcessInfoV1
    {
        public uint Pid;
        public uint Padding;
        public ulong UsedGpuMemoryBytes;
    }

    private readonly object _lock = new();
    private nint _nvmlHandle;
    private bool _initAttempted;
    private bool _nvmlInitialized;
    private IntPtr _device;
    private string _cachedGpuName = string.Empty;
    private DateTime _lastInitRetryUtc = DateTime.MinValue;

    private NvmlInitDelegate? _fnInit;
    private NvmlShutdownDelegate? _fnShutdown;
    private NvmlDeviceGetHandleByIndexDelegate? _fnGetHandleByIndex;
    private NvmlDeviceGetNameDelegate? _fnGetName;
    private NvmlDeviceGetPerformanceStateDelegate? _fnGetPState;
    private NvmlDeviceGetUlongDelegate? _fnGetEventReasons;
    private NvmlDeviceGetUlongDelegate? _fnGetThrottleReasons;
    private NvmlDeviceGetUintDelegate? _fnGetPowerLimit;
    private NvmlDeviceGetUintDelegate? _fnGetPowerDefaultLimit;
    private NvmlDeviceGetPowerConstraintsDelegate? _fnGetPowerConstraints;
    private NvmlDeviceSetUintDelegate? _fnSetPowerLimit;
    private NvmlDeviceGetIntDelegate? _fnGetGpcVfOffset;
    private NvmlDeviceSetIntDelegate? _fnSetGpcVfOffset;
    private NvmlDeviceGetMinMaxIntDelegate? _fnGetGpcMinMaxVfOffset;
    private NvmlDeviceGetIntDelegate? _fnGetMemVfOffset;
    private NvmlDeviceSetIntDelegate? _fnSetMemVfOffset;
    private NvmlDeviceGetMinMaxIntDelegate? _fnGetMemMinMaxVfOffset;
    private NvmlDeviceGetRunningProcessesDelegate? _fnGetGfxProcsV3;
    private NvmlDeviceGetRunningProcessesDelegate? _fnGetGfxProcsV2;
    private NvmlDeviceGetRunningProcessesDelegate? _fnGetGfxProcsV1;
    private NvmlDeviceGetRunningProcessesDelegate? _fnGetCmpProcsV3;
    private NvmlDeviceGetRunningProcessesDelegate? _fnGetCmpProcsV2;
    private NvmlDeviceGetRunningProcessesDelegate? _fnGetCmpProcsV1;

    private int _desiredCoreOffsetMhz;
    private int _desiredMemOffsetMhz;
    private int? _desiredPowerLimitW;

    public GpuTuningStatusDto GetStatus(bool forceWake = false, string systemId = "")
    {
        lock (_lock)
        {
            var status = new GpuTuningStatusDto
            {
                CoreOffsetMhz = _desiredCoreOffsetMhz,
                MemOffsetMhz = _desiredMemOffsetMhz,
                PowerLimitWatts = _desiredPowerLimitW,
                GpuName = _cachedGpuName
            };

            bool awake = GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake();
            status.IsAwake = awake;
            if (!forceWake && !awake)
            {
                status.Supported = true;
                status.PState = "Sleeping (D3)";
                status.ThrottleReasonText = "Idle / Suspended";
                var bounds = OmenDataLoader.LoadGpuOcBounds(systemId, _cachedGpuName);
                status.MinCoreOffsetMhz = bounds.MinCoreMhz;
                status.MaxCoreOffsetMhz = bounds.MaxCoreMhz;
                status.MinMemOffsetMhz = bounds.MinMemMhz;
                status.MaxMemOffsetMhz = bounds.MaxMemMhz;
                return status;
            }

            if (!EnsureReadyLocked())
            {
                status.Supported = false;
                status.LastError = "NVIDIA NVML GPU handle is unavailable.";
                return status;
            }

            status.Supported = true;
            status.GpuName = _cachedGpuName;

            var hpBounds = OmenDataLoader.LoadGpuOcBounds(systemId, _cachedGpuName);
            int minCore = hpBounds.MinCoreMhz;
            int maxCore = hpBounds.MaxCoreMhz;
            int minMem = hpBounds.MinMemMhz;
            int maxMem = hpBounds.MaxMemMhz;

            if (_fnGetGpcMinMaxVfOffset is not null &&
                _fnGetGpcMinMaxVfOffset(_device, out int nvMinCore, out int nvMaxCore) == NvmlSuccess &&
                nvMaxCore > nvMinCore)
            {
                minCore = Math.Max(minCore, nvMinCore);
                maxCore = Math.Min(maxCore, nvMaxCore);
            }

            if (_fnGetMemMinMaxVfOffset is not null &&
                _fnGetMemMinMaxVfOffset(_device, out int nvMinMem, out int nvMaxMem) == NvmlSuccess &&
                nvMaxMem > nvMinMem)
            {
                minMem = Math.Max(minMem, nvMinMem);
                maxMem = Math.Min(maxMem, nvMaxMem);
            }

            status.MinCoreOffsetMhz = minCore;
            status.MaxCoreOffsetMhz = Math.Max(minCore, maxCore);
            status.MinMemOffsetMhz = minMem;
            status.MaxMemOffsetMhz = Math.Max(minMem, maxMem);

            if (_fnGetPState is not null && _fnGetPState(_device, out int pstate) == NvmlSuccess && pstate is >= 0 and <= 15)
            {
                status.PState = $"P{pstate}";
            }

            ulong reasons = 0;
            bool gotReasons = (_fnGetEventReasons is not null && _fnGetEventReasons(_device, out reasons) == NvmlSuccess) ||
                              (_fnGetThrottleReasons is not null && _fnGetThrottleReasons(_device, out reasons) == NvmlSuccess);
            if (gotReasons)
            {
                status.ThrottleReasonText = FormatThrottleReasons(reasons);
            }

            if (_fnGetGpcVfOffset is not null)
            {
                int rc = _fnGetGpcVfOffset(_device, out int curCore);
                if (rc == NvmlSuccess)
                {
                    status.CanSetClockOffsets = _fnSetGpcVfOffset is not null;
                    status.CoreOffsetMhz = curCore;
                }
            }

            if (_fnGetMemVfOffset is not null)
            {
                int rc = _fnGetMemVfOffset(_device, out int curMem);
                if (rc == NvmlSuccess)
                {
                    status.CanSetClockOffsets = status.CanSetClockOffsets || _fnSetMemVfOffset is not null;
                    status.MemOffsetMhz = curMem;
                }
            }

            if (_fnGetPowerLimit is not null && _fnGetPowerLimit(_device, out uint curPlMw) == NvmlSuccess && curPlMw > 0)
            {
                status.PowerLimitWatts = (int)Math.Round(curPlMw / 1000.0);
            }

            if (_fnGetPowerDefaultLimit is not null && _fnGetPowerDefaultLimit(_device, out uint defPlMw) == NvmlSuccess && defPlMw > 0)
            {
                status.DefaultPowerLimitWatts = (int)Math.Round(defPlMw / 1000.0);
            }

            if (_fnGetPowerConstraints is not null &&
                _fnGetPowerConstraints(_device, out uint minPlMw, out uint maxPlMw) == NvmlSuccess &&
                maxPlMw >= minPlMw && maxPlMw > 0)
            {
                int minW = (int)Math.Ceiling(minPlMw / 1000.0);
                int maxW = Math.Max(minW, (int)Math.Floor(maxPlMw / 1000.0));
                status.MinPowerLimitWatts = minW;
                status.MaxPowerLimitWatts = maxW;
                status.CanSetPowerLimit = _fnSetPowerLimit is not null && maxW > minW;
            }

            return status;
        }
    }

    public (bool Success, string? Error, GpuTuningStatusDto Status) ApplyTuning(SetGpuTuningRequest req, string systemId = "")
    {
        lock (_lock)
        {
            if (!EnsureReadyLocked())
            {
                return (false, "NVIDIA GPU is not initialized or unavailable.", GetStatus(forceWake: false, systemId: systemId));
            }

            var bounds = OmenDataLoader.LoadGpuOcBounds(systemId, _cachedGpuName);
            int minCore = bounds.MinCoreMhz;
            int maxCore = bounds.MaxCoreMhz;
            int minMem = bounds.MinMemMhz;
            int maxMem = bounds.MaxMemMhz;

            if (_fnGetGpcMinMaxVfOffset is not null &&
                _fnGetGpcMinMaxVfOffset(_device, out int nvMinCore, out int nvMaxCore) == NvmlSuccess &&
                nvMaxCore > nvMinCore)
            {
                minCore = Math.Max(minCore, nvMinCore);
                maxCore = Math.Min(maxCore, nvMaxCore);
            }

            if (_fnGetMemMinMaxVfOffset is not null &&
                _fnGetMemMinMaxVfOffset(_device, out int nvMinMem, out int nvMaxMem) == NvmlSuccess &&
                nvMaxMem > nvMinMem)
            {
                minMem = Math.Max(minMem, nvMinMem);
                maxMem = Math.Min(maxMem, nvMaxMem);
            }

            maxCore = Math.Max(minCore, maxCore);
            maxMem = Math.Max(minMem, maxMem);

            int targetCore = req.ResetToDefault
                ? 0
                : Math.Clamp(req.CoreOffsetMhz ?? _desiredCoreOffsetMhz, minCore, maxCore);
            int targetMem = req.ResetToDefault
                ? 0
                : Math.Clamp(req.MemOffsetMhz ?? _desiredMemOffsetMhz, minMem, maxMem);

            var errors = new List<string>();
            bool anyAttempted = false;

            if (_fnSetGpcVfOffset is not null && (req.ResetToDefault || req.CoreOffsetMhz.HasValue))
            {
                anyAttempted = true;
                int rc = _fnSetGpcVfOffset(_device, targetCore);
                if (rc == NvmlSuccess)
                {
                    _desiredCoreOffsetMhz = targetCore;
                }
                else if (!(req.ResetToDefault && rc is NvmlErrorNotSupported or NvmlErrorNoPermission))
                {
                    errors.Add($"Core clock offset failed: {DescribeNvmlError(rc)}");
                }
            }

            if (_fnSetMemVfOffset is not null && (req.ResetToDefault || req.MemOffsetMhz.HasValue))
            {
                anyAttempted = true;
                int rc = _fnSetMemVfOffset(_device, targetMem);
                if (rc == NvmlSuccess)
                {
                    _desiredMemOffsetMhz = targetMem;
                }
                else if (!(req.ResetToDefault && rc is NvmlErrorNotSupported or NvmlErrorNoPermission))
                {
                    errors.Add($"Memory clock offset failed: {DescribeNvmlError(rc)}");
                }
            }

            if (_fnSetPowerLimit is not null && (req.ResetToDefault || req.PowerLimitWatts.HasValue))
            {
                uint? targetMw = null;
                if (req.ResetToDefault)
                {
                    if (_fnGetPowerDefaultLimit is not null && _fnGetPowerDefaultLimit(_device, out uint defMw) == NvmlSuccess && defMw > 0)
                    {
                        targetMw = defMw;
                    }
                    _desiredPowerLimitW = null;
                }
                else if (req.PowerLimitWatts.HasValue)
                {
                    uint minMw = 15_000;
                    uint maxMw = 250_000;
                    if (_fnGetPowerConstraints is not null &&
                        _fnGetPowerConstraints(_device, out uint cMin, out uint cMax) == NvmlSuccess &&
                        cMax >= cMin && cMax > 0)
                    {
                        minMw = cMin;
                        maxMw = cMax;
                    }
                    long requestedMw = Math.Clamp((long)req.PowerLimitWatts.Value * 1000L, minMw, maxMw);
                    targetMw = (uint)requestedMw;
                }

                if (targetMw.HasValue)
                {
                    anyAttempted = true;
                    int rc = _fnSetPowerLimit(_device, targetMw.Value);
                    if (rc == NvmlSuccess)
                    {
                        _desiredPowerLimitW = req.ResetToDefault ? null : (int)Math.Round(targetMw.Value / 1000.0);
                    }
                    else if (!(req.ResetToDefault && rc is NvmlErrorNotSupported or NvmlErrorNoPermission))
                    {
                        errors.Add($"Power limit failed: {DescribeNvmlError(rc)}");
                    }
                }
            }

            if (!anyAttempted && errors.Count == 0)
            {
                errors.Add("Installed NVIDIA driver does not expose NVML clock/power tuning interfaces.");
            }

            GpuTuningStatusDto updated = GetStatus(forceWake: true, systemId: systemId);
            string? err = errors.Count > 0 ? string.Join(" ", errors) : null;
            updated.LastError = err;
            return (errors.Count == 0, err, updated);
        }
    }

    public List<DgpuProcessDto> GetRunningProcesses(bool allowCheckWhenSleeping = false)
    {
        lock (_lock)
        {
            if (!allowCheckWhenSleeping && !GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake())
            {
                return [];
            }

            if (!EnsureReadyLocked())
            {
                return [];
            }

            var byPid = new Dictionary<int, (double VramMb, bool IsCompute)>();

            CollectProcesses(_fnGetGfxProcsV3, _fnGetGfxProcsV2, _fnGetGfxProcsV1, isCompute: false, byPid);
            CollectProcesses(_fnGetCmpProcsV3, _fnGetCmpProcsV2, _fnGetCmpProcsV1, isCompute: true, byPid);

            var list = new List<DgpuProcessDto>(byPid.Count);
            foreach (var kv in byPid)
            {
                string name = ResolveProcessName(kv.Key);
                list.Add(new DgpuProcessDto(kv.Key, name, Math.Round(kv.Value.VramMb, 1), kv.Value.IsCompute));
            }

            return list
                .OrderByDescending(p => p.VramMb)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private void CollectProcesses(
        NvmlDeviceGetRunningProcessesDelegate? fnV3,
        NvmlDeviceGetRunningProcessesDelegate? fnV2,
        NvmlDeviceGetRunningProcessesDelegate? fnV1,
        bool isCompute,
        Dictionary<int, (double VramMb, bool IsCompute)> dest)
    {
        if (fnV3 is not null && TryQueryProcessStruct24(fnV3, isCompute, dest))
        {
            return;
        }
        if (fnV2 is not null && TryQueryProcessStruct16(fnV2, isCompute, dest))
        {
            return;
        }
        if (fnV1 is not null)
        {
            _ = TryQueryProcessStruct16(fnV1, isCompute, dest);
        }
    }

    private bool TryQueryProcessStruct24(
        NvmlDeviceGetRunningProcessesDelegate fn,
        bool isCompute,
        Dictionary<int, (double VramMb, bool IsCompute)> dest)
    {
        uint count = 0;
        int rc = fn(_device, ref count, IntPtr.Zero);
        if (rc == NvmlSuccess && count == 0)
        {
            return true;
        }
        if (rc != NvmlSuccess && rc != NvmlErrorInsufficientSize)
        {
            return false;
        }

        count = Math.Clamp(count, 16u, 512u);
        int stride = Marshal.SizeOf<NvmlProcessInfoV2>();
        IntPtr buffer = Marshal.AllocHGlobal((int)count * stride);
        try
        {
            rc = fn(_device, ref count, buffer);
            if (rc == NvmlErrorInsufficientSize && count > 0 && count <= 512)
            {
                Marshal.FreeHGlobal(buffer);
                buffer = Marshal.AllocHGlobal((int)count * stride);
                rc = fn(_device, ref count, buffer);
            }

            if (rc != NvmlSuccess)
            {
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<NvmlProcessInfoV2>(IntPtr.Add(buffer, i * stride));
                if (info.Pid == 0)
                {
                    continue;
                }

                double mb = info.UsedGpuMemoryBytes != ulong.MaxValue && info.UsedGpuMemoryBytes < 128UL * 1024 * 1024 * 1024
                    ? info.UsedGpuMemoryBytes / (1024.0 * 1024.0)
                    : 0;
                MergeProcessEntry(dest, (int)info.Pid, mb, isCompute);
            }

            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private bool TryQueryProcessStruct16(
        NvmlDeviceGetRunningProcessesDelegate fn,
        bool isCompute,
        Dictionary<int, (double VramMb, bool IsCompute)> dest)
    {
        uint count = 0;
        int rc = fn(_device, ref count, IntPtr.Zero);
        if (rc == NvmlSuccess && count == 0)
        {
            return true;
        }
        if (rc != NvmlSuccess && rc != NvmlErrorInsufficientSize)
        {
            return false;
        }

        count = Math.Clamp(count, 16u, 512u);
        int stride = Marshal.SizeOf<NvmlProcessInfoV1>();
        IntPtr buffer = Marshal.AllocHGlobal((int)count * stride);
        try
        {
            rc = fn(_device, ref count, buffer);
            if (rc == NvmlErrorInsufficientSize && count > 0 && count <= 512)
            {
                Marshal.FreeHGlobal(buffer);
                buffer = Marshal.AllocHGlobal((int)count * stride);
                rc = fn(_device, ref count, buffer);
            }

            if (rc != NvmlSuccess)
            {
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<NvmlProcessInfoV1>(IntPtr.Add(buffer, i * stride));
                if (info.Pid == 0)
                {
                    continue;
                }

                double mb = info.UsedGpuMemoryBytes != ulong.MaxValue && info.UsedGpuMemoryBytes < 128UL * 1024 * 1024 * 1024
                    ? info.UsedGpuMemoryBytes / (1024.0 * 1024.0)
                    : 0;
                MergeProcessEntry(dest, (int)info.Pid, mb, isCompute);
            }

            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void MergeProcessEntry(
        Dictionary<int, (double VramMb, bool IsCompute)> dest,
        int pid,
        double vramMb,
        bool isCompute)
    {
        if (dest.TryGetValue(pid, out var existing))
        {
            dest[pid] = (Math.Max(existing.VramMb, vramMb), existing.IsCompute || isCompute);
        }
        else
        {
            dest[pid] = (vramMb, isCompute);
        }
    }

    private static string ResolveProcessName(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            return $"PID {pid}";
        }
    }

    private bool EnsureReadyLocked()
    {
        if (_nvmlInitialized && _device != IntPtr.Zero)
        {
            return true;
        }

        if (_initAttempted && (DateTime.UtcNow - _lastInitRetryUtc).TotalSeconds < 10)
        {
            return false;
        }

        _initAttempted = true;
        _lastInitRetryUtc = DateTime.UtcNow;

        if (_nvmlHandle == 0)
        {
            string sysPath = Path.Combine(Environment.SystemDirectory, "nvml.dll");
            if (!NativeLibrary.TryLoad(sysPath, out _nvmlHandle) &&
                !NativeLibrary.TryLoad("nvml.dll", out _nvmlHandle))
            {
                return false;
            }

            _fnInit = ResolveExport<NvmlInitDelegate>("nvmlInit_v2");
            _fnShutdown = ResolveExport<NvmlShutdownDelegate>("nvmlShutdown");
            _fnGetHandleByIndex = ResolveExport<NvmlDeviceGetHandleByIndexDelegate>("nvmlDeviceGetHandleByIndex_v2");
            _fnGetName = ResolveExport<NvmlDeviceGetNameDelegate>("nvmlDeviceGetName");
            _fnGetPState = ResolveExport<NvmlDeviceGetPerformanceStateDelegate>("nvmlDeviceGetPerformanceState");
            _fnGetEventReasons = ResolveExport<NvmlDeviceGetUlongDelegate>("nvmlDeviceGetCurrentClocksEventReasons");
            _fnGetThrottleReasons = ResolveExport<NvmlDeviceGetUlongDelegate>("nvmlDeviceGetCurrentClocksThrottleReasons");
            _fnGetPowerLimit = ResolveExport<NvmlDeviceGetUintDelegate>("nvmlDeviceGetPowerManagementLimit");
            _fnGetPowerDefaultLimit = ResolveExport<NvmlDeviceGetUintDelegate>("nvmlDeviceGetPowerManagementDefaultLimit");
            _fnGetPowerConstraints = ResolveExport<NvmlDeviceGetPowerConstraintsDelegate>("nvmlDeviceGetPowerManagementLimitConstraints");
            _fnSetPowerLimit = ResolveExport<NvmlDeviceSetUintDelegate>("nvmlDeviceSetPowerManagementLimit");
            _fnGetGpcVfOffset = ResolveExport<NvmlDeviceGetIntDelegate>("nvmlDeviceGetGpcClkVfOffset");
            _fnSetGpcVfOffset = ResolveExport<NvmlDeviceSetIntDelegate>("nvmlDeviceSetGpcClkVfOffset");
            _fnGetGpcMinMaxVfOffset = ResolveExport<NvmlDeviceGetMinMaxIntDelegate>("nvmlDeviceGetGpcClkMinMaxVfOffset");
            _fnGetMemVfOffset = ResolveExport<NvmlDeviceGetIntDelegate>("nvmlDeviceGetMemClkVfOffset");
            _fnSetMemVfOffset = ResolveExport<NvmlDeviceSetIntDelegate>("nvmlDeviceSetMemClkVfOffset");
            _fnGetMemMinMaxVfOffset = ResolveExport<NvmlDeviceGetMinMaxIntDelegate>("nvmlDeviceGetMemClkMinMaxVfOffset");
            _fnGetGfxProcsV3 = ResolveExport<NvmlDeviceGetRunningProcessesDelegate>("nvmlDeviceGetGraphicsRunningProcesses_v3");
            _fnGetGfxProcsV2 = ResolveExport<NvmlDeviceGetRunningProcessesDelegate>("nvmlDeviceGetGraphicsRunningProcesses_v2");
            _fnGetGfxProcsV1 = ResolveExport<NvmlDeviceGetRunningProcessesDelegate>("nvmlDeviceGetGraphicsRunningProcesses");
            _fnGetCmpProcsV3 = ResolveExport<NvmlDeviceGetRunningProcessesDelegate>("nvmlDeviceGetComputeRunningProcesses_v3");
            _fnGetCmpProcsV2 = ResolveExport<NvmlDeviceGetRunningProcessesDelegate>("nvmlDeviceGetComputeRunningProcesses_v2");
            _fnGetCmpProcsV1 = ResolveExport<NvmlDeviceGetRunningProcessesDelegate>("nvmlDeviceGetComputeRunningProcesses");
        }

        if (_fnInit is null || _fnGetHandleByIndex is null)
        {
            return false;
        }

        if (_fnInit() != NvmlSuccess)
        {
            return false;
        }

        if (_fnGetHandleByIndex(0, out _device) != NvmlSuccess || _device == IntPtr.Zero)
        {
            _device = IntPtr.Zero;
            try { _fnShutdown?.Invoke(); } catch { }
            return false;
        }

        _nvmlInitialized = true;
        if (_fnGetName is not null)
        {
            byte[] buf = new byte[96];
            if (_fnGetName(_device, buf, (uint)buf.Length) == NvmlSuccess)
            {
                int nullIdx = Array.IndexOf(buf, (byte)0);
                _cachedGpuName = Encoding.UTF8.GetString(buf, 0, nullIdx >= 0 ? nullIdx : buf.Length).Trim();
            }
        }

        return true;
    }

    private T? ResolveExport<T>(string name) where T : Delegate
    {
        if (_nvmlHandle != 0 && NativeLibrary.TryGetExport(_nvmlHandle, name, out nint proc))
        {
            return Marshal.GetDelegateForFunctionPointer<T>(proc);
        }
        return null;
    }

    private static string FormatThrottleReasons(ulong mask)
    {
        if (mask == 0)
        {
            return "None";
        }

        var list = new List<string>(4);
        if ((mask & 0x0004) != 0) list.Add("Power Limit");
        if ((mask & 0x0020) != 0 || (mask & 0x0040) != 0) list.Add("Thermal");
        if ((mask & 0x0008) != 0) list.Add("HW Slowdown");
        if ((mask & 0x0080) != 0) list.Add("Power Brake");
        if ((mask & 0x0002) != 0) list.Add("App Clock");
        if (list.Count == 0 && (mask & 0x0001) != 0)
        {
            return "GPU Idle";
        }

        return list.Count > 0 ? string.Join(" · ", list) : $"Active (0x{mask:X})";
    }

    private static string DescribeNvmlError(int code) => code switch
    {
        NvmlErrorNotSupported => "Not supported by VBIOS/driver",
        NvmlErrorNoPermission => "Access denied or locked by firmware",
        2 => "Value out of range / invalid argument",
        9 => "NVIDIA driver not loaded",
        _ => $"NVML error {code}"
    };

    public void Dispose()
    {
        lock (_lock)
        {
            if (_nvmlInitialized)
            {
                _nvmlInitialized = false;
                _device = IntPtr.Zero;
                try
                {
                    _fnShutdown?.Invoke();
                }
                catch
                {
                    // Ignore shutdown errors on teardown.
                }
            }

            if (_nvmlHandle != 0)
            {
                NativeLibrary.Free(_nvmlHandle);
                _nvmlHandle = 0;
            }
        }
    }
}
