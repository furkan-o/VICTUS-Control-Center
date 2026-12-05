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
using System.Text;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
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

    private sealed class StorageHealthDisplayRow
    {
        public string Summary { get; init; } = string.Empty;
    }

    private sealed class ProcessDisplayRow
    {
        public string Title { get; init; } = string.Empty;
        public string CpuText { get; init; } = string.Empty;
        public string RamText { get; init; } = string.Empty;
        public string GpuText { get; init; } = string.Empty;
        public string DgpuBadgeText { get; init; } = string.Empty;
        public Visibility DgpuBadgeVisibility { get; init; } = Visibility.Collapsed;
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

    private const int RingSegmentCount = 50;

    private readonly ObservableCollection<CoreTempDisplayRow> _coreTempRows = [];
    private readonly Microsoft.UI.Xaml.Shapes.Path[] _cpuRingSegments = new Microsoft.UI.Xaml.Shapes.Path[RingSegmentCount];
    private readonly Microsoft.UI.Xaml.Shapes.Path[] _ramRingSegments = new Microsoft.UI.Xaml.Shapes.Path[RingSegmentCount];
    private readonly LinearGradientBrush?[] _gpuBarBrushCache = new LinearGradientBrush?[21];

    private static readonly SolidColorBrush FallbackWarningBrush = new(Color.FromArgb(255, 245, 166, 35));
    private static readonly SolidColorBrush FallbackHotBrush = new(Color.FromArgb(255, 255, 77, 79));
    private static readonly SolidColorBrush FallbackSecondaryBrush = new(Color.FromArgb(255, 160, 160, 175));
    private static readonly SolidColorBrush FallbackAccentBrush = new(Color.FromArgb(255, 229, 36, 59));
    private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0, 0, 0, 0));
    private static readonly SolidColorBrush WhiteBrush = new(Color.FromArgb(255, 255, 255, 255));

    private DispatcherTimer? _topProcsTimer;
    private bool _isPageActive;
    private bool _topProcsExpanded;
    private bool _isSamplingProcs;
    private string _lastDrivesSignature = string.Empty;
    private ChargeControlStatusDto? _latestChargeStatus;
    private ServiceStateDto? _latestState;
    private VitalsSnapshot? _latestSnapshot;
    private HardwareCapabilitiesDto? _latestCapabilities;
    private IReadOnlyList<DgpuProcessDto> _latestDgpuProcesses = [];
    private SystemVitalsReader.SystemHardwareInfoSnapshot? _hardwareInfo;
    private bool _deviceSpecsExpanded = true;

    public SystemVitalsPage()
    {
        InitializeComponent();
        CpuCoresItemsControl.ItemsSource = _coreTempRows;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isPageActive = true;
        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        AppServiceLocator.TelemetryHub.TelemetryUpdated += OnTelemetryUpdated;

        ApplyLocalization();
        UpdateUnitToggleVisuals();
        UpdateCsvButtonVisuals();
        UpdateDeviceSpecsCollapseVisuals();

        if (AppServiceLocator.TelemetryHub.LatestFrame is { } latest)
        {
            ApplyTelemetryFrame(latest);
        }
        else
        {
            RenderDrives(AppServiceLocator.VitalsReader.GetDrivesSnapshot());
        }

        _ = RefreshHardwareInfoAsync();
        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _isPageActive = false;
        StopTopProcessesTimer();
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
            UpdateUnitToggleVisuals();
            UpdateCsvButtonVisuals();
            _lastDrivesSignature = string.Empty;
            if (AppServiceLocator.TelemetryHub.LatestFrame is { } latest)
            {
                ApplyTelemetryFrame(latest);
            }
            if (_topProcsExpanded)
            {
                _ = SampleAndRenderTopProcessesAsync();
            }
        });
    }

    private void ApplyTelemetryFrame(TelemetryFrame frame)
    {
        _latestState = frame.ServiceState;
        _latestChargeStatus = frame.ChargeStatus;
        _latestSnapshot = frame.Vitals;
        bool capsArrived = _latestCapabilities is null && frame.Capabilities is not null;
        if (frame.Capabilities is not null)
        {
            _latestCapabilities = frame.Capabilities;
        }
        _latestDgpuProcesses = frame.DgpuProcesses;

        if (capsArrived ||
            (_hardwareInfo is not null &&
             frame.Vitals.DiscreteGpuVramTotalGb is > 0 &&
             _hardwareInfo.GraphicsSummary != $"{frame.Vitals.DiscreteGpuVramTotalGb:0.#} GB"))
        {
            _ = RefreshHardwareInfoAsync();
        }

        RenderDrives(frame.Vitals.Drives);
        RenderSnapshot(frame.Vitals, frame.ServiceState);
        RenderPowerAndBattery(frame.ChargeStatus, AppServiceLocator.Preferences.UseFahrenheit);
        RenderSessionStats(AppServiceLocator.Preferences.UseFahrenheit);
    }

    private void RenderDrives(IReadOnlyList<StorageDriveInfo> drives)
    {
        string sig = string.Join('|', drives.Select(d => $"{d.Name}:{d.FreeBytes:0}:{d.TotalBytes:0}"));
        if (string.Equals(sig, _lastDrivesSignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastDrivesSignature = sig;
        string freeFormat = MainWindow.Loc("Vitals_DriveFreeFormat", "{0} free");
        string totalFormat = MainWindow.Loc("Vitals_DriveTotalFormat", "Total: {0}");
        DrivesItemsControl.ItemsSource = drives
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

    private void RenderSnapshot(VitalsSnapshot snapshot, ServiceStateDto? state)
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
        GpuUsageBar.Foreground = GetCachedUsageBarBrush(gpuUsage);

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
        UpdateRingGeometry(CpuRingCanvas, _cpuRingSegments, cpuUsage);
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

        RenderCpuExtendedMetrics(state);

        // CPU Per-Core Details Drawer (only rebuild visual items when drawer is open)
        if (CpuDetailsDrawer.Visibility == Visibility.Visible)
        {
            UpdateCpuCoresDrawer(state, useF);
        }

        // RAM
        double ramUsage = Math.Clamp(snapshot.RamUsagePercent, 0, 100);
        RamUsageText.Text = $"{ramUsage:F0}%";
        UpdateRingGeometry(RamRingCanvas, _ramRingSegments, ramUsage);
        RamRatioText.Text = $"{snapshot.RamUsedGb:F1} / {snapshot.RamTotalGb:F1} GB";

        // Storage S.M.A.R.T. health
        RenderStorageHealth(state?.StorageHealth, useF);

        // Network
        DownloadSpeedText.Text = $"{snapshot.NetworkDownloadMbps:F2} Mbps";
        UploadSpeedText.Text = $"{snapshot.NetworkUploadMbps:F2} Mbps";

        // 60-second live telemetry charts (backed by TelemetryHub ring buffer)
        double cpuVal = snapshot.CpuTempC ?? state?.CpuTempC ?? 0;
        double gpuVal = dgpuTemp ?? igpuTemp ?? 0;
        double fanMaxRpm = state?.CurrentFanRpms.Count > 0 ? state.CurrentFanRpms.Max() : 0;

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
        await AppServiceLocator.PipeClient.SetPowerModeAsync(req);
        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    private void TempUnitButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string unitTag)
        {
            AppServiceLocator.Preferences.UseFahrenheit = string.Equals(unitTag, "F", StringComparison.OrdinalIgnoreCase);
            UpdateUnitToggleVisuals();
            if (_latestSnapshot is not null)
            {
                bool useF = AppServiceLocator.Preferences.UseFahrenheit;
                RenderSnapshot(_latestSnapshot, _latestState);
                RenderPowerAndBattery(_latestChargeStatus, useF);
                RenderSessionStats(useF);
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
        ResetStatsButton.Content = MainWindow.Loc("Vitals_ResetStatsBtn", "Reset Stats");
        TopProcsCardTitle.Text = MainWindow.Loc("Vitals_TopProcsTitle", "TOP PROCESSES & dGPU ACTIVITY");
        TopProcessesEmptyText.Text = MainWindow.Loc("Vitals_TopProcsEmpty", "Expand to sample live CPU, RAM, and NVIDIA dGPU process activity.");
        DeviceSpecsCardTitle.Text = MainWindow.Loc("Vitals_DeviceSpecsTitle", "DEVICE & HARDWARE SPECS");
        CopySpecsButtonText.Text = MainWindow.Loc("Vitals_CopySpecsBtn", "Copy");
        SpecTileProcessorLabel.Text = MainWindow.Loc("Vitals_SpecProcessor", "Processor");
        SpecTileRamLabel.Text = MainWindow.Loc("Vitals_SpecRam", "Installed RAM");
        SpecTileGpuLabel.Text = MainWindow.Loc("Vitals_SpecGraphics", "Graphics card");
        SpecTileStorageLabel.Text = MainWindow.Loc("Vitals_SpecStorage", "Storage");
        SpecRowDeviceNameLabel.Text = MainWindow.Loc("Vitals_SpecDeviceName", "Device name");
        SpecRowModelLabel.Text = MainWindow.Loc("Vitals_SpecLaptopModel", "Laptop model");
        SpecRowProcessorLabel.Text = MainWindow.Loc("Vitals_SpecProcessor", "Processor");
        SpecRowRamLabel.Text = MainWindow.Loc("Vitals_SpecRam", "Installed RAM");
        SpecRowGpuLabel.Text = MainWindow.Loc("Vitals_SpecGraphics", "Graphics card");
        SpecRowStorageLabel.Text = MainWindow.Loc("Vitals_SpecStorage", "Storage");
        SpecRowBiosLabel.Text = MainWindow.Loc("Vitals_SpecBiosVersion", "BIOS version");
        SpecRowOsLabel.Text = MainWindow.Loc("Vitals_SpecOsAppVersion", "OS / App version");
        UpdateCsvButtonVisuals();
        UpdateLiveChartsCollapseVisuals();
        UpdateTopProcsCollapseVisuals();
        UpdateDeviceSpecsCollapseVisuals();
        RenderHardwareInfo();
    }

    private async Task RefreshHardwareInfoAsync()
    {
        VitalsSnapshot? vitals = _latestSnapshot;
        HardwareCapabilitiesDto? caps = _latestCapabilities;
        SystemVitalsReader.SystemHardwareInfoSnapshot info = await Task.Run(
            () => AppServiceLocator.VitalsReader.GetHardwareInfoSnapshot(vitals, caps));
        if (!_isPageActive)
        {
            return;
        }

        _hardwareInfo = info;
        RenderHardwareInfo();
    }

    private void RenderHardwareInfo()
    {
        if (_hardwareInfo is null)
        {
            return;
        }

        SpecTileProcessorValue.Text = _hardwareInfo.ProcessorName;
        SpecTileProcessorSub.Text = _hardwareInfo.ProcessorSub;
        SpecTileRamValue.Text = _hardwareInfo.RamSummary;
        SpecTileRamSub.Text = _hardwareInfo.RamSub;
        SpecTileGpuValue.Text = _hardwareInfo.GraphicsSummary;
        SpecTileGpuSub.Text = _hardwareInfo.GraphicsSub;
        SpecTileStorageValue.Text = _hardwareInfo.StorageSummary;
        SpecTileStorageSub.Text = _hardwareInfo.StorageSub;

        SpecRowDeviceNameValue.Text = _hardwareInfo.DeviceName;
        SpecRowModelValue.Text = _hardwareInfo.ModelSummary;
        SpecRowProcessorValue.Text = $"{_hardwareInfo.ProcessorName} ({_hardwareInfo.ProcessorSub})";
        SpecRowRamValue.Text = $"{_hardwareInfo.RamSummary} ({_hardwareInfo.RamSub})";
        SpecRowGpuValue.Text = string.IsNullOrWhiteSpace(_hardwareInfo.GraphicsDetail)
            ? _hardwareInfo.GraphicsSummary
            : _hardwareInfo.GraphicsDetail;
        SpecRowStorageValue.Text = string.IsNullOrWhiteSpace(_hardwareInfo.StorageSub)
            ? _hardwareInfo.StorageSummary
            : $"{_hardwareInfo.StorageSummary} ({_hardwareInfo.StorageSub})";
        SpecRowBiosValue.Text = _hardwareInfo.BiosVersion;
        SpecRowOsValue.Text = $"{_hardwareInfo.OsVersion} · VICTUS Control Center v{_hardwareInfo.AppVersion}";
    }

    private void DeviceSpecsHeader_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        ToggleDeviceSpecsExpanded();
    }

    private void DeviceSpecsToggleButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleDeviceSpecsExpanded();
    }

    private void ToggleDeviceSpecsExpanded()
    {
        _deviceSpecsExpanded = !_deviceSpecsExpanded;
        UpdateDeviceSpecsCollapseVisuals();
    }

    private void UpdateDeviceSpecsCollapseVisuals()
    {
        if (DeviceSpecsDetailsPanel is null || DeviceSpecsToggleButton is null)
        {
            return;
        }

        DeviceSpecsDetailsPanel.Visibility = _deviceSpecsExpanded ? Visibility.Visible : Visibility.Collapsed;
        DeviceSpecsToggleButton.Content = _deviceSpecsExpanded
            ? MainWindow.Loc("Vitals_HideCharts", "Hide ▴")
            : MainWindow.Loc("Vitals_ShowCharts", "Show ▾");
    }

    private async void CopySpecsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_hardwareInfo is null)
        {
            await RefreshHardwareInfoAsync();
        }
        if (_hardwareInfo is null)
        {
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"{MainWindow.Loc("Vitals_SpecDeviceName", "Device name")}: {_hardwareInfo.DeviceName}");
        sb.AppendLine($"{MainWindow.Loc("Vitals_SpecLaptopModel", "Laptop model")}: {_hardwareInfo.ModelSummary}");
        sb.AppendLine($"{MainWindow.Loc("Vitals_SpecProcessor", "Processor")}: {_hardwareInfo.ProcessorName} ({_hardwareInfo.ProcessorSub})");
        sb.AppendLine($"{MainWindow.Loc("Vitals_SpecRam", "Installed RAM")}: {_hardwareInfo.RamSummary} ({_hardwareInfo.RamSub})");
        sb.AppendLine($"{MainWindow.Loc("Vitals_SpecGraphics", "Graphics card")}: {_hardwareInfo.GraphicsDetail.Replace(Environment.NewLine, " | ")}");
        sb.AppendLine($"{MainWindow.Loc("Vitals_SpecStorage", "Storage")}: {_hardwareInfo.StorageSummary} ({_hardwareInfo.StorageSub})");
        sb.AppendLine($"{MainWindow.Loc("Vitals_SpecBiosVersion", "BIOS version")}: {_hardwareInfo.BiosVersion}");
        sb.AppendLine($"{MainWindow.Loc("Vitals_SpecOsAppVersion", "OS / App version")}: {_hardwareInfo.OsVersion} · v{_hardwareInfo.AppVersion}");

        var pkg = new DataPackage();
        pkg.SetText(sb.ToString().TrimEnd());
        Clipboard.SetContent(pkg);

        CopySpecsButtonText.Text = MainWindow.Loc("Vitals_CopiedSpecsBtn", "Copied");
        await Task.Delay(1800);
        if (_isPageActive)
        {
            CopySpecsButtonText.Text = MainWindow.Loc("Vitals_CopySpecsBtn", "Copy");
        }
    }

    private void TelemetryChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RedrawTelemetryCharts();
    }

    private void RedrawTelemetryCharts()
    {
        TelemetryHistorySnapshot hist = AppServiceLocator.TelemetryHub.GetHistorySnapshot();
        DrawSparkline(ChartCpuCanvas, hist.CpuTempHistory, 25.0, 100.0, Color.FromArgb(255, 233, 46, 99));
        DrawSparkline(ChartGpuCanvas, hist.GpuTempHistory, 25.0, 95.0, Color.FromArgb(255, 255, 122, 24));
        DrawSparkline(ChartFanCanvas, hist.Fan1RpmHistory, 0.0, 6000.0, Color.FromArgb(255, 56, 189, 248));
    }

    private static void DrawSparkline(Canvas canvas, double[] arr, double minVal, double maxVal, Color strokeColor)
    {
        double w = canvas.ActualWidth;
        double h = canvas.ActualHeight;
        if (w <= 4 || h <= 4 || arr.Length == 0)
        {
            if (canvas.Children.Count == 2 && canvas.Children[0] is Polygon pClear && canvas.Children[1] is Polyline lClear)
            {
                pClear.Points.Clear();
                lClear.Points.Clear();
            }
            return;
        }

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
            int divisor = arr.Length < TelemetryHubService.MaxHistorySamples ? arr.Length - 1 : TelemetryHubService.MaxHistorySamples - 1;
            for (int i = 0; i < arr.Length; i++)
            {
                double x = (double)i / divisor * w;
                double norm = Math.Clamp((arr[i] - minVal) / range, 0.0, 1.0);
                double y = h - padY - norm * usableH;
                var pt = new Point(x, y);
                linePoints.Add(pt);
                fillPoints.Add(pt);
            }
            double lastX = linePoints[^1].X;
            fillPoints.Add(new Point(lastX, h));
        }

        if (canvas.Children.Count == 2 && canvas.Children[0] is Polygon existingPoly && canvas.Children[1] is Polyline existingLine)
        {
            existingPoly.Points = fillPoints;
            existingLine.Points = linePoints;
            return;
        }

        canvas.Children.Clear();
        canvas.Children.Add(new Polygon
        {
            Points = fillPoints,
            Fill = new SolidColorBrush(Color.FromArgb(36, strokeColor.R, strokeColor.G, strokeColor.B))
        });
        canvas.Children.Add(new Polyline
        {
            Points = linePoints,
            Stroke = new SolidColorBrush(strokeColor),
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round
        });
    }

    private void RenderCpuExtendedMetrics(ServiceStateDto? state)
    {
        var parts = new List<string>(3);
        if (state?.CpuPackagePowerW is { } pkgW and > 0)
        {
            parts.Add(string.Format(MainWindow.Loc("Vitals_CpuPkgPowerFormat", "Pkg: {0:0.0} W"), pkgW));
        }
        if (state?.CpuCoreClockMaxMhz is { } clkMhz and > 0)
        {
            parts.Add(string.Format(MainWindow.Loc("Vitals_CpuClockFormat", "Clock: {0:0.00} GHz"), clkMhz / 1000.0));
        }
        if (state?.CpuDistanceToTjMaxC is { } tjDelta)
        {
            parts.Add(string.Format(MainWindow.Loc("Vitals_CpuTjMaxFormat", "TjMax Δ: {0:0}°C"), tjDelta));
        }

        CpuPowerClockText.Text = parts.Count > 0
            ? string.Join(" · ", parts)
            : MainWindow.Loc("Vitals_CpuPowerClockFallback", "Pkg: -- W · Clock: -- GHz");

        CpuThrottleFlags flags = state?.CpuThrottleFlags ?? CpuThrottleFlags.None;
        if (flags.HasFlag(CpuThrottleFlags.Thermal))
        {
            CpuThrottleText.Text = MainWindow.Loc("Vitals_ThrottleThermal", "THERMAL THROTTLE");
            CpuThrottleText.Foreground = FallbackHotBrush;
        }
        else if (flags.HasFlag(CpuThrottleFlags.PowerLimit))
        {
            CpuThrottleText.Text = MainWindow.Loc("Vitals_ThrottlePower", "POWER LIMIT");
            CpuThrottleText.Foreground = FallbackWarningBrush;
        }
        else if (flags.HasFlag(CpuThrottleFlags.TccCeiling))
        {
            CpuThrottleText.Text = MainWindow.Loc("Vitals_ThrottleTcc", "TCC CEILING");
            CpuThrottleText.Foreground = FallbackWarningBrush;
        }
        else
        {
            CpuThrottleText.Text = MainWindow.Loc("Vitals_ThrottleOk", "Nominal");
            CpuThrottleText.Foreground = ResolveBrush("OmenStatusNormalBrush", Color.FromArgb(255, 61, 213, 152));
        }
    }

    private void RenderStorageHealth(List<StorageHealthDto>? smartList, bool useF)
    {
        if (smartList is null || smartList.Count == 0)
        {
            StorageHealthItemsControl.ItemsSource = null;
            return;
        }

        string fmt = MainWindow.Loc("Vitals_SmartHealthFormat", "{0} · {1} · Health: {2} · TBW: {3}");
        StorageHealthItemsControl.ItemsSource = smartList
            .Select(s => new StorageHealthDisplayRow
            {
                Summary = string.Format(
                    fmt,
                    s.Name,
                    s.TempC.HasValue ? FormatTemp(s.TempC.Value, useF) : "--",
                    s.HealthPercent.HasValue ? $"{s.HealthPercent.Value:0}%" : "--%",
                    s.DataWrittenTb.HasValue ? $"{s.DataWrittenTb.Value:0.0} TB" : "--")
            })
            .ToList();
    }

    private void RenderSessionStats(bool useF)
    {
        SessionTelemetryStats stats = AppServiceLocator.TelemetryHub.GetSessionStats();
        if (stats.SampleCount == 0)
        {
            SessionStatsSummaryText.Text = $"{MainWindow.Loc("Vitals_SessionStatsTitle", "SESSION MIN / AVG / MAX")}: --";
            return;
        }

        static string FmtStat(MetricStats m, string unit, Func<double, double>? convert = null, string fmt = "0")
        {
            if (!m.Min.HasValue || !m.Avg.HasValue || !m.Max.HasValue)
            {
                return "--";
            }

            double min = convert?.Invoke(m.Min.Value) ?? m.Min.Value;
            double avg = convert?.Invoke(m.Avg.Value) ?? m.Avg.Value;
            double max = convert?.Invoke(m.Max.Value) ?? m.Max.Value;
            return $"{min.ToString(fmt)}/{avg.ToString(fmt)}/{max.ToString(fmt)}{unit}";
        }

        double ConvertT(double c) => useF ? (c * 9.0 / 5.0) + 32.0 : c;
        string tUnit = useF ? "°F" : "°C";

        string cpuStr = FmtStat(stats.CpuTempC, tUnit, ConvertT, "0");
        string gpuStr = FmtStat(stats.GpuTempC, tUnit, ConvertT, "0");
        string pkgStr = FmtStat(stats.CpuPackagePowerW, "W", null, "0.0");
        string fanStr = FmtStat(stats.Fan1Rpm, " RPM", null, "0");

        string body = string.Format(
            MainWindow.Loc("Vitals_SessionStatsFormat", "CPU: {0} | GPU: {1} | Pkg: {2} | Fan: {3}"),
            cpuStr, gpuStr, pkgStr, fanStr);
        SessionStatsSummaryText.Text = $"{MainWindow.Loc("Vitals_SessionStatsTitle", "SESSION MIN / AVG / MAX")} ({stats.SampleCount}): {body}";
    }

    private void ResetStatsButton_Click(object sender, RoutedEventArgs e)
    {
        AppServiceLocator.TelemetryHub.ResetSessionStats();
        RenderSessionStats(AppServiceLocator.Preferences.UseFahrenheit);
    }

    private void CsvRecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (AppServiceLocator.TelemetryHub.IsRecordingCsv)
        {
            string? savedPath = AppServiceLocator.TelemetryHub.StopCsvRecording();
            UpdateCsvButtonVisuals();
            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                CsvStatusText.Text = string.Format(
                    MainWindow.Loc("Vitals_CsvSavedFormat", "Saved telemetry log: {0}"),
                    System.IO.Path.GetFileName(savedPath));
                CsvStatusText.Visibility = Visibility.Visible;
            }
        }
        else
        {
            string path = AppServiceLocator.TelemetryHub.StartCsvRecording();
            UpdateCsvButtonVisuals();
            CsvStatusText.Text = string.Format(
                MainWindow.Loc("Vitals_CsvRecordingFormat", "Recording: {0}"),
                System.IO.Path.GetFileName(path));
            CsvStatusText.Visibility = Visibility.Visible;
        }
    }

    private void UpdateCsvButtonVisuals()
    {
        bool recording = AppServiceLocator.TelemetryHub.IsRecordingCsv;
        CsvRecordButton.Content = recording
            ? MainWindow.Loc("Vitals_StopCsvBtn", "Stop CSV")
            : MainWindow.Loc("Vitals_RecordCsvBtn", "Record CSV");
        ApplySegmentState(CsvRecordButton, recording);

        if (recording && AppServiceLocator.TelemetryHub.CurrentCsvPath is { } p)
        {
            CsvStatusText.Text = string.Format(
                MainWindow.Loc("Vitals_CsvRecordingFormat", "Recording: {0}"),
                System.IO.Path.GetFileName(p));
            CsvStatusText.Visibility = Visibility.Visible;
        }
    }

    private void TopProcsHeader_PointerPressed(object sender, PointerRoutedEventArgs e)
        => ToggleTopProcsExpanded();

    private void TopProcsToggleButton_Click(object sender, RoutedEventArgs e)
        => ToggleTopProcsExpanded();

    private void ToggleTopProcsExpanded()
    {
        _topProcsExpanded = !_topProcsExpanded;
        UpdateTopProcsCollapseVisuals();
        if (_topProcsExpanded)
        {
            StartTopProcessesTimer();
            _ = SampleAndRenderTopProcessesAsync();
        }
        else
        {
            StopTopProcessesTimer();
        }
    }

    private void UpdateTopProcsCollapseVisuals()
    {
        TopProcsContentPanel.Visibility = _topProcsExpanded ? Visibility.Visible : Visibility.Collapsed;
        TopProcsToggleButton.Content = _topProcsExpanded
            ? MainWindow.Loc("Vitals_HideCharts", "Hide ▴")
            : MainWindow.Loc("Vitals_ShowCharts", "Show ▾");
    }

    private void StartTopProcessesTimer()
    {
        if (_topProcsTimer is null)
        {
            _topProcsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _topProcsTimer.Tick += async (_, _) => await SampleAndRenderTopProcessesAsync();
        }
        _topProcsTimer.Start();
    }

    private void StopTopProcessesTimer()
    {
        _topProcsTimer?.Stop();
    }

    private async Task SampleAndRenderTopProcessesAsync()
    {
        if (!_isPageActive || !_topProcsExpanded || _isSamplingProcs)
        {
            return;
        }

        _isSamplingProcs = true;
        try
        {
            List<ProcessMetricItem> procs = await AppServiceLocator.ProcessMonitor.GetTopProcessesAsync(8, _latestDgpuProcesses);
            if (!_isPageActive || !_topProcsExpanded)
            {
                return;
            }

            if (procs.Count == 0)
            {
                TopProcessesEmptyText.Visibility = Visibility.Visible;
                TopProcessesItemsControl.ItemsSource = null;
                return;
            }

            TopProcessesEmptyText.Visibility = Visibility.Collapsed;
            string dgpuFmt = MainWindow.Loc("Vitals_DgpuBadgeFormat", "dGPU · {0:0} MB");
            TopProcessesItemsControl.ItemsSource = procs.Select(p => new ProcessDisplayRow
            {
                Title = string.IsNullOrWhiteSpace(p.Description) || string.Equals(p.Description, p.Name, StringComparison.OrdinalIgnoreCase)
                    ? $"{p.Name} ({p.Pid})"
                    : $"{p.Description} ({p.Name})",
                CpuText = $"{p.CpuPercent:0.0}% CPU",
                RamText = $"{p.RamMb:0} MB",
                GpuText = p.GpuPercent > 0.1 ? $"{p.GpuPercent:0.0}% GPU" : "-- GPU",
                DgpuBadgeVisibility = p.IsUsingDgpu ? Visibility.Visible : Visibility.Collapsed,
                DgpuBadgeText = p.IsUsingDgpu ? string.Format(dgpuFmt, p.DgpuVramMb) : string.Empty
            }).ToList();
        }
        finally
        {
            _isSamplingProcs = false;
        }
    }

    private LinearGradientBrush GetCachedUsageBarBrush(double usagePercent)
    {
        int bucket = (int)Math.Clamp(Math.Round(usagePercent / 5.0), 0, 20);
        return _gpuBarBrushCache[bucket] ??= MainWindow.CreateUsageGradientBrush(bucket * 5.0);
    }

    private void RenderPowerAndBattery(ChargeControlStatusDto? charge, bool useF)
    {
        bool hasSysStatus = GetSystemPowerStatus(out SYSTEM_POWER_STATUS sysStatus);
        bool onAc = charge?.OnAc ?? (hasSysStatus && sysStatus.ACLineStatus == 1);
        byte? pct = charge?.CapacityPercent ?? (hasSysStatus && sysStatus.BatteryLifePercent <= 100 ? sysStatus.BatteryLifePercent : null);

        BatteryPercentBadgeText.Text = pct.HasValue ? $"{pct.Value}%" : "--%";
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

        if (charge?.IsCharging == true && charge.EstimatedMinutesToLimit is > 0)
        {
            parts.Add(string.Format(
                MainWindow.Loc("Vitals_BattEtaToLimitFormat", "ETA to limit: {0}"),
                FormatEtaMinutes(charge.EstimatedMinutesToLimit.Value)));
        }
        else if (!onAc)
        {
            int? etaMins = charge?.EstimatedMinutesRemaining is > 0
                ? charge.EstimatedMinutesRemaining
                : (hasSysStatus && sysStatus.BatteryLifeTime != uint.MaxValue && sysStatus.BatteryLifeTime > 0
                    ? (int)Math.Ceiling(sysStatus.BatteryLifeTime / 60.0)
                    : null);
            if (etaMins is > 0)
            {
                parts.Add(string.Format(
                    MainWindow.Loc("Vitals_BattEtaRemainingFormat", "Remaining: {0}"),
                    FormatEtaMinutes(etaMins.Value)));
            }
        }

        PowerDetailSubText.Text = parts.Count > 0 ? string.Join(" · ", parts) : "--";
    }

    private static string FormatEtaMinutes(int totalMinutes)
    {
        int hours = totalMinutes / 60;
        int mins = totalMinutes % 60;
        return hours > 0
            ? string.Format(MainWindow.Loc("Common_EtaHoursMinsFormat", "{0}h {1:D2}m"), hours, mins)
            : string.Format(MainWindow.Loc("Common_EtaMinsFormat", "{0}m"), mins);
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

    private static void UpdateRingGeometry(Canvas ringCanvas, Microsoft.UI.Xaml.Shapes.Path[] pool, double percent)
    {
        if (pool[0] is null)
        {
            ringCanvas.Children.Clear();
            const double center = 58.0;
            const double radius = 53.0;
            const double stepPercent = 2.0;

            for (int i = 0; i < pool.Length; i++)
            {
                double segStart = i * stepPercent;
                double segEnd = segStart + stepPercent;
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
                    IsLargeArc = false,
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

                var segmentPath = new Microsoft.UI.Xaml.Shapes.Path
                {
                    Data = geometry,
                    Stroke = new SolidColorBrush(segColor),
                    StrokeThickness = 10,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Visibility = Visibility.Collapsed
                };

                pool[i] = segmentPath;
                ringCanvas.Children.Add(segmentPath);
            }
        }

        double clamped = Math.Clamp(percent, 0, 100);
        for (int i = 0; i < pool.Length; i++)
        {
            bool visible = clamped > 0.1 && (i * 2.0) < clamped;
            pool[i].Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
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
