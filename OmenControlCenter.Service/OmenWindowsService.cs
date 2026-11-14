using System.ServiceProcess;

namespace OmenControlCenter.Service;

/// <summary>
/// Windows Service host running under LocalSystem to provide BIOS WMI and driver control.
/// </summary>
public sealed class OmenWindowsService : ServiceBase
{
    public const string DefaultServiceName = "OmenControlCenterService";

    private ThermalAndPowerEngine? _engine;
    private IpcPipeServer? _pipeServer;

    public OmenWindowsService()
    {
        ServiceName = DefaultServiceName;
        CanStop = true;
        CanShutdown = true;
        CanHandlePowerEvent = true;
    }

    protected override void OnStart(string[] args)
    {
        _engine = new ThermalAndPowerEngine();
        _engine.Start();

        _pipeServer = new IpcPipeServer(_engine);
        _pipeServer.Start();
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

    protected override void OnStop() => StopComponents(isSystemShutdown: false);

    protected override void OnShutdown() => StopComponents(isSystemShutdown: true);

    private void StopComponents(bool isSystemShutdown = false)
    {
        _pipeServer?.Dispose();
        _pipeServer = null;

        _engine?.Stop(isSystemShutdown);
        _engine?.Dispose();
        _engine = null;
    }
}
