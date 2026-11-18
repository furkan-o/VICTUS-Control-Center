using System.Runtime.InteropServices;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

/// <summary>
/// Synchronizes OMEN power modes with Windows 11 Power Mode settings via powrprof.dll.
/// </summary>
public sealed class WindowsPowerModeService
{
    public static readonly Guid GuidPowerModeBestEfficiency = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    public static readonly Guid GuidPowerModeBalanced = Guid.Empty;
    public static readonly Guid GuidPowerModeBestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");

    private static readonly Guid GuidSubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid GuidPerfBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");
    private static readonly Guid GuidProcThrottleMax = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    private static readonly Guid GuidProcFreqMax = new("75b0ae3f-bce0-45a7-8c89-c9611c25e100");
    private static readonly Guid GuidProcFreqMax1 = new("75b0ae3f-bce0-45a7-8c89-c9611c25e101");

    [DllImport("powrprof.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern uint PowerWriteACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        uint acValueIndex);

    [DllImport("powrprof.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern uint PowerWriteDCValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        uint dcValueIndex);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("powrprof.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern uint PowerGetUserConfiguredACPowerMode(out Guid powerModeGuid);

    [DllImport("powrprof.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern uint PowerSetUserConfiguredACPowerMode(ref Guid powerModeGuid);

    [DllImport("powrprof.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern uint PowerGetUserConfiguredDCPowerMode(out Guid powerModeGuid);

    [DllImport("powrprof.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern uint PowerSetUserConfiguredDCPowerMode(ref Guid powerModeGuid);

    public static Guid MapOmenModeToWindowsGuid(OmenPowerMode mode) => mode switch
    {
        OmenPowerMode.Eco or OmenPowerMode.Quiet => GuidPowerModeBestEfficiency,
        OmenPowerMode.Performance or OmenPowerMode.Extreme => GuidPowerModeBestPerformance,
        _ => GuidPowerModeBalanced
    };

    public bool TryApplyPowerMode(OmenPowerMode mode, out string? error)
    {
        Guid target = MapOmenModeToWindowsGuid(mode);
        try
        {
            Guid acGuid = target;
            uint acStatus = PowerSetUserConfiguredACPowerMode(ref acGuid);

            Guid dcGuid = target;
            uint dcStatus = PowerSetUserConfiguredDCPowerMode(ref dcGuid);

            if (acStatus != 0 && dcStatus != 0)
            {
                error = $"powrprof failed (AC={acStatus}, DC={dcStatus}).";
                return false;
            }

            error = null;
            return true;
        }
        catch (EntryPointNotFoundException ex)
        {
            error = $"Windows Power Mode API unavailable on this OS build: {ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            error = $"Failed to sync Windows Power Mode: {ex.Message}";
            return false;
        }
    }

    public Guid? TryGetConfiguredPowerMode(bool onBattery)
    {
        try
        {
            uint status = onBattery
                ? PowerGetUserConfiguredDCPowerMode(out Guid guid)
                : PowerGetUserConfiguredACPowerMode(out guid);
            return status == 0 ? guid : null;
        }
        catch
        {
            return null;
        }
    }

    public bool TryApplyCpuPowerTuning(CpuBoostMode boostMode, int maxCpuStateOnBatteryPercent, out string? error)
    {
        IntPtr schemePtr = IntPtr.Zero;
        try
        {
            uint getStatus = PowerGetActiveScheme(IntPtr.Zero, out schemePtr);
            if (getStatus != 0 || schemePtr == IntPtr.Zero)
            {
                error = $"PowerGetActiveScheme failed ({getStatus}).";
                return false;
            }

            Guid scheme = Marshal.PtrToStructure<Guid>(schemePtr);
            Guid subProc = GuidSubProcessor;

            if (boostMode != CpuBoostMode.SystemDefault)
            {
                Guid boostGuid = GuidPerfBoostMode;
                uint boostVal = (uint)Math.Clamp((int)boostMode, 0, 4);
                uint acRes = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref boostGuid, boostVal);
                uint dcRes = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref boostGuid, boostVal);
                if (acRes != 0 || dcRes != 0)
                {
                    error = $"PowerWriteValueIndex(PERFBOOSTMODE) failed (AC={acRes}, DC={dcRes}).";
                    return false;
                }
            }

            Guid maxGuid = GuidProcThrottleMax;
            uint maxBatteryVal = (uint)Math.Clamp(maxCpuStateOnBatteryPercent, 5, 100);
            uint dcMaxRes = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref maxGuid, maxBatteryVal);
            if (dcMaxRes != 0)
            {
                error = $"PowerWriteDCValueIndex(PROCTHROTTLEMAX) failed ({dcMaxRes}).";
                return false;
            }

            uint applyRes = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
            if (applyRes != 0)
            {
                error = $"PowerSetActiveScheme failed ({applyRes}).";
                return false;
            }

            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to apply CPU power tuning: {ex.Message}";
            return false;
        }
        finally
        {
            if (schemePtr != IntPtr.Zero)
            {
                LocalFree(schemePtr);
            }
        }
    }

    public bool TryApplyPlAndTccThrottle(int effectivePl1Watts, int effectivePl2Watts, bool isThrottledOrCustom)
    {
        _ = effectivePl2Watts;
        IntPtr schemePtr = IntPtr.Zero;
        try
        {
            uint getStatus = PowerGetActiveScheme(IntPtr.Zero, out schemePtr);
            if (getStatus != 0 || schemePtr == IntPtr.Zero)
            {
                return false;
            }

            Guid scheme = Marshal.PtrToStructure<Guid>(schemePtr);
            Guid subProc = GuidSubProcessor;
            Guid maxThrottleGuid = GuidProcThrottleMax;
            Guid freqMaxGuid = GuidProcFreqMax;
            Guid freqMax1Guid = GuidProcFreqMax1;

            uint acThrottleVal;
            uint acFreqMaxVal;
            if (!isThrottledOrCustom || effectivePl1Watts >= 90)
            {
                acThrottleVal = 100;
                acFreqMaxVal = 0;
            }
            else
            {
                double ratio = Math.Clamp((effectivePl1Watts - 15.0) / (89.0 - 15.0), 0.0, 1.0);
                acFreqMaxVal = (uint)Math.Clamp((int)Math.Round(1800.0 + ratio * (4800.0 - 1800.0)), 1800, 4800);
                acThrottleVal = (uint)Math.Clamp((int)Math.Round(55.0 + ratio * (100.0 - 55.0)), 55, 100);
            }

            _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref maxThrottleGuid, acThrottleVal);
            _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref freqMaxGuid, acFreqMaxVal);
            _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subProc, ref freqMax1Guid, acFreqMaxVal);

            return PowerSetActiveScheme(IntPtr.Zero, ref scheme) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (schemePtr != IntPtr.Zero)
            {
                LocalFree(schemePtr);
            }
        }
    }
}
