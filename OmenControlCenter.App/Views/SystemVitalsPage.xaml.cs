using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using OmenControlCenter.App.Services;
using OmenControlCenter.Contracts;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.UI;

namespace OmenControlCenter.App.Views;

public sealed partial class SystemVitalsPage : Page
{
    private sealed class DriveDisplayRow
    {
        public string Name { get; init; } = string.Empty;
        public string FreeText { get; init; } = string.Empty;
        public string TotalText { get; init; } = string.Empty;
        public double UsagePercent { get; init; }
    }

    private sealed class ProcessDisplayRow
    {
        public int Pid { get; init; }
        public string DisplayName { get; init; } = string.Empty;
        public string CpuText { get; init; } = string.Empty;
        public string GpuText { get; init; } = string.Empty;
        public string RamText { get; init; } = string.Empty;
        public string EndLabel { get; init; } = "End";
    }

    private sealed class CoreTempDisplayRow
    {
        public string CoreName { get; init; } = string.Empty;
        public string TempText { get; init; } = string.Empty;
        public Brush TempBrush { get; init; } = new SolidColorBrush(Color.FromArgb(255, 61, 213, 152));
    }

    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _isRefreshing;
    private int _processTickCounter;
    private ServiceStateDto? _latestState;
    private VitalsSnapshot? _latestSnapshot;

