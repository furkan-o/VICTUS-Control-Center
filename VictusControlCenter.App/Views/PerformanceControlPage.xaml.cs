using Microsoft.UI.Input;
using Microsoft.Win32;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using VictusControlCenter.App.Services;
using VictusControlCenter.Contracts;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.UI;

namespace VictusControlCenter.App.Views;

public sealed partial class PerformanceControlPage : Page
{
    private const double PlotLeft = 58.0;
    private const double PlotTop = 18.0;
    private const double PlotRightMargin = 24.0;
    private const double PlotBottomMargin = 34.0;

    private readonly DispatcherTimer _fanSliderDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _cpuPowerDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private int _purgeRemainingSeconds;
    private bool _isPageActive;

    private PowerControlProfile? _roareeProfile;
    private FanCurveTableDto _curveTable = new();
    private OmenPowerMode _powerMode = OmenPowerMode.Balanced;
    private OmenThermalMode _thermalMode = OmenThermalMode.Auto;
    private FanReferenceTemp _referenceTemp = FanReferenceTemp.Cpu;
    private bool _bypassIrSensor;
    private bool _dynamicFanCurveEnabled;
    private bool _independentFanControl;
    private int _manualFanPercent = 50;
    private int _manualFan2Percent = 50;
    private int _zeroRpmTempC;
    private int _fanHysteresisC = 2;
    private double _ewmaRampUp = 0.40;
    private double _ewmaRampDown = 0.30;

    private bool _suppressUiEvents;
    private bool _isDraggingNode;
    private bool _isSendingThermal;
    private bool _hasPendingThermalSend;
    private int _activeNodeIndex = -1;
    private int _hoveredNodeIndex = -1;

    private Line? _liveCrosshairLine;
    private Ellipse? _liveOperatingDot;
    private GpuTuningStatusDto? _lastGpuTuning;
    private List<BiosToggleItemDto>? _lastBiosToggles;
    private CpuVendor _cpuVendor = DetectLocalCpuVendor();
    private bool _supportsRyzenSmu;
    private bool _supportsRyzenCo;
    private string _ryzenCodeName = string.Empty;
    private string _ryzenSmuStatus = string.Empty;

    private double? _liveCpuTempC;
    private double? _liveGpuTempC;
    private double? _liveIrTempC;
    private string _gpuName = "NVIDIA Default";

    public PerformanceControlPage()
    {
        _suppressUiEvents = true;
        try
        {
            InitializeComponent();
        }
        finally
        {
            _suppressUiEvents = false;
        }
        _fanSliderDebounceTimer.Tick += FanSliderDebounceTimer_Tick;
        _cpuPowerDebounceTimer.Tick += CpuPowerDebounceTimer_Tick;
        LoadDefaultProfile();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isPageActive = true;
        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        AppServiceLocator.TelemetryHub.TelemetryUpdated += OnTelemetryUpdated;
        UpdateCpuVendorPanels(AppServiceLocator.TelemetryHub.LatestFrame?.Capabilities);
        ApplyLocalization();
        RebuildPresetChips();

        if (AppServiceLocator.TelemetryHub.LatestFrame is { } latest)
        {
            if (latest.ServiceState is not null)
            {
                ApplyServiceState(latest.ServiceState);
            }
            ApplyTelemetryFrame(latest);
        }
        else
        {
            await SyncStateFromServiceAsync();
        }

        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
        _ = LoadGpuTuningAsync(forceWake: false);
        _ = LoadBiosTogglesAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _isPageActive = false;
        _fanSliderDebounceTimer.Stop();
        _cpuPowerDebounceTimer.Stop();
        AppServiceLocator.TelemetryHub.TelemetryUpdated -= OnTelemetryUpdated;
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
        base.OnNavigatedFrom(e);
    }

