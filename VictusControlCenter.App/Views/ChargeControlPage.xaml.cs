using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using VictusControlCenter.App.Services;
using VictusControlCenter.Contracts;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace VictusControlCenter.App.Views;

/// <summary>
/// Battery charge threshold limiting, smart bypass, thermal guard, and battery health telemetry page.
/// </summary>
public sealed partial class ChargeControlPage : Page
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    private readonly List<string> _commandHistory = [];
    private int _historyIndex = -1;
    private bool _suppressSliderCascade;
    private bool _configLoadedFromService;
    private bool _isPageActive;
    private ChargeControlStatusDto? _lastStatus;
    private List<BatteryHealthHistoryEntryDto> _batteryHistory = [];
    private bool _terminalInitialized;
    private BatteryCalibrationPhase _lastRenderedCalPhase = BatteryCalibrationPhase.Idle;

    public ChargeControlPage()
    {
        InitializeComponent();
        Loaded += ChargeControlPage_Loaded;
        Unloaded += ChargeControlPage_Unloaded;
    }

    private async void ChargeControlPage_Loaded(object sender, RoutedEventArgs e)
    {
        _isPageActive = true;
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        AppServiceLocator.TelemetryHub.TelemetryUpdated -= OnTelemetryUpdated;
        AppServiceLocator.TelemetryHub.TelemetryUpdated += OnTelemetryUpdated;
        ApplyLocalization();

        if (!_terminalInitialized)
        {
            _terminalInitialized = true;
            AppendTerminalLine(Loc("Charge_TermReady", "Debug terminal ready. Type 'help' or 'check' and press Enter."));
        }

        if (AppServiceLocator.TelemetryHub.LatestFrame?.ChargeStatus is { } cachedStatus)
        {
            _lastStatus = cachedStatus;
            ApplyStatus(cachedStatus);
            if (!_configLoadedFromService)
            {
                SyncControlsFromConfig(cachedStatus.Config);
                _configLoadedFromService = true;
            }
        }
        else
        {
            UpdateLocalBatteryFallback();
            await RefreshStatusAsync(syncConfigControls: !_configLoadedFromService);
        }

        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
        await RefreshServicePanelAsync();
        _ = LoadBatteryHistoryAsync();
    }

    private void ChargeControlPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isPageActive = false;
        AppServiceLocator.TelemetryHub.TelemetryUpdated -= OnTelemetryUpdated;
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
    }

    private void OnTelemetryUpdated(TelemetryFrame frame)
    {
        if (!_isPageActive || frame.ChargeStatus is null)
        {
            return;
        }

        ChargeControlStatusDto status = frame.ChargeStatus;
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isPageActive)
            {
                return;
            }

            _lastStatus = status;
            if (StatusInfoBar.Severity == InfoBarSeverity.Warning && StatusInfoBar.IsOpen)
            {
                StatusInfoBar.IsOpen = false;
            }

            ApplyStatus(status);
            if (!_configLoadedFromService)
            {
                SyncControlsFromConfig(status.Config);
                _configLoadedFromService = true;
            }
        });
    }

    private void OnPreferencesChanged()
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            ApplyLocalization();
            if (_lastStatus is not null)
            {
                ApplyStatus(_lastStatus);
            }
            else
            {
                UpdateLocalBatteryFallback();
            }
        });
    }

    private static string Loc(string key, string fallback) => MainWindow.Loc(key, fallback);

    private void ApplyLocalization()
    {
        TitleText.Text = Loc("Charge_Title", "Charge Control");
        SubtitleText.Text = Loc("Charge_Subtitle", "Manage battery charge thresholds, temporary bypass, thermal guard, and HP firmware telemetry.");
        RefreshButton.Content = Loc("Lighting_RefreshBtn", "Refresh");

        SmartBypassHeaderText.Text = Loc("Charge_SmartBypassTitle", "SMART CHARGE & BYPASS");
        SmartBypassDescText.Text = Loc("Charge_SmartBypassDesc", "Temporarily charge to 100% or for 1 hour without changing saved limits.");
        BypassFullButton.Content = Loc("Charge_BypassFullBtn", "Until 100% Full");
        BypassHourButton.Content = Loc("Charge_Bypass1HourBtn", "Charge 1 Hour");
        BypassOffButton.Content = Loc("Charge_BypassOffBtn", "Disable Bypass");

        TempLabelText.Text = Loc("Charge_TempLabel", "TEMPERATURE");
        HealthLabelText.Text = Loc("Charge_HealthLabel", "BATTERY HEALTH");
        CyclesLabelText.Text = Loc("Charge_CyclesLabel", "CYCLE COUNT");
        PowerFlowLabelText.Text = Loc("Charge_PowerFlowLabel", "POWER FLOW");
        VoltageLabelText.Text = Loc("Charge_VoltageLabel", "VOLTAGE");
        EnergyLabelText.Text = Loc("Charge_EnergyLabel", "REMAINING ENERGY");
        CapacityCompareLabelText.Text = Loc("Charge_CapacityCompareLabel", "FULL / DESIGN CAPACITY");
        FirmwareModeLabelText.Text = Loc("Charge_FirmwareModeLabel", "BIOS / LIMITER MODE");

        BatteryHistoryHeaderText.Text = Loc("Charge_HistoryTitle", "BATTERY HEALTH & WEAR TREND");
        BatteryHistoryDescText.Text = Loc("Charge_HistoryDesc", "Daily logged full-charge capacity vs. design capacity over time.");

        AboTitleText.Text = Loc("Charge_AboTitle", "HP Adaptive Battery Optimizer");
        AboDescText.Text = Loc("Charge_AboDesc", "HP BIOS built-in battery lifespan optimization and cell protection status.");
        AboEnableButton.Content = Loc("Charge_AboEnableBtn", "Enable");
        AboDisableButton.Content = Loc("Charge_AboDisableBtn", "Disable");

        CalibrationHeaderText.Text = Loc("Charge_CalTitle", "BATTERY CALIBRATION");
        CalibrationDescText.Text = Loc("Charge_CalDesc", "Recalibrate the battery fuel gauge by charging to 100%, discharging on battery to a target %, and recharging to 100%. Normal charge limits are temporarily bypassed and automatically restored.");
        CalibrationTargetLabelText.Text = Loc("Charge_CalTargetLabel", "Target Discharge Threshold (%)");
        StartCalibrationButton.Content = Loc("Charge_CalStartBtn", "Start Calibration");
        CancelCalibrationButton.Content = Loc("Charge_CalCancelBtn", "Cancel");
        if (_lastStatus is null)
        {
            CalibrationPhaseBadgeText.Text = Loc("Charge_CalPhase_Idle", "Idle");
            CalibrationStatusText.Text = Loc("Charge_CalMsg_Idle", "Ready to calibrate. Keep AC plugged in to begin.");
        }

        LimitsHeaderText.Text = Loc("Charge_LimitsTitle", "Charge Thresholds (Dynamic Limiting)");
        LimitsDescText.Text = Loc("Charge_LimitsDesc", "Set the upper stop level where charging stops and lower start level where charging resumes.");
        Preset60Button.Content = Loc("Charge_Preset60", "60% Max Lifespan");
        Preset80Button.Content = Loc("Charge_Preset80", "80% Balanced");
        Preset90Button.Content = Loc("Charge_Preset90", "90% Travel");
        StopSliderLabelText.Text = Loc("Charge_StopLabel", "Stop Threshold (Upper)");
        StartSliderLabelText.Text = Loc("Charge_StartLabel", "Start Threshold (Lower)");
        ApplyThresholdsButton.Content = Loc("Charge_ApplyLimitsBtn", "Apply Thresholds");

        AdvHeaderText.Text = Loc("Charge_AdvTitle", "Advanced HP BIOS / Firmware Settings");
        AdvDescText.Text = Loc("Charge_AdvDesc", "Configure SBCC/GBCC runtime mode, sleep/shutdown behavior, polling interval, and thermal protection.");
        RunModeTitleText.Text = Loc("Charge_RunModeLabel", "Active Limiting Mode (Run Mode)");
        RunModeDescText.Text = Loc("Charge_RunModeDesc", "Inhibit (SBIS): stops charge immediately | Hold (SBTC): preserves charge lock");
        OffModeTitleText.Text = Loc("Charge_OffModeLabel", "Shutdown & Sleep Mode (Off Mode)");
        OffModeDescText.Text = Loc("Charge_OffModeDesc", "Firmware mode applied before shutdown, sleep, or hibernate.");
        OffMinTitleText.Text = Loc("Charge_OffMinLabel", "Shutdown Auto-Charge Floor (Off Min %)");
        OffMinDescText.Text = Loc("Charge_OffMinDesc", "Allows normal charging at shutdown if battery is at or below this percentage.");
        StopModeTitleText.Text = Loc("Charge_StopModeLabel", "Service Stop Mode");
        PollIntervalTitleText.Text = Loc("Charge_PollIntervalLabel", "Polling Interval (Seconds)");
        ThermalGuardTitleText.Text = Loc("Charge_ThermalGuardLabel", "Thermal Guard (Pause Charge Above Threshold)");
        ManualFwLabelText.Text = Loc("Charge_ManualFwLabel", "Direct Write:");
        RunModeInhibitItem.Content = Loc("Charge_FwMode_InhibitRun", "Inhibit (0x0500 - SBIS)");
        RunModeHoldItem.Content = Loc("Charge_FwMode_HoldRun", "Hold (0x0300 - SBTC)");
        OffModeHoldItem.Content = Loc("Charge_FwMode_Hold", "Hold (SBTC)");
        OffModeAutoItem.Content = Loc("Charge_FwMode_Auto", "Auto (Normal Charge)");
        OffModeInhibitItem.Content = Loc("Charge_FwMode_Inhibit", "Inhibit (SBIS)");
        OffModeKeepItem.Content = Loc("Charge_FwMode_Keep", "Keep (Leave Unchanged)");
        StopModeAutoItem.Content = Loc("Charge_FwMode_Auto", "Auto (Normal Charge)");
        StopModeHoldItem.Content = Loc("Charge_FwMode_Hold", "Hold (SBTC)");
        StopModeInhibitItem.Content = Loc("Charge_FwMode_Inhibit", "Inhibit (SBIS)");
        StopModeKeepItem.Content = Loc("Charge_FwMode_Keep", "Keep (Leave Unchanged)");
        ManualAutoButton.Content = Loc("Charge_FwBtn_Auto", "Auto (0x0000)");
        ManualInhibitButton.Content = Loc("Charge_FwBtn_Inhibit", "Inhibit (0x0500)");
        ManualHoldButton.Content = Loc("Charge_FwBtn_Hold", "Hold (0x0300)");
        SaveAdvancedButton.Content = Loc("Charge_SaveAdvBtn", "Save Advanced Settings");

        ServiceMgmtHeaderText.Text = Loc("Charge_SvcTitle", "Background Windows Service & Integration");
        ServiceMgmtDescText.Text = Loc("Charge_SvcDesc", "HP BIOS WMI (0x2B / 0x07) runs inside VictusControlCenterService (LocalSystem). Manage service state and legacy conflict status here.");
        ServiceCheckBtn.Content = Loc("Charge_SvcCheckBtn", "Check Status");
        SvcMainLabelText.Text = Loc("Charge_SvcMainLabel", "VICTUS SERVICE");
        SvcPipeLabelText.Text = Loc("Charge_SvcPipeLabel", "IPC PIPE");
        SvcLegacyLabelText.Text = Loc("Charge_SvcLegacyLabel", "LEGACY CHARGE SERVICE");
        SvcStartBtn.Content = Loc("Charge_SvcStartBtn", "Start (UAC)");
        SvcStopBtn.Content = Loc("Charge_SvcStopBtn", "Stop (UAC)");
        SvcRestartBtn.Content = Loc("Charge_SvcRestartBtn", "Restart (UAC)");
        SvcReinstallBtn.Content = Loc("Charge_SvcUpdateBtn", "Update / Reinstall Service (UAC)");
        SvcDisableLegacyBtn.Content = Loc("Charge_SvcDisableLegacyBtn", "Disable hp-charge-limit-rs (UAC)");

        TerminalHeaderText.Text = Loc("Charge_TermTitle", "Debug & WMI Diagnostics Terminal");
        TerminalDescText.Text = Loc("Charge_TermDesc", "Inspect live BIOS GBCC (0x2B), GBTI (0x07), HP_BIOSSetting (ABO), service state, and test commands.");
        TermCopyBtn.Content = Loc("Charge_TermCopyBtn", "Copy Log");
        TermClearBtn.Content = Loc("Charge_TermClearBtn", "Clear");
        TermCheckBtn.Content = Loc("Charge_TermCheckBtn", "Run Full Check");
        TermGbccBtn.Content = "GBCC (0x2B)";
        TermGbtiBtn.Content = "GBTI (0x07)";
        TermAboBtn.Content = "ABO (BIOS)";
        TermServiceBtn.Content = Loc("Charge_TermSvcBtn", "Service Check");
        TermRunBtn.Content = Loc("Charge_TermRunBtn", "Run");
        TerminalInputBox.PlaceholderText = Loc("Charge_TermPlaceholder", "check | status | gbcc | gbti | abo | service | set auto|inhibit|hold | clear | help");

        UpdateThermalSliderText(ThermalThresholdSlider.Value);
        PollIntervalValueText.Text = string.Format(Loc("Common_SecondsShortFormat", "{0}s"), (int)Math.Round(PollIntervalSlider.Value));
        RenderBatteryHistoryChart();
    }

    private async Task RefreshStatusAsync(bool syncConfigControls)
    {
        ChargeControlStatusDto? status = await AppServiceLocator.PipeClient.GetChargeStatusAsync();
        if (status is null)
        {
            UpdateLocalBatteryFallback();
            ShowFeedback(
                Loc("Charge_ServiceUpgradeNeeded", "Charge Control service IPC is unavailable. Please install/update VictusControlCenterService as Administrator."),
                InfoBarSeverity.Warning);
            return;
        }

        _lastStatus = status;
        if (StatusInfoBar.Severity == InfoBarSeverity.Warning && StatusInfoBar.IsOpen)
        {
            StatusInfoBar.IsOpen = false;
        }

        ApplyStatus(status);
        if (syncConfigControls)
        {
            SyncControlsFromConfig(status.Config);
            _configLoadedFromService = true;
        }
        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    private void UpdateLocalBatteryFallback()
    {
        if (!GetSystemPowerStatus(out SYSTEM_POWER_STATUS sps))
        {
            return;
        }

        byte cap = sps.BatteryLifePercent <= 100 ? sps.BatteryLifePercent : (byte)0;
        bool onAc = sps.ACLineStatus == 1;
        bool isCharging = (sps.BatteryFlag & 8) != 0;

        PercentValueText.Text = $"{cap}%";
        ChargeProgressBar.Value = cap;
        StatusBadgeText.Text = FormatInstantStatus(onAc, isCharging, cap, bypassActive: false, ChargeLimiterState.Charging);
        AcDetailText.Text = FormatAcDetail(onAc, isCharging, cap);
        BypassStatusText.Text = $"{Loc("Charge_BypassStatusLabel", "Bypass Status")}: {Loc("Charge_BypassOff", "Disabled")}";
    }

    private void ApplyStatus(ChargeControlStatusDto s)
    {
        PercentValueText.Text = $"{s.CapacityPercent}%";
        ChargeProgressBar.Value = s.CapacityPercent;
        StatusBadgeText.Text = FormatInstantStatus(s.OnAc, s.IsCharging, s.CapacityPercent, s.BypassActive, s.LimiterState);
        AcDetailText.Text = FormatAcDetail(s.OnAc, s.IsCharging, s.CapacityPercent);
        BypassStatusText.Text = $"{Loc("Charge_BypassStatusLabel", "Bypass Status")}: {FormatBypassDesc(s.BypassActive, s.BypassMode, s.BypassRemainingMinutes)}";
        if (s.IsCharging && s.EstimatedMinutesToLimit is > 0)
        {
            BatteryEtaText.Text = string.Format(
                Loc("Charge_EtaToLimitFormat", "ETA to limit: ~{0}"),
                FormatEtaMinutes(s.EstimatedMinutesToLimit.Value));
            BatteryEtaText.Visibility = Visibility.Visible;
        }
        else if (!s.OnAc && s.EstimatedMinutesRemaining is > 0)
        {
            BatteryEtaText.Text = string.Format(
                Loc("Charge_EtaRemainingFormat", "Battery remaining: ~{0}"),
                FormatEtaMinutes(s.EstimatedMinutesRemaining.Value));
            BatteryEtaText.Visibility = Visibility.Visible;
        }
        else
        {
            BatteryEtaText.Visibility = Visibility.Collapsed;
        }

        BatteryPackText.Text = string.IsNullOrWhiteSpace(s.BatteryPackName) ? "HP Battery" : s.BatteryPackName;

        bool useF = AppServiceLocator.Preferences.UseFahrenheit;
        TempValueText.Text = s.TemperatureC.HasValue
            ? useF
                ? $"{(s.TemperatureC.Value * 9.0 / 5.0) + 32.0:F1} °F"
                : $"{s.TemperatureC.Value:F1} °C"
            : "--";

        HealthValueText.Text = s.HealthPercent.HasValue
            ? $"{s.HealthPercent.Value:F1}%"
            : "--";

        CyclesValueText.Text = s.CycleCount switch
        {
            null => "--",
            0 => Loc("Charge_CyclesZero", "0 (BMS N/A)"),
            _ => string.Format(CultureInfo.InvariantCulture, "{0}", s.CycleCount.Value)
        };

        double watts = s.RateMw.HasValue ? s.RateMw.Value / 1000.0 : 0.0;
        PowerFlowValueText.Text = FormatPowerWatts(watts, s.OnAc, s.IsCharging, s.IsDischarging);

        VoltageValueText.Text = s.VoltageMv.HasValue
            ? $"{s.VoltageMv.Value / 1000.0:F2} V"
            : "--";

        EnergyValueText.Text = s.RemainingCapacityMwh.HasValue
            ? $"{s.RemainingCapacityMwh.Value / 1000.0:F1} Wh"
            : "--";

        CapacityCompareValueText.Text = (s.FullChargeCapacityMwh.HasValue && s.DesignCapacityMwh.HasValue)
            ? $"{s.FullChargeCapacityMwh.Value:N0} / {s.DesignCapacityMwh.Value:N0} mWh"
            : "--";

        FirmwareModeValueText.Text = $"{FormatReportedModeName(s.ReportedModeName)} ({FormatLimiterState(s.LimiterState)})";
        AboValueText.Text = FormatAboStatus(s.AboEnabled, s.AboActivated);
        AboEnableButton.IsEnabled = s.AboEnabled != true;
        AboDisableButton.IsEnabled = s.AboEnabled != false;
        ApplyCalibrationStatus(s.Calibration ?? new BatteryCalibrationStatusDto(), s);
    }

    private void ApplyCalibrationStatus(BatteryCalibrationStatusDto cal, ChargeControlStatusDto s)
    {
        bool justCompleted = _lastRenderedCalPhase != BatteryCalibrationPhase.Completed &&
                             cal.Phase == BatteryCalibrationPhase.Completed;
        _lastRenderedCalPhase = cal.Phase;
        if (justCompleted)
        {
            _ = LoadBatteryHistoryAsync();
        }

        bool isActive = cal.Phase is BatteryCalibrationPhase.ChargingToFull
            or BatteryCalibrationPhase.Stabilizing
            or BatteryCalibrationPhase.WaitingForUnplug
            or BatteryCalibrationPhase.Discharging
            or BatteryCalibrationPhase.WaitingForPlugIn
            or BatteryCalibrationPhase.RechargingToFull;

        CalibrationPhaseBadgeText.Text = cal.Phase switch
        {
            BatteryCalibrationPhase.ChargingToFull => Loc("Charge_CalPhase_Charging", "Charging to 100%"),
            BatteryCalibrationPhase.Stabilizing => Loc("Charge_CalPhase_Stabilizing", "Stabilizing (100%)"),
            BatteryCalibrationPhase.WaitingForUnplug => Loc("Charge_CalPhase_Unplug", "Unplug AC"),
            BatteryCalibrationPhase.Discharging => Loc("Charge_CalPhase_Discharging", "Discharging"),
            BatteryCalibrationPhase.WaitingForPlugIn => Loc("Charge_CalPhase_PlugIn", "Plug In AC"),
            BatteryCalibrationPhase.RechargingToFull => Loc("Charge_CalPhase_Recharging", "Recharging to 100%"),
            BatteryCalibrationPhase.Completed => Loc("Charge_CalPhase_Completed", "Completed"),
            BatteryCalibrationPhase.Cancelled => Loc("Charge_CalPhase_Cancelled", "Cancelled"),
            _ => Loc("Charge_CalPhase_Idle", "Idle")
        };

        CalibrationStatusText.Text = cal.Phase switch
        {
            BatteryCalibrationPhase.ChargingToFull => s.OnAc
                ? string.Format(Loc("Charge_CalMsg_ChargingAc", "Charging to 100% ({0}%). Charge limit temporarily bypassed."), s.CapacityPercent)
                : string.Format(Loc("Charge_CalMsg_ChargingNoAc", "Plug in the AC adapter to charge to 100% ({0}%)."), s.CapacityPercent),
            BatteryCalibrationPhase.Stabilizing => string.Format(
                Loc("Charge_CalMsg_Stabilizing", "Battery reached {0}%. Holding at 100% briefly so the fuel gauge refreshes capacity."),
                s.CapacityPercent),
            BatteryCalibrationPhase.WaitingForUnplug => string.Format(
                Loc("Charge_CalMsg_Unplug", "Battery reached {0}%. Unplug the AC adapter to discharge to {1}%."),
                s.CapacityPercent,
                cal.TargetDischargePercent),
            BatteryCalibrationPhase.Discharging => s.OnAc
                ? string.Format(Loc("Charge_CalMsg_DischargingAc", "AC adapter detected at {0}%. Unplug AC to continue discharging to {1}%."), s.CapacityPercent, cal.TargetDischargePercent)
                : string.Format(Loc("Charge_CalMsg_Discharging", "Discharging to {0}% (currently {1}%)."), cal.TargetDischargePercent, s.CapacityPercent),
            BatteryCalibrationPhase.WaitingForPlugIn => string.Format(
                Loc("Charge_CalMsg_PlugIn", "Target {0}% reached ({1}%). Plug in the AC adapter to recharge to 100%."),
                cal.TargetDischargePercent,
                s.CapacityPercent),
            BatteryCalibrationPhase.RechargingToFull => s.OnAc
                ? string.Format(Loc("Charge_CalMsg_RechargingAc", "Recharging to 100% ({0}%). Charge limit temporarily bypassed."), s.CapacityPercent)
                : string.Format(Loc("Charge_CalMsg_RechargingNoAc", "AC unplugged at {0}%. Plug in the AC adapter to finish recharging to 100%."), s.CapacityPercent),
            BatteryCalibrationPhase.Completed => Loc("Charge_CalMsg_Completed", "Calibration complete! Normal charge limits restored."),
            BatteryCalibrationPhase.Cancelled => Loc("Charge_CalMsg_Cancelled", "Calibration cancelled. Normal charge limits restored."),
            _ => Loc("Charge_CalMsg_Idle", "Ready to calibrate. Keep AC plugged in to begin.")
        };

        StartCalibrationButton.IsEnabled = !isActive;
        CancelCalibrationButton.IsEnabled = isActive;
        CalibrationTargetSlider.IsEnabled = !isActive;

        if (isActive)
        {
            _suppressSliderCascade = true;
            CalibrationTargetSlider.Value = cal.TargetDischargePercent;
            CalibrationTargetValueText.Text = $"{cal.TargetDischargePercent}%";
            _suppressSliderCascade = false;
        }

        if (cal.InitialFullChargeMwh.HasValue && cal.FinalFullChargeMwh.HasValue)
        {
            long deltaMwh = (long)cal.FinalFullChargeMwh.Value - cal.InitialFullChargeMwh.Value;
            string sign = deltaMwh >= 0 ? "+" : "";
            string healthPart = (cal.InitialHealthPercent.HasValue && cal.FinalHealthPercent.HasValue)
                ? string.Format(Loc("Charge_CalHealthPartFormat", " | Health: {0:0.0}% -> {1:0.0}%"), cal.InitialHealthPercent.Value, cal.FinalHealthPercent.Value)
                : "";
            CalibrationResultText.Text = string.Format(
                Loc("Charge_CalResultFormat", "Full Charge Capacity: {0:N0} mWh -> {1:N0} mWh ({2}{3:N0} mWh)"),
                cal.InitialFullChargeMwh.Value,
                cal.FinalFullChargeMwh.Value,
                sign,
                deltaMwh) + healthPart;
            CalibrationResultText.Visibility = Visibility.Visible;
        }
        else if (isActive && cal.InitialFullChargeMwh.HasValue)
        {
            CalibrationResultText.Text = string.Format(
                Loc("Charge_CalBaselineFormat", "Baseline Full Charge Capacity: {0:N0} mWh"),
                cal.InitialFullChargeMwh.Value) +
                (cal.InitialHealthPercent.HasValue
                    ? string.Format(Loc("Charge_CalBaselineHealthFormat", " ({0:0.0}% health)"), cal.InitialHealthPercent.Value)
                    : "");
            CalibrationResultText.Visibility = Visibility.Visible;
        }
        else
        {
            CalibrationResultText.Visibility = Visibility.Collapsed;
        }
    }

    private void SyncControlsFromConfig(ChargeControlConfigDto cfg)
    {
        _suppressSliderCascade = true;
        try
        {
            StopThresholdSlider.Value = Math.Clamp((double)cfg.StopThreshold, 50, 100);
            StartThresholdSlider.Value = Math.Clamp((double)cfg.StartThreshold, 30, 95);
            StopSliderValueText.Text = $"{cfg.StopThreshold}%";
            StartSliderValueText.Text = $"{cfg.StartThreshold}%";

            SelectComboByTag(RunModeCombo, cfg.RunMode.ToString());
            SelectComboByTag(OffModeCombo, cfg.OffMode.ToString());
            SelectComboByTag(StopModeCombo, cfg.StopMode.ToString());

            OffMinSlider.Value = Math.Clamp((double)cfg.OffMin, 0, 95);
            OffMinValueText.Text = $"{cfg.OffMin}%";

            PollIntervalSlider.Value = Math.Clamp((double)cfg.IntervalSeconds, 5, 120);
            PollIntervalValueText.Text = string.Format(Loc("Common_SecondsShortFormat", "{0}s"), cfg.IntervalSeconds);

            ThermalGuardSwitch.IsOn = cfg.ThermalGuardEnabled;
            ThermalThresholdSlider.Value = Math.Clamp(cfg.ThermalGuardThresholdC, 30, 50);
            UpdateThermalSliderText(ThermalThresholdSlider.Value);
        }
        finally
        {
            _suppressSliderCascade = false;
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (object item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private ChargeControlConfigDto BuildConfigFromUi()
    {
        byte stop = (byte)Math.Round(StopThresholdSlider.Value);
        byte start = (byte)Math.Round(StartThresholdSlider.Value);

        BatteryChargeMode runMode = BatteryChargeMode.Inhibit;
        if (RunModeCombo.SelectedItem is ComboBoxItem rmItem &&
            Enum.TryParse<BatteryChargeMode>(rmItem.Tag?.ToString(), true, out var parsedRun))
        {
            runMode = parsedRun;
        }

        ChargeStopAction offMode = ChargeStopAction.Hold;
        if (OffModeCombo.SelectedItem is ComboBoxItem omItem &&
            Enum.TryParse<ChargeStopAction>(omItem.Tag?.ToString(), true, out var parsedOff))
        {
            offMode = parsedOff;
        }

        ChargeStopAction stopMode = ChargeStopAction.Auto;
        if (StopModeCombo.SelectedItem is ComboBoxItem smItem &&
            Enum.TryParse<ChargeStopAction>(smItem.Tag?.ToString(), true, out var parsedStop))
        {
            stopMode = parsedStop;
        }

        return new ChargeControlConfigDto
        {
            StopThreshold = stop,
            StartThreshold = start,
            IntervalSeconds = (uint)Math.Clamp(Math.Round(PollIntervalSlider.Value), 5, 120),
            RunMode = runMode,
            OffMode = offMode,
            OffMin = (byte)Math.Clamp(Math.Round(OffMinSlider.Value), 0, 95),
            StopMode = stopMode,
            ThermalGuardEnabled = ThermalGuardSwitch.IsOn,
            ThermalGuardThresholdC = Math.Round(ThermalThresholdSlider.Value),
            AutoCalibration = _lastStatus?.Config.AutoCalibration ?? new AutoCalibrationScheduleDto()
        };
    }

    private void OnStopThresholdSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressSliderCascade || StopSliderValueText is null || StartThresholdSlider is null)
        {
            return;
        }

        int stop = (int)Math.Round(e.NewValue);
        StopSliderValueText.Text = $"{stop}%";
        if (stop <= (int)Math.Round(StartThresholdSlider.Value))
        {
            _suppressSliderCascade = true;
            int nextStart = Math.Max(30, stop - 5);
            StartThresholdSlider.Value = nextStart;
            StartSliderValueText.Text = $"{nextStart}%";
            _suppressSliderCascade = false;
        }
    }

    private void OnStartThresholdSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressSliderCascade || StartSliderValueText is null || StopThresholdSlider is null)
        {
            return;
        }

        int start = (int)Math.Round(e.NewValue);
        StartSliderValueText.Text = $"{start}%";
        if (start >= (int)Math.Round(StopThresholdSlider.Value))
        {
            _suppressSliderCascade = true;
            int nextStop = Math.Min(100, start + 5);
            StopThresholdSlider.Value = nextStop;
            StopSliderValueText.Text = $"{nextStop}%";
            _suppressSliderCascade = false;
        }
    }

    private void OnOffMinSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (OffMinValueText is not null)
        {
            OffMinValueText.Text = $"{(int)Math.Round(e.NewValue)}%";
        }
    }

    private void OnPollIntervalSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (PollIntervalValueText is not null)
        {
            PollIntervalValueText.Text = string.Format(Loc("Common_SecondsShortFormat", "{0}s"), (int)Math.Round(e.NewValue));
        }
    }

    private void OnThermalThresholdSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        UpdateThermalSliderText(e.NewValue);
    }

    private void UpdateThermalSliderText(double tempC)
    {
        if (ThermalThresholdValueText is null)
        {
            return;
        }

        bool useF = AppServiceLocator.Preferences.UseFahrenheit;
        ThermalThresholdValueText.Text = useF
            ? $"{(tempC * 9.0 / 5.0) + 32.0:F0}°F"
            : $"{tempC:F0}°C";
    }

    private void SetPresetSliders(int stop, int start)
    {
        _suppressSliderCascade = true;
        StopThresholdSlider.Value = stop;
        StartThresholdSlider.Value = start;
        StopSliderValueText.Text = $"{stop}%";
        StartSliderValueText.Text = $"{start}%";
        _suppressSliderCascade = false;
    }

    private void OnPreset60Clicked(object sender, RoutedEventArgs e) => SetPresetSliders(60, 50);
    private void OnPreset80Clicked(object sender, RoutedEventArgs e) => SetPresetSliders(80, 70);
    private void OnPreset90Clicked(object sender, RoutedEventArgs e) => SetPresetSliders(90, 80);

    private async void OnApplyThresholdsClicked(object sender, RoutedEventArgs e)
    {
        ChargeControlConfigDto cfg = BuildConfigFromUi();
        var (ok, err) = await AppServiceLocator.PipeClient.SetChargeConfigAsync(cfg);
        ShowFeedback(
            ok
                ? string.Format(Loc("Charge_LimitsAppliedFormat", "Charge thresholds applied: Stop {0}% / Start {1}%"), cfg.StopThreshold, cfg.StartThreshold)
                : err ?? Loc("Charge_CommandFailed", "Charge control command failed."),
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        await RefreshStatusAsync(syncConfigControls: ok);
    }

    private async void OnSaveAdvancedClicked(object sender, RoutedEventArgs e)
    {
        ChargeControlConfigDto cfg = BuildConfigFromUi();
        var (ok, err) = await AppServiceLocator.PipeClient.SetChargeConfigAsync(cfg);
        ShowFeedback(
            ok
                ? Loc("Charge_AdvSaved", "Advanced charge control settings saved and applied.")
                : err ?? Loc("Charge_CommandFailed", "Charge control command failed."),
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        await RefreshStatusAsync(syncConfigControls: ok);
    }

    private async void OnBypassFullClicked(object sender, RoutedEventArgs e) =>
        await ApplyBypassAsync(new ChargeBypassRequestDto { BypassType = ChargeBypassType.UntilFull });

    private async void OnBypassHourClicked(object sender, RoutedEventArgs e) =>
        await ApplyBypassAsync(new ChargeBypassRequestDto { BypassType = ChargeBypassType.Timed, Minutes = 60 });

    private async void OnBypassOffClicked(object sender, RoutedEventArgs e) =>
        await ApplyBypassAsync(new ChargeBypassRequestDto { BypassType = ChargeBypassType.Off });

    private async Task ApplyBypassAsync(ChargeBypassRequestDto req)
    {
        var (ok, err) = await AppServiceLocator.PipeClient.SetChargeBypassAsync(req);
        ShowFeedback(
            ok
                ? Loc("Charge_BypassUpdated", "Smart bypass state updated.")
                : err ?? Loc("Charge_CommandFailed", "Charge control command failed."),
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        await RefreshStatusAsync(syncConfigControls: false);
    }

    private async void OnManualAutoClicked(object sender, RoutedEventArgs e) => await SetManualModeAsync(BatteryChargeMode.Auto);
    private async void OnManualInhibitClicked(object sender, RoutedEventArgs e) => await SetManualModeAsync(BatteryChargeMode.Inhibit);
    private async void OnManualHoldClicked(object sender, RoutedEventArgs e) => await SetManualModeAsync(BatteryChargeMode.Hold);

    private async Task SetManualModeAsync(BatteryChargeMode mode)
    {
        var (ok, err) = await AppServiceLocator.PipeClient.SetChargeModeAsync(new SetChargeModeRequestDto { Mode = mode });
        ShowFeedback(
            ok
                ? string.Format(Loc("Charge_ManualModeAppliedFormat", "Firmware mode set to {0}."), mode)
                : err ?? Loc("Charge_CommandFailed", "Charge control command failed."),
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        await RefreshStatusAsync(syncConfigControls: false);
    }

    private async void OnAboEnableClicked(object sender, RoutedEventArgs e) => await SetAboEnabledAsync(true);

    private async void OnAboDisableClicked(object sender, RoutedEventArgs e) => await SetAboEnabledAsync(false);

    private async Task SetAboEnabledAsync(bool enabled)
    {
        var (ok, err) = await AppServiceLocator.PipeClient.SetAdaptiveBatteryOptimizerAsync(new SetAdaptiveBatteryOptimizerRequestDto
        {
            Enabled = enabled
        });
        ShowFeedback(
            ok
                ? (enabled
                    ? Loc("Charge_AboEnabledMsg", "HP Adaptive Battery Optimizer enabled in BIOS.")
                    : Loc("Charge_AboDisabledMsg", "HP Adaptive Battery Optimizer disabled in BIOS."))
                : err ?? Loc("Charge_CommandFailed", "Charge control command failed."),
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        await RefreshStatusAsync(syncConfigControls: false);
    }

    private void OnCalibrationTargetSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressSliderCascade || CalibrationTargetValueText is null) return;
        CalibrationTargetValueText.Text = $"{(int)Math.Round(e.NewValue)}%";
    }

    private async void OnStartCalibrationClicked(object sender, RoutedEventArgs e)
    {
        byte target = (byte)Math.Clamp((int)Math.Round(CalibrationTargetSlider.Value), 5, 20);
        var (ok, err) = await AppServiceLocator.PipeClient.SetBatteryCalibrationAsync(new BatteryCalibrationRequestDto
        {
            Start = true,
            TargetDischargePercent = target
        });
        ShowFeedback(
            ok
                ? string.Format(Loc("Charge_CalStartedFormat", "Battery calibration started (target discharge: {0}%)."), target)
                : err ?? Loc("Charge_CommandFailed", "Charge control command failed."),
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        await RefreshStatusAsync(syncConfigControls: false);
    }

    private async void OnCancelCalibrationClicked(object sender, RoutedEventArgs e)
    {
        var (ok, err) = await AppServiceLocator.PipeClient.SetBatteryCalibrationAsync(new BatteryCalibrationRequestDto
        {
            Start = false
        });
        ShowFeedback(
            ok
                ? Loc("Charge_CalCancelledMsg", "Battery calibration cancelled. Normal charge limits restored.")
                : err ?? Loc("Charge_CommandFailed", "Charge control command failed."),
            ok ? InfoBarSeverity.Informational : InfoBarSeverity.Error);
        await RefreshStatusAsync(syncConfigControls: false);
    }

    private async void OnRefreshClicked(object sender, RoutedEventArgs e)
    {
        await RefreshStatusAsync(syncConfigControls: true);
        await RefreshServicePanelAsync();
    }

    private async Task RefreshServicePanelAsync()
    {
        string mainState = await QueryScServiceStateAsync("VictusControlCenterService");
        string legacyState = await QueryScServiceStateAsync("hp-charge-limit-rs");
        bool pipeOk = AppServiceLocator.PipeClient.IsConnected;

        SvcMainValueText.Text = FormatServiceStateText(mainState);
        SvcMainDot.Fill = GetStatusBrush(mainState.Equals("Running", StringComparison.OrdinalIgnoreCase)
            ? StatusTone.Ok
            : mainState.Equals("Stopped", StringComparison.OrdinalIgnoreCase) ? StatusTone.Warn : StatusTone.Bad);

        SvcPipeValueText.Text = pipeOk
            ? Loc("Service_Connected", "Service Connected")
            : Loc("Service_Offline", "Service Offline");
        SvcPipeDot.Fill = GetStatusBrush(pipeOk ? StatusTone.Ok : StatusTone.Bad);

        bool legacyRunning = legacyState.Equals("Running", StringComparison.OrdinalIgnoreCase);
        bool legacyPresent = !legacyState.Equals("NotInstalled", StringComparison.OrdinalIgnoreCase);
        SvcLegacyValueText.Text = legacyRunning
            ? Loc("Charge_SvcLegacyConflict", "Running (Conflict!)")
            : legacyPresent
                ? $"{FormatServiceStateText(legacyState)} ({Loc("Charge_SvcNoConflict", "No Conflict")})"
                : Loc("Charge_SvcNotInstalled", "Not Installed");
        SvcLegacyDot.Fill = GetStatusBrush(legacyRunning ? StatusTone.Bad : StatusTone.Ok);
        SvcDisableLegacyBtn.Visibility = legacyRunning ? Visibility.Visible : Visibility.Collapsed;
    }

    private string FormatServiceStateText(string rawState) => rawState switch
    {
        "Running" => Loc("Charge_SvcStateRunning", "Running"),
        "Stopped" => Loc("Charge_SvcStateStopped", "Stopped"),
        "StartPending" => Loc("Charge_SvcStateStarting", "Starting"),
        "StopPending" => Loc("Charge_SvcStateStopping", "Stopping"),
        "NotInstalled" => Loc("Charge_SvcNotInstalled", "Not Installed"),
        _ => rawState
    };

    private enum StatusTone { Ok, Warn, Bad }

    private static Brush GetStatusBrush(StatusTone tone)
    {
        string key = tone switch
        {
            StatusTone.Ok => "OmenStatusNormalBrush",
            StatusTone.Warn => "OmenStatusWarningBrush",
            _ => "OmenStatusHotBrush"
        };
        if (Application.Current.Resources.TryGetValue(key, out object? obj) && obj is Brush b)
        {
            return b;
        }
        return tone switch
        {
            StatusTone.Ok => new SolidColorBrush(Color.FromArgb(255, 34, 197, 94)),
            StatusTone.Warn => new SolidColorBrush(Color.FromArgb(255, 245, 158, 11)),
            _ => new SolidColorBrush(Color.FromArgb(255, 239, 68, 68))
        };
    }

    private static async Task<string> QueryScServiceStateAsync(string serviceName)
    {
        return await Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo("sc.exe", $"query {serviceName}")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    return "Unknown";
                }
                Task<string> stdoutTask = Task.Run(() => proc.StandardOutput.ReadToEnd());
                Task<string> stderrTask = Task.Run(() => proc.StandardError.ReadToEnd());
                if (!proc.WaitForExit(3000))
                {
                    try { proc.Kill(); } catch { }
                    return "Unknown";
                }
                Task.WaitAll([stdoutTask, stderrTask], 500);
                string output = (stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty)
                    + "\n"
                    + (stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty);

                if (proc.ExitCode == 1060 || output.Contains("1060", StringComparison.Ordinal))
                {
                    return "NotInstalled";
                }
                if (output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
                {
                    return "Running";
                }
                if (output.Contains("START_PENDING", StringComparison.OrdinalIgnoreCase))
                {
                    return "StartPending";
                }
                if (output.Contains("STOP_PENDING", StringComparison.OrdinalIgnoreCase))
                {
                    return "StopPending";
                }
                if (output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
                {
                    return "Stopped";
                }
                return proc.ExitCode == 0 ? "Unknown" : "NotInstalled";
            }
            catch
            {
                return "Unknown";
            }
        });
    }

    private async Task RunElevatedActionAsync(string exeName, string arguments, string actionLabel)
    {
        AppendTerminalLine($"[UAC] {exeName} {arguments}");
        var (ok, err) = await Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exeName,
                    Arguments = arguments,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    return (false, "Process did not start.");
                }
                if (!proc.WaitForExit(20_000))
                {
                    try { proc.Kill(); } catch { }
                    return (false, "Timed out waiting for elevated command.");
                }
                return (proc.ExitCode == 0, proc.ExitCode == 0 ? null : $"ExitCode={proc.ExitCode}");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        });

        AppendTerminalLine(ok ? $"[OK] {actionLabel}" : $"[FAIL] {actionLabel}: {err}");
        ShowFeedback(
            ok
                ? string.Format(Loc("Charge_SvcActionOkFormat", "Service action completed: {0}"), actionLabel)
                : string.Format(Loc("Charge_SvcActionFailFormat", "Service action failed ({0}): {1}"), actionLabel, err ?? "Cancelled"),
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);

        await Task.Delay(500);
        await RefreshServicePanelAsync();
        await RefreshStatusAsync(syncConfigControls: false);
    }

    private async void OnServiceCheckClicked(object sender, RoutedEventArgs e)
    {
        await RefreshServicePanelAsync();
        await ExecuteTerminalCommandAsync("service");
    }

    private async void OnSvcStartClicked(object sender, RoutedEventArgs e)
        => await RunElevatedActionAsync("sc.exe", "start VictusControlCenterService", "start VictusControlCenterService");

    private async void OnSvcStopClicked(object sender, RoutedEventArgs e)
        => await RunElevatedActionAsync("sc.exe", "stop VictusControlCenterService", "stop VictusControlCenterService");

    private async void OnSvcRestartClicked(object sender, RoutedEventArgs e)
        => await RunElevatedActionAsync(
            "powershell.exe",
            "-NoProfile -ExecutionPolicy Bypass -Command \"Restart-Service -Name VictusControlCenterService -Force\"",
            "Restart VictusControlCenterService");

    private async void OnSvcReinstallClicked(object sender, RoutedEventArgs e)
    {
        string? scriptPath = FindInstallServiceScript();
        if (scriptPath is not null)
        {
            await RunElevatedActionAsync(
                "powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -Configuration Release",
                "Install-OmenControlService.ps1");
            return;
        }

        AppendTerminalLine("[WARN] Scripts\\Install-OmenControlService.ps1 not found near app directory. Falling back to Restart-Service.");
        await RunElevatedActionAsync(
            "powershell.exe",
            "-NoProfile -ExecutionPolicy Bypass -Command \"Restart-Service -Name VictusControlCenterService -Force\"",
            "Restart VictusControlCenterService");
    }

    private async void OnSvcDisableLegacyClicked(object sender, RoutedEventArgs e)
        => await RunElevatedActionAsync(
            "powershell.exe",
            "-NoProfile -ExecutionPolicy Bypass -Command \"Stop-Service hp-charge-limit-rs -Force -ErrorAction SilentlyContinue; Set-Service hp-charge-limit-rs -StartupType Disabled -ErrorAction SilentlyContinue\"",
            "Disable legacy hp-charge-limit-rs");

    private static string? FindInstallServiceScript()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] fixedCandidates =
        [
            System.IO.Path.Combine(AppContext.BaseDirectory, "Scripts", "Install-OmenControlService.ps1"),
            System.IO.Path.Combine(programFiles, "VictusControlCenter", "Scripts", "Install-OmenControlService.ps1")
        ];
        foreach (string c in fixedCandidates)
        {
            if (File.Exists(c))
            {
                return c;
            }
        }

        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                string candidate = System.IO.Path.Combine(dir.FullName, "Scripts", "Install-OmenControlService.ps1");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }
        }
        catch
        {
            // Ignore directory walk failures.
        }
        return null;
    }

    private void AppendTerminalLine(string line)
    {
        string stamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        string entry = $"[{stamp}] {line}";
        TerminalOutputText.Text = string.IsNullOrEmpty(TerminalOutputText.Text)
            ? entry
            : $"{TerminalOutputText.Text}{Environment.NewLine}{entry}";

        TerminalScrollViewer.UpdateLayout();
        TerminalScrollViewer.ChangeView(null, TerminalScrollViewer.ScrollableHeight, null);
    }

    private async Task ExecuteTerminalCommandAsync(string rawInput)
    {
        string cmd = rawInput.Trim();
        if (string.IsNullOrEmpty(cmd))
        {
            return;
        }

        if (_commandHistory.Count == 0 || !string.Equals(_commandHistory[^1], cmd, StringComparison.Ordinal))
        {
            _commandHistory.Add(cmd);
        }
        _historyIndex = _commandHistory.Count;

        AppendTerminalLine($"> {cmd}");
        string lower = cmd.ToLowerInvariant();

        if (lower is "clear" or "cls")
        {
            TerminalOutputText.Text = string.Empty;
            return;
        }

        if (lower is "help" or "?")
        {
            AppendTerminalLine(
                "Commands: check | diag | status | gbcc | gbti | abo | service | set auto|inhibit|hold | clear");
            return;
        }

        if (lower is "service" or "svc")
        {
            string main = await QueryScServiceStateAsync("VictusControlCenterService");
            string legacy = await QueryScServiceStateAsync("hp-charge-limit-rs");
            bool pipe = AppServiceLocator.PipeClient.IsConnected;
            AppendTerminalLine($"[SVC] VictusControlCenterService={main} | Pipe={IpcConstants.PipeName} ({(pipe ? "Connected" : "Offline")}) | Legacy(hp-charge-limit-rs)={legacy}");
            await RefreshServicePanelAsync();
            return;
        }

        if (lower == "status")
        {
            ChargeControlStatusDto? st = await AppServiceLocator.PipeClient.GetChargeStatusAsync();
            if (st is null)
            {
                AppendTerminalLine("[WARN] IPC GetChargeStatus returned null. Showing local GetSystemPowerStatus:");
                if (GetSystemPowerStatus(out SYSTEM_POWER_STATUS sps))
                {
                    AppendTerminalLine($"[LOCAL] Battery={sps.BatteryLifePercent}% | OnAC={sps.ACLineStatus == 1} | Charging={(sps.BatteryFlag & 8) != 0}");
                }
                return;
            }

            AppendTerminalLine($"[STATUS] {st.CapacityPercent}% | AC={st.OnAc} | Charging={st.IsCharging} | Discharging={st.IsDischarging}");
            AppendTerminalLine($"         Pack={st.BatteryPackName ?? "?"} | Health={st.HealthPercent?.ToString("F1") ?? "--"}% ({st.FullChargeCapacityMwh}/{st.DesignCapacityMwh} mWh) | Cycles={st.CycleCount?.ToString() ?? "--"}");
            AppendTerminalLine($"         Voltage={(st.VoltageMv.HasValue ? $"{st.VoltageMv.Value / 1000.0:F2}V" : "--")} | Flow={(st.RateMw.HasValue ? $"{st.RateMw.Value / 1000.0:F2}W" : "--")} | Temp={st.TemperatureC?.ToString("F1") ?? "--"}C");
            AppendTerminalLine($"         GBCC={st.ReportedModeCode} ({st.ReportedModeName}) | State={st.LimiterState} | ABO Enabled={st.AboEnabled}, Activated={st.AboActivated}");
            AppendTerminalLine($"         Config: Stop={st.Config.StopThreshold}%, Start={st.Config.StartThreshold}%, Run={st.Config.RunMode}, Off={st.Config.OffMode}(Min={st.Config.OffMin}%), StopMode={st.Config.StopMode}, Poll={st.Config.IntervalSeconds}s, Thermal={st.Config.ThermalGuardEnabled}@{st.Config.ThermalGuardThresholdC:F0}C");
            return;
        }

        if (lower.StartsWith("set ", StringComparison.Ordinal))
        {
            string arg = lower[4..].Trim();
            BatteryChargeMode? mode = arg switch
            {
                "auto" => BatteryChargeMode.Auto,
                "inhibit" => BatteryChargeMode.Inhibit,
                "hold" => BatteryChargeMode.Hold,
                _ => null
            };
            if (mode is null)
            {
                AppendTerminalLine("[ERR] Usage: set auto | set inhibit | set hold");
                return;
            }
            var (ok, err) = await AppServiceLocator.PipeClient.SetChargeModeAsync(new SetChargeModeRequestDto { Mode = mode.Value });
            AppendTerminalLine(ok ? $"[OK] SetChargeMode({mode.Value}) succeeded." : $"[FAIL] SetChargeMode({mode.Value}): {err}");
            await RefreshStatusAsync(syncConfigControls: false);
            return;
        }

        if (lower is "check" or "diag" or "gbcc" or "gbti" or "abo")
        {
            var sw = Stopwatch.StartNew();
            ChargeDiagnosticsReportDto? rep = await AppServiceLocator.PipeClient.RunChargeDiagnosticsAsync();
            sw.Stop();

            if (rep is null)
            {
                string main = await QueryScServiceStateAsync("VictusControlCenterService");
                string legacy = await QueryScServiceStateAsync("hp-charge-limit-rs");
                AppendTerminalLine($"[FAIL] IPC RunChargeDiagnostics unreachable ({sw.ElapsedMilliseconds}ms). VictusControlCenterService={main}, Legacy={legacy}. Reinstall/restart service as Admin.");
                return;
            }

            if (lower == "gbcc")
            {
                var gbccItem = rep.Items.FirstOrDefault(i => i.Category.Contains("GBCC", StringComparison.OrdinalIgnoreCase));
                AppendTerminalLine(gbccItem is not null
                    ? $"[{(gbccItem.Passed ? "OK" : "FAIL")}] {gbccItem.Category}: {gbccItem.Detail}"
                    : $"[INFO] GBCC Raw: {rep.GbccRawHex}");
                return;
            }

            if (lower == "gbti")
            {
                var gbtiItem = rep.Items.FirstOrDefault(i => i.Category.Contains("GBTI", StringComparison.OrdinalIgnoreCase));
                AppendTerminalLine(gbtiItem is not null
                    ? $"[{(gbtiItem.Passed ? "OK" : "WARN")}] {gbtiItem.Category}: {gbtiItem.Detail}"
                    : $"[INFO] GBTI Raw: {rep.GbtiRawHex}");
                return;
            }

            if (lower == "abo")
            {
                var aboItem = rep.Items.FirstOrDefault(i => i.Category.Contains("ABO", StringComparison.OrdinalIgnoreCase));
                AppendTerminalLine(aboItem is not null
                    ? $"[{(aboItem.Passed ? "OK" : "WARN")}] {aboItem.Category}: {aboItem.Detail}"
                    : "[WARN] No ABO entry found.");
                foreach (string entry in rep.AboRawEntries)
                {
                    AppendTerminalLine($"       {entry}");
                }
                return;
            }

            AppendTerminalLine($"=== Diagnostics Report ({sw.ElapsedMilliseconds} ms) ===");
            foreach (var item in rep.Items)
            {
                string tag = item.IsWarning ? "[WARN]" : item.Passed ? "[OK]  " : "[FAIL]";
                AppendTerminalLine($"{tag} {item.Category}: {item.Detail}");
            }
            return;
        }

        AppendTerminalLine($"[ERR] Unknown command '{cmd}'. Type 'help' for valid commands.");
    }

    private async void OnTermQuickCheckClicked(object sender, RoutedEventArgs e) => await ExecuteTerminalCommandAsync("check");
    private async void OnTermQuickGbccClicked(object sender, RoutedEventArgs e) => await ExecuteTerminalCommandAsync("gbcc");
    private async void OnTermQuickGbtiClicked(object sender, RoutedEventArgs e) => await ExecuteTerminalCommandAsync("gbti");
    private async void OnTermQuickAboClicked(object sender, RoutedEventArgs e) => await ExecuteTerminalCommandAsync("abo");
    private async void OnTermQuickServiceClicked(object sender, RoutedEventArgs e) => await ExecuteTerminalCommandAsync("service");

    private void OnTerminalClearClicked(object sender, RoutedEventArgs e) => TerminalOutputText.Text = string.Empty;

    private void OnTerminalCopyClicked(object sender, RoutedEventArgs e)
    {
        var dp = new DataPackage();
        dp.SetText(TerminalOutputText.Text ?? string.Empty);
        Clipboard.SetContent(dp);
        ShowFeedback(Loc("Charge_TermCopied", "Terminal output copied to clipboard."), InfoBarSeverity.Success);
    }

    private async void OnTerminalRunClicked(object sender, RoutedEventArgs e)
    {
        string cmd = TerminalInputBox.Text;
        TerminalInputBox.Text = string.Empty;
        await ExecuteTerminalCommandAsync(cmd);
    }

    private async void OnTerminalInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            string cmd = TerminalInputBox.Text;
            TerminalInputBox.Text = string.Empty;
            await ExecuteTerminalCommandAsync(cmd);
        }
        else if (e.Key == VirtualKey.Up && _commandHistory.Count > 0)
        {
            e.Handled = true;
            _historyIndex = Math.Max(0, _historyIndex - 1);
            TerminalInputBox.Text = _commandHistory[_historyIndex];
            TerminalInputBox.SelectionStart = TerminalInputBox.Text.Length;
        }
        else if (e.Key == VirtualKey.Down && _commandHistory.Count > 0)
        {
            e.Handled = true;
            _historyIndex = Math.Min(_commandHistory.Count, _historyIndex + 1);
            TerminalInputBox.Text = _historyIndex < _commandHistory.Count ? _commandHistory[_historyIndex] : string.Empty;
            TerminalInputBox.SelectionStart = TerminalInputBox.Text.Length;
        }
    }

    private void ShowFeedback(string message, InfoBarSeverity severity)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }

    private string FormatInstantStatus(bool onAc, bool isCharging, byte capacity, bool bypassActive, ChargeLimiterState state)
    {
        if (state == ChargeLimiterState.ThermalLimiting)
        {
            return Loc("Charge_StateThermal", "Thermal Limit Active");
        }
        if (bypassActive || state == ChargeLimiterState.Bypassing)
        {
            return Loc("Charge_StateBypass", "Bypass Active");
        }
        if (onAc)
        {
            if (isCharging) return Loc("Charge_StateCharging", "Charging");
            if (capacity >= 99) return Loc("Charge_StateFull", "Fully Charged");
            return Loc("Charge_StateLimiting", "Limit Active (Protected)");
        }
        return Loc("Charge_StateBattery", "On Battery");
    }

    private string FormatAcDetail(bool onAc, bool isCharging, byte capacity)
    {
        if (onAc)
        {
            if (isCharging) return Loc("Charge_AcCharging", "Plugged In • Charging");
            if (capacity >= 99) return Loc("Charge_AcFull", "Plugged In • Fully Charged");
            return Loc("Charge_AcStopped", "Plugged In • Charge Stopped (Protection Active)");
        }
        return Loc("Charge_AcBattery", "Running on Battery Power");
    }

    private string FormatPowerWatts(double watts, bool onAc, bool isCharging, bool isDischarging)
    {
        if (isCharging && watts > 0.05)
            return string.Format(CultureInfo.InvariantCulture, "+{0:F2} W ({1})", watts, Loc("Charge_FlowCharging", "Charging"));
        if ((!onAc || isDischarging) && watts > 0.05)
            return string.Format(CultureInfo.InvariantCulture, "-{0:F2} W ({1})", watts, Loc("Charge_FlowDischarging", "Discharging"));
        if (onAc)
            return string.Format(CultureInfo.InvariantCulture, "0.00 W ({0})", Loc("Charge_FlowHeld", "AC Held"));
        return string.Format(CultureInfo.InvariantCulture, "0.00 W ({0})", Loc("Charge_FlowIdle", "Idle"));
    }

    private string FormatLimiterState(ChargeLimiterState state) => state switch
    {
        ChargeLimiterState.Charging => Loc("Charge_LimiterCharging", "Charging"),
        ChargeLimiterState.Limiting => Loc("Charge_LimiterLimiting", "Limiting"),
        ChargeLimiterState.ThermalLimiting => Loc("Charge_LimiterThermal", "Thermal Guard"),
        ChargeLimiterState.OnBattery => Loc("Charge_LimiterBattery", "On Battery"),
        ChargeLimiterState.Bypassing => Loc("Charge_LimiterBypass", "Bypassing"),
        _ => state.ToString()
    };

    private string FormatBypassDesc(bool active, ChargeBypassType mode, int? remainingMins)
    {
        if (!active || mode == ChargeBypassType.Off)
            return Loc("Charge_BypassOff", "Disabled");
        if (mode == ChargeBypassType.UntilFull)
            return Loc("Charge_BypassUntilFull", "Active (Until 100%)");
        if (mode == ChargeBypassType.Timed)
            return string.Format(Loc("Charge_BypassTimedFormat", "Active ({0} min remaining)"), remainingMins ?? 60);
        return Loc("Charge_BypassManual", "Active (Manual)");
    }

    private string FormatAboStatus(bool? enabled, bool? activated)
    {
        if (enabled == true)
        {
            return activated == true
                ? Loc("Charge_AboEnabledActivated", "Enabled • Activated")
                : Loc("Charge_AboEnabledStandby", "Enabled • Standby");
        }
        if (enabled == false)
        {
            return Loc("Charge_AboDisabled", "Disabled");
        }
        if (activated == true)
        {
            return Loc("Charge_AboActivated", "Activated");
        }
        return Loc("Common_Unknown", "Unknown");
    }

    private static string FormatEtaMinutes(int totalMinutes)
    {
        int h = totalMinutes / 60;
        int m = totalMinutes % 60;
        return h > 0
            ? string.Format(Loc("Common_EtaHoursMinsFormat", "{0}h {1:D2}m"), h, m)
            : string.Format(Loc("Common_EtaMinsFormat", "{0}m"), m);
    }

    private static string FormatReportedModeName(string? rawMode)
    {
        if (string.IsNullOrWhiteSpace(rawMode))
        {
            return Loc("Common_Unknown", "Unknown");
        }

        return rawMode.Trim().ToLowerInvariant() switch
        {
            "auto" => Loc("Charge_FwReported_Auto", "Auto"),
            "inhibit" => Loc("Charge_FwReported_Inhibit", "Inhibit"),
            "hold" => Loc("Charge_FwReported_Hold", "Hold"),
            "unknown" => Loc("Common_Unknown", "Unknown"),
            _ => rawMode
        };
    }

    private async Task LoadBatteryHistoryAsync()
    {
        List<BatteryHealthHistoryEntryDto>? items = await AppServiceLocator.PipeClient.GetBatteryHistoryAsync();
        if (!_isPageActive)
        {
            return;
        }

        _batteryHistory = items?
            .Where(x => x.HealthPercent > 0)
            .OrderBy(x => x.DateUtc)
            .ToList() ?? [];

        RenderBatteryHistoryChart();
    }

    private void BatteryHistoryCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RenderBatteryHistoryChart();
    }

    private void RenderBatteryHistoryChart()
    {
        if (BatteryHistoryCanvas is null)
        {
            return;
        }

        BatteryHistoryCanvas.Children.Clear();

        if (_batteryHistory.Count > 0)
        {
            BatteryHealthHistoryEntryDto last = _batteryHistory[^1];
            BatteryHistorySummaryText.Text = string.Format(
                Loc("Charge_HistorySummaryFormat", "{0} days logged · Latest: {1:0.0}% ({2} cycles)"),
                _batteryHistory.Count,
                last.HealthPercent,
                last.CycleCount ?? 0);
        }
        else
        {
            BatteryHistorySummaryText.Text = string.Empty;
        }

        if (_batteryHistory.Count < 2)
        {
            BatteryHistoryEmptyText.Text = Loc("Charge_HistoryEmpty", "At least 2 daily snapshots are needed to plot the long-term battery health trend.");
            BatteryHistoryEmptyText.Visibility = Visibility.Visible;
            BatteryHistoryCanvas.Visibility = Visibility.Collapsed;
            return;
        }

        BatteryHistoryEmptyText.Visibility = Visibility.Collapsed;
        BatteryHistoryCanvas.Visibility = Visibility.Visible;

        double w = BatteryHistoryCanvas.ActualWidth;
        double h = BatteryHistoryCanvas.ActualHeight;
        if (w < 60 || h < 30)
        {
            return;
        }

        double rawMin = _batteryHistory.Min(x => x.HealthPercent);
        double rawMax = _batteryHistory.Max(x => x.HealthPercent);
        double minY = Math.Floor(Math.Max(0.0, rawMin - 2.0));
        double maxY = Math.Ceiling(Math.Min(100.0, Math.Max(minY + 4.0, rawMax + 2.0)));
        double range = Math.Max(1.0, maxY - minY);

        const double padLeft = 42.0;
        const double padRight = 14.0;
        const double padTop = 10.0;
        const double padBottom = 18.0;
        double plotW = Math.Max(20.0, w - padLeft - padRight);
        double plotH = Math.Max(20.0, h - padTop - padBottom);

        bool isLight = ActualTheme == ElementTheme.Light;
        Brush gridBrush = new SolidColorBrush(isLight
            ? Color.FromArgb(40, 0, 0, 0)
            : Color.FromArgb(40, 255, 255, 255));
        Brush textBrush = new SolidColorBrush(isLight
            ? Color.FromArgb(190, 60, 64, 78)
            : Color.FromArgb(180, 180, 182, 194));
        Color strokeColor = Color.FromArgb(255, 61, 213, 152);
        Brush lineBrush = new SolidColorBrush(strokeColor);

        for (int g = 0; g <= 2; g++)
        {
            double frac = g / 2.0;
            double y = padTop + plotH * (1.0 - frac);
            double val = minY + range * frac;

            BatteryHistoryCanvas.Children.Add(new Line
            {
                X1 = padLeft,
                Y1 = y,
                X2 = padLeft + plotW,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1
            });

            var lbl = new TextBlock
            {
                Text = $"{val:0}%",
                FontSize = 10,
                Foreground = textBrush
            };
            Canvas.SetLeft(lbl, 2);
            Canvas.SetTop(lbl, y - 7);
            BatteryHistoryCanvas.Children.Add(lbl);
        }

        var linePts = new PointCollection();
        var fillPts = new PointCollection();
        fillPts.Add(new Point(padLeft, padTop + plotH));

        for (int i = 0; i < _batteryHistory.Count; i++)
        {
            double x = padLeft + (double)i / (_batteryHistory.Count - 1) * plotW;
            double norm = Math.Clamp((_batteryHistory[i].HealthPercent - minY) / range, 0.0, 1.0);
            double y = padTop + (1.0 - norm) * plotH;
            var pt = new Point(x, y);
            linePts.Add(pt);
            fillPts.Add(pt);
        }
        fillPts.Add(new Point(padLeft + plotW, padTop + plotH));

        BatteryHistoryCanvas.Children.Add(new Polygon
        {
            Points = fillPts,
            Fill = new SolidColorBrush(Color.FromArgb(36, strokeColor.R, strokeColor.G, strokeColor.B))
        });

        BatteryHistoryCanvas.Children.Add(new Polyline
        {
            Points = linePts,
            Stroke = lineBrush,
            StrokeThickness = 2.2,
            StrokeLineJoin = PenLineJoin.Round
        });

        foreach (Point pt in linePts)
        {
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = lineBrush
            };
            Canvas.SetLeft(dot, pt.X - 3);
            Canvas.SetTop(dot, pt.Y - 3);
            BatteryHistoryCanvas.Children.Add(dot);
        }
    }
}
