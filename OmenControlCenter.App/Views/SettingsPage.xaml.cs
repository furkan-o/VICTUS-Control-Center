using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmenControlCenter.App.Services;
using OmenControlCenter.Contracts;
using Windows.UI;

namespace OmenControlCenter.App.Views;

/// <summary>
/// Configures appearance theme, live localization, temperature unit, service diagnostics, and Light Studio hardlink.
/// </summary>
public sealed partial class SettingsPage : Page
{
    private bool _isInitializing = true;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += SettingsPage_Loaded;
        Unloaded += SettingsPage_Unloaded;
    }

    private async void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        LoadControlValues();
        ApplyLocalization();
        UpdateHardlinkStatus();
        await CheckServiceAsync();
    }

    private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
    }

    private void OnPreferencesChanged()
    {
        _ = DispatcherQueue.TryEnqueue(async () =>
        {
            ApplyLocalization();
            UpdateHardlinkStatus();
            await CheckServiceAsync();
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
            LanguageCombo.SelectedIndex = string.Equals(p.LanguageCode, "tr-TR", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            FahrenheitToggle.IsOn = p.UseFahrenheit;
            ShowTrayIconToggle.IsOn = p.ShowTrayIcon;
            MinimizeToTrayToggle.IsOn = p.MinimizeToTrayOnExit;
            MinimizeToTrayToggle.IsEnabled = p.ShowTrayIcon;
            TargetPathBox.Text = p.LightStudioTargetPath;
            HardlinkPathBox.Text = p.LightStudioHardlinkPath;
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
        FahrenheitToggle.Header = p.GetString("Settings_TempUnit");

        TrayHeaderText.Text = p.GetString("Settings_TraySection");
        ShowTrayIconToggle.Header = p.GetString("Settings_ShowTrayIcon");
        ShowTrayIconDescText.Text = p.GetString("Settings_ShowTrayIconDesc");
        MinimizeToTrayToggle.Header = p.GetString("Settings_MinimizeToTray");
        MinimizeToTrayDescText.Text = p.GetString("Settings_MinimizeToTrayDesc");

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
}
