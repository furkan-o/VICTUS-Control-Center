namespace VictusControlCenter.App.Services;

/// <summary>
/// Central service registry shared by MainWindow and all WinUI 3 pages.
/// </summary>
public static class AppServiceLocator
{
    public static AppPreferencesService Preferences { get; } = new();

    public static IpcPipeClient PipeClient { get; } = new();

    public static SystemVitalsReader VitalsReader { get; } = new();

    public static ProcessMonitorService ProcessMonitor { get; } = new();

    public static LampArrayLightingService LightingService { get; } = new();

    public static HardlinkService Hardlink { get; } = new();

    public static DisplayRefreshRateService DisplayRefreshRate { get; } = new();

    public static KeyboardBacklightTimeoutService KeyboardBacklightTimeout { get; } = new();

    public static AlertMonitorService AlertMonitor { get; } = new();

    public static WinKeyLockService WinKeyLock { get; } = new();

    public static TelemetryHubService TelemetryHub { get; } = new();

    public static AppUpdateService Updater { get; } = new();
}
