using Microsoft.UI.Input;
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

    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _fanSliderDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _cpuPowerDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private DispatcherTimer? _purgeTimer;
    private int _purgeRemainingSeconds;
    private OmenThermalMode _modeBeforePurge = OmenThermalMode.Auto;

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

    private bool _suppressUiEvents;
    private bool _isDraggingNode;
    private bool _isSendingThermal;
    private bool _hasPendingThermalSend;
    private int _activeNodeIndex = -1;
    private int _hoveredNodeIndex = -1;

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
        _refreshTimer.Tick += RefreshTimer_Tick;
        _fanSliderDebounceTimer.Tick += FanSliderDebounceTimer_Tick;
        _cpuPowerDebounceTimer.Tick += CpuPowerDebounceTimer_Tick;
        LoadDefaultProfile();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        if (App.CurrentMainWindow is not null)
        {
            App.CurrentMainWindow.VisibilityStateChanged += OnWindowVisibilityChanged;
        }
        ApplyLocalization();

        await SyncStateFromServiceAsync();
        await RefreshLiveTelemetryAsync();
        if (App.CurrentMainWindow?.IsHiddenToTray != true)
        {
            _refreshTimer.Start();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _refreshTimer.Stop();
        _fanSliderDebounceTimer.Stop();
        _cpuPowerDebounceTimer.Stop();
        if (_purgeRemainingSeconds > 0)
        {
            _ = StopMaxFanPurgeAsync(restorePreviousMode: true);
        }
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
        if (App.CurrentMainWindow is not null)
        {
            App.CurrentMainWindow.VisibilityStateChanged -= OnWindowVisibilityChanged;
        }
        base.OnNavigatedFrom(e);
    }

    private void OnWindowVisibilityChanged(bool isVisible)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (isVisible)
            {
                await RefreshLiveTelemetryAsync();
                _refreshTimer.Start();
            }
            else
            {
                _refreshTimer.Stop();
            }
        });
    }

    private void OnPreferencesChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyLocalization();
            RedrawFanCurve();
            _ = RefreshLiveTelemetryAsync();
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

            int maxCpu = Math.Clamp(state.MaxCpuStateOnBatteryPercent, 50, 100);
            MaxCpuBatterySlider.Value = maxCpu;
            MaxCpuBatteryValueText.Text = $"{maxCpu}%";

            CustomPowerLimitsToggle.IsOn = state.CustomPowerLimitsEnabled;
            int pl1 = Math.Clamp(state.Pl1Watts > 0 ? state.Pl1Watts : 55, 15, 120);
            int pl2 = Math.Clamp(state.Pl2Watts > 0 ? Math.Max(pl1, state.Pl2Watts) : 90, 25, 150);
            int tcc = Math.Clamp(state.TccOffsetC, 0, 35);
            Pl1PowerSlider.Value = pl1;
            Pl2PowerSlider.Value = pl2;
            TccOffsetSlider.Value = tcc;
            UpdateCpuPowerLimitVisuals(state);

            SyncRefreshRateControls();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private async void RefreshTimer_Tick(object? sender, object e)
    {
        await RefreshLiveTelemetryAsync();
    }

    private async Task RefreshLiveTelemetryAsync()
    {
        try
        {
            ServiceStateDto? state = await AppServiceLocator.PipeClient.GetStateAsync();
            VitalsSnapshot snapshot = AppServiceLocator.VitalsReader.Sample(state?.CpuTempC);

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
                RedrawFanCurve();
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
            await StopMaxFanPurgeAsync(restorePreviousMode: false);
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
        CustomPowerLimitsToggle.IsOn = false;
        Pl1PowerSlider.Value = 55;
        Pl2PowerSlider.Value = 90;
        TccOffsetSlider.Value = 0;
        _suppressUiEvents = false;

        UpdatePowerCardVisuals();
        UpdateThermalControlVisuals();
        UpdateCpuPowerLimitVisuals(null);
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
                    CustomFanCurve = CloneCurveTable(_curveTable)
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

        // Live Reference Temperature Vertical Marker & Operating Point
        double? liveTemp = _referenceTemp switch
        {
            FanReferenceTemp.Gpu => _liveGpuTempC,
            FanReferenceTemp.Ir => _liveIrTempC,
            _ => _liveCpuTempC
        };
        double liveTargetKrpm = 0;
        if (liveTemp.HasValue && liveTemp.Value > 0)
        {
            var tempsList = points.Select(p => p.TemperatureC).ToList();
            var speedsList = points.Select(p => p.SpeedKrpm).ToList();
            liveTargetKrpm = OmenDataLoader.InterpolateCurve(tempsList, speedsList, liveTemp.Value);

            double clampedTemp = Math.Clamp(liveTemp.Value, minTemp, maxTemp);
            double xTemp = PlotLeft + ((clampedTemp - minTemp) / Math.Max(1, maxTemp - minTemp)) * plotWidth;
            Brush liveBrush = ResolveBrush("OmenStatusNormalBrush", Color.FromArgb(255, 61, 213, 152));
            Line tempLine = new()
            {
                X1 = xTemp,
                Y1 = PlotTop,
                X2 = xTemp,
                Y2 = PlotTop + plotHeight,
                Stroke = liveBrush,
                StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 4, 3 }
            };
            FanCurveCanvas.Children.Add(tempLine);

            double yFracLive = (liveTargetKrpm - minKrpm) / Math.Max(1.0, maxKrpm - minKrpm);
            double yLive = PlotTop + (1.0 - Math.Clamp(yFracLive, 0.0, 1.0)) * plotHeight;
            Ellipse liveDot = new()
            {
                Width = 9,
                Height = 9,
                Fill = liveBrush,
                Stroke = new SolidColorBrush(Color.FromArgb(255, 18, 18, 24)),
                StrokeThickness = 1.5
            };
            Canvas.SetLeft(liveDot, xTemp - 4.5);
            Canvas.SetTop(liveDot, yLive - 4.5);
            FanCurveCanvas.Children.Add(liveDot);
        }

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

        if (!anyHighlighted && HoveredNodeInfoText is not null)
        {
            string refName = _referenceTemp switch
            {
                FanReferenceTemp.Gpu => "GPU",
                FanReferenceTemp.Ir => "IR",
                _ => "CPU"
            };
            if (liveTemp.HasValue && liveTemp.Value > 0)
            {
                int targetKrpmInt = (int)Math.Round(liveTargetKrpm);
                HoveredNodeInfoText.Text = $"{refName}: {FormatTemp(liveTemp.Value, useF)} → {targetKrpmInt * 100} RPM ({targetKrpmInt / 10.0:F1} krpm)";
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
        MaxCpuBatteryLabelText.Text = MainWindow.Loc("Perf_MaxCpuBattery", "Max CPU State on Battery");

        string customPlLabel = MainWindow.Loc("Perf_CustomPowerLimits", "Custom CPU Power Limits (PL1 / PL2)");
        CustomPowerLimitsToggle.OnContent = customPlLabel;
        CustomPowerLimitsToggle.OffContent = customPlLabel;
        Pl1LabelText.Text = MainWindow.Loc("Perf_Pl1Label", "PL1 (Sustained)");
        Pl2LabelText.Text = MainWindow.Loc("Perf_Pl2Label", "PL2 (Short Boost)");
        TccOffsetLabelText.Text = MainWindow.Loc("Perf_TccOffsetLabel", "TCC Offset");
        UpdateCpuPowerLimitVisuals(null);

        string arrLabel = MainWindow.Loc("Perf_AutoRefreshRate", "Auto Refresh Rate (AC vs. Battery)");
        AutoRefreshRateToggle.OnContent = arrLabel;
        AutoRefreshRateToggle.OffContent = arrLabel;
        AcRefreshRateCombo.Header = MainWindow.Loc("Perf_RefreshAcHeader", "AC");
        BatteryRefreshRateCombo.Header = MainWindow.Loc("Perf_RefreshBatteryHeader", "Battery");

        string winKeyLabel = MainWindow.Loc("Perf_WinKeyLock", "Windows Key Lock (Game Mode)");
        WinKeyLockToggle.OnContent = winKeyLabel;
        WinKeyLockToggle.OffContent = winKeyLabel;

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

    private async void CpuBoostModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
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
        int pl1 = Math.Clamp((int)Math.Round(Pl1PowerSlider.Value), 15, 120);
        int pl2 = Math.Max(pl1, Math.Clamp((int)Math.Round(Pl2PowerSlider.Value), 25, 150));
        int tcc = Math.Clamp((int)Math.Round(TccOffsetSlider.Value), 0, 35);

        var (ok, err) = await AppServiceLocator.PipeClient.SetCpuPowerTuningAsync(new SetCpuPowerTuningRequest
        {
            CpuBoostMode = boost,
            MaxCpuStateOnBatteryPercent = maxBattery,
            CustomPowerLimitsEnabled = CustomPowerLimitsToggle.IsOn,
            Pl1Watts = pl1,
            Pl2Watts = pl2,
            TccOffsetC = tcc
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

    private void PowerLimitSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_suppressUiEvents && Pl1PowerSlider is not null && Pl2PowerSlider is not null)
        {
            _suppressUiEvents = true;
            try
            {
                if (ReferenceEquals(sender, Pl1PowerSlider) && Pl1PowerSlider.Value > Pl2PowerSlider.Value)
                {
                    Pl2PowerSlider.Value = Math.Clamp(Pl1PowerSlider.Value, 25, 150);
                }
                else if (ReferenceEquals(sender, Pl2PowerSlider) && Pl2PowerSlider.Value < Pl1PowerSlider.Value)
                {
                    Pl1PowerSlider.Value = Math.Clamp(Pl2PowerSlider.Value, 15, 120);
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

        int pl1 = Math.Clamp((int)Math.Round(Pl1PowerSlider.Value), 15, 120);
        int pl2 = Math.Clamp((int)Math.Round(Pl2PowerSlider.Value), 25, 150);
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
        if (_purgeTimer is not null && _purgeRemainingSeconds > 0)
        {
            await StopMaxFanPurgeAsync(restorePreviousMode: true);
            return;
        }

        _modeBeforePurge = _thermalMode == OmenThermalMode.Max ? OmenThermalMode.Auto : _thermalMode;
        _purgeRemainingSeconds = 60;
        _thermalMode = OmenThermalMode.Max;
        UpdateThermalControlVisuals();
        UpdateMaxFanPurgeButtonVisual();
        await SendThermalControlAsync();

        _purgeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _purgeTimer.Tick -= PurgeTimer_Tick;
        _purgeTimer.Tick += PurgeTimer_Tick;
        _purgeTimer.Start();
    }

    private async void PurgeTimer_Tick(object? sender, object e)
    {
        _purgeRemainingSeconds--;
        if (_purgeRemainingSeconds <= 0)
        {
            await StopMaxFanPurgeAsync(restorePreviousMode: true);
            return;
        }

        UpdateMaxFanPurgeButtonVisual();
    }

    private async Task StopMaxFanPurgeAsync(bool restorePreviousMode)
    {
        if (_purgeTimer is not null)
        {
            _purgeTimer.Stop();
            _purgeTimer.Tick -= PurgeTimer_Tick;
        }

        _purgeRemainingSeconds = 0;
        if (restorePreviousMode)
        {
            _thermalMode = _modeBeforePurge;
            UpdateThermalControlVisuals();
            await SendThermalControlAsync();
        }

        UpdateMaxFanPurgeButtonVisual();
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
