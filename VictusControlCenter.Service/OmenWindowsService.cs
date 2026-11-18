using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace VictusControlCenter.Service;

/// <summary>
/// Windows Service host running under LocalSystem to provide BIOS WMI and driver control.
/// </summary>
public sealed class OmenWindowsService : ServiceBase
{
    public const string DefaultServiceName = "VictusControlCenterService";

    private const int ServiceAcceptPreshutdown = 0x00000100;
    private const int ServiceControlShutdown = 0x00000005;
    private const int ServiceControlPreshutdown = 0x0000000F;
    private const int NoError = 0;
    private const uint ShutdownLevelHigh = 0x000003FF;
    private const uint CtrlLogoffEvent = 5;
    private const uint CtrlShutdownEvent = 6;

    private delegate bool ConsoleCtrlDelegate(uint ctrlType);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ServiceControlHandlerExDelegate(int control, int eventType, IntPtr eventData, IntPtr context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessShutdownParameters(uint dwLevel, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handler, bool add);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(
        string lpServiceName,
        ServiceControlHandlerExDelegate lpHandlerProc,
        IntPtr lpContext);

    private ThermalAndPowerEngine? _engine;
    private IpcPipeServer? _pipeServer;
    private ConsoleCtrlDelegate? _consoleCtrlHandler;
    private bool _consoleCtrlRegistered;
    private ServiceControlHandlerExDelegate? _serviceControlWrapper;
    private ServiceControlHandlerExDelegate? _baseCommandCallback;
    private int _preshutdownForwarded;

    public OmenWindowsService()
    {
        ServiceName = DefaultServiceName;
        CanStop = true;
        CanShutdown = true;
        CanHandlePowerEvent = true;
        CanHandleSessionChangeEvent = true;

        EnableAcceptedCommand(ServiceAcceptPreshutdown);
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

        RegisterPreshutdownHandler();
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
                _engine?.HandleSessionEnding();
                break;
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

    private void EnableAcceptedCommand(int commandFlag)
    {
        try
        {
            FieldInfo? acceptedField = typeof(ServiceBase).GetField("_acceptedCommands", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? typeof(ServiceBase).GetField("acceptedCommands", BindingFlags.NonPublic | BindingFlags.Instance);
            if (acceptedField?.GetValue(this) is int current)
            {
                acceptedField.SetValue(this, current | commandFlag);
            }
        }
        catch
        {
            // Non-fatal if ServiceBase internals change.
        }
    }

    private void RegisterPreshutdownHandler()
    {
        try
        {
            MethodInfo? baseCallbackMethod = typeof(ServiceBase).GetMethod(
                "ServiceCommandCallbackEx",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (baseCallbackMethod is null)
            {
                return;
            }

            _baseCommandCallback = (ServiceControlHandlerExDelegate)Delegate.CreateDelegate(
                typeof(ServiceControlHandlerExDelegate),
                this,
                baseCallbackMethod);
            _serviceControlWrapper = HandleServiceControlEx;

            IntPtr handle = RegisterServiceCtrlHandlerExW(ServiceName, _serviceControlWrapper, IntPtr.Zero);
            if (handle != IntPtr.Zero)
            {
                FieldInfo? statusHandleField = typeof(ServiceBase).GetField("_statusHandle", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?? typeof(ServiceBase).GetField("statusHandle", BindingFlags.NonPublic | BindingFlags.Instance);
                statusHandleField?.SetValue(this, handle);
            }
        }
        catch
        {
            // Fall back to standard OnShutdown / OnSessionChange when hooking is unavailable.
        }
    }

    private int HandleServiceControlEx(int control, int eventType, IntPtr eventData, IntPtr context)
    {
        if (control == ServiceControlPreshutdown)
        {
            _engine?.PrepareForShutdown("preshutdown");
            if (Interlocked.Exchange(ref _preshutdownForwarded, 1) == 0 && _baseCommandCallback is not null)
            {
                return _baseCommandCallback(ServiceControlShutdown, eventType, eventData, context);
            }
            return NoError;
        }

        if (control == ServiceControlShutdown && Interlocked.Exchange(ref _preshutdownForwarded, 1) != 0)
        {
            return NoError;
        }

        return _baseCommandCallback?.Invoke(control, eventType, eventData, context) ?? NoError;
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
