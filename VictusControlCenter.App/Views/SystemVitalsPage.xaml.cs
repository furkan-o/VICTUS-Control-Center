using Microsoft.UI;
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
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.UI;

namespace VictusControlCenter.App.Views;

public sealed partial class SystemVitalsPage : Page
{
    private sealed class DriveDisplayRow
    {
        public string Name { get; init; } = string.Empty;
        public string FreeText { get; init; } = string.Empty;
        public string TotalText { get; init; } = string.Empty;
        public double UsagePercent { get; init; }
        public Brush UsageBrush { get; init; } = MainWindow.CreateUsageGradientBrush(0);
    }

    private sealed class CoreTempDisplayRow : INotifyPropertyChanged
    {
        private string _coreName = string.Empty;
        private string _tempText = string.Empty;
        private Brush _tempBrush = FallbackNormalBrush;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string CoreName
        {
            get => _coreName;
            set
            {
                if (_coreName != value)
                {
                    _coreName = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CoreName)));
                }
            }
        }

        public string TempText
        {
            get => _tempText;
            set
            {
                if (_tempText != value)
                {
                    _tempText = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TempText)));
                }
            }
        }

        public Brush TempBrush
        {
            get => _tempBrush;
            set
            {
                if (!ReferenceEquals(_tempBrush, value))
                {
                    _tempBrush = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TempBrush)));
                }
            }
        }
    }

    private static readonly SolidColorBrush FallbackNormalBrush = new(Color.FromArgb(255, 61, 213, 152));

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

    private const int MaxHistorySamples = 30;
    private readonly Queue<double> _cpuTempHistory = new();
    private readonly Queue<double> _gpuTempHistory = new();
    private readonly Queue<double> _fanRpmHistory = new();
    private readonly ObservableCollection<CoreTempDisplayRow> _coreTempRows = [];
    private ChargeControlStatusDto? _latestChargeStatus;
    private static readonly SolidColorBrush FallbackWarningBrush = new(Color.FromArgb(255, 245, 166, 35));
    private static readonly SolidColorBrush FallbackHotBrush = new(Color.FromArgb(255, 255, 77, 79));
    private static readonly SolidColorBrush FallbackSecondaryBrush = new(Color.FromArgb(255, 160, 160, 175));
    private static readonly SolidColorBrush FallbackAccentBrush = new(Color.FromArgb(255, 229, 36, 59));
    private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0, 0, 0, 0));
    private static readonly SolidColorBrush WhiteBrush = new(Color.FromArgb(255, 255, 255, 255));

    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _isRefreshing;
    private ServiceStateDto? _latestState;
    private VitalsSnapshot? _latestSnapshot;

    public SystemVitalsPage()
    {
        InitializeComponent();
        CpuCoresItemsControl.ItemsSource = _coreTempRows;
        _refreshTimer.Tick += RefreshTimer_Tick;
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
        UpdateUnitToggleVisuals();
        BindStartupDrives();

        await RefreshAllAsync();
        if (App.CurrentMainWindow?.IsHiddenToTray != true)
        {
            _refreshTimer.Start();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _refreshTimer.Stop();
        _refreshTimer.Tick -= RefreshTimer_Tick;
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
                await RefreshAllAsync();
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
            UpdateUnitToggleVisuals();
            BindStartupDrives();
            if (_latestSnapshot is not null)
            {
                RenderSnapshot(_latestSnapshot, _latestState, recordHistory: false);
            }
            _ = RefreshAllAsync();
        });
    }

    private void BindStartupDrives()
    {
        string freeFormat = MainWindow.Loc("Vitals_DriveFreeFormat", "{0} free");
        string totalFormat = MainWindow.Loc("Vitals_DriveTotalFormat", "Total: {0}");
        DrivesItemsControl.ItemsSource = AppServiceLocator.VitalsReader.GetStartupDrives()
            .Select(d =>
            {
                double pct = Math.Clamp(d.UsagePercent, 0, 100);
                return new DriveDisplayRow
                {
                    Name = d.Name,
                    FreeText = string.Format(freeFormat, d.FreeText),
                    TotalText = string.Format(totalFormat, d.TotalText),
                    UsagePercent = pct,
                    UsageBrush = MainWindow.CreateUsageGradientBrush(pct)
                };
            })
            .ToList();
    }

    private async void RefreshTimer_Tick(object? sender, object e)
    {
        await RefreshAllAsync();
    }

    private async Task RefreshAllAsync()
    {
        if (_isRefreshing)
        {
            return;
        }

        _isRefreshing = true;
        try
        {
            ServiceStateDto? state = await AppServiceLocator.PipeClient.GetStateAsync();
            _latestState = state;
            _latestChargeStatus = await AppServiceLocator.PipeClient.GetChargeStatusAsync();

            VitalsSnapshot snapshot = AppServiceLocator.VitalsReader.Sample(
                state?.CpuTempC,
                state?.IgpuTempC,
                state?.IgpuLoadPercent,
                state?.DgpuLoadPercent);
            _latestSnapshot = snapshot;

            RenderSnapshot(snapshot, state, recordHistory: true);
            RenderPowerAndBattery(_latestChargeStatus, AppServiceLocator.Preferences.UseFahrenheit);
        }
        catch
        {
            // Keep UI responsive even if telemetry read hits a transient error.
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void RenderSnapshot(VitalsSnapshot snapshot, ServiceStateDto? state, bool recordHistory = true)
    {
        bool useF = AppServiceLocator.Preferences.UseFahrenheit;

        // GPU
        string gpuName = string.IsNullOrWhiteSpace(snapshot.DiscreteGpuName)
            ? snapshot.IntegratedGpuName
            : snapshot.DiscreteGpuName;
        GpuNameText.Text = string.IsNullOrWhiteSpace(gpuName) ? "GPU" : gpuName;

        bool dgpuActive = snapshot.DiscreteGpuActive;
        GpuStateBadgeText.Text = dgpuActive
            ? MainWindow.Loc("Vitals_GpuActive", "ACTIVE")
            : MainWindow.Loc("Vitals_GpuIdle", "SLEEPING");

        if (snapshot.DiscreteGpuTempC.HasValue && snapshot.DiscreteGpuTempC.Value > 0)
        {
            GpuTempText.Text = FormatTemp(snapshot.DiscreteGpuTempC.Value, useF);
            GpuTempText.Foreground = ResolveTemperatureBrush(snapshot.DiscreteGpuTempC.Value, gpuName);
        }
        else
        {
            GpuTempText.Text = "--";
            GpuTempText.Foreground = ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 160, 160, 175));
        }

        double dgpuLoad = Math.Clamp(Math.Max(snapshot.DiscreteGpuUsagePercent, state?.DgpuLoadPercent ?? 0), 0, 100);
        double igpuLoad = Math.Clamp(Math.Max(snapshot.IntegratedGpuUsagePercent, state?.IgpuLoadPercent ?? 0), 0, 100);

        double gpuUsage = dgpuActive ? dgpuLoad : igpuLoad;
        gpuUsage = Math.Clamp(gpuUsage, 0, 100);
        GpuUsageText.Text = $"{gpuUsage:F0}%";
        GpuUsageBar.Value = gpuUsage;
        GpuUsageBar.Foreground = MainWindow.CreateUsageGradientBrush(gpuUsage);

        string igpuName = string.IsNullOrWhiteSpace(snapshot.IntegratedGpuName) ? "iGPU" : snapshot.IntegratedGpuName;
        double? igpuTemp = state?.IgpuTempC ?? snapshot.IntegratedGpuTempC ?? state?.CpuTempC ?? snapshot.CpuTempC;
        string igpuTempPart = igpuTemp is > 0 ? $" · {FormatTemp(igpuTemp.Value, useF)}" : string.Empty;
        IgpuSummaryText.Text = $"iGPU: {igpuName} ({igpuLoad:F0}%){igpuTempPart}";

        // GPU / iGPU Details Drawer
        DetailDgpuNameText.Text = string.IsNullOrWhiteSpace(snapshot.DiscreteGpuName)
            ? MainWindow.Loc("Vitals_DiscreteGpuFallback", "Discrete GPU")
            : snapshot.DiscreteGpuName;
        double? dgpuTemp = snapshot.DiscreteGpuTempC ?? state?.GpuTempC;
        DetailDgpuTempText.Text = dgpuTemp is > 0
            ? string.Format(MainWindow.Loc("Vitals_TempPrefixFormat", "Temp: {0}"), FormatTemp(dgpuTemp.Value, useF))
            : MainWindow.Loc("Vitals_TempUnknown", "Temp: --");
        DetailDgpuTempText.Foreground = dgpuTemp is > 0
            ? ResolveTemperatureBrush(dgpuTemp.Value, gpuName)
            : ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 160, 160, 175));
        DetailDgpuLoadText.Text = dgpuActive
            ? string.Format(MainWindow.Loc("Vitals_LoadFormat", "Load: {0}%"), $"{dgpuLoad:F0}")
            : MainWindow.Loc("Vitals_LoadIdle", "Load: Idle");

        string pwrStr = snapshot.DiscreteGpuPowerW.HasValue ? $"{snapshot.DiscreteGpuPowerW.Value:F1} W" : "-- W";
        string vramStr = snapshot.DiscreteGpuVramUsedGb.HasValue && snapshot.DiscreteGpuVramTotalGb.HasValue
            ? $"{snapshot.DiscreteGpuVramUsedGb.Value:F2} / {snapshot.DiscreteGpuVramTotalGb.Value:F1} GB"
            : "-- / -- GB";
        string coreClkStr = snapshot.DiscreteGpuClockCoreMhz.HasValue ? $"{snapshot.DiscreteGpuClockCoreMhz.Value} MHz" : "-- MHz";
        string memClkStr = snapshot.DiscreteGpuClockMemoryMhz.HasValue ? $"{snapshot.DiscreteGpuClockMemoryMhz.Value} MHz" : "-- MHz";
        DetailDgpuExtraMetricsText.Text = string.Format(
            MainWindow.Loc("Vitals_DgpuExtraFormat", "Power: {0} · VRAM: {1} · Core: {2} · Mem: {3}"),
            pwrStr, vramStr, coreClkStr, memClkStr);

        DetailIgpuNameText.Text = igpuName;
        DetailIgpuTempText.Text = igpuTemp is > 0
            ? string.Format(MainWindow.Loc("Vitals_TempPrefixFormat", "Temp: {0}"), FormatTemp(igpuTemp.Value, useF))
            : MainWindow.Loc("Vitals_TempUnknown", "Temp: --");
        DetailIgpuTempText.Foreground = igpuTemp is > 0
            ? ResolveTemperatureBrush(igpuTemp.Value, isCpu: true)
            : ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 160, 160, 175));
        DetailIgpuLoadText.Text = string.Format(
            MainWindow.Loc("Vitals_LoadFormat", "Load: {0}%"),
            $"{igpuLoad:F0}");

        // CPU
        double cpuUsage = Math.Clamp(snapshot.CpuUsagePercent, 0, 100);
        CpuUsageText.Text = $"{cpuUsage:F0}%";
        UpdateRingGeometry(CpuRingCanvas, cpuUsage);
        CpuNameText.Text = string.IsNullOrWhiteSpace(snapshot.CpuName) ? "CPU" : snapshot.CpuName;

        if (snapshot.CpuTempC.HasValue && snapshot.CpuTempC.Value > 0)
        {
            CpuTempText.Text = FormatTemp(snapshot.CpuTempC.Value, useF);
            CpuTempText.Foreground = ResolveTemperatureBrush(snapshot.CpuTempC.Value, isCpu: true);
        }
        else
        {
            CpuTempText.Text = "--";
            CpuTempText.Foreground = ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 160, 160, 175));
        }

        // CPU Per-Core Details Drawer (only rebuild visual items when drawer is open)
        if (CpuDetailsDrawer.Visibility == Visibility.Visible)
        {
            UpdateCpuCoresDrawer(state, useF);
        }

        // RAM
        double ramUsage = Math.Clamp(snapshot.RamUsagePercent, 0, 100);
        RamUsageText.Text = $"{ramUsage:F0}%";
        UpdateRingGeometry(RamRingCanvas, ramUsage);
        RamRatioText.Text = $"{snapshot.RamUsedGb:F1} / {snapshot.RamTotalGb:F1} GB";

        // Network (Storage is bound once at startup via BindStartupDrives to prevent visual jumping)
        DownloadSpeedText.Text = $"{snapshot.NetworkDownloadMbps:F2} Mbps";
        UploadSpeedText.Text = $"{snapshot.NetworkUploadMbps:F2} Mbps";

        // 60-second live telemetry charts
        double cpuVal = snapshot.CpuTempC ?? state?.CpuTempC ?? 0;
        double gpuVal = dgpuTemp ?? igpuTemp ?? 0;
        double fanMaxRpm = state?.CurrentFanRpms.Count > 0 ? state.CurrentFanRpms.Max() : 0;

        if (recordHistory)
        {
            EnqueueHistorySample(_cpuTempHistory, cpuVal);
            EnqueueHistorySample(_gpuTempHistory, gpuVal);
            EnqueueHistorySample(_fanRpmHistory, fanMaxRpm);
        }

        string cpuTempDisp = cpuVal > 0 ? FormatTemp(cpuVal, useF) : "--";
        ChartCpuValueText.Text = $"{cpuTempDisp} · {cpuUsage:F0}%";

        string gpuTempDisp = gpuVal > 0 ? FormatTemp(gpuVal, useF) : "--";
        string gpuPwrDisp = snapshot.DiscreteGpuPowerW.HasValue ? $" · {snapshot.DiscreteGpuPowerW.Value:F1} W" : string.Empty;
        ChartGpuValueText.Text = $"{gpuTempDisp}{gpuPwrDisp}";

        ChartFanValueText.Text = fanMaxRpm > 0 ? $"{fanMaxRpm:F0} RPM" : "-- RPM";
        if (LiveChartsContentGrid.Visibility == Visibility.Visible)
        {
            RedrawTelemetryCharts();
        }

        // Your Settings + Service status
        if (state is not null)
        {
            SettingPowerValueText.Text = FormatPowerMode(state.PowerMode);
            SettingThermalValueText.Text = FormatThermalMode(state.ThermalMode);
            SettingFansValueText.Text = state.CurrentFanRpms.Count > 0
                ? string.Join(" / ", state.CurrentFanRpms.Select(r => $"{r} RPM"))
                : "-- RPM";

            UpdateQuickModeVisuals(state.PowerMode);

            ServiceLinkStatusText.Text = string.IsNullOrWhiteSpace(state.LastWmiError)
                ? MainWindow.Loc("Vitals_ServiceConnected", "Hardware service: connected")
                : $"{MainWindow.Loc("Vitals_ServiceWarning", "WMI notice:")} {state.LastWmiError}";
        }
        else
        {
            SettingPowerValueText.Text = "--";
            SettingThermalValueText.Text = "--";
            SettingFansValueText.Text = "-- RPM";
            ServiceLinkStatusText.Text = MainWindow.Loc(
                "Vitals_ServiceOffline",
                "Hardware service offline (run VictusControlCenter.Service for WMI/fan control).");
        }
    }

    private async void QuickModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string modeTag)
        {
            return;
        }

        OmenPowerMode targetMode = modeTag switch
        {
            "Eco" => OmenPowerMode.Eco,
            "Performance" => OmenPowerMode.Performance,
            _ => OmenPowerMode.Balanced
        };

        UpdateQuickModeVisuals(targetMode);

        SetPowerModeRequest req = new()
        {
            PowerMode = targetMode
        };
        (bool success, string? error) = await AppServiceLocator.PipeClient.SetPowerModeAsync(req);
        if (!success && !string.IsNullOrWhiteSpace(error))
        {
            ServiceLinkStatusText.Text = error;
        }

        await RefreshAllAsync();
    }

    private void TempUnitButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string unitTag)
        {
            AppServiceLocator.Preferences.UseFahrenheit = string.Equals(unitTag, "F", StringComparison.OrdinalIgnoreCase);
            UpdateUnitToggleVisuals();
            if (_latestSnapshot is not null)
            {
                RenderSnapshot(_latestSnapshot, _latestState, recordHistory: false);
            }
        }
    }

    private void YourSettingsBadgeButton_Click(object sender, RoutedEventArgs e)
    {
        App.CurrentMainWindow?.NavigateToSection("PerformanceControl");
    }

    private void GpuMetricCard_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        GpuDetailsDrawer.Visibility = GpuDetailsDrawer.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void CloseGpuDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        GpuDetailsDrawer.Visibility = Visibility.Collapsed;
    }

    private void CpuMetricCard_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        bool opening = CpuDetailsDrawer.Visibility != Visibility.Visible;
        CpuDetailsDrawer.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        if (opening)
        {
            UpdateCpuCoresDrawer(_latestState, AppServiceLocator.Preferences.UseFahrenheit);
        }
    }

    private void UpdateCpuCoresDrawer(ServiceStateDto? state, bool useF)
    {
        CpuSourceBadgeText.Text = !string.IsNullOrWhiteSpace(state?.CpuTempSource)
            ? string.Format(MainWindow.Loc("Vitals_SourceFormat", "Source: {0}"), state.CpuTempSource)
            : MainWindow.Loc("Vitals_SourceUnknown", "Source: --");
        List<CpuCoreTempDto> cores = state?.CpuCoreTemps ?? [];
        if (cores.Count > 0)
        {
            CpuCoresEmptyText.Visibility = Visibility.Collapsed;
            CpuCoresItemsControl.Visibility = Visibility.Visible;

            while (_coreTempRows.Count > cores.Count)
            {
                _coreTempRows.RemoveAt(_coreTempRows.Count - 1);
            }

            for (int i = 0; i < cores.Count; i++)
            {
                CpuCoreTempDto c = cores[i];
                string name = LocalizeCoreName(c.Name);
                string tempText = FormatTemp(c.TempC, useF);
                Brush brush = ResolveTemperatureBrush(c.TempC, isCpu: true);

                if (i < _coreTempRows.Count)
                {
                    CoreTempDisplayRow row = _coreTempRows[i];
                    row.CoreName = name;
                    row.TempText = tempText;
                    row.TempBrush = brush;
                }
                else
                {
                    _coreTempRows.Add(new CoreTempDisplayRow
                    {
                        CoreName = name,
                        TempText = tempText,
                        TempBrush = brush
                    });
                }
            }
        }
        else
        {
            _coreTempRows.Clear();
            CpuCoresItemsControl.Visibility = Visibility.Collapsed;
            CpuCoresEmptyText.Visibility = Visibility.Visible;
        }
    }

    private void CloseCpuDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        CpuDetailsDrawer.Visibility = Visibility.Collapsed;
    }

    private void LiveChartsHeader_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        ToggleLiveChartsCollapsed();
    }

    private void LiveChartsToggleButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleLiveChartsCollapsed();
    }

    private void ToggleLiveChartsCollapsed()
    {
        AppServiceLocator.Preferences.LiveTelemetryCollapsed = !AppServiceLocator.Preferences.LiveTelemetryCollapsed;
        UpdateLiveChartsCollapseVisuals();
    }

    private void UpdateLiveChartsCollapseVisuals()
    {
        bool collapsed = AppServiceLocator.Preferences.LiveTelemetryCollapsed;
        LiveChartsContentGrid.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        LiveChartsToggleButton.Content = collapsed
            ? MainWindow.Loc("Vitals_ShowCharts", "Show ▾")
            : MainWindow.Loc("Vitals_HideCharts", "Hide ▴");
        if (!collapsed)
        {
            RedrawTelemetryCharts();
        }
    }

    private void ApplyLocalization()
    {
        PageTitleText.Text = MainWindow.Loc("Nav_SystemVitals", "System Vitals");
        string localModel = MainWindow.ReadLocalBiosIdentity().SystemModel;
        DeviceSubtitleText.Text = !string.IsNullOrWhiteSpace(localModel)
            ? localModel
            : MainWindow.Loc("Vitals_DeviceSubtitle", "VICTUS by HP Gaming Laptop");

        QuickEcoButton.Content = MainWindow.Loc("Mode_Eco_Upper", "ECO");
        QuickBalancedButton.Content = MainWindow.Loc("Mode_Balanced_Upper", "BALANCED");
        QuickPerformanceButton.Content = MainWindow.Loc("Mode_Performance_Upper", "PERFORMANCE");

        GpuCardTitle.Text = MainWindow.Loc("Vitals_Gpu", "GPU");
        GpuTempLabel.Text = MainWindow.Loc("Vitals_Temp", "TEMP");
        GpuLoadLabel.Text = MainWindow.Loc("Vitals_Utilization", "UTILIZATION");
        GpuClickHintText.Text = MainWindow.Loc("Vitals_GpuClickHint", "Click box for iGPU & dGPU details ▾");
        CpuCardTitle.Text = MainWindow.Loc("Vitals_Cpu", "CPU");
        CpuCoresHintText.Text = MainWindow.Loc("Vitals_CoresHint", "Cores ▾");
        GpuDetailsTitleText.Text = MainWindow.Loc("Vitals_GpuDetailsTitle", "GPU & iGPU TELEMETRY");
        DgpuSectionLabelText.Text = MainWindow.Loc("Vitals_DgpuSectionLabel", "DISCRETE GPU (NVIDIA / dGPU)");
        IgpuSectionLabelText.Text = MainWindow.Loc("Vitals_IgpuSectionLabel", "INTEGRATED GPU (iGPU)");
        CpuCoresDrawerTitleText.Text = MainWindow.Loc("Vitals_CpuCoresTitle", "CPU CORE TEMPERATURES");
        CpuCoresEmptyText.Text = MainWindow.Loc("Vitals_CpuCoresEmpty", "Per-core DTS readings require the PawnIO driver (or HWiNFO64 Shared Memory).");
        RamCardTitle.Text = MainWindow.Loc("Vitals_Ram", "MEMORY (RAM)");
        RamFooterText.Text = MainWindow.Loc("Vitals_SystemMemory", "System Memory");
        StorageCardTitle.Text = MainWindow.Loc("Vitals_Storage", "STORAGE");

        YourSettingsTitle.Text = MainWindow.Loc("Vitals_YourSettings", "YOUR SETTINGS");
        SettingPowerLabel.Text = MainWindow.Loc("Perf_PowerMode", "Power Mode");
        SettingThermalLabel.Text = MainWindow.Loc("Perf_ThermalControl", "Thermal Control");
        SettingFansLabel.Text = MainWindow.Loc("Vitals_Fans", "Fans");
        SettingNavigateHintText.Text = MainWindow.Loc("Vitals_ClickConfigurePerf", "Click to configure Performance Control →");

        NetworkCardTitle.Text = MainWindow.Loc("Vitals_Network", "NETWORK");
        DownloadLabelText.Text = MainWindow.Loc("Vitals_Download", "DOWNLOAD");
        UploadLabelText.Text = MainWindow.Loc("Vitals_Upload", "UPLOAD");

        PowerCardTitle.Text = MainWindow.Loc("Vitals_PowerBattery", "POWER & BATTERY");
        PowerSourceLabelText.Text = MainWindow.Loc("Vitals_PowerSource", "POWER SOURCE");
        PowerRateLabelText.Text = MainWindow.Loc("Vitals_PowerRate", "POWER RATE");

        LiveChartsCardTitle.Text = MainWindow.Loc("Vitals_LiveChartsTitle", "LIVE TELEMETRY (60s)");
        ChartCpuLabel.Text = MainWindow.Loc("Vitals_ChartCpuLabel", "CPU TEMP & LOAD");
        ChartGpuLabel.Text = MainWindow.Loc("Vitals_ChartGpuLabel", "GPU TEMP & POWER");
        ChartFanLabel.Text = MainWindow.Loc("Vitals_ChartFanLabel", "FAN SPEED (RPM)");
        UpdateLiveChartsCollapseVisuals();
    }

    private void TelemetryChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RedrawTelemetryCharts();
    }

    private static void EnqueueHistorySample(Queue<double> queue, double value)
    {
        queue.Enqueue(Math.Max(0, value));
        while (queue.Count > MaxHistorySamples)
        {
            queue.Dequeue();
        }
    }

    private void RedrawTelemetryCharts()
    {
        DrawSparkline(ChartCpuCanvas, _cpuTempHistory, 25.0, 100.0, Color.FromArgb(255, 233, 46, 99));
        DrawSparkline(ChartGpuCanvas, _gpuTempHistory, 25.0, 95.0, Color.FromArgb(255, 255, 122, 24));
        DrawSparkline(ChartFanCanvas, _fanRpmHistory, 0.0, 6000.0, Color.FromArgb(255, 56, 189, 248));
    }

    private static void DrawSparkline(Canvas canvas, Queue<double> samples, double minVal, double maxVal, Color strokeColor)
    {
        canvas.Children.Clear();
        double w = canvas.ActualWidth;
        double h = canvas.ActualHeight;
        if (w <= 4 || h <= 4 || samples.Count == 0)
        {
            return;
        }

        double[] arr = [.. samples];
        double range = Math.Max(1.0, maxVal - minVal);
        const double padY = 4.0;
        double usableH = Math.Max(4.0, h - padY * 2);

        var linePoints = new PointCollection();
        var fillPoints = new PointCollection();

        if (arr.Length == 1)
        {
            double norm = Math.Clamp((arr[0] - minVal) / range, 0.0, 1.0);
            double y = h - padY - norm * usableH;
            linePoints.Add(new Point(0, y));
            linePoints.Add(new Point(w, y));
            fillPoints.Add(new Point(0, h));
            fillPoints.Add(new Point(0, y));
            fillPoints.Add(new Point(w, y));
            fillPoints.Add(new Point(w, h));
        }
        else
        {
            fillPoints.Add(new Point(0, h));
            for (int i = 0; i < arr.Length; i++)
            {
                double x = (double)i / (MaxHistorySamples - 1) * w;
                if (arr.Length < MaxHistorySamples)
                {
                    x = (double)i / (arr.Length - 1) * w;
                }

                double norm = Math.Clamp((arr[i] - minVal) / range, 0.0, 1.0);
                double y = h - padY - norm * usableH;
                var pt = new Point(x, y);
                linePoints.Add(pt);
                fillPoints.Add(pt);
            }
            double lastX = linePoints[^1].X;
            fillPoints.Add(new Point(lastX, h));
        }

        var fillPolygon = new Polygon
        {
            Points = fillPoints,
            Fill = new SolidColorBrush(Color.FromArgb(36, strokeColor.R, strokeColor.G, strokeColor.B))
        };
        canvas.Children.Add(fillPolygon);

        var polyline = new Polyline
        {
            Points = linePoints,
            Stroke = new SolidColorBrush(strokeColor),
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round
        };
        canvas.Children.Add(polyline);
    }

    private void RenderPowerAndBattery(ChargeControlStatusDto? charge, bool useF)
    {
        bool hasSysStatus = GetSystemPowerStatus(out SYSTEM_POWER_STATUS sysStatus);
        bool onAc = charge?.OnAc ?? (hasSysStatus && sysStatus.ACLineStatus == 1);
        byte pct = charge?.CapacityPercent ?? (hasSysStatus && sysStatus.BatteryLifePercent <= 100 ? sysStatus.BatteryLifePercent : (byte)0);

        BatteryPercentBadgeText.Text = pct > 0 ? $"{pct}%" : "--%";
        PowerSourceValueText.Text = onAc
            ? MainWindow.Loc("Vitals_AcAdapter", "AC Adapter")
            : MainWindow.Loc("Vitals_OnBattery", "On Battery");

        if (charge is not null && charge.RateMw.HasValue)
        {
            double watts = Math.Abs(charge.RateMw.Value) / 1000.0;
            if (charge.IsCharging && watts > 0.2)
            {
                PowerRateValueText.Text = $"+{watts:F1} W ({MainWindow.Loc("Vitals_Charging", "Charging")})";
                PowerRateValueText.Foreground = ResolveBrush("OmenStatusNormalBrush", Color.FromArgb(255, 61, 213, 152));
            }
            else if (charge.IsDischarging && watts > 0.2)
            {
                PowerRateValueText.Text = $"-{watts:F1} W ({MainWindow.Loc("Vitals_Discharging", "Discharging")})";
                PowerRateValueText.Foreground = ResolveBrush(onAc ? "OmenStatusHotBrush" : "OmenStatusWarningBrush", Color.FromArgb(255, 245, 166, 35));
            }
            else
            {
                PowerRateValueText.Text = $"0.0 W ({MainWindow.Loc("Vitals_Idle", "Idle")})";
                PowerRateValueText.Foreground = ResolveBrush("OmenPrimaryTextBrush", Colors.White);
            }
        }
        else
        {
            PowerRateValueText.Text = "-- W";
            PowerRateValueText.Foreground = ResolveBrush("OmenPrimaryTextBrush", Colors.White);
        }

        var parts = new List<string>();
        if (charge?.VoltageMv is > 0)
        {
            parts.Add($"{charge.VoltageMv.Value / 1000.0:F2} V");
        }
        if (charge?.TemperatureC is > 0)
        {
            parts.Add(FormatTemp(charge.TemperatureC.Value, useF));
        }
        if (!onAc && hasSysStatus && sysStatus.BatteryLifeTime != uint.MaxValue && sysStatus.BatteryLifeTime > 0)
        {
            TimeSpan rem = TimeSpan.FromSeconds(sysStatus.BatteryLifeTime);
            parts.Add($"{(int)rem.TotalHours}h {rem.Minutes:D2}m");
        }
        PowerDetailSubText.Text = parts.Count > 0 ? string.Join(" · ", parts) : "--";
    }

    private void UpdateQuickModeVisuals(OmenPowerMode activeMode)
    {
        ApplySegmentState(QuickEcoButton, activeMode == OmenPowerMode.Eco);
        ApplySegmentState(QuickBalancedButton, activeMode == OmenPowerMode.Balanced);
        ApplySegmentState(QuickPerformanceButton, activeMode == OmenPowerMode.Performance);
    }

    private void UpdateUnitToggleVisuals()
    {
        bool useF = AppServiceLocator.Preferences.UseFahrenheit;
        ApplySegmentState(CelsiusButton, !useF);
        ApplySegmentState(FahrenheitButton, useF);
    }

    private static void ApplySegmentState(Button button, bool isActive)
    {
        MainWindow.ApplyGradientButtonState(
            button,
            isActive,
            ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 160, 160, 175)));
    }

    private static void UpdateRingGeometry(Canvas ringCanvas, double percent)
    {
        ringCanvas.Children.Clear();

        double clamped = Math.Clamp(percent, 0, 100);
        if (clamped <= 0.1)
        {
            return;
        }

        const double center = 58.0;
        const double radius = 53.0;
        const double stepPercent = 2.0;

        for (double segStart = 0.0; segStart < clamped; segStart += stepPercent)
        {
            double segEnd = Math.Min(segStart + stepPercent, clamped);
            if (segEnd - segStart <= 0.01)
            {
                continue;
            }

            double startDeg = (segStart / 100.0) * 360.0;
            double endDeg = (segEnd / 100.0) * 360.0;
            double startRad = (-Math.PI / 2.0) + (startDeg * Math.PI / 180.0);
            double endRad = (-Math.PI / 2.0) + (endDeg * Math.PI / 180.0);

            Point startPoint = new(
                center + radius * Math.Cos(startRad),
                center + radius * Math.Sin(startRad));
            Point endPoint = new(
                center + radius * Math.Cos(endRad),
                center + radius * Math.Sin(endRad));

            ArcSegment arc = new()
            {
                Point = endPoint,
                Size = new Size(radius, radius),
                IsLargeArc = (endDeg - startDeg) > 180.0,
                SweepDirection = SweepDirection.Clockwise
            };

            PathFigure figure = new()
            {
                StartPoint = startPoint,
                IsClosed = false
            };
            figure.Segments.Add(arc);

            PathGeometry geometry = new();
            geometry.Figures.Add(figure);

            double midPercent = (segStart + segEnd) * 0.5;
            Color segColor = MainWindow.InterpolateUsageColor(midPercent / 100.0);

            Microsoft.UI.Xaml.Shapes.Path segmentPath = new()
            {
                Data = geometry,
                Stroke = new SolidColorBrush(segColor),
                StrokeThickness = 10,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };

            ringCanvas.Children.Add(segmentPath);
        }
    }

    private static string FormatTemp(double tempC, bool useFahrenheit)
    {
        if (useFahrenheit)
        {
            double tempF = (tempC * 9.0 / 5.0) + 32.0;
            return $"{tempF:F0}°F";
        }

        return $"{tempC:F0}°C";
    }

    private static Brush ResolveTemperatureBrush(double tempC, string gpuName = "", bool isCpu = false)
    {
        double warningThreshold = 85.0;
        double hotThreshold = 95.0;

        if (!isCpu)
        {
            GpuThermalThreshold? threshold = OmenDataLoader.GetGpuThreshold(
                string.IsNullOrWhiteSpace(gpuName) ? "NVIDIA Default" : gpuName);
            if (threshold is not null)
            {
                warningThreshold = threshold.Normal;
                hotThreshold = threshold.Warning;
            }
        }

        if (tempC >= hotThreshold)
        {
            return ResolveBrush("OmenStatusHotBrush", Color.FromArgb(255, 255, 77, 79));
        }

        if (tempC >= warningThreshold)
        {
            return ResolveBrush("OmenStatusWarningBrush", Color.FromArgb(255, 245, 166, 35));
        }

        return ResolveBrush("OmenStatusNormalBrush", Color.FromArgb(255, 61, 213, 152));
    }

    private static string LocalizeCoreName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return rawName;
        }

        string prefix = MainWindow.Loc("Vitals_CorePrefix", "Core #");
        string name = rawName
            .Replace("CPU Core #", prefix, StringComparison.OrdinalIgnoreCase)
            .Replace("Core #", prefix, StringComparison.OrdinalIgnoreCase);
        return name;
    }

    private static string FormatPowerMode(OmenPowerMode mode) => mode switch
    {
        OmenPowerMode.Eco => MainWindow.Loc("Mode_Eco", "Eco"),
        OmenPowerMode.Performance => MainWindow.Loc("Mode_Performance", "Performance"),
        OmenPowerMode.Cool => MainWindow.Loc("Mode_Cool", "Cool"),
        OmenPowerMode.Quiet => MainWindow.Loc("Mode_Quiet", "Quiet"),
        OmenPowerMode.Extreme => MainWindow.Loc("Mode_Extreme", "Extreme"),
        _ => MainWindow.Loc("Mode_Balanced", "Balanced")
    };

    private static string FormatThermalMode(OmenThermalMode mode) => mode switch
    {
        OmenThermalMode.Max => MainWindow.Loc("Thermal_Max", "Max"),
        OmenThermalMode.Quiet => MainWindow.Loc("Thermal_Quiet", "Quiet"),
        OmenThermalMode.Manual => MainWindow.Loc("Thermal_Manual", "Manual"),
        _ => MainWindow.Loc("Thermal_Auto", "Auto")
    };

    private static Brush ResolveBrush(string key, Color fallback)
    {
        if (Application.Current.Resources.TryGetValue(key, out object? res) && res is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }
}