    public SystemVitalsPage()
    {
        InitializeComponent();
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

        _processTickCounter = 0;
        await RefreshAllAsync();
        if (App.CurrentMainWindow?.IsHiddenToTray != true)
        {
            _refreshTimer.Start();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _refreshTimer.Stop();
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
                RenderSnapshot(_latestSnapshot, _latestState);
            }
            _processTickCounter = 0;
            _ = RefreshAllAsync();
        });
    }

    private void BindStartupDrives()
    {
        string freeFormat = MainWindow.Loc("Vitals_DriveFreeFormat", "{0} free");
        string totalFormat = MainWindow.Loc("Vitals_DriveTotalFormat", "Total: {0}");
        DrivesItemsControl.ItemsSource = AppServiceLocator.VitalsReader.GetStartupDrives()
            .Select(d => new DriveDisplayRow
            {
                Name = d.Name,
                FreeText = string.Format(freeFormat, d.FreeText),
                TotalText = string.Format(totalFormat, d.TotalText),
                UsagePercent = Math.Clamp(d.UsagePercent, 0, 100)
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

            VitalsSnapshot snapshot = AppServiceLocator.VitalsReader.Sample(state?.CpuTempC);
            _latestSnapshot = snapshot;

            RenderSnapshot(snapshot, state);

            // Sample top processes every 2 seconds to keep CPU overhead negligible.
            if (_processTickCounter % 2 == 0)
            {
                List<ProcessMetricItem> procs = await AppServiceLocator.ProcessMonitor.GetTopProcessesAsync(10);
                string endLabel = MainWindow.Loc("Vitals_EndProcess", "End");
                ProcessesListView.ItemsSource = procs.Select(p => new ProcessDisplayRow
                {
                    Pid = p.Pid,
                    DisplayName = string.IsNullOrWhiteSpace(p.Description) ? p.Name : p.Description,
                    CpuText = $"{p.CpuPercent:F1}%",
                    GpuText = $"{p.GpuPercent:F1}%",
                    RamText = $"{p.RamMb:F0} MB",
                    EndLabel = endLabel
                }).ToList();
            }

            _processTickCounter++;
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

        double gpuUsage = dgpuActive ? snapshot.DiscreteGpuUsagePercent : snapshot.IntegratedGpuUsagePercent;
        gpuUsage = Math.Clamp(gpuUsage, 0, 100);
        GpuUsageText.Text = $"{gpuUsage:F0}%";
        GpuUsageBar.Value = gpuUsage;

        string igpuName = string.IsNullOrWhiteSpace(snapshot.IntegratedGpuName) ? "iGPU" : snapshot.IntegratedGpuName;
        double? igpuTemp = state?.IgpuTempC ?? snapshot.IntegratedGpuTempC;
        string igpuTempPart = igpuTemp is > 0 ? $" · {FormatTemp(igpuTemp.Value, useF)}" : string.Empty;
        IgpuSummaryText.Text = $"iGPU: {igpuName} ({Math.Clamp(snapshot.IntegratedGpuUsagePercent, 0, 100):F0}%){igpuTempPart}";

        // GPU / iGPU Details Drawer
        DetailDgpuNameText.Text = string.IsNullOrWhiteSpace(snapshot.DiscreteGpuName) ? "Discrete GPU" : snapshot.DiscreteGpuName;
        double? dgpuTemp = snapshot.DiscreteGpuTempC ?? state?.GpuTempC;
        DetailDgpuTempText.Text = dgpuTemp is > 0 ? $"Temp: {FormatTemp(dgpuTemp.Value, useF)}" : "Temp: --";
        DetailDgpuTempText.Foreground = dgpuTemp is > 0
            ? ResolveTemperatureBrush(dgpuTemp.Value, gpuName)
            : ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 160, 160, 175));
        DetailDgpuLoadText.Text = dgpuActive ? $"Load: {Math.Clamp(snapshot.DiscreteGpuUsagePercent, 0, 100):F0}%" : "Load: Idle";

        DetailIgpuNameText.Text = igpuName;
        DetailIgpuTempText.Text = igpuTemp is > 0 ? $"Temp: {FormatTemp(igpuTemp.Value, useF)}" : "Temp: --";
        DetailIgpuTempText.Foreground = igpuTemp is > 0
            ? ResolveTemperatureBrush(igpuTemp.Value, isCpu: true)
            : ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 160, 160, 175));
        DetailIgpuLoadText.Text = $"Load: {Math.Clamp(snapshot.IntegratedGpuUsagePercent, 0, 100):F0}%";

        // CPU
        double cpuUsage = Math.Clamp(snapshot.CpuUsagePercent, 0, 100);
        CpuUsageText.Text = $"{cpuUsage:F0}%";
        UpdateRingGeometry(CpuRingArc, cpuUsage);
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

        // CPU Per-Core Details Drawer
        CpuSourceBadgeText.Text = !string.IsNullOrWhiteSpace(state?.CpuTempSource)
            ? $"Source: {state.CpuTempSource}"
            : "Source: --";
        List<CpuCoreTempDto> cores = state?.CpuCoreTemps ?? [];
        if (cores.Count > 0)
        {
            CpuCoresEmptyText.Visibility = Visibility.Collapsed;
            CpuCoresItemsControl.ItemsSource = cores.Select(c => new CoreTempDisplayRow
            {
                CoreName = c.Name,
                TempText = FormatTemp(c.TempC, useF),
                TempBrush = ResolveTemperatureBrush(c.TempC, isCpu: true)
            }).ToList();
        }
        else
        {
            CpuCoresItemsControl.ItemsSource = null;
            CpuCoresEmptyText.Visibility = Visibility.Visible;
        }

        // RAM
        double ramUsage = Math.Clamp(snapshot.RamUsagePercent, 0, 100);
        RamUsageText.Text = $"{ramUsage:F0}%";
        UpdateRingGeometry(RamRingArc, ramUsage);
        RamRatioText.Text = $"{snapshot.RamUsedGb:F1} / {snapshot.RamTotalGb:F1} GB";

        // Network (Storage is bound once at startup via BindStartupDrives to prevent visual jumping)
        DownloadSpeedText.Text = $"{snapshot.NetworkDownloadMbps:F2} Mbps";
        UploadSpeedText.Text = $"{snapshot.NetworkUploadMbps:F2} Mbps";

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
                "Hardware service offline (run OmenControlCenter.Service for WMI/fan control).");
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
                RenderSnapshot(_latestSnapshot, _latestState);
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
        CpuDetailsDrawer.Visibility = CpuDetailsDrawer.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void CloseCpuDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        CpuDetailsDrawer.Visibility = Visibility.Collapsed;
    }

    private void OpenTaskManagerButton_Click(object sender, RoutedEventArgs e)
    {
        AppServiceLocator.ProcessMonitor.OpenTaskManager();
    }

    private void KillProcessButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not int pid)
        {
            return;
        }

        if (AppServiceLocator.ProcessMonitor.KillProcess(pid, out string? error))
        {
            ProcessActionStatusText.Visibility = Visibility.Collapsed;
            _ = RefreshAllAsync();
        }
        else
        {
            ProcessActionStatusText.Text = error ?? MainWindow.Loc("Vitals_KillFailed", "Unable to terminate process.");
            ProcessActionStatusText.Visibility = Visibility.Visible;
        }
    }

    private void ApplyLocalization()
    {
        PageTitleText.Text = MainWindow.Loc("Nav_SystemVitals", "System Vitals");
        DeviceSubtitleText.Text = MainWindow.Loc("Vitals_DeviceSubtitle", "VICTUS by HP Gaming Laptop • 8BBE");

        QuickEcoButton.Content = MainWindow.Loc("Mode_Eco_Upper", "ECO");
        QuickBalancedButton.Content = MainWindow.Loc("Mode_Balanced_Upper", "BALANCED");
        QuickPerformanceButton.Content = MainWindow.Loc("Mode_Performance_Upper", "PERFORMANCE");

        GpuCardTitle.Text = MainWindow.Loc("Vitals_Gpu", "GPU");
        GpuTempLabel.Text = MainWindow.Loc("Vitals_Temp", "TEMP");
        GpuLoadLabel.Text = MainWindow.Loc("Vitals_Utilization", "UTILIZATION");
        CpuCardTitle.Text = MainWindow.Loc("Vitals_Cpu", "CPU");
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

        TopProcessesTitle.Text = MainWindow.Loc("Vitals_TopProcesses", "TOP PROCESSES");
        OpenTaskManagerButton.Content = MainWindow.Loc("Vitals_OpenTaskManager", "Open Task Manager");
        ColProcessNameText.Text = MainWindow.Loc("Vitals_ColProcess", "PROCESS");
        ColActionText.Text = MainWindow.Loc("Vitals_ColAction", "ACTION");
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
        if (isActive)
        {
            button.Background = ResolveBrush("OmenAccentSolidBrush", Color.FromArgb(255, 229, 36, 59));
            button.Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
        }
        else
        {
            button.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            button.Foreground = ResolveBrush("OmenSecondaryTextBrush", Color.FromArgb(255, 160, 160, 175));
        }
    }

    private static void UpdateRingGeometry(Microsoft.UI.Xaml.Shapes.Path ringPath, double percent)
    {
        double clamped = Math.Clamp(percent, 0, 100);
        if (clamped <= 0.1)
        {
            ringPath.Data = null;
            return;
        }

        // Prevent exact 360° arc start == end collapse in WinUI PathGeometry.
        double angleDeg = clamped >= 99.9 ? 359.5 : (clamped / 100.0) * 360.0;
        const double center = 58.0;
        const double radius = 53.0;

        double startRad = -Math.PI / 2.0;
        double endRad = startRad + (angleDeg * Math.PI / 180.0);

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
            IsLargeArc = angleDeg > 180.0,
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
        ringPath.Data = geometry;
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
