using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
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
    private KeyboardLightingType _cachedKeyboardType = KeyboardLightingType.Unknown;

    public LightingPage()
    {
        InitializeComponent();
        Loaded += LightingPage_Loaded;
        Unloaded += LightingPage_Unloaded;
    }

    private async void LightingPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        ApplyLocalization();
        UpdateZoneSwatches();
        await RefreshAllAsync();
    }

    private static string FormatKeyboardLightingType(KeyboardLightingType? kbType, AppPreferencesService prefs) => kbType switch
    {
        KeyboardLightingType.Normal => prefs.GetString("Lighting_KbType_Normal"),
        KeyboardLightingType.FourZoneWithNumpad => prefs.GetString("Lighting_KbType_FourZoneWithNumpad"),
        KeyboardLightingType.FourZoneWithoutNumpad => prefs.GetString("Lighting_KbType_FourZoneWithoutNumpad"),
        KeyboardLightingType.Rgb => prefs.GetString("Lighting_KbType_Rgb"),
        KeyboardLightingType.OneZoneWithNumpad => prefs.GetString("Lighting_KbType_OneZoneWithNumpad"),
        KeyboardLightingType.OneZoneWithoutNumpad => prefs.GetString("Lighting_KbType_OneZoneWithoutNumpad"),
        KeyboardLightingType.Unknown or null => prefs.GetString("Common_Unknown"),
        _ => kbType.Value.ToString()
    };

    private void LightingPage_Unloaded(object sender, RoutedEventArgs e)
    {
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
    }

    private void OnPreferencesChanged()
    {
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            ApplyLocalization();
            bool prevInit = _isInitializing;
            _isInitializing = true;
            try
            {
                BacklightTimeoutCombo.SelectedIndex = AppServiceLocator.Preferences.KeyboardBacklightTimeoutSeconds switch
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
                _isInitializing = prevInit;
            }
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
        InstallDriverButtonText.Text = p.GetString("Lighting_InstallDriverBtn");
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

        EffectModeLabel.Text = p.GetString("Lighting_EffectModeLabel");
        EffectSpeedLabel.Text = p.GetString("Lighting_EffectSpeedLabel");
        EffectStaticItem.Content = p.GetString("Lighting_Effect_Static");
        EffectBreathingItem.Content = p.GetString("Lighting_Effect_Breathing");
        EffectColorCycleItem.Content = p.GetString("Lighting_Effect_ColorCycle");
        EffectTempItem.Content = p.GetString("Lighting_Effect_Temperature");
        EffectBatteryItem.Content = p.GetString("Lighting_Effect_Battery");

        string sepLabel = p.GetString("Lighting_SeparateAcBatt");
        SeparateAcBattToggle.OnContent = sepLabel;
        SeparateAcBattToggle.OffContent = sepLabel;
        AcBrightnessLabel.Text = p.GetString("Lighting_AcBrightness");
        BattBrightnessLabel.Text = p.GetString("Lighting_BattBrightness");

        string autoOffLabel = p.GetString("Lighting_AutoOffLowBatt");
        AutoOffLowBattToggle.OnContent = autoOffLabel;
        AutoOffLowBattToggle.OffContent = autoOffLabel;
        LowBattThresholdLabel.Text = p.GetString("Lighting_LowBattThreshold");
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

            _cachedKeyboardType = caps?.KeyboardType ?? KeyboardLightingType.Unknown;
            KeyboardTypeValue.Text = FormatKeyboardLightingType(caps?.KeyboardType, prefs);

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

                EffectModeCombo.SelectedIndex = state.LightingEffect switch
                {
                    LightingEffectMode.Breathing => 1,
                    LightingEffectMode.ColorCycle => 2,
                    LightingEffectMode.TemperatureReactive => 3,
                    LightingEffectMode.BatteryLevel => 4,
                    _ => 0
                };
                int speed = Math.Clamp(state.LightingEffectSpeed > 0 ? state.LightingEffectSpeed : 50, 10, 100);
                EffectSpeedSlider.Value = speed;
                EffectSpeedValueText.Text = $"{speed}%";

                SeparateAcBattToggle.IsOn = state.SeparateAcBatteryBrightness;
                AcBatteryBrightnessPanel.Visibility = state.SeparateAcBatteryBrightness ? Visibility.Visible : Visibility.Collapsed;
                int acB = Math.Clamp(state.AcBrightness, 0, 100);
                int battB = Math.Clamp(state.BatteryBrightness, 0, 100);
                AcBrightnessSlider.Value = acB;
                AcBrightnessValueText.Text = $"{acB}%";
                BatteryBrightnessSlider.Value = battB;
                BattBrightnessValueText.Text = $"{battB}%";

                AutoOffLowBattToggle.IsOn = state.AutoOffLightingOnLowBattery;
                LowBattThresholdPanel.Visibility = state.AutoOffLightingOnLowBattery ? Visibility.Visible : Visibility.Collapsed;
                int lowT = Math.Clamp(state.LowBatteryLightingThresholdPercent > 0 ? state.LowBatteryLightingThresholdPercent : 20, 10, 40);
                LowBattThresholdSlider.Value = lowT;
                LowBattThresholdValueText.Text = $"{lowT}%";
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
            bool success;
            bool cancelled = false;
            string? error;

            if (IsCurrentProcessAdministrator())
            {
                (success, error) = await AppServiceLocator.PipeClient.InstallOmenLightingDriverAsync();
            }
            else
            {
                KeyboardLightingType kbType = _cachedKeyboardType;
                if (kbType == KeyboardLightingType.Unknown)
                {
                    HardwareCapabilitiesDto? caps = await AppServiceLocator.PipeClient.GetCapabilitiesAsync();
                    if (caps is not null)
                    {
                        kbType = caps.KeyboardType;
                        _cachedKeyboardType = kbType;
                    }
                }

                int lightingDevice = kbType == KeyboardLightingType.Rgb ? 3 : 0;
                (success, cancelled, error) = await RunElevatedDriverInstallAsync(lightingDevice);
            }

            if (cancelled)
            {
                ShowStatus(
                    MainWindow.Loc("Lighting_DriverInstallCancelled", "Administrator approval (UAC) was cancelled."),
                    InfoBarSeverity.Warning);
                return;
            }

            if (success)
            {
                ShowStatus(p.GetString("Lighting_DriverInstallSuccess"), InfoBarSeverity.Success);
            }
            else
            {
                ShowStatus(error ?? p.GetString("Lighting_DriverInstallFail"), InfoBarSeverity.Error);
            }

            AppServiceLocator.TelemetryHub.TriggerImmediatePoll();
            await RefreshAllAsync();
        }
        finally
        {
            DriverProgress.IsActive = false;
            DriverProgress.Visibility = Visibility.Collapsed;
            InstallDriverButton.IsEnabled = true;
        }
    }

    private static bool IsCurrentProcessAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static Task<(bool Success, bool Cancelled, string? Error)> RunElevatedDriverInstallAsync(int lightingDevice)
    {
        return Task.Run(() =>
        {
            string resultFile = Path.Combine(Path.GetTempPath(), $"vcc-omenlighting-{Guid.NewGuid():N}.txt");
            try
            {
                string infPath = FindOmenLightingInfPath() ?? string.Empty;
                string psScript = BuildElevatedDriverInstallScript(resultFile, infPath, lightingDevice);
                string encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(psScript));

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encodedCommand}",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using var proc = Process.Start(psi);
                if (proc is null)
                {
                    return (false, false, "Failed to launch elevated installer process.");
                }

                if (!proc.WaitForExit(45_000))
                {
                    try { proc.Kill(); } catch { }
                    return (false, false, "Timed out waiting for elevated driver installation.");
                }

                string status = File.Exists(resultFile) ? File.ReadAllText(resultFile).Trim() : string.Empty;
                if (proc.ExitCode == 0 && string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase))
                {
                    return (true, false, (string?)null);
                }

                if (status.StartsWith("ERR:", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, false, status[4..].Trim());
                }

                return (proc.ExitCode == 0, false, proc.ExitCode == 0 ? null : $"Driver installer exited with code {proc.ExitCode}.");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (false, true, (string?)null);
            }
            catch (Exception ex)
            {
                return (false, false, ex.Message);
            }
            finally
            {
                try
                {
                    if (File.Exists(resultFile))
                    {
                        File.Delete(resultFile);
                    }
                }
                catch
                {
                    // Ignore temp file cleanup failures.
                }
            }
        });
    }

    private static string? FindOmenLightingInfPath()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "Drivers", "OMENLighting", "OMENLighting.inf"),
            Path.Combine(programFiles, "VictusControlCenter", "Service", "Drivers", "OMENLighting", "OMENLighting.inf")
        ];

        foreach (string path in candidates)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                string candidate = Path.Combine(dir.FullName, "Drivers", "OMENLighting", "OMENLighting.inf");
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

    private static string BuildElevatedDriverInstallScript(string resultFile, string infPath, int lightingDevice)
    {
        static string EscapeSingleQuoted(string value) => value.Replace("'", "''");

        string escapedResult = EscapeSingleQuoted(resultFile);
        string escapedInf = EscapeSingleQuoted(infPath);
        string escapedPipe = EscapeSingleQuoted(IpcConstants.PipeName);
        string escapedCmd = EscapeSingleQuoted(IpcConstants.CommandInstallOmenLightingDriver);

        return $$"""
            $ErrorActionPreference = 'Stop'
            $resultFile = '{{escapedResult}}'
            $infPath = '{{escapedInf}}'
            $lightingDevice = {{lightingDevice}}
            function Write-Result([string]$msg) {
                [System.IO.File]::WriteAllText($resultFile, $msg, [System.Text.Encoding]::UTF8)
            }
            try {
                try {
                    $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', '{{escapedPipe}}', [System.IO.Pipes.PipeDirection]::InOut)
                    try {
                        $pipe.Connect(2000)
                        $pipe.ReadMode = [System.IO.Pipes.PipeTransmissionMode]::Message
                        $reqBytes = [System.Text.Encoding]::UTF8.GetBytes('{"Command":"{{escapedCmd}}","PayloadJson":null}')
                        $pipe.Write($reqBytes, 0, $reqBytes.Length)
                        $pipe.Flush()
                        $buf = New-Object byte[] 4096
                        $ms = New-Object System.IO.MemoryStream
                        try {
                            do {
                                $read = $pipe.Read($buf, 0, $buf.Length)
                                if ($read -le 0) { break }
                                $ms.Write($buf, 0, $read)
                            } while (-not $pipe.IsMessageComplete)
                            $respText = [System.Text.Encoding]::UTF8.GetString($ms.ToArray())
                            if (-not [string]::IsNullOrWhiteSpace($respText)) {
                                $resp = $respText | ConvertFrom-Json
                                if ($resp.Success) {
                                    Write-Result 'OK'
                                    exit 0
                                } else {
                                    $err = if ($resp.Error) { [string]$resp.Error } else { 'Driver installation failed.' }
                                    Write-Result ('ERR:' + $err)
                                    exit 1
                                }
                            }
                        } finally {
                            $ms.Dispose()
                        }
                    } finally {
                        $pipe.Dispose()
                    }
                } catch {
                    # Service pipe unavailable; fall back to direct elevated pnputil installation.
                }

                if ([string]::IsNullOrWhiteSpace($infPath) -or -not (Test-Path -LiteralPath $infPath)) {
                    Write-Result 'ERR:OMENLighting.inf was not found.'
                    exit 1
                }

                $enumOut = (& pnputil.exe /enum-drivers /class HIDClass | Out-String)
                foreach ($block in ($enumOut -split '(\r?\n){2,}')) {
                    if ($block -match 'omenlighting\.inf' -and $block -match '(?m)^[^\r\n:]+:\s*(oem\d+\.inf)\b') {
                        & pnputil.exe /delete-driver $Matches[1] /uninstall /force | Out-Null
                    }
                }

                $paramsKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\OMENLighting\Parameters'
                if (-not (Test-Path -LiteralPath $paramsKey)) {
                    New-Item -Path $paramsKey -Force | Out-Null
                }
                Set-ItemProperty -Path $paramsKey -Name 'LightingDevice' -Value $lightingDevice -Type DWord

                $addOut = (& pnputil.exe /add-driver $infPath /install 2>&1 | Out-String)
                $pnpExit = $LASTEXITCODE
                if ($pnpExit -ne 0 -and $pnpExit -ne 3010) {
                    Write-Result ('ERR:pnputil /add-driver failed (exit ' + $pnpExit + '): ' + $addOut.Trim())
                    exit 1
                }

                Set-ItemProperty -Path $paramsKey -Name 'LightingDevice' -Value $lightingDevice -Type DWord
                & pnputil.exe /restart-device 'ROOT\OMENLighting\0' 2>$null | Out-Null
                & sc.exe start OMENLighting 2>$null | Out-Null

                Write-Result 'OK'
                exit 0
            } catch {
                Write-Result ('ERR:' + $_.Exception.Message)
                exit 1
            }
            """;
    }

    private async void OpenWinSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        await AppServiceLocator.LightingService.OpenWindowsDynamicLightingSettingsAsync();
    }

    private async void ApplyLampArrayButton_Click(object sender, RoutedEventArgs e)
    {
        var p = AppServiceLocator.Preferences;
        LightingEffectMode effectMode = GetSelectedEffectMode();
        if (effectMode == LightingEffectMode.Static)
        {
            AppServiceLocator.LightingService.StopEffect();
            var (success, error) = await AppServiceLocator.LightingService.SetZoneColorsAsync(_zoneColors);
            ShowStatus(
                success ? p.GetString("Lighting_LampArraySuccess") : (error ?? p.GetString("Lighting_LampArrayFail")),
                success ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        else
        {
            double scale = Math.Clamp(BrightnessSlider.Value / 100.0, 0.0, 1.0);
            int speed = Math.Clamp((int)Math.Round(EffectSpeedSlider.Value), 10, 100);
            AppServiceLocator.LightingService.StartEffect(effectMode, _zoneColors, speed, scale);
            ShowStatus(p.GetString("Lighting_LampArraySuccess"), InfoBarSeverity.Success);
        }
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

    private LightingEffectMode GetSelectedEffectMode()
    {
        if (EffectModeCombo?.SelectedItem is ComboBoxItem { Tag: string tag } &&
            int.TryParse(tag, out int val) &&
            Enum.IsDefined(typeof(LightingEffectMode), val))
        {
            return (LightingEffectMode)val;
        }

        return LightingEffectMode.Static;
    }

    private void EffectSpeedSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (EffectSpeedValueText is not null)
        {
            EffectSpeedValueText.Text = $"{(int)Math.Round(e.NewValue)}%";
        }
    }

    private void AcBattBrightnessSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (AcBrightnessValueText is not null && AcBrightnessSlider is not null)
        {
            AcBrightnessValueText.Text = $"{(int)Math.Round(AcBrightnessSlider.Value)}%";
        }
        if (BattBrightnessValueText is not null && BatteryBrightnessSlider is not null)
        {
            BattBrightnessValueText.Text = $"{(int)Math.Round(BatteryBrightnessSlider.Value)}%";
        }
    }

    private void LowBattThresholdSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (LowBattThresholdValueText is not null)
        {
            LowBattThresholdValueText.Text = $"{(int)Math.Round(e.NewValue)}%";
        }
    }

    private async void EffectOption_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        await SendWmiFourZoneAsync();
    }

    private async void EffectOptionToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (AcBatteryBrightnessPanel is not null && SeparateAcBattToggle is not null)
        {
            AcBatteryBrightnessPanel.Visibility = SeparateAcBattToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        }
        if (LowBattThresholdPanel is not null && AutoOffLowBattToggle is not null)
        {
            LowBattThresholdPanel.Visibility = AutoOffLowBattToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_isInitializing)
        {
            return;
        }

        await SendWmiFourZoneAsync();
    }

    private async void LightingSlider_Commit(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        await SendWmiFourZoneAsync();
    }

    private async Task SendWmiFourZoneAsync()
    {
        LightingEffectMode effectMode = GetSelectedEffectMode();
        var req = new SetFourZoneLightingRequest
        {
            Enabled = KeyboardBacklightToggle.IsOn,
            Brightness = (int)BrightnessSlider.Value,
            ZoneColors = _zoneColors
                .Select(c => 0xFF000000u | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B)
                .ToList(),
            EffectMode = effectMode,
            EffectSpeed = Math.Clamp((int)Math.Round(EffectSpeedSlider.Value), 10, 100),
            SeparateAcBatteryBrightness = SeparateAcBattToggle.IsOn,
            AcBrightness = (int)Math.Round(AcBrightnessSlider.Value),
            BatteryBrightness = (int)Math.Round(BatteryBrightnessSlider.Value),
            AutoOffOnLowBattery = AutoOffLowBattToggle.IsOn,
            LowBatteryThresholdPercent = (int)Math.Round(LowBattThresholdSlider.Value)
        };

        var p = AppServiceLocator.Preferences;
        var (success, error) = await AppServiceLocator.PipeClient.SetFourZoneLightingAsync(req);
        if (!req.Enabled || effectMode == LightingEffectMode.Static)
        {
            AppServiceLocator.LightingService.StopEffect();
        }
        else if (AppServiceLocator.LightingService.HasActiveEffect)
        {
            AppServiceLocator.LightingService.StartEffect(
                effectMode,
                _zoneColors,
                req.EffectSpeed ?? 50,
                Math.Clamp(req.Brightness / 100.0, 0.0, 1.0));
        }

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
