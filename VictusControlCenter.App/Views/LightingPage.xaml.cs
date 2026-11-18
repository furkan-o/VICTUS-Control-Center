using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using VictusControlCenter.App.Services;
using VictusControlCenter.Contracts;
using Windows.UI;

namespace VictusControlCenter.App.Views;

/// <summary>
/// Manages Windows Dynamic Lighting (LampArray + OMENLighting VHF driver) and BIOS WMI 4-Zone fallback.
/// </summary>
public sealed partial class LightingPage : Page
{
    private readonly Color[] _zoneColors =
    [
        Color.FromArgb(255, 255, 23, 68),
        Color.FromArgb(255, 233, 30, 99),
        Color.FromArgb(255, 255, 109, 0),
        Color.FromArgb(255, 255, 171, 0)
    ];

    private bool _isInitializing = true;

    public LightingPage()
    {
        InitializeComponent();
        Loaded += LightingPage_Loaded;
        Unloaded += LightingPage_Unloaded;
    }

    private async void LightingPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        ApplyLocalization();
        UpdateZoneSwatches();
        await RefreshAllAsync();
    }

    private void LightingPage_Unloaded(object sender, RoutedEventArgs e)
    {
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
    }

    private void OnPreferencesChanged()
    {
        _ = DispatcherQueue.TryEnqueue(async () =>
        {
            ApplyLocalization();
            await RefreshAllAsync();
        });
    }

    private void ApplyLocalization()
    {
        var p = AppServiceLocator.Preferences;
        TitleText.Text = p.GetString("Lighting_Title");
        SubtitleText.Text = p.GetString("Lighting_Subtitle");
        RefreshButton.Content = p.GetString("Lighting_RefreshBtn");
        WdlTitleText.Text = p.GetString("Lighting_WdlStatusTitle");
        VhfDriverLabel.Text = p.GetString("Lighting_VhfDriver");
        LampCountLabel.Text = p.GetString("Lighting_DeviceCount");
        KeyboardTypeLabel.Text = p.GetString("Lighting_KeyboardLayout");
        InstallDriverButton.Content = p.GetString("Lighting_InstallDriverBtn");
        OpenWinSettingsButton.Content = p.GetString("Lighting_OpenWinSettingsBtn");
        ApplyLampArrayButton.Content = p.GetString("Lighting_ApplyLampArrayBtn");
        FallbackTitleText.Text = p.GetString("Lighting_FallbackTitle");
        FallbackNoteText.Text = p.GetString("Lighting_FallbackNote");
        KeyboardBacklightToggle.Header = p.GetString("Lighting_KeyboardEnable");
        BrightnessLabel.Text = p.GetString("Lighting_Brightness");
        PresetsLabel.Text = p.GetString("Lighting_Presets");
        PresetRedButton.Content = p.GetString("Lighting_PresetRed");
        PresetCyanButton.Content = p.GetString("Lighting_PresetCyan");
        PresetSunsetButton.Content = p.GetString("Lighting_PresetSunset");
        PresetWhiteButton.Content = p.GetString("Lighting_PresetWhite");
        Zone1Label.Text = p.GetString("Lighting_Zone1");
        Zone2Label.Text = p.GetString("Lighting_Zone2");
        Zone3Label.Text = p.GetString("Lighting_Zone3");
        Zone4Label.Text = p.GetString("Lighting_Zone4");
        ApplyWmiButton.Content = p.GetString("Lighting_ApplyWmiBtn");
        BacklightTimeoutTitleText.Text = p.GetString("Lighting_TimeoutTitle");
        BacklightTimeoutDescText.Text = p.GetString("Lighting_TimeoutDesc");
        TimeoutNeverItem.Content = p.GetString("Lighting_TimeoutNever");
        Timeout15sItem.Content = p.GetString("Lighting_Timeout15s");
        Timeout30sItem.Content = p.GetString("Lighting_Timeout30s");
        Timeout60sItem.Content = p.GetString("Lighting_Timeout60s");
        Timeout120sItem.Content = p.GetString("Lighting_Timeout120s");
        Timeout300sItem.Content = p.GetString("Lighting_Timeout300s");
    }

    private async Task RefreshAllAsync()
    {
        _isInitializing = true;
        try
        {
            var prefs = AppServiceLocator.Preferences;
            LampArrayStatusSnapshot lampStatus = await AppServiceLocator.LightingService.GetStatusAsync();
            HardwareCapabilitiesDto? caps = await AppServiceLocator.PipeClient.GetCapabilitiesAsync();
            ServiceStateDto? state = await AppServiceLocator.PipeClient.GetStateAsync();

            bool wdlActive = lampStatus.GlobalAmbientLightingEnabled || lampStatus.AnyDeviceEnabled;
            WdlBadgeText.Text = wdlActive ? prefs.GetString("Lighting_WdlEnabled") : prefs.GetString("Lighting_WdlDisabled");
            WdlBadge.Background = new SolidColorBrush(wdlActive
                ? Color.FromArgb(64, 46, 204, 113)
                : Color.FromArgb(64, 243, 156, 18));

            bool driverInstalled = (caps?.OmenLightingDriverInstalled ?? false) || lampStatus.OmenLightingServiceInstalled;
            VhfDriverValue.Text = driverInstalled
                ? $"{prefs.GetString("Lighting_Installed")} (Device={lampStatus.ConfiguredLightingDeviceType?.ToString() ?? "0"})"
                : prefs.GetString("Lighting_NotInstalled");

            int totalLamps = lampStatus.Devices.Sum(d => d.LampCount);
            LampCountValue.Text = lampStatus.Devices.Count > 0
                ? $"{lampStatus.Devices.Count} ({totalLamps} {prefs.GetString("Lighting_LampsUnit")})"
                : "0";

            WdlDetailText.Text = lampStatus.Devices.Count > 0
                ? string.Join(" | ", lampStatus.Devices.Select(d => $"{d.Name} [{d.LampCount} {(d.IsVhfOmen ? "VHF" : "HID")}]"))
                : prefs.GetString("Lighting_NoLampArrayDetail");

            KeyboardTypeValue.Text = caps?.KeyboardType.ToString() ?? prefs.GetString("Common_Unknown");

            if (state is not null)
            {
                KeyboardBacklightToggle.IsOn = state.FourZoneEnabled;
                BrightnessSlider.Value = Math.Clamp(state.FourZoneBrightness, 0, 100);
                BrightnessValueText.Text = $"{(int)BrightnessSlider.Value}%";

                if (state.FourZoneColors.Count >= 4)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        uint packed = state.FourZoneColors[i];
                        _zoneColors[i] = Color.FromArgb(
                            255,
                            (byte)((packed >> 16) & 0xFF),
                            (byte)((packed >> 8) & 0xFF),
                            (byte)(packed & 0xFF));
                    }

                    UpdateZoneSwatches();
                }
            }

            int timeoutSec = prefs.KeyboardBacklightTimeoutSeconds;
            BacklightTimeoutCombo.SelectedIndex = timeoutSec switch
            {
                15 => 1,
                30 => 2,
                60 => 3,
                120 => 4,
                300 => 5,
                _ => 0
            };
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void UpdateZoneSwatches()
    {
        Zone1Swatch.Background = new SolidColorBrush(_zoneColors[0]);
        Zone2Swatch.Background = new SolidColorBrush(_zoneColors[1]);
        Zone3Swatch.Background = new SolidColorBrush(_zoneColors[2]);
        Zone4Swatch.Background = new SolidColorBrush(_zoneColors[3]);

        Zone1HexText.Text = FormatHex(_zoneColors[0]);
        Zone2HexText.Text = FormatHex(_zoneColors[1]);
        Zone3HexText.Text = FormatHex(_zoneColors[2]);
        Zone4HexText.Text = FormatHex(_zoneColors[3]);
    }

    private static string FormatHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private void ShowStatus(string message, InfoBarSeverity severity)
    {
        StatusInfoBar.Message = message;
        StatusInfoBar.Severity = severity;
        StatusInfoBar.IsOpen = true;
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAllAsync();
    }

    private async void InstallDriverButton_Click(object sender, RoutedEventArgs e)
    {
        InstallDriverButton.IsEnabled = false;
        DriverProgress.IsActive = true;
        DriverProgress.Visibility = Visibility.Visible;
        try
        {
            var p = AppServiceLocator.Preferences;
            var (success, error) = await AppServiceLocator.PipeClient.InstallOmenLightingDriverAsync();
            if (success)
            {
                ShowStatus(p.GetString("Lighting_DriverInstallSuccess"), InfoBarSeverity.Success);
            }
            else
            {
                ShowStatus(error ?? p.GetString("Lighting_DriverInstallFail"), InfoBarSeverity.Error);
            }

            await RefreshAllAsync();
        }
        finally
        {
            DriverProgress.IsActive = false;
            DriverProgress.Visibility = Visibility.Collapsed;
            InstallDriverButton.IsEnabled = true;
        }
    }

    private async void OpenWinSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        await AppServiceLocator.LightingService.OpenWindowsDynamicLightingSettingsAsync();
    }

    private async void ApplyLampArrayButton_Click(object sender, RoutedEventArgs e)
    {
        var p = AppServiceLocator.Preferences;
        var (success, error) = await AppServiceLocator.LightingService.SetZoneColorsAsync(_zoneColors);
        ShowStatus(
            success ? p.GetString("Lighting_LampArraySuccess") : (error ?? p.GetString("Lighting_LampArrayFail")),
            success ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private void ZoneColorPicker_ColorChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (_isInitializing)
        {
            return;
        }

        if (sender.Tag is string tag && int.TryParse(tag, out int idx) && idx >= 0 && idx < 4)
        {
            _zoneColors[idx] = Color.FromArgb(255, args.NewColor.R, args.NewColor.G, args.NewColor.B);
            UpdateZoneSwatches();
        }
    }

    private void BrightnessSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (BrightnessValueText is not null)
        {
            BrightnessValueText.Text = $"{(int)e.NewValue}%";
        }
    }

    private async void KeyboardBacklightToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        await SendWmiFourZoneAsync();
    }

    private async void ApplyWmiButton_Click(object sender, RoutedEventArgs e)
    {
        await SendWmiFourZoneAsync();
    }

    private void BacklightTimeoutCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        if (BacklightTimeoutCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            int.TryParse(tag, out int seconds))
        {
            AppServiceLocator.Preferences.KeyboardBacklightTimeoutSeconds = seconds;
        }
    }

    private async Task SendWmiFourZoneAsync()
    {
        var req = new SetFourZoneLightingRequest
        {
            Enabled = KeyboardBacklightToggle.IsOn,
            Brightness = (int)BrightnessSlider.Value,
            ZoneColors = _zoneColors
                .Select(c => 0xFF000000u | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B)
                .ToList()
        };

        var p = AppServiceLocator.Preferences;
        var (success, error) = await AppServiceLocator.PipeClient.SetFourZoneLightingAsync(req);
        ShowStatus(
            success ? p.GetString("Lighting_WmiSuccess") : (error ?? p.GetString("Lighting_WmiFail")),
            success ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    private void ApplyPreset(Color c0, Color c1, Color c2, Color c3)
    {
        _zoneColors[0] = c0;
        _zoneColors[1] = c1;
        _zoneColors[2] = c2;
        _zoneColors[3] = c3;
        UpdateZoneSwatches();
    }

    private void PresetOmenRed_Click(object sender, RoutedEventArgs e)
        => ApplyPreset(
            Color.FromArgb(255, 229, 34, 62),
            Color.FromArgb(255, 229, 34, 62),
            Color.FromArgb(255, 229, 34, 62),
            Color.FromArgb(255, 255, 255, 255));

    private void PresetCyan_Click(object sender, RoutedEventArgs e)
        => ApplyPreset(
            Color.FromArgb(255, 0, 188, 212),
            Color.FromArgb(255, 0, 150, 255),
            Color.FromArgb(255, 41, 121, 255),
            Color.FromArgb(255, 0, 229, 255));

    private void PresetSunset_Click(object sender, RoutedEventArgs e)
        => ApplyPreset(
            Color.FromArgb(255, 233, 46, 99),
            Color.FromArgb(255, 255, 87, 34),
            Color.FromArgb(255, 255, 138, 0),
            Color.FromArgb(255, 255, 193, 7));

    private void PresetWhite_Click(object sender, RoutedEventArgs e)
        => ApplyPreset(
            Color.FromArgb(255, 255, 255, 255),
            Color.FromArgb(255, 255, 255, 255),
            Color.FromArgb(255, 255, 255, 255),
            Color.FromArgb(255, 255, 255, 255));
}
