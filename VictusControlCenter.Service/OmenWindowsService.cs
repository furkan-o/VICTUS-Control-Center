using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace VictusControlCenter.Service;

/// <summary>
/// Windows Service host running under LocalSystem to provide BIOS WMI and driver control.
/// </summary>
public sealed class OmenWindowsService : ServiceBase
{
    public const string DefaultServiceName = "VictusControlCenterService";

    private const uint ShutdownLevelHigh = 0x000003FF;
    private const uint CtrlLogoffEvent = 5;
    private const uint CtrlShutdownEvent = 6;
    private const uint DeviceNotifyCallback = 2;
    private const uint PbtPowerSettingChange = 0x8013;
    private const uint InvalidSessionId = 0xFFFFFFFF;

    // GUID_LOW_POWER_EPOCH: signaled when entering/exiting Modern Standby (S0ix)
    private static readonly Guid GuidLowPowerEpoch = new("02731015-4510-4526-99e6-e5a17ebd1aea");

    private delegate bool ConsoleCtrlDelegate(uint ctrlType);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessShutdownParameters(uint dwLevel, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handler, bool add);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSettingRegisterNotification(
        ref Guid settingGuid,
        uint flags,
        ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient,
        out IntPtr registrationHandle);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);

    private ThermalAndPowerEngine? _engine;
    private IpcPipeServer? _pipeServer;
    private ConsoleCtrlDelegate? _consoleCtrlHandler;
    private bool _consoleCtrlRegistered;
    private DeviceNotifyCallbackRoutine? _powerCallbackDelegate;
    private IntPtr _lowPowerEpochRegHandle;

    public OmenWindowsService()
    {
        ServiceName = DefaultServiceName;
        CanStop = true;
        CanShutdown = true;
        CanHandlePowerEvent = true;
        CanHandleSessionChangeEvent = true;
    }

    protected override void OnStart(string[] args)
    {
        try
        {
            SetProcessShutdownParameters(ShutdownLevelHigh, 0);
        }
        catch
        {
            // Ignore shutdown priority failures in restricted hosts.
        }

        _engine = new ThermalAndPowerEngine();
        _engine.Start();

        _pipeServer = new IpcPipeServer(_engine);
        _pipeServer.Start();

        try
        {
            _consoleCtrlHandler = OnConsoleCtrlEvent;
            _consoleCtrlRegistered = SetConsoleCtrlHandler(_consoleCtrlHandler, true);
        }
        catch
        {
            // Non-fatal in Session 0 service host.
        }

        RegisterModernStandbyNotification();
    }

    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        switch (powerStatus)
        {
            case PowerBroadcastStatus.QuerySuspend:
            case PowerBroadcastStatus.Suspend:
                _engine?.HandleSuspend();
                break;
            case PowerBroadcastStatus.ResumeAutomatic:
            case PowerBroadcastStatus.ResumeSuspend:
            case PowerBroadcastStatus.ResumeCritical:
                _engine?.HandleResume();
                break;
        }

        return base.OnPowerEvent(powerStatus);
    }

    protected override void OnSessionChange(SessionChangeDescription changeDescription)
    {
        switch (changeDescription.Reason)
        {
            case SessionChangeReason.SessionLogoff:
            {
                uint activeConsole = WTSGetActiveConsoleSessionId();
                if (activeConsole == InvalidSessionId || changeDescription.SessionId == (int)activeConsole)
                {
                    _engine?.HandleSessionEnding();
                }
                break;
            }
            case SessionChangeReason.SessionLogon:
            case SessionChangeReason.SessionUnlock:
                _engine?.HandleSessionLogon();
                break;
        }

        base.OnSessionChange(changeDescription);
    }

    protected override void OnStop() => StopComponents(isSystemShutdown: false);

    protected override void OnShutdown()
    {
        _engine?.PrepareForShutdown("shutdown");
        StopComponents(isSystemShutdown: true);
    }

    private void RegisterModernStandbyNotification()
    {
        try
        {
            _powerCallbackDelegate = OnPowerSettingCallback;
            var subParams = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = Marshal.GetFunctionPointerForDelegate(_powerCallbackDelegate),
                Context = IntPtr.Zero
            };
            Guid guid = GuidLowPowerEpoch;
            if (PowerSettingRegisterNotification(ref guid, DeviceNotifyCallback, ref subParams, out IntPtr handle) == 0)
            {
                _lowPowerEpochRegHandle = handle;
            }
        }
        catch
        {
            // Ignore on OS builds without GUID_LOW_POWER_EPOCH.
        }
    }

    private uint OnPowerSettingCallback(IntPtr context, uint type, IntPtr setting)
    {
        if (type == PbtPowerSettingChange && setting != IntPtr.Zero)
        {
            try
            {
                POWERBROADCAST_SETTING pbs = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(setting);
                if (pbs.PowerSetting == GuidLowPowerEpoch && pbs.DataLength >= 1)
                {
                    if (pbs.Data != 0)
                    {
                        _engine?.HandleSuspend();
                    }
                    else
                    {
                        _engine?.HandleResume();
                    }
                }
            }
            catch
            {
                // Keep callback resilient.
            }
        }

        return 0;
    }

    private bool OnConsoleCtrlEvent(uint ctrlType)
    {
        if (ctrlType is CtrlLogoffEvent or CtrlShutdownEvent)
        {
            _engine?.PrepareForShutdown("ctrl-shutdown");
        }

        return false;
    }

    private void StopComponents(bool isSystemShutdown = false)
    {
        if (_lowPowerEpochRegHandle != IntPtr.Zero)
        {
            try
            {
                PowerSettingUnregisterNotification(_lowPowerEpochRegHandle);
            }
            catch
            {
                // Ignore unregister errors during teardown.
            }
            _lowPowerEpochRegHandle = IntPtr.Zero;
        }

        if (_consoleCtrlRegistered && _consoleCtrlHandler is not null)
        {
            try
            {
                SetConsoleCtrlHandler(_consoleCtrlHandler, false);
            }
            catch
            {
                // Ignore cleanup failure.
            }
            _consoleCtrlRegistered = false;
        }

        _pipeServer?.Dispose();
        _pipeServer = null;

        _engine?.Stop(isSystemShutdown);
        _engine?.Dispose();
        _engine = null;
    }
}