    private void OnTelemetryUpdated(TelemetryFrame frame)
    {
        if (!_isPageActive)
        {
            return;
        }

        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (_isPageActive)
            {
                ApplyTelemetryFrame(frame);
            }
        });
    }

    private void OnPreferencesChanged()
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isPageActive)
            {
                return;
            }

            ApplyLocalization();
            RebuildPresetChips();
            SyncRefreshRateControls();
            RedrawFanCurve();
            if (_lastGpuTuning is not null)
            {
                ApplyGpuTuningStatus(_lastGpuTuning);
            }
            if (_lastBiosToggles is not null)
            {
                RenderBiosToggles(_lastBiosToggles);
            }
            if (AppServiceLocator.TelemetryHub.LatestFrame is { } latest)
            {
                ApplyTelemetryFrame(latest);
            }
        });
    }

    private void LoadDefaultProfile()
    {
        try
        {
            _roareeProfile = OmenDataLoader.LoadRoareeProfile();
            _curveTable = OmenDataLoader.ToFanCurveTableDto(_roareeProfile.SwFanControlCustomFanCurve);
        }
        catch
        {
            _curveTable = OmenDataLoader.NormalizeFanCurveTable(CreateFallbackCurveTable());
        }
    }

    private async Task SyncStateFromServiceAsync()
    {
        ServiceStateDto? state = await AppServiceLocator.PipeClient.GetStateAsync();
        if (state is null)
        {
            UpdatePowerCardVisuals();
            UpdateThermalControlVisuals();
            RedrawFanCurve();
            return;
        }

        ApplyServiceState(state);
    }

    private void ApplyServiceState(ServiceStateDto state)
    {
        _suppressUiEvents = true;
        try
        {
            _powerMode = state.PowerMode;
            _thermalMode = state.ThermalMode;
            _bypassIrSensor = state.BypassIrSensor;
            _referenceTemp = (_bypassIrSensor && state.ReferenceTemp == FanReferenceTemp.Ir)
                ? FanReferenceTemp.Cpu
                : state.ReferenceTemp;
            _dynamicFanCurveEnabled = state.DynamicFanCurveEnabled;
            _independentFanControl = state.IndependentFanControl;
            _manualFanPercent = Math.Clamp(state.ManualFanPercent, 0, 100);
            _manualFan2Percent = Math.Clamp(state.ManualFan2Percent, 0, 100);

            DynamicPowerToggle.IsOn = state.DynamicPowerEnabled;
            IrBypassToggle.IsOn = _bypassIrSensor;
            _liveCpuTempC = state.CpuTempC ?? _liveCpuTempC;
            _liveGpuTempC = state.GpuTempC ?? _liveGpuTempC;
            _liveIrTempC = _bypassIrSensor ? null : state.IrTempC;
            AutoEcoBatteryToggle.IsOn = state.AutoEcoOnBattery;
            AutoPerfGameToggle.IsOn = state.AutoPerformanceOnGame;
            Win11PowerSyncToggle.IsOn = state.Win11PowerModeSync;

            ManualFanSlider.Value = _manualFanPercent;
            FanSliderValueText.Text = $"{_manualFanPercent}%";
            ManualFan2Slider.Value = _manualFan2Percent;
            Fan2SliderValueText.Text = $"{_manualFan2Percent}%";
            IndependentFanCheckBox.IsChecked = _independentFanControl;
            DynamicFanCurveCheckBox.IsChecked = _dynamicFanCurveEnabled;

            if (state.CustomFanCurve.CpuPoints.Count > 0 ||
                state.CustomFanCurve.GpuPoints.Count > 0 ||
                state.CustomFanCurve.IrPoints.Count > 0)
            {
                _curveTable = OmenDataLoader.NormalizeFanCurveTable(CloneCurveTable(state.CustomFanCurve));
            }

            UpdatePowerCardVisuals();
            UpdateThermalControlVisuals();
            RedrawFanCurve();

            int boostTag = (int)state.CpuBoostMode;
            CpuBoostModeCombo.SelectedIndex = boostTag switch
            {
                0 => 1,
                1 => 2,
                3 => 3,
                2 => 4,
                4 => 5,
                _ => 0
            };
            UpdateCpuBoostDescription();

            int maxCpu = Math.Clamp(state.MaxCpuStateOnBatteryPercent, 50, 100);
            MaxCpuBatterySlider.Value = maxCpu;
            MaxCpuBatteryValueText.Text = $"{maxCpu}%";

            CustomPowerLimitsToggle.IsOn = state.CustomPowerLimitsEnabled;
            int pl1 = Math.Clamp(state.Pl1Watts > 0 ? state.Pl1Watts : 55, 15, 140);
            int pl2 = Math.Clamp(state.Pl2Watts > 0 ? Math.Max(pl1, state.Pl2Watts) : 90, 25, 175);
            int tcc = Math.Clamp(state.TccOffsetC, 0, 35);
            Pl1PowerSlider.Value = pl1;
            Pl2PowerSlider.Value = pl2;
            TccOffsetSlider.Value = tcc;
            UpdateCpuPowerLimitVisuals(state);

            RyzenTuningToggle.IsOn = state.RyzenTuningEnabled;
            int stapm = Math.Clamp(state.RyzenStapmWatts > 0 ? state.RyzenStapmWatts : 45, 15, 100);
            int slowPpt = Math.Clamp(state.RyzenSlowPptWatts > 0 ? Math.Max(stapm, state.RyzenSlowPptWatts) : 54, 15, 120);
            int fastPpt = Math.Clamp(state.RyzenFastPptWatts > 0 ? Math.Max(slowPpt, state.RyzenFastPptWatts) : 65, 20, 140);
            int tctl = Math.Clamp(state.RyzenTctlTempC > 0 ? state.RyzenTctlTempC : 95, 65, 100);
            int co = Math.Clamp(state.RyzenCurveOptimizerAllCore, -30, 0);
            RyzenStapmSlider.Value = stapm;
            RyzenSlowPptSlider.Value = Math.Clamp(slowPpt, 15, 120);
            RyzenFastPptSlider.Value = Math.Clamp(fastPpt, 20, 140);
            RyzenTctlSlider.Value = tctl;
            RyzenCoSlider.Value = co;
            UpdateRyzenTuningVisuals(state);

            _zeroRpmTempC = state.ZeroRpmTempC >= 35 ? Math.Clamp(state.ZeroRpmTempC, 35, 60) : 0;
            _fanHysteresisC = Math.Clamp(state.FanHysteresisC > 0 ? state.FanHysteresisC : 2, 1, 8);
            _ewmaRampUp = Math.Clamp(state.EwmaRampUp > 0 ? state.EwmaRampUp : 0.40, 0.15, 0.80);
            _ewmaRampDown = Math.Clamp(state.EwmaRampDown > 0 ? state.EwmaRampDown : 0.30, 0.10, 0.60);
            if (ZeroRpmTempSlider is not null) ZeroRpmTempSlider.Value = _zeroRpmTempC >= 35 ? _zeroRpmTempC : 30;
            if (FanHysteresisSlider is not null) FanHysteresisSlider.Value = _fanHysteresisC;
            if (EwmaRampUpSlider is not null) EwmaRampUpSlider.Value = _ewmaRampUp;
            if (EwmaRampDownSlider is not null) EwmaRampDownSlider.Value = _ewmaRampDown;
            UpdateAdvancedThermalLabels();

            _purgeRemainingSeconds = state.FanPurgeRemainingSeconds;
            UpdateMaxFanPurgeButtonVisual();

            SyncRefreshRateControls();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void ApplyTelemetryFrame(TelemetryFrame frame)
    {
        try
        {
            ServiceStateDto? state = frame.ServiceState;
            VitalsSnapshot snapshot = frame.Vitals;
            UpdateCpuVendorPanels(frame.Capabilities);

            _liveCpuTempC = state?.CpuTempC ?? snapshot.CpuTempC;
            _liveGpuTempC = state?.GpuTempC ?? snapshot.DiscreteGpuTempC ?? _liveGpuTempC;
            bool bypassFromService = state?.BypassIrSensor ?? _bypassIrSensor;
            _liveIrTempC = bypassFromService ? null : state?.IrTempC;
            if (!string.IsNullOrWhiteSpace(snapshot.DiscreteGpuName))
            {
                _gpuName = snapshot.DiscreteGpuName;
            }

            bool useF = AppServiceLocator.Preferences.UseFahrenheit;
            FooterCpuTempValue.Text = _liveCpuTempC.HasValue && _liveCpuTempC.Value > 0
                ? FormatTemp(_liveCpuTempC.Value, useF)
                : "--";
            FooterCpuTempValue.Foreground = _liveCpuTempC.HasValue && _liveCpuTempC.Value > 0
                ? ResolveTempBrush(_liveCpuTempC.Value, isCpu: true)
                : ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 160, 160, 175));

            FooterGpuTempValue.Text = _liveGpuTempC.HasValue && _liveGpuTempC.Value > 0
                ? FormatTemp(_liveGpuTempC.Value, useF)
                : "--";
            FooterGpuTempValue.Foreground = _liveGpuTempC.HasValue && _liveGpuTempC.Value > 0
                ? ResolveTempBrush(_liveGpuTempC.Value, isCpu: false, _gpuName)
                : ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 160, 160, 175));

            FooterCpuUtilValue.Text = $"{Math.Clamp(snapshot.CpuUsagePercent, 0, 100):F0}%";
            UpdateReferenceTempButtonLabels(useF);

            if (state is not null)
            {
                if (state.BypassIrSensor != _bypassIrSensor)
                {
                    _suppressUiEvents = true;
                    _bypassIrSensor = state.BypassIrSensor;
                    if (IrBypassToggle is not null) IrBypassToggle.IsOn = _bypassIrSensor;
                    if (_bypassIrSensor && _referenceTemp == FanReferenceTemp.Ir)
                    {
                        _referenceTemp = FanReferenceTemp.Cpu;
                    }
                    _suppressUiEvents = false;
                    UpdateThermalControlVisuals();
                }

                int prevPurge = _purgeRemainingSeconds;
                _purgeRemainingSeconds = state.FanPurgeRemainingSeconds;
                if (prevPurge != _purgeRemainingSeconds || (prevPurge > 0 && _purgeRemainingSeconds == 0))
                {
                    if (_thermalMode != state.ThermalMode)
                    {
                        _thermalMode = state.ThermalMode;
                        UpdateThermalControlVisuals();
                    }

                    if (_cpuVendor == CpuVendor.Amd)
                    {
                        UpdateRyzenTuningVisuals(state);
                    }
                    UpdateMaxFanPurgeButtonVisual();
                }

                if (!_isSendingThermal && !_cpuPowerDebounceTimer.IsEnabled)
                {
                    if (_powerMode != state.PowerMode)
                    {
                        _powerMode = state.PowerMode;
                        UpdatePowerCardVisuals();
                    }

                    if (_thermalMode != state.ThermalMode)
                    {
                        _thermalMode = state.ThermalMode;
                        UpdateThermalControlVisuals();
                    }

                    if (_cpuVendor == CpuVendor.Amd)
                    {
                        UpdateRyzenTuningVisuals(state);
                    }

                    int expectedBoostIdx = (int)state.CpuBoostMode switch
                    {
                        0 => 1,
                        1 => 2,
                        3 => 3,
                        2 => 4,
                        4 => 5,
                        _ => 0
                    };
                    if (CpuBoostModeCombo is not null && !CpuBoostModeCombo.IsDropDownOpen && CpuBoostModeCombo.SelectedIndex != expectedBoostIdx)
                    {
                        _suppressUiEvents = true;
                        try
                        {
                            CpuBoostModeCombo.SelectedIndex = expectedBoostIdx;
                        }
                        finally
                        {
                            _suppressUiEvents = false;
                        }
                        UpdateCpuBoostDescription();
                    }
                }

                ThermalFanReadoutText.Text = state.CurrentFanRpms.Count > 0
                    ? $"{MainWindow.Loc("Perf_LiveFans", "Live fans:")} {string.Join(" / ", state.CurrentFanRpms.Select(r => $"{r} RPM"))}"
                    : MainWindow.Loc("Perf_LiveFansUnknown", "Live fans: -- RPM");

                ServiceStatusBannerText.Text = string.IsNullOrWhiteSpace(state.LastWmiError)
                    ? MainWindow.Loc("Vitals_ServiceConnected", "Hardware service: connected")
                    : state.LastWmiError;
                UpdateCpuPowerLimitBadge(state);
            }
            else
            {
                ThermalFanReadoutText.Text = MainWindow.Loc("Perf_LiveFansUnknown", "Live fans: -- RPM");
                ServiceStatusBannerText.Text = MainWindow.Loc("Perf_ServiceOffline", "Service offline");
            }

            if (!_isDraggingNode)
            {
                UpdateLiveCrosshairOverlay();
            }
        }
        catch
        {
            // Keep UI alive if telemetry sampling fails transiently.
        }
    }

    private async void PowerModeCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
        {
            return;
        }

        _powerMode = tag switch
        {
            "Eco" => OmenPowerMode.Eco,
            "Performance" => OmenPowerMode.Performance,
            _ => OmenPowerMode.Balanced
        };

        UpdatePowerCardVisuals();
        await SendPowerModeAsync();
    }

    private async void DynamicPowerToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        await SendPowerModeAsync();
    }

    private async void IrBypassToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        _bypassIrSensor = IrBypassToggle.IsOn;
        bool switchedFromIr = false;
        if (_bypassIrSensor)
        {
            _liveIrTempC = null;
            if (_referenceTemp == FanReferenceTemp.Ir)
            {
                _referenceTemp = FanReferenceTemp.Cpu;
                switchedFromIr = true;
            }
        }

        UpdateThermalControlVisuals();
        RedrawFanCurve();

        (bool success, string? error) = await AppServiceLocator.PipeClient.SetIrSensorBypassAsync(_bypassIrSensor);
        if (!success && !string.IsNullOrWhiteSpace(error))
        {
            ServiceStatusBannerText.Text = error;
            return;
        }

        if (switchedFromIr && _dynamicFanCurveEnabled)
        {
            await SendThermalControlAsync();
        }

        if (success && _bypassIrSensor)
        {
            ServiceStateDto? updated = await AppServiceLocator.PipeClient.GetStateAsync();
            if (updated?.PendingRebootForMux == true && XamlRoot is not null)
            {
                ContentDialog dialog = new()
                {
                    XamlRoot = XamlRoot,
                    Title = MainWindow.Loc("Graphics_RestartDialogTitle", "Restart Required"),
                    Content = MainWindow.Loc(
                        "Perf_IrBypassDiscreteRebootBody",
                        "IR Sensor Bypass enforces Discrete Graphics to avoid Hybrid MUX issues on the embedded controller. Your PC must restart for the graphics switch to take effect. Restart now?"),
                    PrimaryButtonText = MainWindow.Loc("Graphics_RestartNow", "Restart Now"),
                    CloseButtonText = MainWindow.Loc("Graphics_RestartLater", "Restart Later"),
                    DefaultButton = ContentDialogButton.Close
                };

                ContentDialogResult res = await dialog.ShowAsync();
                if (res == ContentDialogResult.Primary)
                {
                    await AppServiceLocator.PipeClient.RebootSystemAsync();
                }
            }
        }
    }

    private async void AutoPolicyToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        await SendPowerModeAsync();
    }

    private async Task SendPowerModeAsync()
    {
        SetPowerModeRequest req = new()
        {
            PowerMode = _powerMode,
            DynamicPowerEnabled = DynamicPowerToggle.IsOn,
            BypassIrSensor = IrBypassToggle.IsOn,
            AutoEcoOnBattery = AutoEcoBatteryToggle.IsOn,
            AutoPerformanceOnGame = AutoPerfGameToggle.IsOn,
            Win11PowerModeSync = Win11PowerSyncToggle.IsOn
        };

        (bool success, string? error) = await AppServiceLocator.PipeClient.SetPowerModeAsync(req);
        if (!success && !string.IsNullOrWhiteSpace(error))
        {
            ServiceStatusBannerText.Text = error;
        }
    }

    private async void ThermalModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
        {
            return;
        }

        if (_purgeRemainingSeconds > 0)
        {
            await AppServiceLocator.PipeClient.StopFanPurgeAsync(restorePreviousMode: false);
            _purgeRemainingSeconds = 0;
            UpdateMaxFanPurgeButtonVisual();
        }

        _thermalMode = tag switch
        {
            "Max" => OmenThermalMode.Max,
            "Quiet" => OmenThermalMode.Quiet,
            "Manual" => OmenThermalMode.Manual,
            _ => OmenThermalMode.Auto
        };

        if (_thermalMode != OmenThermalMode.Manual && _dynamicFanCurveEnabled)
        {
            _suppressUiEvents = true;
            _dynamicFanCurveEnabled = false;
            DynamicFanCurveCheckBox.IsChecked = false;
            _suppressUiEvents = false;
        }

        UpdateThermalControlVisuals();
        RedrawFanCurve();
        await SendThermalControlAsync();
    }

    private void ManualFanSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        _manualFanPercent = (int)Math.Round(e.NewValue);
        if (FanSliderValueText is not null)
        {
            FanSliderValueText.Text = $"{_manualFanPercent}%";
        }

        if (_suppressUiEvents)
        {
            return;
        }

        _thermalMode = OmenThermalMode.Manual;
        _dynamicFanCurveEnabled = false;
        if (!_independentFanControl)
        {
            _manualFan2Percent = _manualFanPercent;
            _suppressUiEvents = true;
            if (ManualFan2Slider is not null) ManualFan2Slider.Value = _manualFan2Percent;
            if (Fan2SliderValueText is not null) Fan2SliderValueText.Text = $"{_manualFan2Percent}%";
            _suppressUiEvents = false;
        }
        _suppressUiEvents = true;
        if (DynamicFanCurveCheckBox is not null) DynamicFanCurveCheckBox.IsChecked = false;
        _suppressUiEvents = false;

        UpdateThermalControlVisuals();
        _fanSliderDebounceTimer.Stop();
        _fanSliderDebounceTimer.Start();
    }

    private async void ManualFanSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        _fanSliderDebounceTimer.Stop();
        _thermalMode = OmenThermalMode.Manual;
        _dynamicFanCurveEnabled = false;
        if (!_independentFanControl)
        {
            _manualFan2Percent = _manualFanPercent;
            _suppressUiEvents = true;
            ManualFan2Slider.Value = _manualFan2Percent;
            Fan2SliderValueText.Text = $"{_manualFan2Percent}%";
            _suppressUiEvents = false;
        }
        _suppressUiEvents = true;
        DynamicFanCurveCheckBox.IsChecked = false;
        _suppressUiEvents = false;

        UpdateThermalControlVisuals();
        RedrawFanCurve();
        await SendThermalControlAsync();
    }

    private void ManualFan2Slider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        _manualFan2Percent = (int)Math.Round(e.NewValue);
        if (Fan2SliderValueText is not null)
        {
            Fan2SliderValueText.Text = $"{_manualFan2Percent}%";
        }

        if (_suppressUiEvents)
        {
            return;
        }

        _thermalMode = OmenThermalMode.Manual;
        _dynamicFanCurveEnabled = false;
        _independentFanControl = true;
        _suppressUiEvents = true;
        if (IndependentFanCheckBox is not null) IndependentFanCheckBox.IsChecked = true;
        if (DynamicFanCurveCheckBox is not null) DynamicFanCurveCheckBox.IsChecked = false;
        _suppressUiEvents = false;

        UpdateThermalControlVisuals();
        _fanSliderDebounceTimer.Stop();
        _fanSliderDebounceTimer.Start();
    }

    private async void ManualFan2Slider_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        _fanSliderDebounceTimer.Stop();
        _thermalMode = OmenThermalMode.Manual;
        _dynamicFanCurveEnabled = false;
        _independentFanControl = true;
        _suppressUiEvents = true;
        IndependentFanCheckBox.IsChecked = true;
        DynamicFanCurveCheckBox.IsChecked = false;
        _suppressUiEvents = false;

        UpdateThermalControlVisuals();
        RedrawFanCurve();
        await SendThermalControlAsync();
    }

    private async void FanSliderDebounceTimer_Tick(object? sender, object e)
    {
        _fanSliderDebounceTimer.Stop();
        RedrawFanCurve();
        await SendThermalControlAsync();
    }

    private async void IndependentFanCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        _independentFanControl = IndependentFanCheckBox.IsChecked == true;
        if (_independentFanControl)
        {
            _thermalMode = OmenThermalMode.Manual;
            _dynamicFanCurveEnabled = false;
            _suppressUiEvents = true;
            DynamicFanCurveCheckBox.IsChecked = false;
            _suppressUiEvents = false;
        }
        else
        {
            _manualFan2Percent = _manualFanPercent;
            _suppressUiEvents = true;
            ManualFan2Slider.Value = _manualFan2Percent;
            Fan2SliderValueText.Text = $"{_manualFan2Percent}%";
            _suppressUiEvents = false;
        }

        UpdateThermalControlVisuals();
        RedrawFanCurve();
        await SendThermalControlAsync();
    }

    private async void DynamicFanCurveCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        _dynamicFanCurveEnabled = DynamicFanCurveCheckBox.IsChecked == true;
        if (_dynamicFanCurveEnabled)
        {
            _thermalMode = OmenThermalMode.Manual;
        }

        UpdateThermalControlVisuals();
        RedrawFanCurve();
        await SendThermalControlAsync();
    }

    private async void ReferenceTempButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
        {
            return;
        }

        FanReferenceTemp requested = tag switch
        {
            "Gpu" => FanReferenceTemp.Gpu,
            "Ir" => FanReferenceTemp.Ir,
            _ => FanReferenceTemp.Cpu
        };
        if (requested == FanReferenceTemp.Ir && _bypassIrSensor)
        {
            return;
        }

        _referenceTemp = requested;

        UpdateThermalControlVisuals();
        RedrawFanCurve();
        await SendThermalControlAsync();
    }

    private async void ResetDefaultButton_Click(object sender, RoutedEventArgs e)
    {
        LoadDefaultProfile();
        _suppressUiEvents = true;
        _powerMode = OmenPowerMode.Balanced;
        _thermalMode = OmenThermalMode.Auto;
        _dynamicFanCurveEnabled = false;
        _independentFanControl = false;
        _manualFanPercent = 50;
        _manualFan2Percent = 50;
        ManualFanSlider.Value = 50;
        FanSliderValueText.Text = "50%";
        ManualFan2Slider.Value = 50;
        Fan2SliderValueText.Text = "50%";
        IndependentFanCheckBox.IsChecked = false;
        DynamicFanCurveCheckBox.IsChecked = false;
        CpuBoostModeCombo.SelectedIndex = 0;
        MaxCpuBatterySlider.Value = 100;
        MaxCpuBatteryValueText.Text = "100%";
        CustomPowerLimitsToggle.IsOn = false;
        Pl1PowerSlider.Value = 55;
        Pl2PowerSlider.Value = 90;
        TccOffsetSlider.Value = 0;
        RyzenTuningToggle.IsOn = false;
        RyzenStapmSlider.Value = 45;
        RyzenSlowPptSlider.Value = 54;
        RyzenFastPptSlider.Value = 65;
        RyzenTctlSlider.Value = 95;
        RyzenCoSlider.Value = 0;
        _suppressUiEvents = false;

        UpdateCpuBoostDescription();
        UpdatePowerCardVisuals();
        UpdateThermalControlVisuals();
        UpdateCpuPowerLimitVisuals(null);
        UpdateRyzenTuningVisuals(null);
        RedrawFanCurve();

        (bool success, string? error) = await AppServiceLocator.PipeClient.ResetToDefaultAsync("Performance");
        if (!success && !string.IsNullOrWhiteSpace(error))
        {
            ServiceStatusBannerText.Text = error;
        }
        else
        {
            await SyncStateFromServiceAsync();
        }
    }

    private async Task SendThermalControlAsync()
    {
        if (_isSendingThermal)
        {
            _hasPendingThermalSend = true;
            return;
        }

        _isSendingThermal = true;
        try
        {
            do
            {
                _hasPendingThermalSend = false;
                SetThermalControlRequest req = new()
                {
                    ThermalMode = _thermalMode,
                    ManualFanPercent = _manualFanPercent,
                    IndependentFanControl = _independentFanControl,
                    ManualFan2Percent = _independentFanControl ? _manualFan2Percent : _manualFanPercent,
                    DynamicFanCurveEnabled = _dynamicFanCurveEnabled,
                    ReferenceTemp = (_bypassIrSensor && _referenceTemp == FanReferenceTemp.Ir) ? FanReferenceTemp.Cpu : _referenceTemp,
                    BypassIrSensor = _bypassIrSensor,
                    CustomFanCurve = CloneCurveTable(_curveTable),
                    ZeroRpmTempC = _zeroRpmTempC >= 35 ? _zeroRpmTempC : 0,
                    FanHysteresisC = Math.Clamp(_fanHysteresisC, 1, 8),
                    EwmaRampUp = Math.Clamp(_ewmaRampUp, 0.15, 0.80),
                    EwmaRampDown = Math.Clamp(_ewmaRampDown, 0.10, 0.60)
                };

                (bool success, string? error) = await AppServiceLocator.PipeClient.SetThermalControlAsync(req);
                if (!success && !string.IsNullOrWhiteSpace(error))
                {
                    ServiceStatusBannerText.Text = error;
                }
            }
            while (_hasPendingThermalSend);
        }
        finally
        {
            _isSendingThermal = false;
        }
    }

    private void FanCurveCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawFanCurve();

    private void FanCurveCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        List<FanCurvePointDto> points = GetActiveCurvePoints();
        if (points.Count == 0 || FanCurveCanvas.ActualWidth <= PlotLeft + PlotRightMargin)
        {
            return;
        }

        PointerPoint ptr = e.GetCurrentPoint(FanCurveCanvas);
        if (!ptr.Properties.IsLeftButtonPressed)
        {
            return;
        }

        Point pos = ptr.Position;
        int closestIdx = FindClosestPointIndex(points, pos);
        if (closestIdx < 0)
        {
            return;
        }

        _isDraggingNode = true;
        _activeNodeIndex = closestIdx;
        _hoveredNodeIndex = closestIdx;
        FanCurveCanvas.CapturePointer(e.Pointer);

        // Immediately ensure Manual + Dynamic fan curve is enabled when user edits the graph.
        if (_thermalMode != OmenThermalMode.Manual || !_dynamicFanCurveEnabled)
        {
            _suppressUiEvents = true;
            _thermalMode = OmenThermalMode.Manual;
            _dynamicFanCurveEnabled = true;
            DynamicFanCurveCheckBox.IsChecked = true;
            _suppressUiEvents = false;
            UpdateThermalControlVisuals();
        }

        UpdateNodeFromPointerY(points, _activeNodeIndex, pos.Y);
        RedrawFanCurve();
    }

    private void FanCurveCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        List<FanCurvePointDto> points = GetActiveCurvePoints();
        if (points.Count == 0)
        {
            return;
        }

        Point pos = e.GetCurrentPoint(FanCurveCanvas).Position;
        if (_isDraggingNode && _activeNodeIndex >= 0 && _activeNodeIndex < points.Count)
        {
            UpdateNodeFromPointerY(points, _activeNodeIndex, pos.Y);
            RedrawFanCurve();
            return;
        }

        int hover = FindClosestPointIndex(points, pos, maxDistancePx: 20.0);
        if (hover != _hoveredNodeIndex)
        {
            _hoveredNodeIndex = hover;
            RedrawFanCurve();
        }
    }

    private async void FanCurveCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingNode)
        {
            return;
        }

        _isDraggingNode = false;
        _activeNodeIndex = -1;
        FanCurveCanvas.ReleasePointerCaptures();
        RedrawFanCurve();
        await SendThermalControlAsync();
    }

    private void FanCurveCanvas_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingNode && _hoveredNodeIndex != -1)
        {
            _hoveredNodeIndex = -1;
            HoveredNodeInfoText.Text = string.Empty;
            RedrawFanCurve();
        }
    }

    private void UpdateNodeFromPointerY(List<FanCurvePointDto> points, int index, double pointerY)
    {
        (int minKrpm, int maxKrpm) = GetPointBounds(index, points.Count);
        (int axisMinKrpm, int axisMaxKrpm) = GetCurveAxisKrpmRange();

        double plotHeight = Math.Max(40, FanCurveCanvas.ActualHeight - PlotTop - PlotBottomMargin);
        double normalized = 1.0 - Math.Clamp((pointerY - PlotTop) / plotHeight, 0.0, 1.0);
        int rawKrpm = (int)Math.Round(axisMinKrpm + normalized * (axisMaxKrpm - axisMinKrpm));
        int clamped = Math.Clamp(rawKrpm, minKrpm, maxKrpm);

        points[index] = new FanCurvePointDto(points[index].TemperatureC, clamped);
    }

    private int FindClosestPointIndex(List<FanCurvePointDto> points, Point pos, double maxDistancePx = 9999.0)
    {
        (int minTemp, int maxTemp) = GetCurveTempRange(points);
        (int minKrpm, int maxKrpm) = GetCurveAxisKrpmRange();

        int bestIdx = -1;
        double bestDist = double.MaxValue;

        for (int i = 0; i < points.Count; i++)
        {
            Point nodePos = CurvePointToCanvas(points[i], minTemp, maxTemp, minKrpm, maxKrpm);
            double dx = nodePos.X - pos.X;
            double dy = nodePos.Y - pos.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist < bestDist && dist <= maxDistancePx)
            {
                bestDist = dist;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    private void RedrawFanCurve()
    {
        if (FanCurveCanvas is null)
        {
            return;
        }

        double width = FanCurveCanvas.ActualWidth;
        double height = FanCurveCanvas.ActualHeight;
        if (width < PlotLeft + PlotRightMargin + 40 || height < PlotTop + PlotBottomMargin + 40)
        {
            return;
        }

        FanCurveCanvas.Children.Clear();

        List<FanCurvePointDto> points = GetActiveCurvePoints();
        if (points.Count == 0)
        {
            return;
        }

        (int minTemp, int maxTemp) = GetCurveTempRange(points);
        (int minKrpm, int maxKrpm) = GetCurveAxisKrpmRange();

        double plotWidth = width - PlotLeft - PlotRightMargin;
        double plotHeight = height - PlotTop - PlotBottomMargin;

        Brush gridBrush = ResolveBrush("OmenGridLineBrush", Color.FromArgb(40, 255, 255, 255));
        Brush mutedTextBrush = ResolveBrush("OmenMutedTextBrush", Color.FromArgb(255, 130, 130, 148));
        Brush accentBrush = MainWindow.CreateAccentGradientBrush();
        Brush secondaryBrush = ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 170, 170, 185));

        // Horizontal grid + Y-axis labels (Min .. Max krpm)
        const int yTicks = 4;
        for (int t = 0; t <= yTicks; t++)
        {
            double frac = t / (double)yTicks;
            double y = PlotTop + plotHeight * (1.0 - frac);
            double krpmVal = (minKrpm + (maxKrpm - minKrpm) * frac) / 10.0;

            Line hLine = new()
            {
                X1 = PlotLeft,
                Y1 = y,
                X2 = PlotLeft + plotWidth,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1
            };
            FanCurveCanvas.Children.Add(hLine);

            string yText = t == 0
                ? $"Min ({krpmVal:F1})"
                : t == yTicks
                    ? $"{MainWindow.Loc("Thermal_Max", "Max")} ({krpmVal:F1})"
                    : $"{krpmVal:F1}k";

            TextBlock label = new()
            {
                Text = yText,
                FontSize = 10,
                Foreground = mutedTextBrush
            };
            Canvas.SetLeft(label, 2);
            Canvas.SetTop(label, y - 7);
            FanCurveCanvas.Children.Add(label);
        }

        // Vertical grid + X-axis temperature labels
        bool useF = AppServiceLocator.Preferences.UseFahrenheit;
        foreach (FanCurvePointDto pt in points)
        {
            Point canvasPt = CurvePointToCanvas(pt, minTemp, maxTemp, minKrpm, maxKrpm);
            Line vLine = new()
            {
                X1 = canvasPt.X,
                Y1 = PlotTop,
                X2 = canvasPt.X,
                Y2 = PlotTop + plotHeight,
                Stroke = gridBrush,
                StrokeThickness = 1
            };
            FanCurveCanvas.Children.Add(vLine);

            string xText = useF
                ? $"{Math.Round((pt.TemperatureC * 9.0 / 5.0) + 32.0):F0}°F"
                : $"{pt.TemperatureC}°C";

            TextBlock xLabel = new()
            {
                Text = xText,
                FontSize = 10,
                Foreground = mutedTextBrush
            };
            Canvas.SetLeft(xLabel, canvasPt.X - 14);
            Canvas.SetTop(xLabel, PlotTop + plotHeight + 8);
            FanCurveCanvas.Children.Add(xLabel);
        }

        // Lower/Upper Safe Boundary Shading from Roaree JSON
        Polygon boundPoly = new()
        {
            Fill = new SolidColorBrush(Color.FromArgb(24, 229, 36, 59))
        };
        for (int i = 0; i < points.Count; i++)
        {
            (_, int upper) = GetPointBounds(i, points.Count);
            Point topPt = CurvePointToCanvas(new FanCurvePointDto(points[i].TemperatureC, upper), minTemp, maxTemp, minKrpm, maxKrpm);
            boundPoly.Points.Add(topPt);
        }
        for (int i = points.Count - 1; i >= 0; i--)
        {
            (int lower, _) = GetPointBounds(i, points.Count);
            Point botPt = CurvePointToCanvas(new FanCurvePointDto(points[i].TemperatureC, lower), minTemp, maxTemp, minKrpm, maxKrpm);
            boundPoly.Points.Add(botPt);
        }
        FanCurveCanvas.Children.Add(boundPoly);

        // Main Fan Curve Polyline
        Polyline curveLine = new()
        {
            Stroke = _dynamicFanCurveEnabled ? accentBrush : secondaryBrush,
            StrokeThickness = 2.5
        };

        for (int i = 0; i < points.Count; i++)
        {
            curveLine.Points.Add(CurvePointToCanvas(points[i], minTemp, maxTemp, minKrpm, maxKrpm));
        }
        FanCurveCanvas.Children.Add(curveLine);

        // Interactive Node Handles
        bool anyHighlighted = false;
        for (int i = 0; i < points.Count; i++)
        {
            Point nodePos = CurvePointToCanvas(points[i], minTemp, maxTemp, minKrpm, maxKrpm);
            bool isHighlighted = i == _activeNodeIndex || i == _hoveredNodeIndex;
            double radius = isHighlighted ? 7.0 : 5.5;

            Ellipse dot = new()
            {
                Width = radius * 2,
                Height = radius * 2,
                Fill = _dynamicFanCurveEnabled ? accentBrush : secondaryBrush,
                Stroke = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                StrokeThickness = isHighlighted ? 2.5 : 1.5
            };
            Canvas.SetLeft(dot, nodePos.X - radius);
            Canvas.SetTop(dot, nodePos.Y - radius);
            FanCurveCanvas.Children.Add(dot);

            if (isHighlighted)
            {
                anyHighlighted = true;
                HoveredNodeInfoText.Text = $"{FormatTemp(points[i].TemperatureC, useF)} → {points[i].SpeedKrpm * 100} RPM ({points[i].SpeedKrpm / 10.0:F1} krpm)";
            }
        }

        UpdateLiveCrosshairOverlay(skipInfoText: anyHighlighted);
    }

    private void UpdateLiveCrosshairOverlay(bool skipInfoText = false)
    {
        if (FanCurveOverlayCanvas is null || FanCurveCanvas is null)
        {
            return;
        }

        double width = FanCurveCanvas.ActualWidth;
        double height = FanCurveCanvas.ActualHeight;
        List<FanCurvePointDto> points = GetActiveCurvePoints();
        if (width < PlotLeft + PlotRightMargin + 40 || height < PlotTop + PlotBottomMargin + 40 || points.Count == 0)
        {
            return;
        }

        if (_liveCrosshairLine is null || _liveOperatingDot is null || FanCurveOverlayCanvas.Children.Count < 2)
        {
            FanCurveOverlayCanvas.Children.Clear();
            Brush liveBrush = ResolveBrush("OmenStatusNormalBrush", Color.FromArgb(255, 61, 213, 152));
            _liveCrosshairLine = new Line
            {
                Stroke = liveBrush,
                StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 4, 3 },
                Visibility = Visibility.Collapsed
            };
            _liveOperatingDot = new Ellipse
            {
                Width = 9,
                Height = 9,
                Fill = liveBrush,
                Stroke = new SolidColorBrush(Color.FromArgb(255, 18, 18, 24)),
                StrokeThickness = 1.5,
                Visibility = Visibility.Collapsed
            };
            FanCurveOverlayCanvas.Children.Add(_liveCrosshairLine);
            FanCurveOverlayCanvas.Children.Add(_liveOperatingDot);
        }

        double? liveTemp = _referenceTemp switch
        {
            FanReferenceTemp.Gpu => _liveGpuTempC,
            FanReferenceTemp.Ir => _liveIrTempC,
            _ => _liveCpuTempC
        };

        bool hasTemp = liveTemp.HasValue && liveTemp.Value > 0;
        double liveTargetKrpm = 0;
        if (hasTemp)
        {
            (int minTemp, int maxTemp) = GetCurveTempRange(points);
            (int minKrpm, int maxKrpm) = GetCurveAxisKrpmRange();
            double plotWidth = width - PlotLeft - PlotRightMargin;
            double plotHeight = height - PlotTop - PlotBottomMargin;

            var tempsList = points.Select(p => p.TemperatureC).ToList();
            var speedsList = points.Select(p => p.SpeedKrpm).ToList();
            liveTargetKrpm = OmenDataLoader.InterpolateCurve(tempsList, speedsList, liveTemp!.Value);

            double clampedTemp = Math.Clamp(liveTemp.Value, minTemp, maxTemp);
            double xTemp = PlotLeft + ((clampedTemp - minTemp) / Math.Max(1, maxTemp - minTemp)) * plotWidth;
            double yFracLive = (liveTargetKrpm - minKrpm) / Math.Max(1.0, maxKrpm - minKrpm);
            double yLive = PlotTop + (1.0 - Math.Clamp(yFracLive, 0.0, 1.0)) * plotHeight;

            _liveCrosshairLine.X1 = xTemp;
            _liveCrosshairLine.Y1 = PlotTop;
            _liveCrosshairLine.X2 = xTemp;
            _liveCrosshairLine.Y2 = PlotTop + plotHeight;
            _liveCrosshairLine.Visibility = Visibility.Visible;

            Canvas.SetLeft(_liveOperatingDot, xTemp - 4.5);
            Canvas.SetTop(_liveOperatingDot, yLive - 4.5);
            _liveOperatingDot.Visibility = Visibility.Visible;
        }
        else
        {
            _liveCrosshairLine.Visibility = Visibility.Collapsed;
            _liveOperatingDot.Visibility = Visibility.Collapsed;
        }

        if (!skipInfoText && !_isDraggingNode && _hoveredNodeIndex < 0 && HoveredNodeInfoText is not null)
        {
            bool useF = AppServiceLocator.Preferences.UseFahrenheit;
            string refName = _referenceTemp switch
            {
                FanReferenceTemp.Gpu => "GPU",
                FanReferenceTemp.Ir => "IR",
                _ => "CPU"
            };
            if (hasTemp)
            {
                int targetKrpmInt = (int)Math.Round(liveTargetKrpm);
                HoveredNodeInfoText.Text = $"{refName}: {FormatTemp(liveTemp!.Value, useF)} → {targetKrpmInt * 100} RPM ({targetKrpmInt / 10.0:F1} krpm)";
            }
            else
            {
                HoveredNodeInfoText.Text = $"{refName}: --";
            }
        }
    }

    private Point CurvePointToCanvas(FanCurvePointDto pt, int minTemp, int maxTemp, int minKrpm, int maxKrpm)
    {
        double plotWidth = Math.Max(40, FanCurveCanvas.ActualWidth - PlotLeft - PlotRightMargin);
        double plotHeight = Math.Max(40, FanCurveCanvas.ActualHeight - PlotTop - PlotBottomMargin);

        double xFrac = (pt.TemperatureC - minTemp) / (double)Math.Max(1, maxTemp - minTemp);
        double yFrac = (pt.SpeedKrpm - minKrpm) / (double)Math.Max(1, maxKrpm - minKrpm);

        return new Point(
            PlotLeft + Math.Clamp(xFrac, 0, 1) * plotWidth,
            PlotTop + (1.0 - Math.Clamp(yFrac, 0, 1)) * plotHeight);
    }

    private List<FanCurvePointDto> GetActiveCurvePoints() => _referenceTemp switch
    {
        FanReferenceTemp.Gpu => _curveTable.GpuPoints,
        FanReferenceTemp.Ir => _curveTable.IrPoints,
        _ => _curveTable.CpuPoints
    };

    private (int MinTemp, int MaxTemp) GetCurveTempRange(List<FanCurvePointDto> points)
    {
        if (points.Count >= 2)
        {
            return (points[0].TemperatureC, points[^1].TemperatureC);
        }

        return _referenceTemp == FanReferenceTemp.Ir ? (30, 55) : (35, 90);
    }

    private (int MinKrpm, int MaxKrpm) GetCurveAxisKrpmRange() => (18, 58);

    private (int MinKrpm, int MaxKrpm) GetPointBounds(int index, int count)
    {
        List<FanCurvePointDto> activePoints = GetActiveCurvePoints();
        int tempC = index >= 0 && index < activePoints.Count ? activePoints[index].TemperatureC : 50;
        int lower = (_referenceTemp != FanReferenceTemp.Ir && tempC >= 85) ? 23 : 18;
        return (lower, 58);
    }

    private void UpdatePowerCardVisuals()
    {
        Brush accent = MainWindow.CreateAccentGradientBrush();
        Brush normalBorder = ResolveBrush("OmenCardBorderBrush", Color.FromArgb(255, 42, 42, 54));

        EcoModeCardButton.BorderBrush = _powerMode == OmenPowerMode.Eco ? accent : normalBorder;
        BalancedModeCardButton.BorderBrush = _powerMode == OmenPowerMode.Balanced ? accent : normalBorder;
        PerformanceModeCardButton.BorderBrush = _powerMode == OmenPowerMode.Performance ? accent : normalBorder;
    }

    private void UpdateReferenceTempButtonLabels(bool useFahrenheit)
    {
        if (RefCpuButton is null || RefGpuButton is null || RefIrButton is null)
        {
            return;
        }

        RefCpuButton.Content = _liveCpuTempC is > 0
            ? $"CPU ({FormatTemp(_liveCpuTempC.Value, useFahrenheit)})"
            : "CPU";
        RefGpuButton.Content = _liveGpuTempC is > 0
            ? $"GPU ({FormatTemp(_liveGpuTempC.Value, useFahrenheit)})"
            : "GPU";
        RefIrButton.Content = !_bypassIrSensor && _liveIrTempC is > 0
            ? $"IR ({FormatTemp(_liveIrTempC.Value, useFahrenheit)})"
            : "IR";
    }

    private void UpdateThermalControlVisuals()
    {
        if (ThermalMaxButton is null ||
            ThermalQuietButton is null ||
            RefCpuButton is null ||
            IndependentFanCheckBox is null ||
            Fan2SliderContainer is null)
        {
            return;
        }

        ApplySegmentState(ThermalMaxButton, _thermalMode == OmenThermalMode.Max);
        ApplySegmentState(ThermalAutoButton, _thermalMode == OmenThermalMode.Auto);
        ApplySegmentState(ThermalQuietButton, _thermalMode == OmenThermalMode.Quiet);
        ApplySegmentState(ThermalManualButton, _thermalMode == OmenThermalMode.Manual);

        if (_bypassIrSensor && _referenceTemp == FanReferenceTemp.Ir)
        {
            _referenceTemp = FanReferenceTemp.Cpu;
        }

        ApplySegmentState(RefCpuButton, _referenceTemp == FanReferenceTemp.Cpu);
        ApplySegmentState(RefGpuButton, _referenceTemp == FanReferenceTemp.Gpu);
        ApplySegmentState(RefIrButton, !_bypassIrSensor && _referenceTemp == FanReferenceTemp.Ir);
        RefIrButton.IsEnabled = !_bypassIrSensor;
        RefIrButton.Opacity = _bypassIrSensor ? 0.45 : 1.0;
        UpdateReferenceTempButtonLabels(AppServiceLocator.Preferences.UseFahrenheit);
        ToolTipService.SetToolTip(
            RefIrButton,
            _bypassIrSensor
                ? MainWindow.Loc("Perf_RefIrBypassedTooltip", "Disabled while IR Sensor Bypass is enabled.")
                : null);

        ManualFanSlider.IsEnabled = !_dynamicFanCurveEnabled;
        ManualFan2Slider.IsEnabled = !_dynamicFanCurveEnabled;
        IndependentFanCheckBox.IsEnabled = !_dynamicFanCurveEnabled;
        Fan2SliderContainer.Visibility = _independentFanControl ? Visibility.Visible : Visibility.Collapsed;
        SystemFanSliderLabel.Text = _independentFanControl
            ? MainWindow.Loc("Perf_Fan1CpuRpm", "Fan 1 — CPU (RPM)")
            : MainWindow.Loc("Perf_SystemFanRpm", "System fan (RPM)");
    }

    private static void ApplySegmentState(Button button, bool isActive)
    {
        MainWindow.ApplyGradientButtonState(
            button,
            isActive,
            ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 160, 160, 175)));
    }

    private void ApplyLocalization()
    {
        PageTitleText.Text = MainWindow.Loc("Nav_PerformanceControl", "Performance Control");
        PageSubtitleText.Text = MainWindow.Loc("Perf_Subtitle", "Power modes, dynamic power & custom thermal fan curves");
        PowerModeSectionTitle.Text = MainWindow.Loc("Perf_PowerModeUpper", "POWER MODE");

        string dynLabel = MainWindow.Loc("Perf_DynamicPower", "VICTUS Dynamic Power");
        DynamicPowerToggle.OnContent = dynLabel;
        DynamicPowerToggle.OffContent = dynLabel;
        ToolTipService.SetToolTip(
            DynamicPowerInfoButton,
            MainWindow.Loc("Perf_DynamicPowerInfoTooltip", "About VICTUS Dynamic Power"));
        DynamicPowerInfoTitleText.Text = MainWindow.Loc("Perf_DynamicPowerInfoTitle", "VICTUS Dynamic Power");
        DynamicPowerInfoDescText.Text = MainWindow.Loc(
            "Perf_DynamicPowerInfoDesc",
            "When fan control is set to Auto, Dynamic Power monitors CPU and chassis (IR) surface temperatures. Under heavy heat (chassis >= 57°C or CPU >= 93°C), it temporarily applies Cool thermal policy to reduce surface heat and thermal throttling, then restores your selected power mode once cooled (chassis <= 47°C and CPU <= 85°C).");

        string irBypassLabel = MainWindow.Loc("Perf_IrBypass", "IR Sensor Bypass (Hall-Effect Cable Removed)");
        IrBypassToggle.OnContent = irBypassLabel;
        IrBypassToggle.OffContent = irBypassLabel;
        ToolTipService.SetToolTip(
            IrBypassInfoButton,
            MainWindow.Loc("Perf_IrBypassInfoTooltip", "About IR Sensor Bypass"));
        IrBypassInfoTitleText.Text = MainWindow.Loc("Perf_IrBypassInfoTitle", "IR Sensor Bypass (Hall-Effect Fix)");
        IrBypassInfoDescText.Text = MainWindow.Loc(
            "Perf_IrBypassInfoDesc",
            "On HP Victus/OMEN models where the Hall-effect sensor board cable has been disconnected to prevent black-screen or keyboard dropouts, the chassis IR surface sensor is also disconnected and reports invalid readings. Enabling this bypass ignores the IR sensor across CPU fallback telemetry, VICTUS Dynamic Power thresholds, and custom fan curves, and locks fan curve reference temperature to CPU/GPU.");
        ToolTipService.SetToolTip(
            RefIrButton,
            _bypassIrSensor
                ? MainWindow.Loc("Perf_RefIrBypassedTooltip", "Disabled while IR Sensor Bypass is enabled.")
                : null);

        AutoPowerSettingsButton.Content = MainWindow.Loc("Perf_AutoPowerSettings", "Auto Power Mode Settings");
        FlyoutTitleText.Text = MainWindow.Loc("Perf_AutoPowerSettings", "Auto Power Mode Settings");
        AutoEcoBatteryToggle.Header = MainWindow.Loc("Perf_AutoEcoBattery", "Auto ECO on Battery");
        AutoPerfGameToggle.Header = MainWindow.Loc("Perf_AutoPerfGame", "Auto Performance on Game Launch");
        Win11PowerSyncToggle.Header = MainWindow.Loc("Perf_Win11Sync", "Sync Windows 11 Power Mode");

        EcoCardTitleText.Text = MainWindow.Loc("Mode_Eco_Upper", "ECO");
        EcoCardDescText.Text = MainWindow.Loc("Perf_EcoDesc", "Prioritizes battery life, quiet acoustics and low power draw.");
        BalancedCardTitleText.Text = MainWindow.Loc("Mode_Balanced_Upper", "BALANCED");
        BalancedCardDescText.Text = MainWindow.Loc("Perf_BalancedDesc", "Balances thermal headroom (55W PL1 / 90°C) with acoustic comfort.");
        PerformanceCardTitleText.Text = MainWindow.Loc("Mode_Performance_Upper", "PERFORMANCE");
        PerformanceCardDescText.Text = MainWindow.Loc("Perf_PerformanceDesc", "Unlocks maximum CPU/GPU boost (up to 90W PL1 / 95°C) for gaming.");

        ThermalControlTitle.Text = MainWindow.Loc("Perf_ThermalControlUpper", "THERMAL CONTROL");
        ThermalMaxButton.Content = MainWindow.Loc("Thermal_Max_Upper", "MAX");
        ThermalAutoButton.Content = MainWindow.Loc("Thermal_Auto_Upper", "AUTO");
        ThermalQuietButton.Content = MainWindow.Loc("Thermal_Quiet_Upper", "QUIET");
        ThermalManualButton.Content = MainWindow.Loc("Thermal_Manual_Upper", "MANUAL");
        ResetDefaultButton.Content = MainWindow.Loc("Common_ResetDefault", "Reset to default");
        UpdateMaxFanPurgeButtonVisual();

        SystemFanSliderLabel.Text = _independentFanControl
            ? MainWindow.Loc("Perf_Fan1CpuRpm", "Fan 1 — CPU (RPM)")
            : MainWindow.Loc("Perf_SystemFanRpm", "System fan (RPM)");
        Fan2SliderLabel.Text = MainWindow.Loc("Perf_Fan2GpuRpm", "Fan 2 — GPU (RPM)");
        FanLowLabelText.Text = MainWindow.Loc("Common_Low", "LOW");
        FanHighLabelText.Text = MainWindow.Loc("Common_High", "HIGH");
        Fan2LowLabelText.Text = MainWindow.Loc("Common_Low", "LOW");
        Fan2HighLabelText.Text = MainWindow.Loc("Common_High", "HIGH");
        IndependentFanCheckBox.Content = MainWindow.Loc("Perf_IndependentFans", "Separate Fan 1 / Fan 2");
        DynamicFanCurveCheckBox.Content = MainWindow.Loc("Perf_DynamicFanCurve", "Dynamic fan curve");
        ReferenceTempLabelText.Text = MainWindow.Loc("Perf_ReferenceTemp", "Reference Temp");
        CurveInstructionText.Text = MainWindow.Loc("Perf_CurveHint", "Click or drag nodes on the curve to customize fan speed (krpm) across temperatures.");

        FooterCpuTempLabel.Text = MainWindow.Loc("Perf_FooterCpuTemp", "CPU Temp:");
        FooterGpuTempLabel.Text = MainWindow.Loc("Perf_FooterGpuTemp", "GPU Temp:");
        FooterCpuUtilLabel.Text = MainWindow.Loc("Perf_FooterCpuUtil", "CPU Utilization:");

        PowerTuningTitleText.Text = MainWindow.Loc("Perf_PowerTuningTitle", "CPU & DISPLAY POWER TUNING");
        CpuBoostModeLabelText.Text = MainWindow.Loc("Perf_CpuBoostMode", "CPU Boost Mode");
        BoostDefaultItem.Content = MainWindow.Loc("Perf_BoostDefault", "System Default");
        BoostDisabledItem.Content = MainWindow.Loc("Perf_BoostDisabled", "Disabled");
        BoostEnabledItem.Content = MainWindow.Loc("Perf_BoostEnabled", "Enabled");
        BoostEfficientItem.Content = MainWindow.Loc("Perf_BoostEfficient", "Efficient Enabled");
        BoostAggressiveItem.Content = MainWindow.Loc("Perf_BoostAggressive", "Aggressive");
        BoostEffAggressiveItem.Content = MainWindow.Loc("Perf_BoostEffAggressive", "Efficient Aggressive");
        ToolTipService.SetToolTip(BoostDefaultItem, MainWindow.Loc("Perf_BoostDefaultDesc", "Uses the Windows power plan's default boost behavior without overriding it."));
        ToolTipService.SetToolTip(BoostDisabledItem, MainWindow.Loc("Perf_BoostDisabledDesc", "Locks CPU to base clock with Turbo Boost off. Lowest temperatures, fan noise, and power draw."));
        ToolTipService.SetToolTip(BoostEnabledItem, MainWindow.Loc("Perf_BoostEnabledDesc", "Allows Turbo Boost when workload demands it while keeping standard power and thermal scaling."));
        ToolTipService.SetToolTip(BoostEfficientItem, MainWindow.Loc("Perf_BoostEfficientDesc", "Uses Turbo Boost only when it improves energy efficiency. Great balance of performance and cooler temps."));
        ToolTipService.SetToolTip(BoostAggressiveItem, MainWindow.Loc("Perf_BoostAggressiveDesc", "Boosts to maximum Turbo frequencies as quickly and often as thermal limits allow. Best for peak gaming/burst speed, highest heat."));
        ToolTipService.SetToolTip(BoostEffAggressiveItem, MainWindow.Loc("Perf_BoostEffAggressiveDesc", "Aggressively boosts to high frequencies while respecting hardware efficiency hints. Strong performance with slightly less heat than Aggressive."));
        foreach (ComboBoxItem item in new[] { BoostDefaultItem, BoostDisabledItem, BoostEnabledItem, BoostEfficientItem, BoostAggressiveItem, BoostEffAggressiveItem })
        {
            ToolTipService.SetPlacement(item, Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Right);
        }
        UpdateCpuBoostDescription();
        MaxCpuBatteryLabelText.Text = MainWindow.Loc("Perf_MaxCpuBattery", "Max CPU State on Battery");

        string customPlLabel = MainWindow.Loc("Perf_CustomPowerLimits", "Custom CPU Power Limits (PL1 / PL2)");
        CustomPowerLimitsToggle.OnContent = customPlLabel;
        CustomPowerLimitsToggle.OffContent = customPlLabel;
        Pl1LabelText.Text = MainWindow.Loc("Perf_Pl1Label", "PL1 (Sustained)");
        Pl2LabelText.Text = MainWindow.Loc("Perf_Pl2Label", "PL2 (Short Boost)");
        TccOffsetLabelText.Text = MainWindow.Loc("Perf_TccOffsetLabel", "TCC Offset");
        UpdateCpuPowerLimitVisuals(null);

        string ryzenLabel = MainWindow.Loc("Perf_RyzenTuningToggle", "AMD Ryzen SMU Power & Curve Tuning");
        RyzenTuningToggle.OnContent = ryzenLabel;
        RyzenTuningToggle.OffContent = ryzenLabel;
        RyzenStapmLabelText.Text = MainWindow.Loc("Perf_RyzenStapmLabel", "STAPM (Sustained)");
        RyzenSlowPptLabelText.Text = MainWindow.Loc("Perf_RyzenSlowPptLabel", "Slow PPT (Sustained)");
        RyzenFastPptLabelText.Text = MainWindow.Loc("Perf_RyzenFastPptLabel", "Fast PPT (Boost)");
        RyzenTctlLabelText.Text = MainWindow.Loc("Perf_RyzenTctlLabel", "Tctl Thermal Limit");
        RyzenCoLabelText.Text = MainWindow.Loc("Perf_RyzenCoLabel", "Curve Optimizer (All-Core)");
        UpdateRyzenTuningVisuals(AppServiceLocator.TelemetryHub.LatestFrame?.ServiceState);

        string arrLabel = MainWindow.Loc("Perf_AutoRefreshRate", "Auto Refresh Rate (AC vs. Battery)");
        AutoRefreshRateToggle.OnContent = arrLabel;
        AutoRefreshRateToggle.OffContent = arrLabel;
        AcRefreshRateCombo.Header = MainWindow.Loc("Perf_RefreshAcHeader", "AC");
        BatteryRefreshRateCombo.Header = MainWindow.Loc("Perf_RefreshBatteryHeader", "Battery");

        string winKeyLabel = MainWindow.Loc("Perf_WinKeyLock", "Windows Key Lock (Game Mode)");
        WinKeyLockToggle.OnContent = winKeyLabel;
        WinKeyLockToggle.OffContent = winKeyLabel;

        QuickProfilesTitleText.Text = MainWindow.Loc("Perf_QuickProfilesTitle", "QUICK PROFILES & CUSTOM PRESETS");
        SavePresetButton.Content = MainWindow.Loc("Perf_SavePresetBtn", "Save Current");
        AdvancedThermalExpanderHeader.Text = MainWindow.Loc("Perf_AdvancedThermalExpander", "Advanced Fan Hysteresis & Zero-RPM Control");
        ZeroRpmLabelText.Text = MainWindow.Loc("Perf_ZeroRpmLabel", "Zero-RPM Fan Stop Temp");
        HysteresisLabelText.Text = MainWindow.Loc("Perf_HysteresisLabel", "Thermal Hysteresis (°C)");
        RampUpLabelText.Text = MainWindow.Loc("Perf_RampUpLabel", "EWMA Ramp-Up Gain");
        RampDownLabelText.Text = MainWindow.Loc("Perf_RampDownLabel", "EWMA Ramp-Down Gain");
        ApplyAdvancedThermalButton.Content = MainWindow.Loc("Perf_ApplyAdvancedThermalBtn", "Apply Curve Tuning");
        UpdateAdvancedThermalLabels();

        GpuTuningTitleText.Text = MainWindow.Loc("Perf_GpuTuningTitle", "NVIDIA dGPU CLOCK & POWER TUNING (NVML)");
        WakeGpuButton.Content = MainWindow.Loc("Perf_GpuWakeBtn", "Wake & Refresh dGPU");
        GpuCoreOffsetLabelText.Text = MainWindow.Loc("Perf_GpuCoreOffsetLabel", "Core Clock Offset (MHz)");
        GpuMemOffsetLabelText.Text = MainWindow.Loc("Perf_GpuMemOffsetLabel", "Memory Clock Offset (MHz)");
        GpuPowerLimitLabelText.Text = MainWindow.Loc("Perf_GpuPowerLimitLabel", "GPU Power Limit (W)");
        ApplyGpuTuningButton.Content = MainWindow.Loc("Perf_GpuApplyBtn", "Apply GPU Tuning");
        ResetGpuTuningButton.Content = MainWindow.Loc("Perf_GpuResetBtn", "Reset GPU Offsets");
        BiosSwitchesTitleText.Text = MainWindow.Loc("Perf_BiosSwitchesTitle", "HP BIOS HARDWARE SWITCHES");

        SyncRefreshRateControls();
    }

    private void SyncRefreshRateControls()
    {
        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            var prefs = AppServiceLocator.Preferences;
            AutoRefreshRateToggle.IsOn = prefs.AutoRefreshRateEnabled;
            WinKeyLockToggle.IsOn = prefs.WinKeyLockEnabled;

            int currentHz = AppServiceLocator.DisplayRefreshRate.GetCurrentRefreshRateHz();
            CurrentRefreshRateBadgeText.Text = currentHz > 0
                ? string.Format(MainWindow.Loc("Perf_CurrentHzFormat", "Display: {0} Hz"), currentHz)
                : string.Empty;

            List<int> rates = AppServiceLocator.DisplayRefreshRate.GetSupportedRefreshRates();
            if (AcRefreshRateCombo.Items.Count == 0)
            {
                AcRefreshRateCombo.Items.Add(new ComboBoxItem { Tag = 0, Content = MainWindow.Loc("Perf_RefreshAutoMax", "Auto (Max)") });
                BatteryRefreshRateCombo.Items.Add(new ComboBoxItem { Tag = 0, Content = MainWindow.Loc("Perf_RefreshAutoMin", "Auto (Min)") });
                foreach (int hz in rates)
                {
                    AcRefreshRateCombo.Items.Add(new ComboBoxItem { Tag = hz, Content = $"{hz} Hz" });
                    BatteryRefreshRateCombo.Items.Add(new ComboBoxItem { Tag = hz, Content = $"{hz} Hz" });
                }
            }
            else
            {
                if (AcRefreshRateCombo.Items[0] is ComboBoxItem acAutoItem)
                {
                    acAutoItem.Content = MainWindow.Loc("Perf_RefreshAutoMax", "Auto (Max)");
                }
                if (BatteryRefreshRateCombo.Items.Count > 0 && BatteryRefreshRateCombo.Items[0] is ComboBoxItem batAutoItem)
                {
                    batAutoItem.Content = MainWindow.Loc("Perf_RefreshAutoMin", "Auto (Min)");
                }
            }

            SelectHzComboItem(AcRefreshRateCombo, prefs.AcRefreshRateHz);
            SelectHzComboItem(BatteryRefreshRateCombo, prefs.BatteryRefreshRateHz);
            AcRefreshRateCombo.IsEnabled = prefs.AutoRefreshRateEnabled;
            BatteryRefreshRateCombo.IsEnabled = prefs.AutoRefreshRateEnabled;
        }
        finally
        {
            _suppressUiEvents = prevSuppress;
        }
    }

    private static void SelectHzComboItem(ComboBox combo, int targetHz)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem { Tag: int hz } && hz == targetHz)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private void UpdateCpuBoostDescription(string? overrideTag = null)
    {
        if (CpuBoostModeDescText is null)
        {
            return;
        }

        string tag = overrideTag
            ?? (CpuBoostModeCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString()
            ?? "-1";

        (string modeTitle, string desc) = tag switch
        {
            "0" => (
                MainWindow.Loc("Perf_BoostDisabled", "Disabled"),
                MainWindow.Loc("Perf_BoostDisabledDesc", "Locks CPU to base clock with Turbo Boost off. Lowest temperatures, fan noise, and power draw.")),
            "1" => (
                MainWindow.Loc("Perf_BoostEnabled", "Enabled"),
                MainWindow.Loc("Perf_BoostEnabledDesc", "Allows Turbo Boost when workload demands it while keeping standard power and thermal scaling.")),
            "3" => (
                MainWindow.Loc("Perf_BoostEfficient", "Efficient Enabled"),
                MainWindow.Loc("Perf_BoostEfficientDesc", "Uses Turbo Boost only when it improves energy efficiency. Great balance of performance and cooler temps.")),
            "2" => (
                MainWindow.Loc("Perf_BoostAggressive", "Aggressive"),
                MainWindow.Loc("Perf_BoostAggressiveDesc", "Boosts to maximum Turbo frequencies as quickly and often as thermal limits allow. Best for peak gaming/burst speed, highest heat.")),
            "4" => (
                MainWindow.Loc("Perf_BoostEffAggressive", "Efficient Aggressive"),
                MainWindow.Loc("Perf_BoostEffAggressiveDesc", "Aggressively boosts to high frequencies while respecting hardware efficiency hints. Strong performance with slightly less heat than Aggressive.")),
            _ => (
                MainWindow.Loc("Perf_BoostDefault", "System Default"),
                MainWindow.Loc("Perf_BoostDefaultDesc", "Uses the Windows power plan's default boost behavior without overriding it."))
        };

        if (CpuBoostModeSelectedTitleText is not null)
        {
            CpuBoostModeSelectedTitleText.Text = modeTitle;
        }
        CpuBoostModeDescText.Text = desc;
    }

    private void BoostModeItem_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is ComboBoxItem item && item.Tag is not null)
        {
            UpdateCpuBoostDescription(item.Tag.ToString());
        }
    }

    private void BoostModeItem_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is ComboBoxItem item && item.Tag is not null)
        {
            UpdateCpuBoostDescription(item.Tag.ToString());
        }
    }

    private void CpuBoostModeCombo_DropDownClosed(object sender, object e)
    {
        UpdateCpuBoostDescription();
    }

    private async void CpuBoostModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateCpuBoostDescription();

        if (_suppressUiEvents)
        {
            return;
        }

        await SendCpuPowerTuningAsync();
    }

    private void MaxCpuBatterySlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (MaxCpuBatteryValueText is not null)
        {
            MaxCpuBatteryValueText.Text = $"{(int)Math.Round(e.NewValue)}%";
        }
    }

    private async void MaxCpuBatterySlider_Commit(object sender, PointerRoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        await SendCpuPowerTuningAsync();
    }

    private async Task SendCpuPowerTuningAsync()
    {
        CpuBoostMode boost = CpuBoostMode.SystemDefault;
        if (CpuBoostModeCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            int.TryParse(tag, out int boostVal) &&
            Enum.IsDefined(typeof(CpuBoostMode), boostVal))
        {
            boost = (CpuBoostMode)boostVal;
        }

        int maxBattery = Math.Clamp((int)Math.Round(MaxCpuBatterySlider.Value), 50, 100);
        int pl1 = Math.Clamp((int)Math.Round(Pl1PowerSlider.Value), 15, 140);
        int pl2 = Math.Max(pl1, Math.Clamp((int)Math.Round(Pl2PowerSlider.Value), 25, 175));
        int tcc = Math.Clamp((int)Math.Round(TccOffsetSlider.Value), 0, 35);

        bool isAmd = _cpuVendor == CpuVendor.Amd;
        int stapm = Math.Clamp((int)Math.Round(RyzenStapmSlider.Value), 15, 100);
        int slowPpt = Math.Clamp(Math.Max(stapm, (int)Math.Round(RyzenSlowPptSlider.Value)), 15, 120);
        int fastPpt = Math.Clamp(Math.Max(slowPpt, (int)Math.Round(RyzenFastPptSlider.Value)), 20, 140);
        int tctl = Math.Clamp((int)Math.Round(RyzenTctlSlider.Value), 65, 100);
        int co = Math.Clamp((int)Math.Round(RyzenCoSlider.Value), -30, 0);

        var (ok, err) = await AppServiceLocator.PipeClient.SetCpuPowerTuningAsync(new SetCpuPowerTuningRequest
        {
            CpuBoostMode = boost,
            MaxCpuStateOnBatteryPercent = maxBattery,
            CustomPowerLimitsEnabled = !isAmd && CustomPowerLimitsToggle.IsOn,
            Pl1Watts = isAmd ? null : pl1,
            Pl2Watts = isAmd ? null : pl2,
            TccOffsetC = isAmd ? null : tcc,
            RyzenTuningEnabled = isAmd ? RyzenTuningToggle.IsOn : null,
            RyzenStapmWatts = isAmd ? stapm : null,
            RyzenSlowPptWatts = isAmd ? slowPpt : null,
            RyzenFastPptWatts = isAmd ? fastPpt : null,
            RyzenTctlTempC = isAmd ? tctl : null,
            RyzenCurveOptimizerAllCore = isAmd ? co : null
        });

        if (!ok && !string.IsNullOrWhiteSpace(err))
        {
            ServiceStatusBannerText.Text = err;
        }
    }

    private async void CustomPowerLimitsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        UpdateCpuPowerLimitVisuals(null);
        await SendCpuPowerTuningAsync();
    }

    private static CpuVendor DetectLocalCpuVendor()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? vendor = key?.GetValue("VendorIdentifier")?.ToString();
            string? name = key?.GetValue("ProcessorNameString")?.ToString();
            if (!string.IsNullOrWhiteSpace(vendor))
            {
                if (vendor.Contains("AuthenticAMD", StringComparison.OrdinalIgnoreCase)) return CpuVendor.Amd;
                if (vendor.Contains("GenuineIntel", StringComparison.OrdinalIgnoreCase)) return CpuVendor.Intel;
            }
            if (!string.IsNullOrWhiteSpace(name))
            {
                if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("Ryzen", StringComparison.OrdinalIgnoreCase)) return CpuVendor.Amd;
                if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return CpuVendor.Intel;
            }
        }
        catch
        {
        }
        return CpuVendor.Unknown;
    }

    private void UpdateCpuVendorPanels(HardwareCapabilitiesDto? caps)
    {
        if (caps is not null)
        {
            if (caps.CpuVendor != CpuVendor.Unknown)
            {
                _cpuVendor = caps.CpuVendor;
            }
            _supportsRyzenSmu = caps.SupportsRyzenSmuTuning;
            _supportsRyzenCo = caps.SupportsRyzenCurveOptimizer;
            _ryzenCodeName = caps.RyzenCodeName ?? string.Empty;
            _ryzenSmuStatus = caps.RyzenSmuStatus ?? string.Empty;
        }

        if (IntelPowerLimitsPanel is not null)
        {
            IntelPowerLimitsPanel.Visibility = _cpuVendor == CpuVendor.Intel
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (AmdRyzenTuningPanel is not null)
        {
            AmdRyzenTuningPanel.Visibility = _cpuVendor == CpuVendor.Amd
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private async void RyzenTuningToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        UpdateRyzenTuningVisuals(null);
        await SendCpuPowerTuningAsync();
    }

    private void RyzenSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_suppressUiEvents && RyzenStapmSlider is not null && RyzenSlowPptSlider is not null && RyzenFastPptSlider is not null)
        {
            _suppressUiEvents = true;
            try
            {
                if (ReferenceEquals(sender, RyzenStapmSlider))
                {
                    if (RyzenSlowPptSlider.Value < RyzenStapmSlider.Value)
                        RyzenSlowPptSlider.Value = Math.Clamp(RyzenStapmSlider.Value, 15, 120);
                    if (RyzenFastPptSlider.Value < RyzenSlowPptSlider.Value)
                        RyzenFastPptSlider.Value = Math.Clamp(RyzenSlowPptSlider.Value, 20, 140);
                }
                else if (ReferenceEquals(sender, RyzenSlowPptSlider))
                {
                    if (RyzenSlowPptSlider.Value < RyzenStapmSlider.Value)
                        RyzenStapmSlider.Value = Math.Clamp(RyzenSlowPptSlider.Value, 15, 100);
                    if (RyzenFastPptSlider.Value < RyzenSlowPptSlider.Value)
                        RyzenFastPptSlider.Value = Math.Clamp(RyzenSlowPptSlider.Value, 20, 140);
                }
                else if (ReferenceEquals(sender, RyzenFastPptSlider))
                {
                    if (RyzenFastPptSlider.Value < RyzenSlowPptSlider.Value)
                        RyzenSlowPptSlider.Value = Math.Clamp(RyzenFastPptSlider.Value, 15, 120);
                    if (RyzenSlowPptSlider.Value < RyzenStapmSlider.Value)
                        RyzenStapmSlider.Value = Math.Clamp(RyzenSlowPptSlider.Value, 15, 100);
                }
            }
            finally
            {
                _suppressUiEvents = false;
            }
        }

        UpdateRyzenTuningVisuals(null);
        if (_suppressUiEvents)
        {
            return;
        }

        _cpuPowerDebounceTimer.Stop();
        _cpuPowerDebounceTimer.Start();
    }

    private void UpdateRyzenTuningVisuals(ServiceStateDto? state)
    {
        if (RyzenTuningToggle is null || RyzenStapmSlider is null || RyzenSlowPptSlider is null || RyzenFastPptSlider is null || RyzenTctlSlider is null || RyzenCoSlider is null)
        {
            return;
        }

        bool smuReady = _supportsRyzenSmu;
        RyzenTuningToggle.IsEnabled = smuReady;
        bool active = smuReady && RyzenTuningToggle.IsOn;

        RyzenStapmSlider.IsEnabled = active;
        RyzenSlowPptSlider.IsEnabled = active;
        RyzenFastPptSlider.IsEnabled = active;
        RyzenTctlSlider.IsEnabled = active;
        RyzenCoSlider.IsEnabled = active && _supportsRyzenCo;

        int stapm = Math.Clamp((int)Math.Round(RyzenStapmSlider.Value), 15, 100);
        int slowPpt = Math.Clamp((int)Math.Round(RyzenSlowPptSlider.Value), 15, 120);
        int fastPpt = Math.Clamp((int)Math.Round(RyzenFastPptSlider.Value), 20, 140);
        int tctl = Math.Clamp((int)Math.Round(RyzenTctlSlider.Value), 65, 100);
        int co = Math.Clamp((int)Math.Round(RyzenCoSlider.Value), -30, 0);

        RyzenStapmValueText.Text = $"{stapm} W";
        RyzenSlowPptValueText.Text = $"{slowPpt} W";
        RyzenFastPptValueText.Text = $"{fastPpt} W";
        RyzenTctlValueText.Text = FormatTemp(tctl, AppServiceLocator.Preferences.UseFahrenheit);
        RyzenCoValueText.Text = co == 0 ? "0" : co.ToString();

        if (RyzenSmuStatusBadgeText is not null)
        {
            RyzenSmuStatusBadgeText.Text = smuReady
                ? string.Format(MainWindow.Loc("Perf_RyzenSmuReadyFormat", "SMU Ready ({0})"), string.IsNullOrWhiteSpace(_ryzenCodeName) ? "Ryzen" : _ryzenCodeName)
                : MainWindow.Loc("Perf_RyzenSmuUnavailable", "SMU Unavailable");
        }

        if (RyzenLiveStatusText is not null)
        {
            string? liveMsg = state?.RyzenLastApplyStatus;
            if (!smuReady && !string.IsNullOrWhiteSpace(_ryzenSmuStatus))
            {
                RyzenLiveStatusText.Text = _ryzenSmuStatus;
            }
            else if (smuReady && !_supportsRyzenCo)
            {
                string coMsg = MainWindow.Loc("Perf_RyzenCoLocked", "Curve Optimizer unsupported on this SMU");
                RyzenLiveStatusText.Text = string.IsNullOrWhiteSpace(liveMsg) ? coMsg : $"{liveMsg} · {coMsg}";
            }
            else if (!string.IsNullOrWhiteSpace(liveMsg))
            {
                RyzenLiveStatusText.Text = string.Format(MainWindow.Loc("Perf_RyzenLiveStatusFormat", "SMU: {0}"), liveMsg);
            }
            else
            {
                RyzenLiveStatusText.Text = string.Empty;
            }
        }
    }

    private void PowerLimitSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_suppressUiEvents && Pl1PowerSlider is not null && Pl2PowerSlider is not null)
        {
            _suppressUiEvents = true;
            try
            {
                if (ReferenceEquals(sender, Pl1PowerSlider) && Pl1PowerSlider.Value > Pl2PowerSlider.Value)
                {
                    Pl2PowerSlider.Value = Math.Clamp(Pl1PowerSlider.Value, 25, 175);
                }
                else if (ReferenceEquals(sender, Pl2PowerSlider) && Pl2PowerSlider.Value < Pl1PowerSlider.Value)
                {
                    Pl1PowerSlider.Value = Math.Clamp(Pl2PowerSlider.Value, 15, 140);
                }
            }
            finally
            {
                _suppressUiEvents = false;
            }
        }

        UpdateCpuPowerLimitVisuals(null);
        if (_suppressUiEvents)
        {
            return;
        }

        _cpuPowerDebounceTimer.Stop();
        _cpuPowerDebounceTimer.Start();
    }

    private async void PowerLimitSlider_Commit(object sender, PointerRoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        _cpuPowerDebounceTimer.Stop();
        await SendCpuPowerTuningAsync();
    }

    private async void CpuPowerDebounceTimer_Tick(object? sender, object e)
    {
        _cpuPowerDebounceTimer.Stop();
        await SendCpuPowerTuningAsync();
    }

    private void UpdateCpuPowerLimitVisuals(ServiceStateDto? state)
    {
        if (Pl1PowerSlider is null || Pl2PowerSlider is null || TccOffsetSlider is null || CustomPowerLimitsToggle is null)
        {
            return;
        }

        bool customEnabled = CustomPowerLimitsToggle.IsOn;
        Pl1PowerSlider.IsEnabled = customEnabled;
        Pl2PowerSlider.IsEnabled = customEnabled;

        int pl1 = Math.Clamp((int)Math.Round(Pl1PowerSlider.Value), 15, 140);
        int pl2 = Math.Clamp((int)Math.Round(Pl2PowerSlider.Value), 25, 175);
        int tcc = Math.Clamp((int)Math.Round(TccOffsetSlider.Value), 0, 35);

        Pl1SliderValueText.Text = $"{pl1} W";
        Pl2SliderValueText.Text = $"{pl2} W";

        bool useF = AppServiceLocator.Preferences.UseFahrenheit;
        int maxTempC = 100 - tcc;
        string maxTempStr = FormatTemp(maxTempC, useF);
        TccOffsetSliderValueText.Text = tcc > 0
            ? string.Format(MainWindow.Loc("Perf_TccMaxTempFormat", "-{0}°C ({1} max)"), tcc, maxTempStr)
            : string.Format(MainWindow.Loc("Perf_TccZeroFormat", "0°C ({0} max)"), maxTempStr);

        if (state is not null)
        {
            UpdateCpuPowerLimitBadge(state);
        }
        else if (EffectiveCpuLimitsBadgeText is not null)
        {
            int previewPl1 = customEnabled
                ? pl1
                : _powerMode switch
                {
                    OmenPowerMode.Eco or OmenPowerMode.Quiet => 35,
                    OmenPowerMode.Performance or OmenPowerMode.Extreme => 90,
                    _ => 55
                };
            int previewPl2 = customEnabled
                ? Math.Max(pl1, pl2)
                : _powerMode switch
                {
                    OmenPowerMode.Eco or OmenPowerMode.Quiet => 55,
                    OmenPowerMode.Performance or OmenPowerMode.Extreme => 115,
                    _ => 90
                };
            EffectiveCpuLimitsBadgeText.Text = string.Format(
                MainWindow.Loc("Perf_EffectiveLimitsFormat", "Active: {0}W PL1 / {1}W PL2"),
                previewPl1,
                previewPl2);
        }
    }

    private void UpdateCpuPowerLimitBadge(ServiceStateDto? state)
    {
        if (EffectiveCpuLimitsBadgeText is null || state is null)
        {
            return;
        }

        int basePl1 = state.CustomPowerLimitsEnabled
            ? Math.Clamp(state.Pl1Watts, 15, 140)
            : state.PowerMode switch
            {
                OmenPowerMode.Eco or OmenPowerMode.Quiet => 35,
                OmenPowerMode.Performance or OmenPowerMode.Extreme => 90,
                _ => 55
            };
        int effPl1 = state.EffectivePl1Watts ?? basePl1;
        int pl2 = state.CustomPowerLimitsEnabled
            ? Math.Max(basePl1, Math.Clamp(state.Pl2Watts, 25, 175))
            : state.PowerMode switch
            {
                OmenPowerMode.Eco or OmenPowerMode.Quiet => 55,
                OmenPowerMode.Performance or OmenPowerMode.Extreme => 115,
                _ => 90
            };

        EffectiveCpuLimitsBadgeText.Text = string.Format(
            MainWindow.Loc("Perf_EffectiveLimitsFormat", "Active: {0}W PL1 / {1}W PL2"),
            effPl1,
            pl2);

        if (LiveCpuTelemetryBadgeText is not null)
        {
            string pkgStr = state.CpuPackagePowerW is { } w and > 0 ? $"{w:0.0}" : "--";
            string clkStr = state.CpuCoreClockMaxMhz is { } mhz and > 0 ? $"{mhz / 1000.0:0.00}" : "--";
            string throttleStr = state.CpuThrottleFlags.HasFlag(CpuThrottleFlags.Thermal)
                ? MainWindow.Loc("Vitals_ThrottleThermal", "THERMAL THROTTLE")
                : state.CpuThrottleFlags.HasFlag(CpuThrottleFlags.PowerLimit)
                    ? MainWindow.Loc("Vitals_ThrottlePower", "POWER LIMIT")
                    : state.CpuThrottleFlags.HasFlag(CpuThrottleFlags.TccCeiling)
                        ? MainWindow.Loc("Vitals_ThrottleTcc", "TCC CEILING")
                        : MainWindow.Loc("Vitals_ThrottleOk", "Nominal");
            LiveCpuTelemetryBadgeText.Text = string.Format(
                MainWindow.Loc("Perf_LiveCpuTelemetryFormat", "Pkg: {0} W · Peak Clock: {1} GHz · Effective PL1: {2} · Status: {3}"),
                pkgStr, clkStr, $"{effPl1}W", throttleStr);
        }
    }

    private void AutoRefreshRateToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        bool enabled = AutoRefreshRateToggle.IsOn;
        AppServiceLocator.Preferences.AutoRefreshRateEnabled = enabled;
        AcRefreshRateCombo.IsEnabled = enabled;
        BatteryRefreshRateCombo.IsEnabled = enabled;
        if (enabled)
        {
            AppServiceLocator.DisplayRefreshRate.EvaluateAndApply(force: true);
        }
        SyncRefreshRateControls();
    }

    private void RefreshRateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        if (AcRefreshRateCombo.SelectedItem is ComboBoxItem { Tag: int acHz })
        {
            AppServiceLocator.Preferences.AcRefreshRateHz = acHz;
        }

        if (BatteryRefreshRateCombo.SelectedItem is ComboBoxItem { Tag: int batHz })
        {
            AppServiceLocator.Preferences.BatteryRefreshRateHz = batHz;
        }

        if (AppServiceLocator.Preferences.AutoRefreshRateEnabled)
        {
            AppServiceLocator.DisplayRefreshRate.EvaluateAndApply(force: true);
            SyncRefreshRateControls();
        }
    }

    private void WinKeyLockToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        AppServiceLocator.Preferences.WinKeyLockEnabled = WinKeyLockToggle.IsOn;
    }

    private async void MaxFanPurgeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_purgeRemainingSeconds > 0)
        {
            await AppServiceLocator.PipeClient.StopFanPurgeAsync(restorePreviousMode: true);
            _purgeRemainingSeconds = 0;
        }
        else
        {
            var (ok, err) = await AppServiceLocator.PipeClient.StartFanPurgeAsync(60);
            if (ok)
            {
                _purgeRemainingSeconds = 60;
                _thermalMode = OmenThermalMode.Max;
                UpdateThermalControlVisuals();
            }
            else if (!string.IsNullOrWhiteSpace(err))
            {
                ServiceStatusBannerText.Text = err;
            }
        }

        UpdateMaxFanPurgeButtonVisual();
        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    private void UpdateMaxFanPurgeButtonVisual()
    {
        bool active = _purgeRemainingSeconds > 0;
        MainWindow.ApplyGradientButtonState(
            MaxFanPurgeButton,
            active,
            ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 160, 160, 175)));
        MaxFanPurgeButton.Content = active
            ? string.Format(MainWindow.Loc("Perf_StopCooldownFormat", "Stop Cooldown ({0}s)"), _purgeRemainingSeconds)
            : MainWindow.Loc("Perf_MaxFanCooldown", "60s Max Fan Cooldown");
    }

    private void RebuildPresetChips()
    {
        if (PresetChipsPanel is null)
        {
            return;
        }

        PresetChipsPanel.Children.Clear();
        var prefs = AppServiceLocator.Preferences;

        foreach (UserProfilePresetDto preset in prefs.GetBuiltInPresets().Concat(prefs.CustomPresets))
        {
            var chipGrid = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2
            };

            UserProfilePresetDto captured = preset;
            string displayName = prefs.GetLocalizedPresetName(captured);
            var applyBtn = new Button
            {
                Content = displayName,
                Style = (Style)Application.Current.Resources["OmenSegmentButtonStyle"],
                Padding = new Thickness(12, 6, 12, 6)
            };
            applyBtn.Click += async (_, _) =>
            {
                var (ok, err) = await App.ApplyPresetAsync(captured);
                PresetStatusText.Text = ok
                    ? string.Format(MainWindow.Loc("Perf_PresetAppliedFormat", "Applied preset: {0}"), displayName)
                    : err ?? MainWindow.Loc("Common_Failed", "Failed");
                PresetStatusText.Visibility = Visibility.Visible;
                await SyncStateFromServiceAsync();
            };
            chipGrid.Children.Add(applyBtn);

            if (!preset.IsBuiltIn)
            {
                var delBtn = new Button
                {
                    Content = "✕",
                    Style = (Style)Application.Current.Resources["OmenSegmentButtonStyle"],
                    Padding = new Thickness(7, 6, 7, 6),
                    FontSize = 11
                };
                string nameToDelete = preset.Name;
                delBtn.Click += (_, _) =>
                {
                    AppServiceLocator.Preferences.DeleteCustomPreset(nameToDelete);
                    RebuildPresetChips();
                    PresetStatusText.Text = string.Format(MainWindow.Loc("Perf_PresetDeletedFormat", "Deleted custom preset: {0}"), nameToDelete);
                    PresetStatusText.Visibility = Visibility.Visible;
                };
                chipGrid.Children.Add(delBtn);
            }

            PresetChipsPanel.Children.Add(chipGrid);
        }
    }

    private async void SavePresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var nameBox = new TextBox
        {
            PlaceholderText = MainWindow.Loc("Perf_SavePresetNamePlaceholder", "Enter preset name (e.g., Competitive FPS)")
        };

        var dialog = new ContentDialog
        {
            Title = MainWindow.Loc("Perf_SavePresetDialogTitle", "Save Custom Profile Preset"),
            Content = nameBox,
            PrimaryButtonText = MainWindow.Loc("Perf_SavePresetBtn", "Save Current"),
            CloseButtonText = MainWindow.Loc("Charge_CalCancelBtn", "Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        ContentDialogResult res = await dialog.ShowAsync();
        if (res != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(nameBox.Text))
        {
            return;
        }

        CpuBoostMode boost = CpuBoostMode.SystemDefault;
        if (CpuBoostModeCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            int.TryParse(tag, out int boostVal) &&
            Enum.IsDefined(typeof(CpuBoostMode), boostVal))
        {
            boost = (CpuBoostMode)boostVal;
        }

        ServiceStateDto? latestState = AppServiceLocator.TelemetryHub.LatestFrame?.ServiceState;
        bool hasAwakeGpu = _lastGpuTuning is { Supported: true, IsAwake: true };
        var preset = new UserProfilePresetDto
        {
            Name = nameBox.Text.Trim(),
            IsBuiltIn = false,
            PowerMode = _powerMode,
            ThermalMode = _thermalMode,
            ManualFanPercent = _manualFanPercent,
            IndependentFanControl = _independentFanControl,
            ManualFan2Percent = _manualFan2Percent,
            DynamicFanCurveEnabled = _dynamicFanCurveEnabled,
            ReferenceTemp = _referenceTemp,
            CustomFanCurve = CloneCurveTable(_curveTable),
            ZeroRpmTempC = _zeroRpmTempC >= 35 ? _zeroRpmTempC : 0,
            FanHysteresisC = _fanHysteresisC,
            EwmaRampUp = _ewmaRampUp,
            EwmaRampDown = _ewmaRampDown,
            CustomPowerLimitsEnabled = CustomPowerLimitsToggle.IsOn,
            Pl1Watts = Math.Clamp((int)Math.Round(Pl1PowerSlider.Value), 15, 140),
            Pl2Watts = Math.Max(
                Math.Clamp((int)Math.Round(Pl1PowerSlider.Value), 15, 140),
                Math.Clamp((int)Math.Round(Pl2PowerSlider.Value), 25, 175)),
            TccOffsetC = Math.Clamp((int)Math.Round(TccOffsetSlider.Value), 0, 35),
            CpuBoostMode = boost,
            MaxCpuStateOnBatteryPercent = Math.Clamp((int)Math.Round(MaxCpuBatterySlider.Value), 50, 100),
            GpuCoreOffsetMhz = hasAwakeGpu ? (int)Math.Round(GpuCoreOffsetSlider.Value) : (latestState?.GpuCoreOffsetMhz ?? 0),
            GpuMemOffsetMhz = hasAwakeGpu ? (int)Math.Round(GpuMemOffsetSlider.Value) : (latestState?.GpuMemOffsetMhz ?? 0),
            GpuPowerLimitWatts = hasAwakeGpu && _lastGpuTuning?.CanSetPowerLimit == true
                ? (int)Math.Round(GpuPowerLimitSlider.Value)
                : latestState?.GpuPowerLimitWatts,
            RefreshRateHz = AppServiceLocator.DisplayRefreshRate.GetCurrentRefreshRateHz(),
            FourZoneEnabled = latestState?.FourZoneEnabled,
            FourZoneBrightness = latestState?.FourZoneBrightness,
            LightingEffect = latestState?.LightingEffect ?? LightingEffectMode.Static,
            LightingEffectSpeed = latestState?.LightingEffectSpeed,
            FourZoneColors = latestState?.FourZoneColors is { Count: > 0 } ? [.. latestState.FourZoneColors] : []
        };

        AppServiceLocator.Preferences.SaveCustomPreset(preset);
        RebuildPresetChips();
        PresetStatusText.Text = string.Format(MainWindow.Loc("Perf_PresetSavedFormat", "Saved custom preset: {0}"), preset.Name);
        PresetStatusText.Visibility = Visibility.Visible;
    }

    private void AdvancedThermalSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        int zRaw = (int)Math.Round(ZeroRpmTempSlider.Value);
        _zeroRpmTempC = zRaw >= 35 ? Math.Clamp(zRaw, 35, 60) : 0;
        _fanHysteresisC = Math.Clamp((int)Math.Round(FanHysteresisSlider.Value), 1, 8);
        _ewmaRampUp = Math.Round(Math.Clamp(EwmaRampUpSlider.Value, 0.15, 0.80), 2);
        _ewmaRampDown = Math.Round(Math.Clamp(EwmaRampDownSlider.Value, 0.10, 0.60), 2);
        UpdateAdvancedThermalLabels();
    }

    private void UpdateAdvancedThermalLabels()
    {
        if (ZeroRpmValueText is null)
        {
            return;
        }

        bool useF = AppServiceLocator.Preferences.UseFahrenheit;
        ZeroRpmValueText.Text = _zeroRpmTempC >= 35
            ? FormatTemp(_zeroRpmTempC, useF)
            : MainWindow.Loc("Perf_ZeroRpmOff", "Off (Always Spinning)");
        HysteresisValueText.Text = $"{_fanHysteresisC}°C";
        RampUpValueText.Text = $"{_ewmaRampUp:0.00}";
        RampDownValueText.Text = $"{_ewmaRampDown:0.00}";
    }

    private async void ApplyAdvancedThermalButton_Click(object sender, RoutedEventArgs e)
    {
        await SendThermalControlAsync();
        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    private async Task LoadGpuTuningAsync(bool forceWake)
    {
        GpuTuningStatusDto? status = await AppServiceLocator.PipeClient.GetGpuTuningAsync(forceWake);
        if (!_isPageActive)
        {
            return;
        }

        ApplyGpuTuningStatus(status);
    }

    private void ApplyGpuTuningStatus(GpuTuningStatusDto? status)
    {
        _lastGpuTuning = status;
        if (status is null || !status.Supported)
        {
            GpuTuningCard.Visibility = Visibility.Collapsed;
            return;
        }

        GpuTuningCard.Visibility = Visibility.Visible;
        if (!status.IsAwake)
        {
            GpuTuningControlsPanel.Visibility = Visibility.Collapsed;
            GpuSleepingNoticeText.Visibility = Visibility.Visible;
            GpuSleepingNoticeText.Text = MainWindow.Loc("Perf_GpuSleepingMsg", "NVIDIA dGPU is sleeping in D3cold to save power. Click 'Wake & Refresh dGPU' to query offsets.");
            GpuPStateBadgeText.Text = MainWindow.Loc("Perf_GpuD3ColdBadge", "D3cold");
            return;
        }

        GpuSleepingNoticeText.Visibility = Visibility.Collapsed;
        GpuTuningControlsPanel.Visibility = Visibility.Visible;
        GpuPStateBadgeText.Text = string.Format(
            MainWindow.Loc("Perf_GpuPStateFormat", "{0} · {1} · Throttle: {2}"),
            status.GpuName,
            status.PState,
            LocalizeGpuThrottleReason(status.ThrottleReasonText));

        _suppressUiEvents = true;
        try
        {
            int minCore = status.MinCoreOffsetMhz;
            int maxCore = Math.Max(minCore, status.MaxCoreOffsetMhz);
            GpuCoreOffsetSlider.Minimum = minCore;
            GpuCoreOffsetSlider.Maximum = maxCore;
            GpuCoreOffsetSlider.Value = Math.Clamp(status.CoreOffsetMhz, minCore, maxCore);
            GpuCoreOffsetSlider.IsEnabled = status.CanSetClockOffsets && maxCore > minCore;

            int minMem = status.MinMemOffsetMhz;
            int maxMem = Math.Max(minMem, status.MaxMemOffsetMhz);
            GpuMemOffsetSlider.Minimum = minMem;
            GpuMemOffsetSlider.Maximum = maxMem;
            GpuMemOffsetSlider.Value = Math.Clamp(status.MemOffsetMhz, minMem, maxMem);
            GpuMemOffsetSlider.IsEnabled = status.CanSetClockOffsets && maxMem > minMem;

            if (status.CanSetPowerLimit &&
                status.MinPowerLimitWatts.HasValue &&
                status.MaxPowerLimitWatts.HasValue &&
                status.PowerLimitWatts.HasValue)
            {
                int minPwr = status.MinPowerLimitWatts.Value;
                int maxPwr = Math.Max(minPwr, status.MaxPowerLimitWatts.Value);
                GpuPowerLimitPanel.Visibility = Visibility.Visible;
                GpuPowerLimitCol.Width = new GridLength(1, GridUnitType.Star);
                GpuPowerLimitSlider.Minimum = minPwr;
                GpuPowerLimitSlider.Maximum = maxPwr;
                GpuPowerLimitSlider.Value = Math.Clamp(status.PowerLimitWatts.Value, minPwr, maxPwr);
                GpuPowerLimitSlider.IsEnabled = maxPwr > minPwr;
            }
            else
            {
                GpuPowerLimitPanel.Visibility = Visibility.Collapsed;
                GpuPowerLimitCol.Width = new GridLength(0);
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }

        UpdateGpuTuningValueLabels();
        if (!string.IsNullOrWhiteSpace(status.LastError))
        {
            GpuTuningStatusText.Text = status.LastError;
        }
    }

    private void GpuTuningSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_suppressUiEvents)
        {
            UpdateGpuTuningValueLabels();
        }
    }

    private void UpdateGpuTuningValueLabels()
    {
        int core = (int)Math.Round(GpuCoreOffsetSlider.Value);
        int mem = (int)Math.Round(GpuMemOffsetSlider.Value);
        int pwr = (int)Math.Round(GpuPowerLimitSlider.Value);
        GpuCoreOffsetValueText.Text = core > 0 ? $"+{core} MHz" : $"{core} MHz";
        GpuMemOffsetValueText.Text = mem > 0 ? $"+{mem} MHz" : $"{mem} MHz";
        GpuPowerLimitValueText.Text = $"{pwr} W";
    }

    private async void WakeGpuButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadGpuTuningAsync(forceWake: true);
    }

    private async void ApplyGpuTuningButton_Click(object sender, RoutedEventArgs e)
    {
        var req = new SetGpuTuningRequest
        {
            CoreOffsetMhz = (int)Math.Round(GpuCoreOffsetSlider.Value),
            MemOffsetMhz = (int)Math.Round(GpuMemOffsetSlider.Value),
            PowerLimitWatts = _lastGpuTuning?.CanSetPowerLimit == true ? (int)Math.Round(GpuPowerLimitSlider.Value) : null
        };

        var (ok, err, status) = await AppServiceLocator.PipeClient.SetGpuTuningAsync(req);
        if (status is not null)
        {
            ApplyGpuTuningStatus(status);
        }

        GpuTuningStatusText.Text = ok
            ? MainWindow.Loc("Perf_GpuAppliedMsg", "GPU clock/power tuning updated.")
            : err ?? MainWindow.Loc("Common_Failed", "Failed");
    }

    private async void ResetGpuTuningButton_Click(object sender, RoutedEventArgs e)
    {
        var (ok, err, status) = await AppServiceLocator.PipeClient.SetGpuTuningAsync(new SetGpuTuningRequest
        {
            ResetToDefault = true
        });
        if (status is not null)
        {
            ApplyGpuTuningStatus(status);
        }

        GpuTuningStatusText.Text = ok
            ? MainWindow.Loc("Perf_GpuAppliedMsg", "GPU clock/power tuning updated.")
            : err ?? MainWindow.Loc("Common_Failed", "Failed");
    }

    private static string LocalizeGpuThrottleReason(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return MainWindow.Loc("Perf_GpuThrottle_None", "None");
        }

        string[] parts = raw.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i] switch
            {
                "None" => MainWindow.Loc("Perf_GpuThrottle_None", "None"),
                "GPU Idle" => MainWindow.Loc("Perf_GpuThrottle_Idle", "GPU Idle"),
                "Power Limit" => MainWindow.Loc("Perf_GpuThrottle_PowerLimit", "Power Limit"),
                "Thermal" => MainWindow.Loc("Perf_GpuThrottle_Thermal", "Thermal"),
                "HW Slowdown" => MainWindow.Loc("Perf_GpuThrottle_HwSlowdown", "HW Slowdown"),
                "Power Brake" => MainWindow.Loc("Perf_GpuThrottle_PowerBrake", "Power Brake"),
                "App Clock" => MainWindow.Loc("Perf_GpuThrottle_AppClock", "App Clock"),
                "Idle / Suspended" => MainWindow.Loc("Perf_GpuThrottle_Suspended", "Idle / Suspended"),
                _ => parts[i]
            };
        }

        return string.Join(" · ", parts);
    }

    private async Task LoadBiosTogglesAsync()
    {
        List<BiosToggleItemDto>? toggles = await AppServiceLocator.PipeClient.GetBiosTogglesAsync();
        if (!_isPageActive)
        {
            return;
        }

        RenderBiosToggles(toggles);
    }

    private void RenderBiosToggles(List<BiosToggleItemDto>? toggles)
    {
        _lastBiosToggles = toggles;
        BiosTogglesPanel.Children.Clear();
        if (toggles is null || toggles.Count == 0)
        {
            BiosSwitchesEmptyText.Text = MainWindow.Loc("Perf_BiosSwitchesEmpty", "No writable InstrumentedBIOS toggles exposed on this firmware.");
            BiosSwitchesEmptyText.Visibility = Visibility.Visible;
            return;
        }

        BiosSwitchesEmptyText.Visibility = Visibility.Collapsed;
        foreach (BiosToggleItemDto item in toggles)
        {
            var rowGrid = new Grid { ColumnSpacing = 12 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string localizedTitle = item.Key switch
            {
                "action_keys" => MainWindow.Loc("Perf_BiosKey_ActionKeys", item.DisplayName),
                "fan_always_on" => MainWindow.Loc("Perf_BiosKey_FanAlwaysOn", item.DisplayName),
                "usb_charging" => MainWindow.Loc("Perf_BiosKey_UsbCharging", item.DisplayName),
                _ => item.DisplayName
            };
            string localizedRaw = item.RawValue.Trim() switch
            {
                var v when v.Equals("Enabled", StringComparison.OrdinalIgnoreCase) => MainWindow.Loc("Perf_BiosVal_Enabled", "Enabled"),
                var v when v.Equals("Disabled", StringComparison.OrdinalIgnoreCase) => MainWindow.Loc("Perf_BiosVal_Disabled", "Disabled"),
                _ => item.RawValue
            };

            var labelStack = new StackPanel { Spacing = 2 };
            labelStack.Children.Add(new TextBlock
            {
                Text = localizedTitle,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ResolveBrush("OmenPrimaryTextBrush", Microsoft.UI.Colors.White)
            });

            string subText = item.IsReadOnly
                ? $"{localizedRaw} ({MainWindow.Loc("Perf_BiosReadOnlyTag", "Read-Only in BIOS")})"
                : $"{item.BiosName}: {localizedRaw}";
            labelStack.Children.Add(new TextBlock
            {
                Text = subText,
                FontSize = 11,
                Foreground = ResolveBrush("OmenMutedTextBrush", Color.FromArgb(255, 130, 130, 148))
            });
            Grid.SetColumn(labelStack, 0);
            rowGrid.Children.Add(labelStack);

            var toggle = new ToggleSwitch
            {
                MinWidth = 0,
                IsOn = item.Enabled,
                IsEnabled = !item.IsReadOnly
            };
            string itemKey = item.Key;
            toggle.Toggled += async (s, _) =>
            {
                if (_suppressUiEvents || s is not ToggleSwitch sw)
                {
                    return;
                }

                sw.IsEnabled = false;
                var (ok, err, updated) = await AppServiceLocator.PipeClient.SetBiosToggleAsync(new SetBiosToggleRequest(itemKey, sw.IsOn));
                if (updated is not null && _isPageActive)
                {
                    RenderBiosToggles(updated);
                }
                else
                {
                    sw.IsEnabled = true;
                }

                ServiceStatusBannerText.Text = ok
                    ? MainWindow.Loc("Perf_BiosToggleUpdated", "BIOS hardware switch updated.")
                    : err ?? ServiceStatusBannerText.Text;
            };
            Grid.SetColumn(toggle, 1);
            rowGrid.Children.Add(toggle);

            BiosTogglesPanel.Children.Add(rowGrid);
        }
    }

    private static FanCurveTableDto CloneCurveTable(FanCurveTableDto source) => new()
    {
        CpuPoints = source.CpuPoints.Select(p => new FanCurvePointDto(p.TemperatureC, p.SpeedKrpm)).ToList(),
        GpuPoints = source.GpuPoints.Select(p => new FanCurvePointDto(p.TemperatureC, p.SpeedKrpm)).ToList(),
        IrPoints = source.IrPoints.Select(p => new FanCurvePointDto(p.TemperatureC, p.SpeedKrpm)).ToList()
    };

    private static FanCurveTableDto CreateFallbackCurveTable() => new()
    {
        CpuPoints =
        [
            new(50, 18), new(55, 22), new(60, 23), new(65, 25),
            new(70, 28), new(75, 32), new(80, 34), new(85, 37), new(90, 39)
        ],
        GpuPoints =
        [
            new(50, 18), new(55, 22), new(60, 23), new(65, 25),
            new(70, 28), new(75, 32), new(80, 34), new(85, 37), new(90, 39)
        ],
        IrPoints = [new(40, 0), new(55, 39)]
    };

    private static string FormatTemp(double tempC, bool useFahrenheit)
    {
        if (useFahrenheit)
        {
            return $"{(tempC * 9.0 / 5.0) + 32.0:F0}°F";
        }

        return $"{tempC:F0}°C";
    }

    private static Brush ResolveTempBrush(double tempC, bool isCpu, string gpuName = "")
    {
        double warn = 85;
        double hot = 95;
        if (!isCpu)
        {
            GpuThermalThreshold? threshold = OmenDataLoader.GetGpuThreshold(
                string.IsNullOrWhiteSpace(gpuName) ? "NVIDIA Default" : gpuName);
            if (threshold is not null)
            {
                warn = threshold.Normal;
                hot = threshold.Warning;
            }
        }

        if (tempC >= hot)
        {
            return ResolveBrush("OmenStatusHotBrush", Color.FromArgb(255, 255, 77, 79));
        }

        if (tempC >= warn)
        {
            return ResolveBrush("OmenStatusWarningBrush", Color.FromArgb(255, 245, 166, 35));
        }

        return ResolveBrush("OmenStatusNormalBrush", Color.FromArgb(255, 61, 213, 152));
    }

    private static Brush ResolveBrush(string key, Color fallback)
    {
        if (Application.Current.Resources.TryGetValue(key, out object? res) && res is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }
}
