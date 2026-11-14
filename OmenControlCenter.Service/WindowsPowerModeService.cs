using System.Runtime.InteropServices;
using OmenControlCenter.Contracts;

namespace OmenControlCenter.Service;

/// <summary>
/// Synchronizes OMEN power modes with Windows 11 Power Mode settings via powrprof.dll.
/// </summary>
public sealed class WindowsPowerModeService
{
    public static readonly Guid GuidPowerModeBestEfficiency = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    public static readonly Guid GuidPowerModeBalanced = Guid.Empty;
    public static readonly Guid GuidPowerModeBestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");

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
}
