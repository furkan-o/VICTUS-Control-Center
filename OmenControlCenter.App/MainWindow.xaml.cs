using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmenControlCenter.App.Services;
using OmenControlCenter.App.Views;
using OmenControlCenter.Contracts;
using Windows.UI;
using WinRT.Interop;

namespace OmenControlCenter.App;

public sealed partial class MainWindow : Window
{
    private const uint WmSetIcon = 0x0080;
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;
    private const int SmCxIcon = 11;
    private const int SmCyIcon = 12;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private readonly DispatcherTimer _statusTimer = new();
    private readonly IntPtr _hwnd;
    private readonly TrayIconService _trayIcon;
    private IntPtr _smallWindowIcon;
    private IntPtr _bigWindowIcon;
    private string _activeSection = "SystemVitals";
    private bool _forceExit;
    private bool _hasConnectedHardwareModel;

    public bool IsHiddenToTray { get; private set; }
    public event Action<bool>? VisibilityStateChanged;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = false;
        Title = "VICTUS Control Center";

        _hwnd = WindowNative.GetWindowHandle(this);
        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icoPath))
        {
            try
            {
                AppWindow.SetIcon(icoPath);
            }
            catch
            {
                // Ignore if shell rejects icon format.
            }

            int smW = Math.Max(16, GetSystemMetrics(SmCxSmIcon));
            int smH = Math.Max(16, GetSystemMetrics(SmCySmIcon));
            int lgW = Math.Max(32, GetSystemMetrics(SmCxIcon));
            int lgH = Math.Max(32, GetSystemMetrics(SmCyIcon));
            _smallWindowIcon = LoadImageW(IntPtr.Zero, icoPath, ImageIcon, smW, smH, LrLoadFromFile);
            _bigWindowIcon = LoadImageW(IntPtr.Zero, icoPath, ImageIcon, lgW, lgH, LrLoadFromFile);
            if (_smallWindowIcon != IntPtr.Zero)
            {
                SendMessageW(_hwnd, WmSetIcon, IntPtr.Zero, _smallWindowIcon);
            }
            if (_bigWindowIcon != IntPtr.Zero)
            {
                SendMessageW(_hwnd, WmSetIcon, new IntPtr(1), _bigWindowIcon);
            }
        }

        _trayIcon = new TrayIconService(_hwnd);
        _trayIcon.OpenRequested += () => DispatcherQueue.TryEnqueue(RestoreFromTray);
        _trayIcon.SectionRequested += section => DispatcherQueue.TryEnqueue(() =>
        {
            RestoreFromTray();
            NavigateToSection(section);
        });
        _trayIcon.ExitRequested += () => DispatcherQueue.TryEnqueue(ForceExit);

        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnWindowClosed;

        ApplyPreferencesToShell();
        NavigateToSection("SystemVitals");

        _statusTimer.Interval = TimeSpan.FromSeconds(3);
        _statusTimer.Tick += async (_, _) => await RefreshServiceStatusAsync();
        _statusTimer.Start();

        _ = RefreshServiceStatusAsync();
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
        _statusTimer.Stop();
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

        SetForegroundWindow(_hwnd);
        Activate();
        _statusTimer.Start();
        _ = RefreshServiceStatusAsync();
        VisibilityStateChanged?.Invoke(true);
    }

    public void ForceExit()
    {
        _forceExit = true;
        _statusTimer.Stop();
        _trayIcon.Dispose();
        Close();
        Application.Current.Exit();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _statusTimer.Stop();
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
        AppWindow.Closing -= OnAppWindowClosing;
        _trayIcon.Dispose();
        if (_smallWindowIcon != IntPtr.Zero)
        {
            DestroyIcon(_smallWindowIcon);
            _smallWindowIcon = IntPtr.Zero;
        }
        if (_bigWindowIcon != IntPtr.Zero)
        {
            DestroyIcon(_bigWindowIcon);
            _bigWindowIcon = IntPtr.Zero;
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
            DeviceSubtitleText.Text = Loc("App_BrandSubtitle", "Control Center");
        }

        _trayIcon.SetVisible(AppServiceLocator.Preferences.ShowTrayIcon, appTitle);

        bool isDark = !string.Equals(AppServiceLocator.Preferences.ThemeMode, "Light", StringComparison.OrdinalIgnoreCase);
        ThemeToggleIcon.Glyph = isDark ? "\uE708" : "\uE706";
        ThemeToggleText.Text = isDark
            ? Loc("Theme_Dark", "Dark")
            : Loc("Theme_Light", "Light");

        bool isTurkish = AppServiceLocator.Preferences.LanguageCode.StartsWith("tr", StringComparison.OrdinalIgnoreCase);
        LanguageToggleText.Text = isTurkish ? "TR" : "EN";

        TabSystemVitals.Content = Loc("Nav_SystemVitals", "System Vitals");
        TabPerformanceControl.Content = Loc("Nav_PerformanceControl", "Performance Control");
        TabGraphicsSwitcher.Content = Loc("Nav_GraphicsSwitcher", "Graphics Switcher");
        TabLighting.Content = Loc("Nav_Lighting", "Lighting");
        TabChargeControl.Content = Loc("Nav_ChargeControl", "Charge Control");

        ToolTipService.SetToolTip(ThemeToggleButton, Loc("Tooltip_ThemeToggle", "Toggle Dark / Light theme"));
        ToolTipService.SetToolTip(LanguageToggleButton, Loc("Tooltip_LanguageToggle", "Switch language (EN / TR)"));
        ToolTipService.SetToolTip(SettingsButton, Loc("Tooltip_Settings", "Settings"));

        UpdateServiceBadgeVisual(AppServiceLocator.PipeClient.IsConnected);
        UpdateTabHighlight();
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

    private void OnThemeToggleClick(object sender, RoutedEventArgs e)
    {
        string current = AppServiceLocator.Preferences.ThemeMode;
        AppServiceLocator.Preferences.ThemeMode =
            string.Equals(current, "Light", StringComparison.OrdinalIgnoreCase) ? "Dark" : "Light";
    }

    private void OnLanguageToggleClick(object sender, RoutedEventArgs e)
    {
        bool isTurkish = AppServiceLocator.Preferences.LanguageCode.StartsWith("tr", StringComparison.OrdinalIgnoreCase);
        AppServiceLocator.Preferences.SetLanguage(isTurkish ? "en-US" : "tr-TR");
    }

    private void UpdateTabHighlight()
    {
        Brush activeText = (Brush)RootGrid.Resources.MergedDictionaries
            .Concat(Application.Current.Resources.MergedDictionaries)
            .SelectMany(_ => Array.Empty<KeyValuePair<object, object>>())
            .FirstOrDefault().Value ?? GetThemeBrush("OmenPrimaryTextBrush", Colors.White);

        Brush primaryBrush = GetThemeBrush("OmenPrimaryTextBrush", Colors.White);
        Brush secondaryBrush = GetThemeBrush("OmenSecondaryTextBrush", Colors.Gray);
        Brush accentBrush = GetThemeBrush("OmenAccentSolidBrush", Color.FromArgb(255, 233, 46, 99));
        Brush transparentBrush = new SolidColorBrush(Colors.Transparent);

        Button[] tabs = [TabSystemVitals, TabPerformanceControl, TabGraphicsSwitcher, TabLighting, TabChargeControl];
        foreach (Button tab in tabs)
        {
            bool isSelected = string.Equals(tab.Tag as string, _activeSection, StringComparison.OrdinalIgnoreCase);
            tab.Foreground = isSelected ? primaryBrush : secondaryBrush;
            tab.BorderBrush = isSelected ? accentBrush : transparentBrush;
        }

        SettingsButton.BorderBrush = string.Equals(_activeSection, "Settings", StringComparison.OrdinalIgnoreCase)
            ? accentBrush
            : GetThemeBrush("OmenCardBorderBrush", Colors.DimGray);
        _ = activeText;
    }

    private async Task RefreshServiceStatusAsync()
    {
        try
        {
            HardwareCapabilitiesDto? caps = await AppServiceLocator.PipeClient.GetCapabilitiesAsync();
            bool connected = AppServiceLocator.PipeClient.IsConnected || caps is not null;
            UpdateServiceBadgeVisual(connected);
            if (caps is not null && !string.IsNullOrWhiteSpace(caps.ModelName))
            {
                _hasConnectedHardwareModel = true;
                DeviceSubtitleText.Text = string.IsNullOrWhiteSpace(caps.SystemId)
                    ? caps.ModelName
                    : $"{caps.ModelName} ({caps.SystemId})";
            }
        }
        catch
        {
            UpdateServiceBadgeVisual(false);
        }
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
}
