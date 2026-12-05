using System.Diagnostics;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VictusControlCenter.App.Services;
using VictusControlCenter.Contracts;
using Windows.ApplicationModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace VictusControlCenter.App.Views;

/// <summary>
/// Configures appearance theme, live localization, temperature unit, service diagnostics, Light Studio hardlink, and debug terminal.
/// </summary>
public sealed partial class SettingsPage : Page
{
    private static readonly HashSet<string> ServiceDebugCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "help", "?", "state", "caps", "temps", "sensors", "fan-status", "wmi-log", "omen-key", "test-max", "test-sw", "wmi"
    };

    private bool _isInitializing = true;
    private bool _isLoaded;
    private bool _isUpdatingApp;
    private ChargeControlConfigDto? _latestChargeConfig;
    private ChargeControlStatusDto? _latestChargeStatus;
    private readonly List<string> _termHistory = [];
    private int _termHistoryIndex = -1;
    private readonly StringBuilder _termBuffer = new();
    private bool _isExecutingTerminal;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += SettingsPage_Loaded;
        Unloaded += SettingsPage_Unloaded;
    }

    private async void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        AppServiceLocator.TelemetryHub.TelemetryUpdated -= OnTelemetryUpdated;
        AppServiceLocator.TelemetryHub.TelemetryUpdated += OnTelemetryUpdated;
        AppServiceLocator.Updater.UpdateStateChanged -= OnUpdateStateChanged;
        AppServiceLocator.Updater.UpdateStateChanged += OnUpdateStateChanged;
        LoadControlValues();
        ApplyLocalization();
        RenderUpdateState(AppServiceLocator.Updater.LatestResult);
        if (_termBuffer.Length == 0)
        {
            AppendTerminalLine(AppServiceLocator.Preferences.GetString("Settings_DebugTermReady"));
        }
        UpdateHardlinkStatus();
        await RefreshStartupTaskStateAsync();
        await CheckServiceAsync();
    }

    private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
        AppServiceLocator.TelemetryHub.TelemetryUpdated -= OnTelemetryUpdated;
        AppServiceLocator.Updater.UpdateStateChanged -= OnUpdateStateChanged;
    }

    private void OnUpdateStateChanged(AppUpdateInfo? info)
    {
        if (!_isLoaded)
        {
            return;
        }

        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (_isLoaded && !_isUpdatingApp)
            {
                RenderUpdateState(info);
            }
        });
    }

    private void OnTelemetryUpdated(TelemetryFrame frame)
    {
        if (!_isLoaded)
        {
            return;
        }

        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isLoaded)
            {
                return;
            }

            if (frame.ServiceState is not null)
            {
                UpdateQuietHoursBadge(frame.ServiceState.QuietHours, frame.ServiceState.QuietHoursActive);
            }

            if (frame.ChargeStatus is not null)
            {
                _latestChargeStatus = frame.ChargeStatus;
                _latestChargeConfig = frame.ChargeStatus.Config;
                UpdateAutoCalStatusDisplay(frame.ChargeStatus);
            }
        });
    }

    private void OnPreferencesChanged()
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isLoaded)
            {
                return;
            }

            ApplyLocalization();
            UpdateHardlinkStatus();
        });
    }

    private void LoadControlValues()
    {
        _isInitializing = true;
        try
        {
            var p = AppServiceLocator.Preferences;
            ThemeCombo.SelectedIndex = p.ThemeMode switch
            {
                "Light" => 1,
                "System" => 2,
                _ => 0
            };
            LanguageCombo.SelectedIndex = p.LanguageCode.ToLowerInvariant() switch
            {
                "tr-tr" => 1,
                "hi-in" => 2,
                "fr-fr" => 3,
                "de-de" => 4,
                "es-es" => 5,
                "ru-ru" => 6,
                _ => 0
            };
            FahrenheitToggle.IsOn = p.UseFahrenheit;
            AutoCheckUpdatesToggle.IsOn = p.AutoCheckUpdates;
            ShowTrayIconToggle.IsOn = p.ShowTrayIcon;
            MinimizeToTrayToggle.IsOn = p.MinimizeToTrayOnExit;
            MinimizeToTrayToggle.IsEnabled = p.ShowTrayIcon;
            TargetPathBox.Text = p.LightStudioTargetPath;
            HardlinkPathBox.Text = p.LightStudioHardlinkPath;
            HighCpuAlertToggle.IsOn = p.HighCpuTempAlertEnabled;
            HighCpuThresholdBox.Value = p.HighCpuTempThresholdC;
            HighGpuAlertToggle.IsOn = p.HighGpuTempAlertEnabled;
            HighGpuThresholdBox.Value = p.HighGpuTempThresholdC;
            HighBatteryTempAlertToggle.IsOn = p.HighBatteryTempAlertEnabled;
            HighBatteryTempThresholdBox.Value = p.HighBatteryTempThresholdC;
            LowBatteryAlertToggle.IsOn = p.LowBatteryAlertEnabled;
            LowBatteryThresholdBox.Value = p.LowBatteryThresholdPercent;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void ApplyLocalization()
    {
        var p = AppServiceLocator.Preferences;
        TitleText.Text = p.GetString("Settings_Title");
        AppearanceHeaderText.Text = p.GetString("Settings_Appearance");
        ThemeCombo.Header = p.GetString("Settings_ThemeMode");
        ThemeDarkItem.Content = p.GetString("Settings_ThemeDark");
        ThemeLightItem.Content = p.GetString("Settings_ThemeLight");
        ThemeSystemItem.Content = p.GetString("Settings_ThemeSystem");
        LanguageCombo.Header = p.GetString("Settings_Language");
        LangEnItem.Content = p.GetString("Settings_LangEn");
        LangTrItem.Content = p.GetString("Settings_LangTr");
        LangHiItem.Content = p.GetString("Settings_LangHi");
        LangFrItem.Content = p.GetString("Settings_LangFr");
        LangDeItem.Content = p.GetString("Settings_LangDe");
        LangEsItem.Content = p.GetString("Settings_LangEs");
        LangRuItem.Content = p.GetString("Settings_LangRu");
        FahrenheitToggle.Header = p.GetString("Settings_TempUnit");

        UpdatesHeaderText.Text = p.GetString("Settings_UpdatesSection");
        UpdatesDescText.Text = p.GetString("Settings_UpdatesDesc");
        AutoCheckUpdatesToggle.Header = p.GetString("Settings_AutoCheckUpdates");
        CheckUpdatesButton.Content = p.GetString("Settings_CheckUpdatesBtn");
        InstallUpdateButton.Content = p.GetString("Settings_InstallUpdateBtn");
        OpenReleasePageButton.Content = p.GetString("Settings_OpenReleaseBtn");
        if (!_isUpdatingApp)
        {
            RenderUpdateState(AppServiceLocator.Updater.LatestResult);
        }

        TrayHeaderText.Text = p.GetString("Settings_TraySection");
        ShowTrayIconToggle.Header = p.GetString("Settings_ShowTrayIcon");
        ShowTrayIconDescText.Text = p.GetString("Settings_ShowTrayIconDesc");
        MinimizeToTrayToggle.Header = p.GetString("Settings_MinimizeToTray");
        MinimizeToTrayDescText.Text = p.GetString("Settings_MinimizeToTrayDesc");
        StartOnStartupToggle.Header = p.GetString("Settings_StartOnStartup");
        StartOnStartupDescText.Text = p.GetString("Settings_StartOnStartupDesc");

        AlertsHeaderText.Text = p.GetString("Settings_AlertsSection");
        AlertsDescText.Text = p.GetString("Settings_AlertsDesc");
        HighCpuAlertToggle.Header = p.GetString("Settings_HighCpuAlert");
        HighCpuThresholdBox.Header = p.GetString("Settings_ThresholdC");
        HighGpuAlertToggle.Header = p.GetString("Settings_HighGpuAlert");
        HighGpuThresholdBox.Header = p.GetString("Settings_ThresholdC");
        HighBatteryTempAlertToggle.Header = p.GetString("Settings_HighBatteryTempAlert");
        HighBatteryTempThresholdBox.Header = p.GetString("Settings_ThresholdC");
        LowBatteryAlertToggle.Header = p.GetString("Settings_LowBatteryAlert");
        LowBatteryThresholdBox.Header = p.GetString("Settings_ThresholdPercent");

        QuietHoursHeaderText.Text = p.GetString("Settings_QuietHoursSection");
        QuietHoursDescText.Text = p.GetString("Settings_QuietHoursDesc");
        QuietHoursEnableToggle.Header = p.GetString("Settings_QuietHoursEnable");
        QuietHoursStartPicker.Header = p.GetString("Settings_QuietHoursStart");
        QuietHoursEndPicker.Header = p.GetString("Settings_QuietHoursEnd");
        QuietHoursForceFanToggle.Header = p.GetString("Settings_QuietHoursForceFan");
        QuietHoursDimLightingToggle.Header = p.GetString("Settings_QuietHoursDimLighting");
        QuietHoursBrightnessLabel.Text = p.GetString("Settings_QuietHoursBrightness");
        UpdateQuietHoursBrightnessLabel();
        if (AppServiceLocator.TelemetryHub.LatestFrame?.ServiceState is { } qState)
        {
            UpdateQuietHoursBadge(qState.QuietHours, qState.QuietHoursActive);
        }
        else
        {
            UpdateQuietHoursBadge(BuildQuietHoursFromUi(), false);
        }

        AutoCalHeaderText.Text = p.GetString("Settings_AutoCalSection");
        AutoCalDescText.Text = p.GetString("Settings_AutoCalDesc");
        AutoCalEnableToggle.Header = p.GetString("Settings_AutoCalEnable");
        AutoCalModeCombo.Header = p.GetString("Settings_AutoCalMode");
        AutoCalModeTopUpItem.Content = p.GetString("Settings_AutoCalModeTopUp");
        AutoCalModeGuidedItem.Content = p.GetString("Settings_AutoCalModeGuided");
        AutoCalFrequencyCombo.Header = p.GetString("Settings_AutoCalFrequency");
        AutoCalFreqWeeklyItem.Content = p.GetString("Settings_AutoCalFreqWeekly");
        AutoCalFreqBiWeeklyItem.Content = p.GetString("Settings_AutoCalFreqBiWeekly");
        AutoCalFreqMonthlyItem.Content = p.GetString("Settings_AutoCalFreqMonthly");
        AutoCalDayCombo.Header = p.GetString("Settings_AutoCalDay");
        AutoCalDaySunItem.Content = p.GetString("Day_Sunday");
        AutoCalDayMonItem.Content = p.GetString("Day_Monday");
        AutoCalDayTueItem.Content = p.GetString("Day_Tuesday");
        AutoCalDayWedItem.Content = p.GetString("Day_Wednesday");
        AutoCalDayThuItem.Content = p.GetString("Day_Thursday");
        AutoCalDayFriItem.Content = p.GetString("Day_Friday");
        AutoCalDaySatItem.Content = p.GetString("Day_Saturday");
        AutoCalTimePicker.Header = p.GetString("Settings_AutoCalTime");
        AutoCalTargetLabel.Text = p.GetString("Settings_AutoCalTarget");
        AutoCalRunNowButton.Content = p.GetString("Settings_AutoCalRunNowBtn");
        AutoCalSkipNextButton.Content = p.GetString("Settings_AutoCalSkipNextBtn");
        UpdateAutoCalControlsVisibility();
        UpdateAutoCalStatusDisplay(_latestChargeStatus);

        ServiceHeaderText.Text = p.GetString("Settings_ServiceSection");
        ServiceDescText.Text = p.GetString("Settings_ServiceDesc");
        InstallHintText.Text = p.GetString("Settings_InstallHint");
        CheckServiceButton.Content = p.GetString("Settings_CheckServiceBtn");

        HardlinkHeaderText.Text = p.GetString("Settings_HardlinkSection");
        HardlinkDescText.Text = p.GetString("Settings_HardlinkDesc");
        TargetPathBox.Header = p.GetString("Settings_TargetPath");
        HardlinkPathBox.Header = p.GetString("Settings_HardlinkPath");
        CreateHardlinkButton.Content = p.GetString("Settings_CreateHardlinkBtn");
        LaunchHardlinkButton.Content = p.GetString("Settings_LaunchHardlinkBtn");

        BackupHeaderText.Text = p.GetString("Settings_BackupSection");
        BackupDescText.Text = p.GetString("Settings_BackupDesc");
        ExportConfigButton.Content = p.GetString("Settings_ExportConfigBtn");
        ImportConfigButton.Content = p.GetString("Settings_ImportConfigBtn");

        DebugTermHeaderText.Text = p.GetString("Settings_DebugTermTitle");
        DebugTermDescText.Text = p.GetString("Settings_DebugTermDesc");
        DebugTermInputBox.PlaceholderText = p.GetString("Settings_DebugTermPlaceholder");
        DebugTermRunButton.Content = p.GetString("Settings_DebugTermRunBtn");
        DebugTermClearButton.Content = p.GetString("Settings_DebugTermClearBtn");
        DebugTermCopyButton.Content = p.GetString("Settings_DebugTermCopyBtn");
    }

    private async Task CheckServiceAsync()
    {
        var p = AppServiceLocator.Preferences;
        HardwareCapabilitiesDto? caps = await AppServiceLocator.PipeClient.GetCapabilitiesAsync();
        ServiceStateDto? state = await AppServiceLocator.PipeClient.GetStateAsync();
        bool connected = AppServiceLocator.PipeClient.IsConnected && caps is not null;

        ServiceBadgeText.Text = connected ? p.GetString("Service_Connected") : p.GetString("Service_Disconnected");
        ServiceBadge.Background = new SolidColorBrush(connected
            ? Color.FromArgb(64, 46, 204, 113)
            : Color.FromArgb(64, 231, 76, 60));

        string wmiErr = string.IsNullOrWhiteSpace(state?.LastWmiError)
            ? p.GetString("Common_None")
            : state!.LastWmiError!;

        ServiceHardwareText.Text = connected
            ? string.Format(
                p.GetString("Settings_PipeFormat"),
                IpcConstants.PipeName,
                caps!.SystemId,
                caps.ModelName,
                caps.NumFans,
                caps.ThermalPolicyVersion,
                wmiErr)
            : string.Format(p.GetString("Settings_PipeNotResponding"), IpcConstants.PipeName);

        if (state is not null)
        {
            ApplyQuietHoursToUi(state.QuietHours, state.QuietHoursActive);
        }

        ChargeControlStatusDto? chargeStatus = await AppServiceLocator.PipeClient.GetChargeStatusAsync();
        if (chargeStatus is not null)
        {
            ApplyAutoCalToUi(chargeStatus);
        }
    }

    private void ApplyQuietHoursToUi(QuietHoursConfigDto? cfg, bool isActive)
    {
        cfg ??= new QuietHoursConfigDto();
        _isInitializing = true;
        try
        {
            QuietHoursEnableToggle.IsOn = cfg.Enabled;
            QuietHoursStartPicker.SelectedTime = new TimeSpan(Math.Clamp(cfg.StartHour, 0, 23), Math.Clamp(cfg.StartMinute, 0, 59), 0);
            QuietHoursEndPicker.SelectedTime = new TimeSpan(Math.Clamp(cfg.EndHour, 0, 23), Math.Clamp(cfg.EndMinute, 0, 59), 0);
            QuietHoursForceFanToggle.IsOn = cfg.ForceQuietFanMode;
            QuietHoursDimLightingToggle.IsOn = cfg.DimKeyboardLighting;
            QuietHoursBrightnessSlider.Value = Math.Clamp(cfg.QuietKeyboardBrightness, 0, 50);
            UpdateQuietHoursControlsEnabled();
            UpdateQuietHoursBrightnessLabel();
            UpdateQuietHoursBadge(cfg, isActive);
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void UpdateQuietHoursControlsEnabled()
    {
        bool enabled = QuietHoursEnableToggle.IsOn;
        QuietHoursStartPicker.IsEnabled = enabled;
        QuietHoursEndPicker.IsEnabled = enabled;
        QuietHoursForceFanToggle.IsEnabled = enabled;
        QuietHoursDimLightingToggle.IsEnabled = enabled;
        QuietHoursBrightnessSlider.IsEnabled = enabled && QuietHoursDimLightingToggle.IsOn;
    }

    private void UpdateQuietHoursBrightnessLabel()
    {
        int pct = (int)Math.Round(QuietHoursBrightnessSlider.Value);
        QuietHoursBrightnessValueText.Text = pct <= 0
            ? AppServiceLocator.Preferences.GetString("Settings_QuietHoursBrightnessOff")
            : $"{pct}%";
    }

    private void UpdateQuietHoursBadge(QuietHoursConfigDto cfg, bool isActive)
    {
        var p = AppServiceLocator.Preferences;
        if (!cfg.Enabled)
        {
            QuietHoursStatusBadgeText.Text = p.GetString("Settings_QuietHoursOff");
            QuietHoursStatusBadge.Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 144));
        }
        else if (isActive)
        {
            QuietHoursStatusBadgeText.Text = p.GetString("Settings_QuietHoursActive");
            QuietHoursStatusBadge.Background = new SolidColorBrush(Color.FromArgb(64, 46, 204, 113));
        }
        else
        {
            QuietHoursStatusBadgeText.Text = p.GetString("Settings_QuietHoursScheduled");
            QuietHoursStatusBadge.Background = new SolidColorBrush(Color.FromArgb(64, 243, 156, 18));
        }
    }

    private QuietHoursConfigDto BuildQuietHoursFromUi()
    {
        TimeSpan start = QuietHoursStartPicker.SelectedTime ?? new TimeSpan(23, 0, 0);
        TimeSpan end = QuietHoursEndPicker.SelectedTime ?? new TimeSpan(7, 0, 0);
        return new QuietHoursConfigDto
        {
            Enabled = QuietHoursEnableToggle.IsOn,
            StartHour = start.Hours,
            StartMinute = start.Minutes,
            EndHour = end.Hours,
            EndMinute = end.Minutes,
            ForceQuietFanMode = QuietHoursForceFanToggle.IsOn,
            DimKeyboardLighting = QuietHoursDimLightingToggle.IsOn,
            QuietKeyboardBrightness = Math.Clamp((int)Math.Round(QuietHoursBrightnessSlider.Value), 0, 50)
        };
    }

    private async void QuietHoursSettingChanged_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        UpdateQuietHoursControlsEnabled();
        await SaveQuietHoursAsync();
    }

    private async void QuietHoursTimePicker_SelectedTimeChanged(TimePicker sender, TimePickerSelectedValueChangedEventArgs args)
    {
        if (_isInitializing)
        {
            return;
        }

        await SaveQuietHoursAsync();
    }

    private void QuietHoursBrightnessSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (QuietHoursBrightnessValueText is not null)
        {
            UpdateQuietHoursBrightnessLabel();
        }
    }

    private async void QuietHoursBrightnessSlider_Commit(object sender, PointerRoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        await SaveQuietHoursAsync();
    }

    private async Task SaveQuietHoursAsync()
    {
        QuietHoursConfigDto cfg = BuildQuietHoursFromUi();
        var (ok, err) = await AppServiceLocator.PipeClient.SetQuietHoursAsync(cfg);
        if (!ok)
        {
            StatusInfoBar.Message = err ?? AppServiceLocator.Preferences.GetString("Error_ServiceUnreachable");
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.IsOpen = true;
            return;
        }

        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    private void ApplyAutoCalToUi(ChargeControlStatusDto status)
    {
        _latestChargeStatus = status;
        _latestChargeConfig = status.Config;
        AutoCalibrationScheduleDto sched = status.Config.AutoCalibration ?? new AutoCalibrationScheduleDto();

        _isInitializing = true;
        try
        {
            AutoCalEnableToggle.IsOn = sched.Enabled;
            AutoCalModeCombo.SelectedIndex = sched.Mode == BatteryCalibrationMode.FullGuided ? 1 : 0;
            AutoCalFrequencyCombo.SelectedIndex = sched.Frequency switch
            {
                CalibrationScheduleFrequency.BiWeekly => 1,
                CalibrationScheduleFrequency.Monthly => 2,
                _ => 0
            };
            AutoCalDayCombo.SelectedIndex = (int)sched.DayOfWeek;
            AutoCalTimePicker.SelectedTime = new TimeSpan(Math.Clamp(sched.StartHour, 0, 23), Math.Clamp(sched.StartMinute, 0, 59), 0);
            int targetPct = Math.Clamp((int)sched.TargetDischargePercent, 5, 20);
            AutoCalTargetSlider.Value = targetPct;
            AutoCalTargetValueText.Text = $"{targetPct}%";
            UpdateAutoCalControlsVisibility();
            UpdateAutoCalStatusDisplay(status);
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void UpdateAutoCalControlsVisibility()
    {
        bool enabled = AutoCalEnableToggle.IsOn;
        bool isGuided = AutoCalModeCombo.SelectedIndex == 1;
        AutoCalModeCombo.IsEnabled = enabled;
        AutoCalFrequencyCombo.IsEnabled = enabled;
        AutoCalDayCombo.IsEnabled = enabled;
        AutoCalTimePicker.IsEnabled = enabled;
        AutoCalTargetPanel.Visibility = isGuided ? Visibility.Visible : Visibility.Collapsed;
        AutoCalTargetSlider.IsEnabled = enabled && isGuided;
        AutoCalSkipNextButton.IsEnabled = enabled;
    }

    private void UpdateAutoCalStatusDisplay(ChargeControlStatusDto? status)
    {
        var p = AppServiceLocator.Preferences;
        AutoCalibrationScheduleDto sched = status?.Config.AutoCalibration ?? BuildAutoCalFromUi(null);
        BatteryCalibrationPhase calPhase = status?.Calibration.Phase ?? BatteryCalibrationPhase.Idle;
        bool isRunning = calPhase is BatteryCalibrationPhase.ChargingToFull
            or BatteryCalibrationPhase.Stabilizing
            or BatteryCalibrationPhase.WaitingForUnplug
            or BatteryCalibrationPhase.Discharging
            or BatteryCalibrationPhase.WaitingForPlugIn
            or BatteryCalibrationPhase.RechargingToFull;

        if (isRunning)
        {
            AutoCalStatusBadgeText.Text = p.GetString("Settings_AutoCalBadgeRunning");
            AutoCalStatusBadge.Background = new SolidColorBrush(Color.FromArgb(64, 46, 204, 113));
        }
        else if (!sched.Enabled)
        {
            AutoCalStatusBadgeText.Text = p.GetString("Settings_AutoCalBadgeOff");
            AutoCalStatusBadge.Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 144));
        }
        else if (!string.IsNullOrWhiteSpace(status?.AutoCalibrationDeferReason))
        {
            AutoCalStatusBadgeText.Text = p.GetString("Settings_AutoCalBadgeDeferred");
            AutoCalStatusBadge.Background = new SolidColorBrush(Color.FromArgb(64, 243, 156, 18));
        }
        else
        {
            AutoCalStatusBadgeText.Text = p.GetString("Settings_AutoCalBadgeScheduled");
            AutoCalStatusBadge.Background = new SolidColorBrush(Color.FromArgb(64, 59, 130, 246));
        }

        string lastText = sched.LastCompletedUtc.HasValue
            ? sched.LastCompletedUtc.Value.ToLocalTime().ToString("g")
            : p.GetString("Settings_AutoCalNever");
        string nextText = status?.NextScheduledCalibrationUtc.HasValue == true
            ? status.NextScheduledCalibrationUtc.Value.ToLocalTime().ToString("g")
            : p.GetString("Settings_AutoCalNone");

        string summary = string.Format(p.GetString("Settings_AutoCalSummaryFormat"), lastText, nextText);
        if (!string.IsNullOrWhiteSpace(status?.AutoCalibrationDeferReason))
        {
            string reasonKey = status.AutoCalibrationDeferReason switch
            {
                "OnBattery" => "Settings_AutoCalDeferOnBattery",
                "ThermalGuard" => "Settings_AutoCalDeferThermal",
                "QuietHours" => "Settings_AutoCalDeferQuietHours",
                "BypassActive" => "Settings_AutoCalDeferBypass",
                _ => string.Empty
            };
            if (!string.IsNullOrEmpty(reasonKey))
            {
                summary = $"{summary} · {p.GetString(reasonKey)}";
            }
        }

        AutoCalSummaryText.Text = summary;
        AutoCalRunNowButton.IsEnabled = !isRunning;
    }

    private AutoCalibrationScheduleDto BuildAutoCalFromUi(AutoCalibrationScheduleDto? existing)
    {
        TimeSpan time = AutoCalTimePicker.SelectedTime ?? new TimeSpan(10, 0, 0);
        BatteryCalibrationMode mode = AutoCalModeCombo.SelectedIndex == 1
            ? BatteryCalibrationMode.FullGuided
            : BatteryCalibrationMode.TopUp100;
        CalibrationScheduleFrequency freq = AutoCalFrequencyCombo.SelectedIndex switch
        {
            1 => CalibrationScheduleFrequency.BiWeekly,
            2 => CalibrationScheduleFrequency.Monthly,
            _ => CalibrationScheduleFrequency.Weekly
        };
        DayOfWeek day = AutoCalDayCombo.SelectedIndex is >= 0 and <= 6
            ? (DayOfWeek)AutoCalDayCombo.SelectedIndex
            : DayOfWeek.Sunday;

        return new AutoCalibrationScheduleDto
        {
            Enabled = AutoCalEnableToggle.IsOn,
            Mode = mode,
            Frequency = freq,
            DayOfWeek = day,
            StartHour = time.Hours,
            StartMinute = time.Minutes,
            TargetDischargePercent = (byte)Math.Clamp((int)Math.Round(AutoCalTargetSlider.Value), 5, 20),
            EnabledAtUtc = existing?.EnabledAtUtc,
            LastCompletedUtc = existing?.LastCompletedUtc,
            SkipUntilUtc = existing?.SkipUntilUtc
        };
    }

    private async Task SaveAutoCalConfigAsync()
    {
        ChargeControlConfigDto? cfg = _latestChargeConfig
            ?? (await AppServiceLocator.PipeClient.GetChargeStatusAsync())?.Config;
        cfg ??= new ChargeControlConfigDto();

        cfg.AutoCalibration = BuildAutoCalFromUi(cfg.AutoCalibration);
        var (ok, err) = await AppServiceLocator.PipeClient.SetChargeConfigAsync(cfg);
        if (!ok)
        {
            StatusInfoBar.Message = err ?? AppServiceLocator.Preferences.GetString("Error_ServiceUnreachable");
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.IsOpen = true;
            return;
        }

        _latestChargeConfig = cfg;
        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    private async void AutoCalSettingChanged_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        UpdateAutoCalControlsVisibility();
        await SaveAutoCalConfigAsync();
    }

    private async void AutoCalCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        UpdateAutoCalControlsVisibility();
        await SaveAutoCalConfigAsync();
    }

    private async void AutoCalTimePicker_SelectedTimeChanged(TimePicker sender, TimePickerSelectedValueChangedEventArgs args)
    {
        if (_isInitializing)
        {
            return;
        }

        await SaveAutoCalConfigAsync();
    }

    private void AutoCalTargetSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (AutoCalTargetValueText is not null)
        {
            AutoCalTargetValueText.Text = $"{(int)Math.Round(e.NewValue)}%";
        }
    }

    private async void AutoCalTargetSlider_Commit(object sender, PointerRoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        await SaveAutoCalConfigAsync();
    }

    private async void AutoCalRunNowButton_Click(object sender, RoutedEventArgs e)
    {
        var p = AppServiceLocator.Preferences;
        AutoCalibrationScheduleDto sched = BuildAutoCalFromUi(null);
        var (ok, err) = await AppServiceLocator.PipeClient.SetBatteryCalibrationAsync(new BatteryCalibrationRequestDto
        {
            Start = true,
            Mode = sched.Mode,
            TargetDischargePercent = sched.TargetDischargePercent
        });

        StatusInfoBar.Message = ok
            ? p.GetString("Settings_AutoCalStartedMsg")
            : err ?? p.GetString("Error_ServiceUnreachable");
        StatusInfoBar.Severity = ok ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
        StatusInfoBar.IsOpen = true;
        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    private async void AutoCalSkipNextButton_Click(object sender, RoutedEventArgs e)
    {
        var p = AppServiceLocator.Preferences;
        var (ok, err) = await AppServiceLocator.PipeClient.SetBatteryCalibrationAsync(new BatteryCalibrationRequestDto
        {
            SkipNextScheduled = true
        });

        StatusInfoBar.Message = ok
            ? p.GetString("Settings_AutoCalSkippedMsg")
            : err ?? p.GetString("Error_ServiceUnreachable");
        StatusInfoBar.Severity = ok ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
        StatusInfoBar.IsOpen = true;
        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    private void UpdateHardlinkStatus()
    {
        var p = AppServiceLocator.Preferences;
        bool valid = AppServiceLocator.Hardlink.IsHardlinkValid(HardlinkPathBox.Text);
        HardlinkStatusText.Text = valid ? p.GetString("Settings_HardlinkReady") : p.GetString("Settings_HardlinkMissing");
        LaunchHardlinkButton.IsEnabled = valid;
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        if (ThemeCombo.SelectedItem is ComboBoxItem { Tag: string theme })
        {
            AppServiceLocator.Preferences.ThemeMode = theme;
            if (XamlRoot?.Content is FrameworkElement root)
            {
                AppServiceLocator.Preferences.ApplyTheme(root);
            }
        }
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        if (LanguageCombo.SelectedItem is ComboBoxItem { Tag: string culture })
        {
            AppServiceLocator.Preferences.SetLanguage(culture);
        }
    }

    private void FahrenheitToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        AppServiceLocator.Preferences.UseFahrenheit = FahrenheitToggle.IsOn;
    }

    private void AutoCheckUpdatesToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        AppServiceLocator.Preferences.AutoCheckUpdates = AutoCheckUpdatesToggle.IsOn;
    }

    private void RenderUpdateState(AppUpdateInfo? info)
    {
        var p = AppServiceLocator.Preferences;
        string currentVer = (info?.CurrentVersion ?? AppUpdateService.GetCurrentVersion()).ToString(4);

        if (info is null)
        {
            UpdateStatusBadgeText.Text = string.Format(p.GetString("Settings_UpdateBadgeCurrentFormat"), currentVer);
            UpdateStatusBadge.Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 144));
            UpdateStatusText.Text = string.Format(p.GetString("Settings_UpdateBadgeCurrentFormat"), currentVer);
            InstallUpdateButton.Visibility = Visibility.Collapsed;
            OpenReleasePageButton.Visibility = Visibility.Collapsed;
            UpdateReleaseNotesBorder.Visibility = Visibility.Collapsed;
            return;
        }

        if (!string.IsNullOrWhiteSpace(info.ErrorMessage))
        {
            UpdateStatusBadgeText.Text = string.Format(p.GetString("Settings_UpdateBadgeCurrentFormat"), currentVer);
            UpdateStatusBadge.Background = new SolidColorBrush(Color.FromArgb(64, 231, 76, 60));
            UpdateStatusText.Text = string.Format(p.GetString("Settings_UpdateCheckFailedFormat"), info.ErrorMessage);
            InstallUpdateButton.Visibility = Visibility.Collapsed;
            OpenReleasePageButton.Visibility = Visibility.Visible;
            UpdateReleaseNotesBorder.Visibility = Visibility.Collapsed;
            return;
        }

        if (info.NoReleasesPublished)
        {
            UpdateStatusBadgeText.Text = string.Format(p.GetString("Settings_UpdateBadgeCurrentFormat"), currentVer);
            UpdateStatusBadge.Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 144));
            UpdateStatusText.Text = string.Format(p.GetString("Settings_UpdateNoReleases"), currentVer);
            InstallUpdateButton.Visibility = Visibility.Collapsed;
            OpenReleasePageButton.Visibility = Visibility.Visible;
            UpdateReleaseNotesBorder.Visibility = Visibility.Collapsed;
            return;
        }

        if (info.IsUpdateAvailable && info.LatestVersion is not null)
        {
            string latestStr = info.LatestVersion.ToString(4);
            UpdateStatusBadgeText.Text = string.Format(p.GetString("Settings_UpdateBadgeAvailableFormat"), latestStr);
            UpdateStatusBadge.Background = new SolidColorBrush(Color.FromArgb(72, 233, 46, 99));
            UpdateStatusText.Text = string.Format(p.GetString("Settings_UpdateAvailableFormat"), latestStr, currentVer);
            InstallUpdateButton.Visibility = string.IsNullOrWhiteSpace(info.BundleDownloadUrl) ? Visibility.Collapsed : Visibility.Visible;
            OpenReleasePageButton.Visibility = Visibility.Visible;
            if (!string.IsNullOrWhiteSpace(info.ReleaseNotes))
            {
                UpdateReleaseNotesText.Text = info.ReleaseNotes.Trim();
                UpdateReleaseNotesBorder.Visibility = Visibility.Visible;
            }
            else
            {
                UpdateReleaseNotesBorder.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            UpdateStatusBadgeText.Text = p.GetString("Settings_UpdateBadgeUpToDate");
            UpdateStatusBadge.Background = new SolidColorBrush(Color.FromArgb(64, 46, 204, 113));
            UpdateStatusText.Text = string.Format(p.GetString("Settings_UpdateUpToDateFormat"), currentVer);
            InstallUpdateButton.Visibility = Visibility.Collapsed;
            OpenReleasePageButton.Visibility = Visibility.Visible;
            UpdateReleaseNotesBorder.Visibility = Visibility.Collapsed;
        }
    }

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingApp)
        {
            return;
        }

        var p = AppServiceLocator.Preferences;
        CheckUpdatesButton.IsEnabled = false;
        InstallUpdateButton.IsEnabled = false;
        UpdateStatusText.Text = p.GetString("Settings_UpdateChecking");

        try
        {
            AppUpdateInfo info = await AppServiceLocator.Updater.CheckForUpdatesAsync(silent: false);
            RenderUpdateState(info);
        }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
            InstallUpdateButton.IsEnabled = true;
        }
    }

    private async void InstallUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingApp)
        {
            return;
        }

        AppUpdateInfo? info = AppServiceLocator.Updater.LatestResult;
        if (info is null || !info.IsUpdateAvailable)
        {
            return;
        }

        var p = AppServiceLocator.Preferences;
        _isUpdatingApp = true;
        CheckUpdatesButton.IsEnabled = false;
        InstallUpdateButton.IsEnabled = false;
        UpdateDownloadProgressBar.Value = 0;
        UpdateDownloadProgressBar.Visibility = Visibility.Visible;

        var progress = new Progress<(double Percent, string Detail)>(rep =>
        {
            if (!_isLoaded)
            {
                return;
            }

            UpdateDownloadProgressBar.Value = rep.Percent;
            if (rep.Percent < 85.5)
            {
                UpdateStatusText.Text = string.Format(
                    p.GetString("Settings_UpdateDownloadingFormat"),
                    rep.Percent,
                    rep.Detail);
            }
            else if (rep.Percent < 100.0)
            {
                UpdateStatusText.Text = p.GetString("Settings_UpdateVerifying");
            }
        });

        try
        {
            var (launched, cancelled, error) = await AppServiceLocator.Updater.DownloadAndLaunchInstallerAsync(info, progress);
            if (launched)
            {
                string msg = p.GetString("Settings_UpdateUacLaunched");
                UpdateStatusText.Text = msg;
                StatusInfoBar.Message = msg;
                StatusInfoBar.Severity = InfoBarSeverity.Informational;
                StatusInfoBar.IsOpen = true;
            }
            else if (cancelled)
            {
                string msg = p.GetString("Settings_UpdateUacCancelled");
                StatusInfoBar.Message = msg;
                StatusInfoBar.Severity = InfoBarSeverity.Warning;
                StatusInfoBar.IsOpen = true;
                RenderUpdateState(info);
            }
            else
            {
                string msg = string.Format(p.GetString("Settings_UpdateInstallFailedFormat"), error ?? p.GetString("Common_Failed"));
                UpdateStatusText.Text = msg;
                StatusInfoBar.Message = msg;
                StatusInfoBar.Severity = InfoBarSeverity.Error;
                StatusInfoBar.IsOpen = true;
            }
        }
        finally
        {
            _isUpdatingApp = false;
            CheckUpdatesButton.IsEnabled = true;
            InstallUpdateButton.IsEnabled = true;
            UpdateDownloadProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void OpenReleasePageButton_Click(object sender, RoutedEventArgs e)
    {
        string targetUrl = AppServiceLocator.Updater.LatestResult?.ReleaseUrl ?? AppUpdateService.ReleasesPageUrl;
        if (Uri.TryCreate(targetUrl, UriKind.Absolute, out Uri? uri))
        {
            _ = await Launcher.LaunchUriAsync(uri);
        }
    }

    private void ShowTrayIconToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        bool show = ShowTrayIconToggle.IsOn;
        AppServiceLocator.Preferences.ShowTrayIcon = show;
        MinimizeToTrayToggle.IsEnabled = show;
    }

    private void MinimizeToTrayToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        AppServiceLocator.Preferences.MinimizeToTrayOnExit = MinimizeToTrayToggle.IsOn;
    }

    private void AlertSettingChanged_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        var p = AppServiceLocator.Preferences;
        p.HighCpuTempAlertEnabled = HighCpuAlertToggle.IsOn;
        p.HighGpuTempAlertEnabled = HighGpuAlertToggle.IsOn;
        p.HighBatteryTempAlertEnabled = HighBatteryTempAlertToggle.IsOn;
        p.LowBatteryAlertEnabled = LowBatteryAlertToggle.IsOn;
    }

    private void AlertThresholdChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_isInitializing || double.IsNaN(args.NewValue))
        {
            return;
        }

        var p = AppServiceLocator.Preferences;
        if (ReferenceEquals(sender, HighCpuThresholdBox))
        {
            p.HighCpuTempThresholdC = args.NewValue;
        }
        else if (ReferenceEquals(sender, HighGpuThresholdBox))
        {
            p.HighGpuTempThresholdC = args.NewValue;
        }
        else if (ReferenceEquals(sender, HighBatteryTempThresholdBox))
        {
            p.HighBatteryTempThresholdC = args.NewValue;
        }
        else if (ReferenceEquals(sender, LowBatteryThresholdBox))
        {
            p.LowBatteryThresholdPercent = (int)Math.Round(args.NewValue);
        }
    }

    private async Task RefreshStartupTaskStateAsync()
    {
        _isInitializing = true;
        try
        {
            StartupTask task = await StartupTask.GetAsync("VictusControlCenterStartup");
            StartOnStartupToggle.IsOn = task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
            StartOnStartupToggle.IsEnabled = task.State is not StartupTaskState.DisabledByPolicy and not StartupTaskState.EnabledByPolicy;
        }
        catch
        {
            StartOnStartupToggle.IsEnabled = false;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private async void StartOnStartupToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        var p = AppServiceLocator.Preferences;
        bool wantEnabled = StartOnStartupToggle.IsOn;

        try
        {
            StartupTask task = await StartupTask.GetAsync("VictusControlCenterStartup");
            if (wantEnabled)
            {
                StartupTaskState result = await task.RequestEnableAsync();
                _isInitializing = true;
                StartOnStartupToggle.IsOn = result is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
                _isInitializing = false;

                if (result == StartupTaskState.DisabledByUser)
                {
                    StatusInfoBar.Message = p.GetString("Settings_StartupDisabledByUser");
                    StatusInfoBar.Severity = InfoBarSeverity.Warning;
                    StatusInfoBar.IsOpen = true;
                }
                else if (result == StartupTaskState.DisabledByPolicy)
                {
                    StatusInfoBar.Message = p.GetString("Settings_StartupDisabledByPolicy");
                    StatusInfoBar.Severity = InfoBarSeverity.Warning;
                    StatusInfoBar.IsOpen = true;
                }
            }
            else
            {
                task.Disable();
            }
        }
        catch
        {
            _isInitializing = true;
            StartOnStartupToggle.IsOn = false;
            _isInitializing = false;
        }
    }

    private void PathBox_LostFocus(object sender, RoutedEventArgs e)
    {
        AppServiceLocator.Preferences.LightStudioTargetPath = TargetPathBox.Text;
        AppServiceLocator.Preferences.LightStudioHardlinkPath = HardlinkPathBox.Text;
        UpdateHardlinkStatus();
    }

    private async void CheckServiceButton_Click(object sender, RoutedEventArgs e)
    {
        await CheckServiceAsync();
    }

    private void CreateHardlinkButton_Click(object sender, RoutedEventArgs e)
    {
        AppServiceLocator.Preferences.LightStudioTargetPath = TargetPathBox.Text;
        AppServiceLocator.Preferences.LightStudioHardlinkPath = HardlinkPathBox.Text;

        var p = AppServiceLocator.Preferences;
        bool ok = AppServiceLocator.Hardlink.CreateHardlink(TargetPathBox.Text, HardlinkPathBox.Text, out string? error);
        StatusInfoBar.Message = ok ? p.GetString("Settings_HardlinkCreated") : (error ?? p.GetString("Settings_HardlinkFailed"));
        StatusInfoBar.Severity = ok ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        StatusInfoBar.IsOpen = true;
        UpdateHardlinkStatus();
    }

    private void LaunchHardlinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (!AppServiceLocator.Hardlink.Launch(HardlinkPathBox.Text, out string? error))
        {
            StatusInfoBar.Message = error ?? AppServiceLocator.Preferences.GetString("Settings_HardlinkLaunchFailed");
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.IsOpen = true;
        }
    }

    private async void ExportConfigButton_Click(object sender, RoutedEventArgs e)
    {
        if (App.CurrentMainWindow is null)
        {
            return;
        }

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = $"victus-control-center-config-{DateTime.Now:yyyyMMdd}"
        };
        picker.FileTypeChoices.Add("JSON Configuration", [".json"]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.CurrentMainWindow));

        StorageFile? file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return;
        }

        ServiceStateDto? state = AppServiceLocator.TelemetryHub.LatestFrame?.ServiceState
            ?? await AppServiceLocator.PipeClient.GetStateAsync();
        ChargeControlStatusDto? charge = AppServiceLocator.TelemetryHub.LatestFrame?.ChargeStatus
            ?? await AppServiceLocator.PipeClient.GetChargeStatusAsync();
        string json = AppServiceLocator.Preferences.ExportBackupJson(state, charge?.Config);
        await FileIO.WriteTextAsync(file, json);

        StatusInfoBar.Message = string.Format(AppServiceLocator.Preferences.GetString("Settings_ExportSuccess"), file.Name);
        StatusInfoBar.Severity = InfoBarSeverity.Success;
        StatusInfoBar.IsOpen = true;
    }

    private async void ImportConfigButton_Click(object sender, RoutedEventArgs e)
    {
        if (App.CurrentMainWindow is null)
        {
            return;
        }

        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary
        };
        picker.FileTypeFilter.Add(".json");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.CurrentMainWindow));

        StorageFile? file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        var p = AppServiceLocator.Preferences;
        string json = await FileIO.ReadTextAsync(file);
        if (!p.TryImportBackupJson(json, out ServiceStateDto? importedState, out ChargeControlConfigDto? importedCharge, out string? error))
        {
            StatusInfoBar.Message = $"{p.GetString("Settings_ImportFailed")} {error}".Trim();
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.IsOpen = true;
            return;
        }

        LoadControlValues();
        if (XamlRoot?.Content is FrameworkElement root)
        {
            p.ApplyTheme(root);
        }

        bool ipcAllOk = true;
        if (importedState is not null)
        {
            var (okPwr, _) = await AppServiceLocator.PipeClient.SetPowerModeAsync(new SetPowerModeRequest
            {
                PowerMode = importedState.PowerMode,
                DynamicPowerEnabled = importedState.DynamicPowerEnabled,
                BypassIrSensor = importedState.BypassIrSensor,
                AutoEcoOnBattery = importedState.AutoEcoOnBattery,
                AutoPerformanceOnGame = importedState.AutoPerformanceOnGame,
                Win11PowerModeSync = importedState.Win11PowerModeSync
            });
            ipcAllOk &= okPwr;

            var (okThm, _) = await AppServiceLocator.PipeClient.SetThermalControlAsync(new SetThermalControlRequest
            {
                ThermalMode = importedState.ThermalMode,
                ManualFanPercent = importedState.ManualFanPercent,
                IndependentFanControl = importedState.IndependentFanControl,
                ManualFan2Percent = importedState.ManualFan2Percent,
                DynamicFanCurveEnabled = importedState.DynamicFanCurveEnabled,
                ReferenceTemp = importedState.ReferenceTemp,
                BypassIrSensor = importedState.BypassIrSensor,
                CustomFanCurve = importedState.CustomFanCurve,
                ZeroRpmTempC = importedState.ZeroRpmTempC,
                FanHysteresisC = importedState.FanHysteresisC,
                EwmaRampUp = importedState.EwmaRampUp,
                EwmaRampDown = importedState.EwmaRampDown
            });
            ipcAllOk &= okThm;

            if (importedState.LightingEffect == LightingEffectMode.Static)
            {
                AppServiceLocator.LightingService.StopEffect();
            }

            var (okLit, _) = await AppServiceLocator.PipeClient.SetFourZoneLightingAsync(new SetFourZoneLightingRequest
            {
                Enabled = importedState.FourZoneEnabled,
                Brightness = importedState.FourZoneBrightness,
                ZoneColors = importedState.FourZoneColors,
                EffectMode = importedState.LightingEffect,
                EffectSpeed = importedState.LightingEffectSpeed,
                SeparateAcBatteryBrightness = importedState.SeparateAcBatteryBrightness,
                AcBrightness = importedState.AcBrightness,
                BatteryBrightness = importedState.BatteryBrightness,
                AutoOffOnLowBattery = importedState.AutoOffLightingOnLowBattery,
                LowBatteryThresholdPercent = importedState.LowBatteryLightingThresholdPercent
            });
            ipcAllOk &= okLit;

            var (okCpu, _) = await AppServiceLocator.PipeClient.SetCpuPowerTuningAsync(new SetCpuPowerTuningRequest
            {
                CpuBoostMode = importedState.CpuBoostMode,
                MaxCpuStateOnBatteryPercent = importedState.MaxCpuStateOnBatteryPercent,
                CustomPowerLimitsEnabled = importedState.CustomPowerLimitsEnabled,
                Pl1Watts = importedState.Pl1Watts,
                Pl2Watts = importedState.Pl2Watts,
                TccOffsetC = importedState.TccOffsetC
            });
            ipcAllOk &= okCpu;

            if (importedState.QuietHours is not null)
            {
                var (okQuiet, _) = await AppServiceLocator.PipeClient.SetQuietHoursAsync(importedState.QuietHours);
                ipcAllOk &= okQuiet;
                ApplyQuietHoursToUi(importedState.QuietHours, importedState.QuietHoursActive);
            }

            if (GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake() &&
                (importedState.GpuCoreOffsetMhz != 0 || importedState.GpuMemOffsetMhz != 0 || importedState.GpuPowerLimitWatts.HasValue))
            {
                var (okGpu, _, _) = await AppServiceLocator.PipeClient.SetGpuTuningAsync(new SetGpuTuningRequest
                {
                    CoreOffsetMhz = importedState.GpuCoreOffsetMhz,
                    MemOffsetMhz = importedState.GpuMemOffsetMhz,
                    PowerLimitWatts = importedState.GpuPowerLimitWatts
                });
                ipcAllOk &= okGpu;
            }
        }

        if (importedCharge is not null)
        {
            var (okChg, _) = await AppServiceLocator.PipeClient.SetChargeConfigAsync(importedCharge);
            ipcAllOk &= okChg;
            ChargeControlStatusDto? updatedChg = await AppServiceLocator.PipeClient.GetChargeStatusAsync();
            if (updatedChg is not null)
            {
                ApplyAutoCalToUi(updatedChg);
            }
        }

        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();

        StatusInfoBar.Message = ipcAllOk
            ? p.GetString("Settings_ImportSuccess")
            : p.GetString("Error_ServiceUnreachable");
        StatusInfoBar.Severity = ipcAllOk ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        StatusInfoBar.IsOpen = true;
    }

    private async void QuickDebugCommand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string cmd })
        {
            await ExecuteDebugCommandAsync(cmd);
        }
    }

    private async void DebugTermRunButton_Click(object sender, RoutedEventArgs e)
    {
        string cmd = DebugTermInputBox.Text;
        DebugTermInputBox.Text = string.Empty;
        await ExecuteDebugCommandAsync(cmd);
    }

    private async void DebugTermInputBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            string cmd = DebugTermInputBox.Text;
            DebugTermInputBox.Text = string.Empty;
            await ExecuteDebugCommandAsync(cmd);
            return;
        }

        if (_termHistory.Count == 0)
        {
            return;
        }

        if (e.Key == VirtualKey.Up)
        {
            e.Handled = true;
            _termHistoryIndex = _termHistoryIndex <= 0 ? 0 : _termHistoryIndex - 1;
            DebugTermInputBox.Text = _termHistory[_termHistoryIndex];
            DebugTermInputBox.SelectionStart = DebugTermInputBox.Text.Length;
        }
        else if (e.Key == VirtualKey.Down)
        {
            e.Handled = true;
            if (_termHistoryIndex < _termHistory.Count - 1)
            {
                _termHistoryIndex++;
                DebugTermInputBox.Text = _termHistory[_termHistoryIndex];
                DebugTermInputBox.SelectionStart = DebugTermInputBox.Text.Length;
            }
            else
            {
                _termHistoryIndex = _termHistory.Count;
                DebugTermInputBox.Text = string.Empty;
            }
        }
    }

    private void DebugTermClearButton_Click(object sender, RoutedEventArgs e)
    {
        _termBuffer.Clear();
        AppendTerminalLine(AppServiceLocator.Preferences.GetString("Settings_DebugTermReady"));
    }

    private void DebugTermCopyButton_Click(object sender, RoutedEventArgs e)
    {
        var pkg = new DataPackage();
        pkg.SetText(_termBuffer.ToString());
        Clipboard.SetContent(pkg);
        StatusInfoBar.Message = AppServiceLocator.Preferences.GetString("Settings_DebugTermCopied");
        StatusInfoBar.Severity = InfoBarSeverity.Informational;
        StatusInfoBar.IsOpen = true;
    }

    private async Task ExecuteDebugCommandAsync(string rawCommand)
    {
        string trimmed = (rawCommand ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed) || _isExecutingTerminal)
        {
            return;
        }

        if (_termHistory.Count == 0 || !string.Equals(_termHistory[^1], trimmed, StringComparison.Ordinal))
        {
            _termHistory.Add(trimmed);
        }
        _termHistoryIndex = _termHistory.Count;

        if (trimmed.Equals("clear", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("cls", StringComparison.OrdinalIgnoreCase))
        {
            _termBuffer.Clear();
            AppendTerminalLine(AppServiceLocator.Preferences.GetString("Settings_DebugTermReady"));
            return;
        }

        _isExecutingTerminal = true;
        DebugTermRunButton.IsEnabled = false;
        AppendTerminalLine($"$ {trimmed}");

        try
        {
            string[] tokens = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string first = tokens[0];
            bool explicitSvc = first.Equals("svc", StringComparison.OrdinalIgnoreCase);
            bool explicitPs = first.Equals("ps", StringComparison.OrdinalIgnoreCase);

            if (explicitSvc || (!explicitPs && ServiceDebugCommands.Contains(first)))
            {
                string svcCommand = explicitSvc ? (tokens.Length > 1 ? tokens[1] : "help") : trimmed;
                DebugCommandResponse resp = await AppServiceLocator.PipeClient.RunDebugCommandAsync(svcCommand);
                if (!string.IsNullOrWhiteSpace(resp.Output))
                {
                    AppendTerminalLine(resp.Output);
                }

                if (!resp.Success && !string.IsNullOrWhiteSpace(resp.Error))
                {
                    AppendTerminalLine($"[ERR] {resp.Error}");
                }
            }
            else
            {
                string psCommand = explicitPs ? (tokens.Length > 1 ? tokens[1] : string.Empty) : trimmed;
                if (string.IsNullOrWhiteSpace(psCommand))
                {
                    AppendTerminalLine("[ERR] Empty PowerShell command.");
                }
                else
                {
                    string psOutput = await RunLocalPowerShellAsync(psCommand);
                    if (!string.IsNullOrWhiteSpace(psOutput))
                    {
                        AppendTerminalLine(psOutput);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppendTerminalLine($"[ERR] {ex.Message}");
        }
        finally
        {
            _isExecutingTerminal = false;
            DebugTermRunButton.IsEnabled = true;
        }
    }

    private static async Task<string> RunLocalPowerShellAsync(string command)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return "[ERR] Failed to start powershell.exe.";
        }

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore kill errors on timed-out child process.
            }
            return "[ERR] Command timed out after 15 seconds.";
        }

        string stdout = (await stdoutTask).TrimEnd();
        string stderr = (await stderrTask).TrimEnd();
        if (!string.IsNullOrEmpty(stderr))
        {
            return string.IsNullOrEmpty(stdout) ? $"[STDERR]\n{stderr}" : $"{stdout}\n[STDERR]\n{stderr}";
        }

        return string.IsNullOrEmpty(stdout) ? $"(exit {proc.ExitCode})" : stdout;
    }

    private void AppendTerminalLine(string text)
    {
        if (_termBuffer.Length > 0)
        {
            _termBuffer.AppendLine();
        }
        _termBuffer.Append(text);

        if (_termBuffer.Length > 32768)
        {
            string trimmedTail = _termBuffer.ToString(_termBuffer.Length - 24576, 24576);
            _termBuffer.Clear();
            _termBuffer.Append(trimmedTail);
        }

        DebugTermOutputText.Text = _termBuffer.ToString();
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            DebugTermScrollViewer.ChangeView(null, DebugTermScrollViewer.ScrollableHeight, null);
        });
    }
}
