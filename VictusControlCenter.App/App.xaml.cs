using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using VictusControlCenter.App.Services;
using VictusControlCenter.Contracts;
using Windows.ApplicationModel.Activation;

namespace VictusControlCenter.App;

public partial class App : Application
{
    public const string OmenKeyActivateEventName = @"Global\VictusControlCenter_OmenKeyActivate";
    private const string SingleInstanceKey = "VictusControlCenter_MainInstance";

    private sealed class ParsedCommandRequest
    {
        public OmenPowerMode? PowerMode { get; set; }
        public OmenThermalMode? ThermalMode { get; set; }
        public int? PurgeSeconds { get; set; }
        public bool StopPurge { get; set; }
        public ChargeBypassRequestDto? ChargeBypass { get; set; }
        public string? WinKeyAction { get; set; }
        public string? PresetName { get; set; }
        public string? NavigatePage { get; set; }
        public bool IsSilent { get; set; }

        public bool HasHardwareCommands =>
            PowerMode.HasValue ||
            ThermalMode.HasValue ||
            PurgeSeconds.HasValue ||
            StopPurge ||
            ChargeBypass is not null ||
            !string.IsNullOrEmpty(WinKeyAction) ||
            !string.IsNullOrEmpty(PresetName);

        public bool HasAnyAction => HasHardwareCommands || !string.IsNullOrEmpty(NavigatePage);
    }

    private CancellationTokenSource? _activationListenerCts;

    public static MainWindow? CurrentMainWindow { get; private set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        AppActivationArguments? currentActivation = null;
        try
        {
            currentActivation = AppInstance.GetCurrent().GetActivatedEventArgs();
        }
        catch
        {
            // Ignore AppInstance lookup failures in restricted test environments.
        }

        if (TryRedirectToExistingInstance(currentActivation))
        {
            Environment.Exit(0);
            return;
        }

        ParsedCommandRequest cmd = ParseActivationCommands(currentActivation, args.Arguments, Environment.GetCommandLineArgs());
        if (cmd.IsSilent && cmd.HasHardwareCommands && !IsStartupOrTrayLaunch(currentActivation) && string.IsNullOrEmpty(cmd.WinKeyAction))
        {
            try
            {
                ExecuteCommandsAsync(cmd, window: null).Wait(TimeSpan.FromSeconds(4));
            }
            catch
            {
                // Ignore command execution timeouts during silent one-shot invocation.
            }

            Environment.Exit(0);
            return;
        }

        bool startInTray = IsStartupOrTrayLaunch(currentActivation) || cmd.IsSilent;

        MainWindow window = new();
        CurrentMainWindow = window;
        window.Closed += OnMainWindowClosed;
        if (window.Content is FrameworkElement root)
        {
            AppServiceLocator.Preferences.ApplyTheme(root);
        }

        StartOmenKeyActivationListener(window);
        AppServiceLocator.DisplayRefreshRate.Start();
        AppServiceLocator.TelemetryHub.Start();
        AppServiceLocator.KeyboardBacklightTimeout.Start();
        AppServiceLocator.AlertMonitor.Start();
        AppServiceLocator.WinKeyLock.Start(window.DispatcherQueue);
        AppServiceLocator.Updater.StartBackgroundCheck();

        if (cmd.HasAnyAction)
        {
            _ = ExecuteCommandsAsync(cmd, window);
        }

        if (startInTray && AppServiceLocator.Preferences.ShowTrayIcon)
        {
            window.HideToTray();
        }
        else
        {
            window.Activate();
        }
    }

    private static bool TryRedirectToExistingInstance(AppActivationArguments? activatedArgs)
    {
        try
        {
            activatedArgs ??= AppInstance.GetCurrent().GetActivatedEventArgs();
            AppInstance mainInstance = AppInstance.FindOrRegisterForKey(SingleInstanceKey);
            if (!mainInstance.IsCurrent)
            {
                Task.Run(() => mainInstance.RedirectActivationToAsync(activatedArgs).AsTask()).GetAwaiter().GetResult();
                return true;
            }

            mainInstance.Activated += OnMainInstanceActivated;
        }
        catch
        {
            // Continue normal launch if AppInstance registration is unavailable.
        }

        return false;
    }

