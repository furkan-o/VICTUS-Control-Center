using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VictusControlCenter.App.Services;
using VictusControlCenter.App.Views;
using VictusControlCenter.Contracts;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace VictusControlCenter.App;

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    private const int SwRestore = 9;
    private const int SwShow = 5;

    private readonly IntPtr _hwnd;
    private readonly TrayIconService _trayIcon;
    private string _activeSection = "SystemVitals";
    private bool _forceExit;
    private bool _hasConnectedHardwareModel;

    public bool IsHiddenToTray { get; private set; }
    public event Action<bool>? VisibilityStateChanged;

    public MainWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop
        {
            Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base
        };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(HeaderBar);

        _hwnd = WindowNative.GetWindowHandle(this);
        ConfigureBorderlessSettingsStyleTitleBar();
        ConfigureWindowIcon();

        _trayIcon = new TrayIconService(_hwnd);
        _trayIcon.OpenRequested += () => DispatcherQueue.TryEnqueue(RestoreFromTray);
        _trayIcon.SectionRequested += section => DispatcherQueue.TryEnqueue(() =>
        {
            RestoreFromTray();
            NavigateToSection(section);
        });
        _trayIcon.ExitRequested += () => DispatcherQueue.TryEnqueue(ForceExit);
        _trayIcon.PowerBroadcastReceived += () => AppServiceLocator.DisplayRefreshRate.HandlePowerBroadcast();
        _trayIcon.DisplayChanged += () => AppServiceLocator.DisplayRefreshRate.HandleDisplayChange();
        _trayIcon.PowerModeRequested += mode => _ = HandleTrayPowerModeAsync(mode);
        _trayIcon.ThermalModeRequested += mode => _ = HandleTrayThermalModeAsync(mode);
        _trayIcon.FanPurgeToggleRequested += () => _ = HandleTrayFanPurgeToggleAsync();
        _trayIcon.ChargeBypassRequested += bypass => _ = HandleTrayChargeBypassAsync(bypass);
        _trayIcon.WinKeyLockToggleRequested += () => DispatcherQueue.TryEnqueue(() =>
        {
            AppServiceLocator.Preferences.WinKeyLockEnabled = !AppServiceLocator.Preferences.WinKeyLockEnabled;
            AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
        });

        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        AppServiceLocator.TelemetryHub.TelemetryUpdated += OnTelemetryUpdated;
        AppServiceLocator.Updater.UpdateStateChanged += OnUpdateStateChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnWindowClosed;

        ApplyPreferencesToShell();
        UpdateSettingsUpdateIndicator(AppServiceLocator.Updater.LatestResult);
        NavigateToSection("SystemVitals");

        if (AppServiceLocator.TelemetryHub.LatestFrame is { } initialFrame)
        {
            OnTelemetryUpdated(initialFrame);
        }
    }

    private void ConfigureBorderlessSettingsStyleTitleBar()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        AppWindowTitleBar titleBar = AppWindow.TitleBar;
        titleBar.ExtendsContentIntoTitleBar = true;
        titleBar.IconShowOptions = IconShowOptions.HideIconAndSystemMenu;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
    }

    private void ConfigureWindowIcon()
    {
        try
        {
            string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (System.IO.File.Exists(iconPath))
            {
                AppWindow.SetIcon(iconPath);
            }
        }
        catch
        {
            // Ignore if icon asset is unavailable in restricted environments.
        }
    }

    private void UpdateCaptionButtonColors(bool isDark)
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        AppWindowTitleBar titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = isDark ? Colors.White : Color.FromArgb(255, 21, 23, 28);
        titleBar.ButtonInactiveForegroundColor = isDark
            ? Color.FromArgb(255, 140, 142, 152)
            : Color.FromArgb(255, 120, 124, 136);
        titleBar.ButtonHoverBackgroundColor = isDark
            ? Color.FromArgb(24, 255, 255, 255)
            : Color.FromArgb(20, 0, 0, 0);
        titleBar.ButtonHoverForegroundColor = isDark ? Colors.White : Color.FromArgb(255, 21, 23, 28);
        titleBar.ButtonPressedBackgroundColor = isDark
            ? Color.FromArgb(40, 255, 255, 255)
            : Color.FromArgb(32, 0, 0, 0);
        titleBar.ButtonPressedForegroundColor = isDark ? Colors.White : Color.FromArgb(255, 21, 23, 28);
    }

    private void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        RootGrid.ActualThemeChanged -= OnRootGridActualThemeChanged;
        RootGrid.ActualThemeChanged += OnRootGridActualThemeChanged;
        UpdateHeaderTabFadeBrushes();
        UpdateHeaderTabScrollOverflow();
        UpdateTitleBarPassthroughRegions();
    }

    private void OnRootGridActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateHeaderTabFadeBrushes();
    }

    private void HeaderBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTitleBarPassthroughRegions();
    }

    private void HeaderInteractivePanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateHeaderTabScrollOverflow();
        UpdateTitleBarPassthroughRegions();
    }

    private void HeaderTabsScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        UpdateHeaderTabScrollOverflow();
    }

    private void HeaderTabsScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateHeaderTabScrollOverflow();
        UpdateTitleBarPassthroughRegions();
    }

    private void HeaderTabsScrollLeftButton_Click(object sender, RoutedEventArgs e)
    {
        double targetOffset = Math.Max(0, HeaderTabsScrollViewer.HorizontalOffset - 180);
        HeaderTabsScrollViewer.ChangeView(targetOffset, null, null, false);
    }

    private void HeaderTabsScrollRightButton_Click(object sender, RoutedEventArgs e)
    {
        double targetOffset = Math.Min(HeaderTabsScrollViewer.ScrollableWidth, HeaderTabsScrollViewer.HorizontalOffset + 180);
        HeaderTabsScrollViewer.ChangeView(targetOffset, null, null, false);
    }

    private void UpdateHeaderTabFadeBrushes()
    {
        if (HeaderTabsLeftGradient is null || HeaderTabsRightGradient is null)
        {
            return;
        }

        bool isDark = IsEffectiveDarkTheme();
        Color baseColor = isDark
            ? Color.FromArgb(255, 32, 32, 32)
            : Color.FromArgb(255, 243, 243, 243);
        if (Application.Current.Resources.TryGetValue("SolidBackgroundFillColorBase", out object? resObj) && resObj is Color resColor)
        {
            baseColor = resColor;
        }

        LinearGradientBrush leftBrush = new() { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        leftBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(245, baseColor.R, baseColor.G, baseColor.B), Offset = 0.0 });
        leftBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(220, baseColor.R, baseColor.G, baseColor.B), Offset = 0.55 });
        leftBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, baseColor.R, baseColor.G, baseColor.B), Offset = 1.0 });
        HeaderTabsLeftGradient.Background = leftBrush;

        LinearGradientBrush rightBrush = new() { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        rightBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, baseColor.R, baseColor.G, baseColor.B), Offset = 0.0 });
        rightBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(220, baseColor.R, baseColor.G, baseColor.B), Offset = 0.45 });
        rightBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(245, baseColor.R, baseColor.G, baseColor.B), Offset = 1.0 });
        HeaderTabsRightGradient.Background = rightBrush;
    }

    private void UpdateHeaderTabScrollOverflow()
    {
        if (HeaderTabsScrollViewer is null || HeaderTabsLeftFade is null || HeaderTabsRightFade is null)
        {
            return;
        }

        double scrollable = HeaderTabsScrollViewer.ScrollableWidth;
        double offset = HeaderTabsScrollViewer.HorizontalOffset;
        HeaderTabsLeftFade.Visibility = scrollable > 2 && offset > 2 ? Visibility.Visible : Visibility.Collapsed;
        HeaderTabsRightFade.Visibility = scrollable > 2 && offset < scrollable - 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HeaderTabsScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (HeaderTabsScrollViewer.ScrollableWidth <= 0)
        {
            return;
        }

        int delta = e.GetCurrentPoint(HeaderTabsScrollViewer).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        double targetOffset = Math.Clamp(
            HeaderTabsScrollViewer.HorizontalOffset - delta,
            0,
            HeaderTabsScrollViewer.ScrollableWidth);
        HeaderTabsScrollViewer.ChangeView(targetOffset, null, null);
        e.Handled = true;
    }

    private void UpdateTitleBarPassthroughRegions()
    {
        if (RootGrid.XamlRoot is null)
        {
            return;
        }

        try
        {
            List<RectInt32> rects = [];
            AddElementPixelRect(rects, HeaderTabsContainer);
            AddElementPixelRect(rects, HeaderRightControlsPanel);

            InputNonClientPointerSource nonClientSource = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            nonClientSource.SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
        }
        catch
        {
            // Ignore transient layout state before window handle is fully ready.
        }
    }

    private void AddElementPixelRect(List<RectInt32> rects, FrameworkElement element)
    {
        if (RootGrid.XamlRoot is null || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return;
        }

        double scale = RootGrid.XamlRoot.RasterizationScale;
        GeneralTransform transform = element.TransformToVisual(RootGrid);
        Point topLeft = transform.TransformPoint(new Point(0, 0));
        rects.Add(new RectInt32(
            (int)Math.Round(topLeft.X * scale),
            (int)Math.Round(topLeft.Y * scale),
            (int)Math.Ceiling(element.ActualWidth * scale),
            (int)Math.Ceiling(element.ActualHeight * scale)));
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_forceExit &&
            AppServiceLocator.Preferences.ShowTrayIcon &&
            AppServiceLocator.Preferences.MinimizeToTrayOnExit &&
            _trayIcon.IsVisible)
        {
            args.Cancel = true;
            HideToTray();
        }
    }

    public void HideToTray()
    {
        IsHiddenToTray = true;
        AppServiceLocator.TelemetryHub.SetWindowVisible(false);
        AppWindow.Hide();
        VisibilityStateChanged?.Invoke(false);
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
    }

    public void RestoreFromTray()
    {
        IsHiddenToTray = false;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }
        else
        {
            ShowWindow(_hwnd, SwShow);
        }

        ForceBringToForeground();
        Activate();
        AppServiceLocator.TelemetryHub.SetWindowVisible(true);
        VisibilityStateChanged?.Invoke(true);
    }

    private void ForceBringToForeground()
    {
        IntPtr foregroundHwnd = GetForegroundWindow();
        if (foregroundHwnd == _hwnd)
        {
            return;
        }

        uint currentThread = GetCurrentThreadId();
        uint foregroundThread = foregroundHwnd != IntPtr.Zero
            ? GetWindowThreadProcessId(foregroundHwnd, out _)
            : 0;

        bool attached = false;
        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
            {
                attached = AttachThreadInput(foregroundThread, currentThread, true);
            }

            ShowWindow(_hwnd, IsIconic(_hwnd) ? SwRestore : 5 /* SW_SHOW */);
            BringWindowToTop(_hwnd);
            SetForegroundWindow(_hwnd);
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(foregroundThread, currentThread, false);
            }
        }
    }

    public void ForceExit()
    {
        _forceExit = true;
        AppServiceLocator.TelemetryHub.TelemetryUpdated -= OnTelemetryUpdated;
        AppServiceLocator.Updater.UpdateStateChanged -= OnUpdateStateChanged;
        _trayIcon.Dispose();
        Close();
        Application.Current.Exit();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        AppServiceLocator.TelemetryHub.TelemetryUpdated -= OnTelemetryUpdated;
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
        AppServiceLocator.Updater.UpdateStateChanged -= OnUpdateStateChanged;
        AppWindow.Closing -= OnAppWindowClosing;
        _trayIcon.Dispose();
    }

    private void OnUpdateStateChanged(AppUpdateInfo? info)
    {
        DispatcherQueue.TryEnqueue(() => UpdateSettingsUpdateIndicator(info));
    }

    private void UpdateSettingsUpdateIndicator(AppUpdateInfo? info)
    {
        bool available = info?.IsUpdateAvailable == true;
        if (SettingsUpdateDot is not null)
        {
            SettingsUpdateDot.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        }

        if (SettingsButton is not null)
        {
            string tip = available && info?.LatestVersion is not null
                ? string.Format(
                    Loc("Tooltip_SettingsUpdateAvailable", "Settings · Update available (v{0})"),
                    info.LatestVersion.ToString(4))
                : Loc("Tooltip_Settings", "Settings");
            ToolTipService.SetToolTip(SettingsButton, tip);
        }
    }

    private void OnPreferencesChanged()
    {
        DispatcherQueue.TryEnqueue(ApplyPreferencesToShell);
    }

    private void ApplyPreferencesToShell()
    {
        AppServiceLocator.Preferences.ApplyTheme(RootGrid);

        string appTitle = Loc("App_Title", "VICTUS Control Center");
        Title = appTitle;
        BrandTitleText.Text = Loc("App_BrandPrimary", "VICTUS");
        if (!_hasConnectedHardwareModel)
        {
            var (localSku, _) = ReadLocalBiosIdentity();
            DeviceSubtitleText.Text = !string.IsNullOrWhiteSpace(localSku)
                ? localSku
                : Loc("App_BrandSubtitle", "Control Center");
        }

        _trayIcon.SetVisible(AppServiceLocator.Preferences.ShowTrayIcon, appTitle);

        bool isDark = IsEffectiveDarkTheme();
        UpdateCaptionButtonColors(isDark);

        TabSystemVitalsText.Text = Loc("Nav_SystemVitals", "System Vitals");
        TabPerformanceControlText.Text = Loc("Nav_PerformanceControl", "Performance Control");
        TabGraphicsSwitcherText.Text = Loc("Nav_GraphicsSwitcher", "Graphics Switcher");
        TabLightingText.Text = Loc("Nav_Lighting", "Lighting");
        TabChargeControlText.Text = Loc("Nav_ChargeControl", "Charge Control");

        UpdateSettingsUpdateIndicator(AppServiceLocator.Updater.LatestResult);

        UpdateServiceBadgeVisual(AppServiceLocator.PipeClient.IsConnected);
        UpdateHeaderTabFadeBrushes();
        UpdateTabHighlight();
        UpdateTitleBarPassthroughRegions();
        DispatcherQueue.TryEnqueue(UpdateHeaderTabScrollOverflow);
    }

    public void NavigateToSection(string section)
    {
        _activeSection = section;
        Type pageType = section switch
        {
            "PerformanceControl" => typeof(PerformanceControlPage),
            "GraphicsSwitcher" => typeof(GraphicsSwitcherPage),
            "Lighting" => typeof(LightingPage),
            "ChargeControl" => typeof(ChargeControlPage),
            "Settings" => typeof(SettingsPage),
            _ => typeof(SystemVitalsPage)
        };

        if (ContentFrame.CurrentSourcePageType != pageType)
        {
            ContentFrame.Navigate(pageType);
        }
        UpdateTabHighlight();
    }

    private void OnTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            NavigateToSection(tag);
        }
    }

    private void UpdateTabHighlight()
    {
        bool isDark = IsEffectiveDarkTheme();
        Brush primaryBrush = new SolidColorBrush(isDark ? Colors.White : Color.FromArgb(255, 21, 23, 28));
        Brush secondaryBrush = new SolidColorBrush(isDark ? Color.FromArgb(255, 180, 182, 194) : Color.FromArgb(255, 83, 88, 101));
        Brush accentGradient = CreateAccentGradientBrush();
        Brush transparentBrush = new SolidColorBrush(Colors.Transparent);

        Button[] tabs = [TabSystemVitals, TabPerformanceControl, TabGraphicsSwitcher, TabLighting, TabChargeControl];
        foreach (Button tab in tabs)
        {
            bool isSelected = string.Equals(tab.Tag as string, _activeSection, StringComparison.OrdinalIgnoreCase);
            tab.Foreground = isSelected ? primaryBrush : secondaryBrush;
            tab.BorderBrush = isSelected ? accentGradient : transparentBrush;
            if (isSelected)
            {
                tab.StartBringIntoView();
            }
        }

        SettingsButton.BorderBrush = string.Equals(_activeSection, "Settings", StringComparison.OrdinalIgnoreCase)
            ? accentGradient
            : GetThemeBrush("OmenCardBorderBrush", Color.FromArgb(30, 255, 255, 255));
    }

    internal static LinearGradientBrush CreateAccentGradientBrush()
    {
        LinearGradientBrush brush = new()
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0)
        };
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 233, 46, 99), Offset = 0.0 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 255, 122, 24), Offset = 1.0 });
        return brush;
    }

    internal static Color InterpolateUsageColor(double fraction)
    {
        double t = Math.Clamp(fraction, 0.0, 1.0);
        if (t <= 0.5)
        {
            double local = t / 0.5;
            return Color.FromArgb(
                255,
                (byte)Math.Round(34 + (245 - 34) * local),
                (byte)Math.Round(197 + (158 - 197) * local),
                (byte)Math.Round(94 + (11 - 94) * local));
        }

        double highLocal = (t - 0.5) / 0.5;
        return Color.FromArgb(
            255,
            (byte)Math.Round(245 + (239 - 245) * highLocal),
            (byte)Math.Round(158 + (68 - 158) * highLocal),
            (byte)Math.Round(11 + (68 - 11) * highLocal));
    }

    internal static LinearGradientBrush CreateUsageGradientBrush(double usagePercent = 0.0)
    {
        double p = Math.Clamp(usagePercent, 0.0, 100.0) / 100.0;
        LinearGradientBrush brush = new()
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0)
        };
        brush.GradientStops.Add(new GradientStop { Color = InterpolateUsageColor(0.0), Offset = 0.0 });
        brush.GradientStops.Add(new GradientStop { Color = InterpolateUsageColor(p * 0.5), Offset = 0.5 });
        brush.GradientStops.Add(new GradientStop { Color = InterpolateUsageColor(p), Offset = 1.0 });
        return brush;
    }

    internal static void ApplyGradientButtonState(Button button, bool isActive, Brush inactiveForeground)
    {
        if (isActive)
        {
            LinearGradientBrush gradient = CreateAccentGradientBrush();
            SolidColorBrush white = new(Colors.White);
            button.Background = gradient;
            button.Foreground = white;
            button.BorderThickness = new Thickness(0);
            button.Resources["ButtonBackground"] = gradient;
            button.Resources["ButtonBackgroundPointerOver"] = gradient;
            button.Resources["ButtonBackgroundPressed"] = gradient;
            button.Resources["ButtonForeground"] = white;
            button.Resources["ButtonForegroundPointerOver"] = white;
            button.Resources["ButtonForegroundPressed"] = white;
        }
        else
        {
            SolidColorBrush transparent = new(Colors.Transparent);
            button.Background = transparent;
            button.Foreground = inactiveForeground;
            button.BorderThickness = new Thickness(1);
            button.Resources.Remove("ButtonBackground");
            button.Resources.Remove("ButtonBackgroundPointerOver");
            button.Resources.Remove("ButtonBackgroundPressed");
            button.Resources.Remove("ButtonForeground");
            button.Resources.Remove("ButtonForegroundPointerOver");
            button.Resources.Remove("ButtonForegroundPressed");
        }
    }

    private void OnTelemetryUpdated(TelemetryFrame frame)
    {
        var prefs = AppServiceLocator.Preferences;
        _trayIcon.UpdateStatus(frame.ServiceState, frame.ChargeStatus, prefs.WinKeyLockEnabled);

        if (frame.IsServiceConnected)
        {
            double? cpuT = frame.ServiceState?.CpuTempC ?? frame.Vitals.CpuTempC;
            double? gpuT = frame.Vitals.DiscreteGpuActive ? (frame.Vitals.DiscreteGpuTempC ?? frame.ServiceState?.GpuTempC) : null;
            int fan1Rpm = frame.ServiceState?.CurrentFanRpms is { Count: > 0 } rpms ? rpms[0] : 0;
            byte? battPct = frame.ChargeStatus?.CapacityPercent;

            var parts = new List<string>(5) { "Victus CC" };
            if (cpuT.HasValue) parts.Add($"CPU {prefs.FormatTemp(cpuT.Value)}");
            if (gpuT.HasValue) parts.Add($"GPU {prefs.FormatTemp(gpuT.Value)}");
            parts.Add($"{fan1Rpm} RPM");
            if (battPct.HasValue) parts.Add($"{battPct.Value}%");
            _trayIcon.UpdateTooltip(string.Join(" | ", parts));
        }

        else
        {
            _trayIcon.UpdateTooltip("Victus CC | Service disconnected");
        }

        _ = DispatcherQueue.TryEnqueue(() =>
        {
            UpdateServiceBadgeVisual(frame.IsServiceConnected);
            if (!_hasConnectedHardwareModel && frame.Capabilities is { } caps)
            {
                string sku = !string.IsNullOrWhiteSpace(caps.SystemSku)
                    ? caps.SystemSku
                    : ReadLocalBiosIdentity().SystemSku;

                if (!string.IsNullOrWhiteSpace(sku))
                {
                    _hasConnectedHardwareModel = true;
                    DeviceSubtitleText.Text = sku;
                }
                else if (!string.IsNullOrWhiteSpace(caps.ModelName))
                {
                    _hasConnectedHardwareModel = true;
                    DeviceSubtitleText.Text = string.IsNullOrWhiteSpace(caps.SystemId)
                        ? caps.ModelName
                        : $"{caps.ModelName} ({caps.SystemId})";
                }
            }
        });
    }

    private static async Task HandleTrayPowerModeAsync(OmenPowerMode mode)
    {
        ServiceStateDto? state = AppServiceLocator.TelemetryHub.LatestFrame?.ServiceState;
        await AppServiceLocator.PipeClient.SetPowerModeAsync(new SetPowerModeRequest
        {
            PowerMode = mode,
            DynamicPowerEnabled = state?.DynamicPowerEnabled,
            BypassIrSensor = state?.BypassIrSensor,
            AutoEcoOnBattery = state?.AutoEcoOnBattery,
            AutoPerformanceOnGame = state?.AutoPerformanceOnGame,
            Win11PowerModeSync = state?.Win11PowerModeSync
        }).ConfigureAwait(false);
        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    private bool IsEffectiveDarkTheme()
    {
        string theme = AppServiceLocator.Preferences.ThemeMode;
        if (string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return RootGrid.ActualTheme == ElementTheme.Dark;
    }

    private static async Task HandleTrayThermalModeAsync(OmenThermalMode mode)
    {
        ServiceStateDto? state = AppServiceLocator.TelemetryHub.LatestFrame?.ServiceState
            ?? await AppServiceLocator.PipeClient.GetStateAsync().ConfigureAwait(false);
        await AppServiceLocator.PipeClient.SetThermalControlAsync(new SetThermalControlRequest
        {
            ThermalMode = mode,
            ManualFanPercent = state?.ManualFanPercent ?? 50,
            IndependentFanControl = state?.IndependentFanControl ?? false,
            ManualFan2Percent = state?.ManualFan2Percent ?? 50,
            DynamicFanCurveEnabled = mode == OmenThermalMode.Manual && (state?.DynamicFanCurveEnabled ?? false),
            ReferenceTemp = state?.ReferenceTemp ?? FanReferenceTemp.Cpu,
            CustomFanCurve = state?.CustomFanCurve,
            BypassIrSensor = state?.BypassIrSensor ?? false
        }).ConfigureAwait(false);
        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    private static async Task HandleTrayFanPurgeToggleAsync()
    {
        int remaining = AppServiceLocator.TelemetryHub.LatestFrame?.ServiceState?.FanPurgeRemainingSeconds ?? 0;
        if (remaining > 0)
        {
            await AppServiceLocator.PipeClient.StopFanPurgeAsync(restorePreviousMode: true).ConfigureAwait(false);
        }
        else
        {
            await AppServiceLocator.PipeClient.StartFanPurgeAsync(60).ConfigureAwait(false);
        }
        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    private static async Task HandleTrayChargeBypassAsync(ChargeBypassRequestDto bypass)
    {
        await AppServiceLocator.PipeClient.SetChargeBypassAsync(bypass).ConfigureAwait(false);
        AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
    }

    private void UpdateServiceBadgeVisual(bool connected)
    {
        ServiceStatusDot.Fill = connected
            ? GetThemeBrush("OmenStatusNormalBrush", Color.FromArgb(255, 34, 197, 94))
            : GetThemeBrush("OmenStatusHotBrush", Color.FromArgb(255, 239, 68, 68));
        ServiceStatusText.Text = connected
            ? Loc("Service_Connected", "Service Connected")
            : Loc("Service_Offline", "Service Offline");
    }

    private Brush GetThemeBrush(string key, Color fallback)
    {
        if (Application.Current.Resources.TryGetValue(key, out object? obj) && obj is Brush brush)
        {
            return brush;
        }
        return new SolidColorBrush(fallback);
    }

    internal static string Loc(string key, string fallback)
    {
        try
        {
            string val = AppServiceLocator.Preferences.GetString(key);
            if (!string.IsNullOrWhiteSpace(val) && !string.Equals(val, key, StringComparison.Ordinal))
            {
                return val;
            }
        }
        catch
        {
            // Fall back to default literal when resource lookup is unavailable.
        }
        return fallback;
    }

    internal static (string SystemSku, string SystemModel) ReadLocalBiosIdentity()
    {
        try
        {
            using Microsoft.Win32.RegistryKey? biosKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            if (biosKey is not null)
            {
                string sku = (biosKey.GetValue("SystemSKU")?.ToString() ?? string.Empty).Trim();
                string model = (biosKey.GetValue("SystemProductName")?.ToString() ?? string.Empty).Trim();
                return (sku, model);
            }
        }
        catch
        {
            // Ignore registry access errors in restricted environments.
        }

        return (string.Empty, string.Empty);
    }
}
