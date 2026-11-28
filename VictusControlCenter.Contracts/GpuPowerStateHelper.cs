using System.Runtime.InteropServices;

namespace VictusControlCenter.Contracts;

/// <summary>
/// Queries Windows PnP device power state (D0 vs D1-D3) via cfgmgr32.dll without waking sleeping NVIDIA dGPUs.
/// </summary>
public static class GpuPowerStateHelper
{
    private const uint CrSuccess = 0x00000000;
    private const uint CrNoSuchDevNode = 0x0000000D;
    private const uint CrBufferSmall = 0x0000001A;
    private const uint CmLocateDevNodeNormal = 0x00000000;
    private const uint CmGetIdListFilterPresent = 0x00000100;
    private const uint CmGetIdListFilterClass = 0x00000200;
    private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    private static DEVPROPKEY DevPkeyDevicePowerData = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 32
    };

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string? pszFilter, char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_DevNode_PropertyW(
        uint dnDevInst,
        ref DEVPROPKEY propertyKey,
        out uint propertyType,
        byte[]? propertyBuffer,
        ref uint propertyBufferSize,
        uint ulFlags);

    private static readonly object SyncLock = new();
    private static List<uint> _cachedNvidiaDevInsts = [];
    private static DateTime _lastResolveUtc = DateTime.MinValue;

    /// <summary>
    /// Returns false only when NVIDIA PCI devnode(s) exist and ALL report a sleeping D-state (D1/D2/D3).
    /// Returns true if D0 (awake) or if power state telemetry is unavailable (safe fallback).
    /// </summary>
    public static bool IsNvidiaDiscreteGpuAwake()
    {
        try
        {
            lock (SyncLock)
            {
                if (_cachedNvidiaDevInsts.Count == 0 || (DateTime.UtcNow - _lastResolveUtc).TotalSeconds >= 60)
                {
                    _cachedNvidiaDevInsts = ResolveNvidiaDevInsts();
                    _lastResolveUtc = DateTime.UtcNow;
                }

                if (_cachedNvidiaDevInsts.Count == 0)
                {
                    return true;
                }

                bool anyResolved = false;
                bool anyAwake = false;
                bool needReResolve = false;

                foreach (uint devInst in _cachedNvidiaDevInsts)
                {
                    uint state = QueryDevicePowerState(devInst, out uint status);
                    if (status == CrNoSuchDevNode)
                    {
                        needReResolve = true;
                        continue;
                    }

                    if (status == CrSuccess && state >= 1 && state <= 4)
                    {
                        anyResolved = true;
                        if (state == 1) // PowerDeviceD0
                        {
                            anyAwake = true;
                            break;
                        }
                    }
                }

                if (needReResolve)
                {
                    anyResolved = false;
                    anyAwake = false;
                    _cachedNvidiaDevInsts = ResolveNvidiaDevInsts();
                    _lastResolveUtc = DateTime.UtcNow;
                    foreach (uint devInst in _cachedNvidiaDevInsts)
                    {
                        uint state = QueryDevicePowerState(devInst, out uint status);
                        if (status == CrSuccess && state >= 1 && state <= 4)
                        {
                            anyResolved = true;
                            if (state == 1)
                            {
                                anyAwake = true;
                                break;
                            }
                        }
                    }
                }

                return !anyResolved || anyAwake;
            }
        }
        catch
        {
            return true;
        }
    }

    private static List<uint> ResolveNvidiaDevInsts()
    {
        var result = new List<uint>();
        const uint flags = CmGetIdListFilterClass | CmGetIdListFilterPresent;

        if (CM_Get_Device_ID_List_SizeW(out uint len, DisplayClassGuid, flags) != CrSuccess || len <= 1)
        {
            return result;
        }

        char[] buf = new char[len];
        if (CM_Get_Device_ID_ListW(DisplayClassGuid, buf, len, flags) != CrSuccess)
        {
            return result;
        }

        string multiSz = new(buf, 0, (int)len);
        string[] deviceIds = multiSz.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        foreach (string id in deviceIds)
        {
            if (id.StartsWith(@"PCI\VEN_10DE", StringComparison.OrdinalIgnoreCase) &&
                CM_Locate_DevNodeW(out uint devInst, id, CmLocateDevNodeNormal) == CrSuccess)
            {
                result.Add(devInst);
            }
        }

        return result;
    }

    private static uint QueryDevicePowerState(uint devInst, out uint status)
    {
        byte[] buf = new byte[64];
        uint size = (uint)buf.Length;
        DEVPROPKEY key = DevPkeyDevicePowerData;
        status = CM_Get_DevNode_PropertyW(devInst, ref key, out _, buf, ref size, 0);
        if (status == CrBufferSmall && size is >= 8 and <= 4096)
        {
            buf = new byte[size];
            status = CM_Get_DevNode_PropertyW(devInst, ref key, out _, buf, ref size, 0);
        }

        if (status == CrSuccess && size >= 8)
        {
            // CM_POWER_DATA layout: uint PD_Size (offset 0), DEVICE_POWER_STATE PD_MostRecentPowerState (offset 4)
            return BitConverter.ToUInt32(buf, 4);
        }

        return 0;
    }
}