    private static void OnMainInstanceActivated(object? sender, AppActivationArguments e)
    {
        string? launchArgs = e.Kind == ExtendedActivationKind.Launch && e.Data is ILaunchActivatedEventArgs la
            ? la.Arguments
            : null;
        ParsedCommandRequest cmd = ParseActivationCommands(e, launchArgs, null);
        MainWindow? window = CurrentMainWindow;

        if (cmd.HasAnyAction)
        {
            _ = ExecuteCommandsAsync(cmd, window);
        }

        if (window is not null && !cmd.IsSilent && !IsStartupOrTrayLaunch(e))
        {
            window.DispatcherQueue.TryEnqueue(window.RestoreFromTray);
        }
    }

    public static async Task<(bool Success, string? Error)> ApplyPresetAsync(UserProfilePresetDto preset)
    {
        if (preset is null)
        {
            return (false, "Preset is empty.");
        }

        var pipe = AppServiceLocator.PipeClient;
        ServiceStateDto? current = AppServiceLocator.TelemetryHub.LatestFrame?.ServiceState
            ?? await pipe.GetStateAsync().ConfigureAwait(false);

        var (okPower, errPower) = await pipe.SetPowerModeAsync(new SetPowerModeRequest
        {
            PowerMode = preset.PowerMode,
            DynamicPowerEnabled = current?.DynamicPowerEnabled,
            BypassIrSensor = current?.BypassIrSensor,
            AutoEcoOnBattery = current?.AutoEcoOnBattery,
            AutoPerformanceOnGame = current?.AutoPerformanceOnGame,
            Win11PowerModeSync = current?.Win11PowerModeSync
        }).ConfigureAwait(false);

        var (okThermal, errThermal) = await pipe.SetThermalControlAsync(new SetThermalControlRequest
        {
            ThermalMode = preset.ThermalMode,
            ManualFanPercent = preset.ManualFanPercent,
            IndependentFanControl = preset.IndependentFanControl ?? current?.IndependentFanControl ?? false,
            ManualFan2Percent = preset.ManualFan2Percent ?? current?.ManualFan2Percent ?? preset.ManualFanPercent,
            DynamicFanCurveEnabled = preset.DynamicFanCurveEnabled,
            ReferenceTemp = preset.ReferenceTemp,
            CustomFanCurve = preset.CustomFanCurve,
            ZeroRpmTempC = preset.ZeroRpmTempC,
            FanHysteresisC = preset.FanHysteresisC,
            EwmaRampUp = preset.EwmaRampUp,
            EwmaRampDown = preset.EwmaRampDown,
            BypassIrSensor = current?.BypassIrSensor ?? false
        }).ConfigureAwait(false);

        var (okCpu, errCpu) = await pipe.SetCpuPowerTuningAsync(new SetCpuPowerTuningRequest
        {
            CpuBoostMode = preset.CpuBoostMode,
            MaxCpuStateOnBatteryPercent = preset.MaxCpuStateOnBatteryPercent ?? current?.MaxCpuStateOnBatteryPercent ?? 100,
            CustomPowerLimitsEnabled = preset.CustomPowerLimitsEnabled,
            Pl1Watts = preset.Pl1Watts,
            Pl2Watts = preset.Pl2Watts,
            TccOffsetC = preset.TccOffsetC
        }).ConfigureAwait(false);

        bool shouldApplyGpuTuning = preset.GpuCoreOffsetMhz != 0 ||
                                    preset.GpuMemOffsetMhz != 0 ||
                                    preset.GpuPowerLimitWatts is > 0 ||
                                    (current is not null && (current.GpuCoreOffsetMhz != 0 || current.GpuMemOffsetMhz != 0 || current.GpuPowerLimitWatts is > 0));
        if (GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake() && shouldApplyGpuTuning)
        {
            await pipe.SetGpuTuningAsync(new SetGpuTuningRequest
            {
                CoreOffsetMhz = preset.GpuCoreOffsetMhz,
                MemOffsetMhz = preset.GpuMemOffsetMhz,
                PowerLimitWatts = preset.GpuPowerLimitWatts
            }).ConfigureAwait(false);
        }

        AppServiceLocator.DisplayRefreshRate.ApplyPresetRefreshRate(preset.RefreshRateHz);

        List<uint> colors = preset.FourZoneColors is { Count: >= 4 }
            ? [.. preset.FourZoneColors]
            : (current?.FourZoneColors is { Count: >= 4 } ? [.. current.FourZoneColors] : [0xFFE5223Eu, 0xFFE5223Eu, 0xFFE5223Eu, 0xFFFFFFFFu]);

        if (preset.LightingEffect == LightingEffectMode.Static)
        {
            AppServiceLocator.LightingService.StopEffect();
        }

        await pipe.SetFourZoneLightingAsync(new SetFourZoneLightingRequest
        {
            Enabled = preset.FourZoneEnabled ?? current?.FourZoneEnabled ?? true,
            Brightness = preset.FourZoneBrightness ?? current?.FourZoneBrightness ?? 100,
            ZoneColors = colors,
            EffectMode = preset.LightingEffect,
            EffectSpeed = preset.LightingEffectSpeed ?? current?.LightingEffectSpeed ?? 50
        }).ConfigureAwait(false);

        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();

        if (!okPower) return (false, errPower);
        if (!okThermal) return (false, errThermal);
        if (!okCpu) return (false, errCpu);
        return (true, null);
    }

    private static async Task ExecuteCommandsAsync(ParsedCommandRequest cmd, MainWindow? window)
    {
        try
        {
            var pipe = AppServiceLocator.PipeClient;

            if (!string.IsNullOrWhiteSpace(cmd.PresetName))
            {
                var prefs = AppServiceLocator.Preferences;
                UserProfilePresetDto? match = prefs.GetBuiltInPresets()
                    .Concat(prefs.CustomPresets)
                    .FirstOrDefault(p =>
                        string.Equals(p.Name, cmd.PresetName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(prefs.GetLocalizedPresetName(p), cmd.PresetName, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    await ApplyPresetAsync(match).ConfigureAwait(false);
                }
            }

            if (cmd.PowerMode.HasValue)
            {
                await pipe.SetPowerModeAsync(new SetPowerModeRequest { PowerMode = cmd.PowerMode.Value }).ConfigureAwait(false);
            }

            if (cmd.ThermalMode.HasValue)
            {
                ServiceStateDto? state = AppServiceLocator.TelemetryHub.LatestFrame?.ServiceState
                    ?? await pipe.GetStateAsync().ConfigureAwait(false);
                await pipe.SetThermalControlAsync(new SetThermalControlRequest
                {
                    ThermalMode = cmd.ThermalMode.Value,
                    ManualFanPercent = state?.ManualFanPercent ?? 50,
                    IndependentFanControl = state?.IndependentFanControl ?? false,
                    ManualFan2Percent = state?.ManualFan2Percent ?? 50,
                    DynamicFanCurveEnabled = cmd.ThermalMode.Value == OmenThermalMode.Manual && (state?.DynamicFanCurveEnabled ?? false),
                    ReferenceTemp = state?.ReferenceTemp ?? FanReferenceTemp.Cpu,
                    CustomFanCurve = state?.CustomFanCurve,
                    ZeroRpmTempC = state?.ZeroRpmTempC ?? 0,
                    FanHysteresisC = state?.FanHysteresisC ?? 2,
                    EwmaRampUp = state?.EwmaRampUp ?? 0.50,
                    EwmaRampDown = state?.EwmaRampDown ?? 0.30,
                    BypassIrSensor = state?.BypassIrSensor ?? false
                }).ConfigureAwait(false);
            }

            if (cmd.StopPurge)
            {
                await pipe.StopFanPurgeAsync(restorePreviousMode: true).ConfigureAwait(false);
            }
            else if (cmd.PurgeSeconds.HasValue)
            {
                await pipe.StartFanPurgeAsync(Math.Clamp(cmd.PurgeSeconds.Value, 10, 300)).ConfigureAwait(false);
            }

            if (cmd.ChargeBypass is not null)
            {
                await pipe.SetChargeBypassAsync(cmd.ChargeBypass).ConfigureAwait(false);
            }

            if (!string.IsNullOrEmpty(cmd.WinKeyAction))
            {
                bool target = cmd.WinKeyAction switch
                {
                    "on" => true,
                    "off" => false,
                    _ => !AppServiceLocator.Preferences.WinKeyLockEnabled
                };
                if (window is not null)
                {
                    window.DispatcherQueue.TryEnqueue(() => AppServiceLocator.Preferences.WinKeyLockEnabled = target);
                }
                else
                {
                    AppServiceLocator.Preferences.WinKeyLockEnabled = target;
                }
            }

            if (window is not null && !string.IsNullOrWhiteSpace(cmd.NavigatePage))
            {
                string page = cmd.NavigatePage;
                window.DispatcherQueue.TryEnqueue(() => window.NavigateToSection(page));
            }

            AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
        }
        catch
        {
            // Keep activation resilient on transient service errors.
        }
    }

    private static ParsedCommandRequest ParseActivationCommands(
        AppActivationArguments? activatedArgs,
        string? launchArgsString,
        string[]? rawCliArgs)
    {
        var req = new ParsedCommandRequest();

        if (activatedArgs?.Kind == ExtendedActivationKind.Protocol &&
            activatedArgs.Data is IProtocolActivatedEventArgs protocolArgs &&
            protocolArgs.Uri is { } uri)
        {
            ParseProtocolUri(uri, req);
        }

        var tokens = new List<string>();
        if (rawCliArgs is { Length: > 1 })
        {
            tokens.AddRange(rawCliArgs.Skip(1));
        }
        else if (!string.IsNullOrWhiteSpace(launchArgsString))
        {
            tokens.AddRange(SplitCommandLineTokens(launchArgsString));
        }

        for (int i = 0; i < tokens.Count; i++)
        {
            string tok = tokens[i];
            if ((tok.StartsWith("victuscontrolcenter:", StringComparison.OrdinalIgnoreCase) ||
                 tok.StartsWith("omencommandcenter:", StringComparison.OrdinalIgnoreCase)) &&
                Uri.TryCreate(tok, UriKind.Absolute, out Uri? inlineUri))
            {
                ParseProtocolUri(inlineUri, req);
                continue;
            }

            if (tok.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                tok.Equals("-s", StringComparison.OrdinalIgnoreCase) ||
                tok.Equals("--tray", StringComparison.OrdinalIgnoreCase) ||
                tok.Equals("--startup", StringComparison.OrdinalIgnoreCase))
            {
                req.IsSilent = true;
            }
            else if (tok.Equals("--mode", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
            {
                req.PowerMode = ParsePowerMode(tokens[++i]);
            }
            else if (tok.Equals("--thermal", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
            {
                req.ThermalMode = ParseThermalMode(tokens[++i]);
            }
            else if (tok.Equals("--purge", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < tokens.Count && !tokens[i + 1].StartsWith('-'))
                {
                    string val = tokens[++i];
                    if (val.Equals("stop", StringComparison.OrdinalIgnoreCase) || val.Equals("off", StringComparison.OrdinalIgnoreCase))
                    {
                        req.StopPurge = true;
                    }
                    else if (int.TryParse(val, out int secs))
                    {
                        req.PurgeSeconds = secs;
                    }
                    else
                    {
                        req.PurgeSeconds = 60;
                    }
                }
                else
                {
                    req.PurgeSeconds = 60;
                }
            }
            else if (tok.Equals("--bypass", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
            {
                req.ChargeBypass = ParseBypassType(tokens[++i]);
            }
            else if (tok.Equals("--winkey", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
            {
                req.WinKeyAction = tokens[++i].ToLowerInvariant();
            }
            else if (tok.Equals("--preset", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
            {
                req.PresetName = tokens[++i];
            }
            else if (tok.Equals("--page", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
            {
                req.NavigatePage = NormalizePageName(tokens[++i]);
            }
        }

        return req;
    }

    private static void ParseProtocolUri(Uri uri, ParsedCommandRequest req)
    {
        if (!string.IsNullOrEmpty(uri.Query))
        {
            foreach (string kv in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = kv.IndexOf('=');
                string k = eq >= 0 ? kv[..eq] : kv;
                string v = eq >= 0 ? Uri.UnescapeDataString(kv[(eq + 1)..]) : string.Empty;
                if (k.Equals("silent", StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrEmpty(v) || v is "1" or "true" or "yes"))
                {
                    req.IsSilent = true;
                }
            }
        }

        string action = uri.Host?.Trim().ToLowerInvariant() ?? string.Empty;
        string arg = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'));
        if (string.IsNullOrEmpty(action) && !string.IsNullOrEmpty(arg))
        {
            string[] parts = arg.Split('/', 2, StringSplitOptions.RemoveEmptyEntries);
            action = parts.Length > 0 ? parts[0].Trim().ToLowerInvariant() : string.Empty;
            arg = parts.Length > 1 ? parts[1] : string.Empty;
        }

        switch (action)
        {
            case "mode":
                req.PowerMode = ParsePowerMode(arg);
                break;
            case "thermal":
                req.ThermalMode = ParseThermalMode(arg);
                break;
            case "purge":
                if (arg.Equals("stop", StringComparison.OrdinalIgnoreCase) || arg.Equals("off", StringComparison.OrdinalIgnoreCase))
                {
                    req.StopPurge = true;
                }
                else
                {
                    req.PurgeSeconds = int.TryParse(arg, out int secs) ? secs : 60;
                }
                break;
            case "bypass":
                req.ChargeBypass = ParseBypassType(arg);
                break;
            case "winkey":
                req.WinKeyAction = string.IsNullOrEmpty(arg) ? "toggle" : arg.ToLowerInvariant();
                break;
            case "preset":
                if (!string.IsNullOrWhiteSpace(arg))
                {
                    req.PresetName = arg;
                }
                break;
            case "page":
                req.NavigatePage = NormalizePageName(arg);
                break;
        }
    }

    private static OmenPowerMode? ParsePowerMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "eco" => OmenPowerMode.Eco,
        "balanced" or "bal" => OmenPowerMode.Balanced,
        "performance" or "perf" => OmenPowerMode.Performance,
        _ => null
    };

    private static OmenThermalMode? ParseThermalMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "auto" => OmenThermalMode.Auto,
        "quiet" => OmenThermalMode.Quiet,
        "max" => OmenThermalMode.Max,
        "manual" => OmenThermalMode.Manual,
        _ => null
    };

    private static ChargeBypassRequestDto? ParseBypassType(string value) => value.Trim().ToLowerInvariant() switch
    {
        "off" or "0" => new ChargeBypassRequestDto { BypassType = ChargeBypassType.Off },
        "manual" => new ChargeBypassRequestDto { BypassType = ChargeBypassType.Manual },
        "full" or "untilfull" or "fullonce" => new ChargeBypassRequestDto { BypassType = ChargeBypassType.UntilFull },
        "1h" or "60" => new ChargeBypassRequestDto { BypassType = ChargeBypassType.Timed, Minutes = 60 },
        "2h" or "120" => new ChargeBypassRequestDto { BypassType = ChargeBypassType.Timed, Minutes = 120 },
        _ => null
    };

    private static string? NormalizePageName(string value) => value.Trim().ToLowerInvariant() switch
    {
        "vitals" or "systemvitals" or "home" => "SystemVitals",
        "performance" or "performancecontrol" or "perf" => "PerformanceControl",
        "graphics" or "graphicsswitcher" or "gpu" or "mux" => "GraphicsSwitcher",
        "lighting" or "rgb" => "Lighting",
        "charge" or "chargecontrol" or "battery" => "ChargeControl",
        "settings" => "Settings",
        _ => null
    };

    private static List<string> SplitCommandLineTokens(string input)
    {
        var list = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;

        foreach (char c in input)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    list.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
        {
            list.Add(current.ToString());
        }

        return list;
    }

    private void StartOmenKeyActivationListener(MainWindow window)
    {
        _activationListenerCts?.Cancel();
        _activationListenerCts?.Dispose();
        _activationListenerCts = new CancellationTokenSource();
        CancellationToken ct = _activationListenerCts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                EventWaitHandle? activateEvent = null;
                try
                {
                    if (!EventWaitHandle.TryOpenExisting(OmenKeyActivateEventName, out activateEvent))
                    {
                        await Task.Delay(3000, ct);
                        continue;
                    }

                    WaitHandle[] handles = [activateEvent, ct.WaitHandle];
                    while (!ct.IsCancellationRequested)
                    {
                        int signaled = WaitHandle.WaitAny(handles);
                        if (signaled == 1)
                        {
                            break;
                        }

                        if (signaled == 0)
                        {
                            window.DispatcherQueue.TryEnqueue(window.RestoreFromTray);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try
                    {
                        await Task.Delay(3000, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
                finally
                {
                    activateEvent?.Dispose();
                }
            }
        }, ct);
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        _activationListenerCts?.Cancel();
        _activationListenerCts?.Dispose();
        _activationListenerCts = null;

        AppServiceLocator.AlertMonitor.Dispose();
        AppServiceLocator.TelemetryHub.Dispose();
        AppServiceLocator.KeyboardBacklightTimeout.Dispose();
        AppServiceLocator.LightingService.Dispose();
        AppServiceLocator.DisplayRefreshRate.Dispose();
        AppServiceLocator.WinKeyLock.Dispose();
        AppServiceLocator.ProcessMonitor.Dispose();
        AppServiceLocator.VitalsReader.Dispose();
    }

    private static bool IsStartupOrTrayLaunch(AppActivationArguments? activatedArgs = null)
    {
        try
        {
            activatedArgs ??= AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activatedArgs.Kind == ExtendedActivationKind.StartupTask)
            {
                return true;
            }
        }
        catch
        {
            // Fallback to CLI argument check below.
        }

        return Environment.GetCommandLineArgs().Any(a =>
            a.Equals("--tray", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--startup", StringComparison.OrdinalIgnoreCase));
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        e.Handled = true;
    }
}
