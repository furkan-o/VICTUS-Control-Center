using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.UI.Xaml;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Persists user preferences and provides instant runtime theme and multi-language localization updates.
/// </summary>
public sealed partial class AppPreferencesService
{
    public sealed class PreferencesData
    {
        public string ThemeMode { get; set; } = "Dark";
        public string LanguageCode { get; set; } = "en-US";
        public bool UseFahrenheit { get; set; }
        public bool ShowTrayIcon { get; set; } = true;
        public bool MinimizeToTrayOnExit { get; set; } = true;
        public string LightStudioTargetPath { get; set; } = DefaultTargetPath;
        public string LightStudioHardlinkPath { get; set; } = DefaultHardlinkPath;
        public bool AutoRefreshRateEnabled { get; set; }
        public int AcRefreshRateHz { get; set; }
        public int BatteryRefreshRateHz { get; set; }
        public int KeyboardBacklightTimeoutSeconds { get; set; }
        public bool HighCpuTempAlertEnabled { get; set; }
        public double HighCpuTempThresholdC { get; set; } = 92.0;
        public bool HighGpuTempAlertEnabled { get; set; }
        public double HighGpuTempThresholdC { get; set; } = 85.0;
        public bool HighBatteryTempAlertEnabled { get; set; }
        public double HighBatteryTempThresholdC { get; set; } = 42.0;
        public bool LowBatteryAlertEnabled { get; set; }
        public int LowBatteryThresholdPercent { get; set; } = 15;
        public bool WinKeyLockEnabled { get; set; }
        public bool LiveTelemetryCollapsed { get; set; }
        public bool AutoCheckUpdates { get; set; } = true;
        public List<UserProfilePresetDto> CustomPresets { get; set; } = [];
    }

    public sealed class FullConfigBackupDto
    {
        public int SchemaVersion { get; set; } = 1;
        public DateTime ExportedUtc { get; set; } = DateTime.UtcNow;
        public PreferencesData Preferences { get; set; } = new();
        public ServiceStateDto? ServiceState { get; set; }
        public ChargeControlConfigDto? ChargeConfig { get; set; }
    }

    private static readonly JsonSerializerOptions BackupJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private const string DefaultTargetPath = @"C:\Program Files\WindowsApps\AD2F1837.OMENLightStudio_1.0.0.0_x64__v10z8vjag6ke6\LightStudio-ui\LightStudio-ui.exe";

    private static readonly string DefaultHardlinkPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VictusControlCenter",
        "Links",
        "LightStudio-ui.exe");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _settingsFilePath;
    private PreferencesData _data;

    public event Action? PreferencesChanged;

    public AppPreferencesService()
    {
        _settingsFilePath = ResolveSettingsPath();
        _data = LoadFromDisk();
        ApplyCulture(_data.LanguageCode);
    }

    public string ThemeMode
    {
        get => _data.ThemeMode;
        set
        {
            string normalized = value is "Light" or "System" ? value : "Dark";
            if (_data.ThemeMode != normalized)
            {
                _data.ThemeMode = normalized;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public string LanguageCode
    {
        get => _data.LanguageCode;
        set => SetLanguage(value);
    }

    public bool UseFahrenheit
    {
        get => _data.UseFahrenheit;
        set
        {
            if (_data.UseFahrenheit != value)
            {
                _data.UseFahrenheit = value;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public bool ShowTrayIcon
    {
        get => _data.ShowTrayIcon;
        set
        {
            if (_data.ShowTrayIcon != value)
            {
                _data.ShowTrayIcon = value;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public bool MinimizeToTrayOnExit
    {
        get => _data.MinimizeToTrayOnExit;
        set
        {
            if (_data.MinimizeToTrayOnExit != value)
            {
                _data.MinimizeToTrayOnExit = value;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public string LightStudioTargetPath
    {
        get => _data.LightStudioTargetPath;
        set
        {
            string val = value?.Trim() ?? string.Empty;
            if (_data.LightStudioTargetPath != val)
            {
                _data.LightStudioTargetPath = val;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public string LightStudioHardlinkPath
    {
        get => _data.LightStudioHardlinkPath;
        set
        {
            string val = value?.Trim() ?? string.Empty;
            if (_data.LightStudioHardlinkPath != val)
            {
                _data.LightStudioHardlinkPath = val;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public bool AutoRefreshRateEnabled
    {
        get => _data.AutoRefreshRateEnabled;
        set
        {
            if (_data.AutoRefreshRateEnabled != value)
            {
                _data.AutoRefreshRateEnabled = value;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public int AcRefreshRateHz
    {
        get => _data.AcRefreshRateHz;
        set
        {
            int v = Math.Max(0, value);
            if (_data.AcRefreshRateHz != v)
            {
                _data.AcRefreshRateHz = v;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public int BatteryRefreshRateHz
    {
        get => _data.BatteryRefreshRateHz;
        set
        {
            int v = Math.Max(0, value);
            if (_data.BatteryRefreshRateHz != v)
            {
                _data.BatteryRefreshRateHz = v;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public int KeyboardBacklightTimeoutSeconds
    {
        get => _data.KeyboardBacklightTimeoutSeconds;
        set
        {
            int v = Math.Max(0, value);
            if (_data.KeyboardBacklightTimeoutSeconds != v)
            {
                _data.KeyboardBacklightTimeoutSeconds = v;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public bool HighCpuTempAlertEnabled
    {
        get => _data.HighCpuTempAlertEnabled;
        set
        {
            if (_data.HighCpuTempAlertEnabled != value)
            {
                _data.HighCpuTempAlertEnabled = value;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public double HighCpuTempThresholdC
    {
        get => _data.HighCpuTempThresholdC <= 0 ? 92.0 : Math.Clamp(_data.HighCpuTempThresholdC, 60.0, 105.0);
        set
        {
            double v = Math.Clamp(value, 60.0, 105.0);
            if (Math.Abs(_data.HighCpuTempThresholdC - v) > 0.01)
            {
                _data.HighCpuTempThresholdC = v;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public bool HighGpuTempAlertEnabled
    {
        get => _data.HighGpuTempAlertEnabled;
        set
        {
            if (_data.HighGpuTempAlertEnabled != value)
            {
                _data.HighGpuTempAlertEnabled = value;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public double HighGpuTempThresholdC
    {
        get => _data.HighGpuTempThresholdC <= 0 ? 85.0 : Math.Clamp(_data.HighGpuTempThresholdC, 60.0, 100.0);
        set
        {
            double v = Math.Clamp(value, 60.0, 100.0);
            if (Math.Abs(_data.HighGpuTempThresholdC - v) > 0.01)
            {
                _data.HighGpuTempThresholdC = v;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public bool HighBatteryTempAlertEnabled
    {
        get => _data.HighBatteryTempAlertEnabled;
        set
        {
            if (_data.HighBatteryTempAlertEnabled != value)
            {
                _data.HighBatteryTempAlertEnabled = value;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public double HighBatteryTempThresholdC
    {
        get => _data.HighBatteryTempThresholdC <= 0 ? 42.0 : Math.Clamp(_data.HighBatteryTempThresholdC, 30.0, 60.0);
        set
        {
            double v = Math.Clamp(value, 30.0, 60.0);
            if (Math.Abs(_data.HighBatteryTempThresholdC - v) > 0.01)
            {
                _data.HighBatteryTempThresholdC = v;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public bool LowBatteryAlertEnabled
    {
        get => _data.LowBatteryAlertEnabled;
        set
        {
            if (_data.LowBatteryAlertEnabled != value)
            {
                _data.LowBatteryAlertEnabled = value;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public int LowBatteryThresholdPercent
    {
        get => _data.LowBatteryThresholdPercent <= 0 ? 15 : Math.Clamp(_data.LowBatteryThresholdPercent, 5, 50);
        set
        {
            int v = Math.Clamp(value, 5, 50);
            if (_data.LowBatteryThresholdPercent != v)
            {
                _data.LowBatteryThresholdPercent = v;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public bool WinKeyLockEnabled
    {
        get => _data.WinKeyLockEnabled;
        set
        {
            if (_data.WinKeyLockEnabled != value)
            {
                _data.WinKeyLockEnabled = value;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public bool LiveTelemetryCollapsed
    {
        get => _data.LiveTelemetryCollapsed;
        set
        {
            if (_data.LiveTelemetryCollapsed != value)
            {
                _data.LiveTelemetryCollapsed = value;
                Save();
            }
        }
    }

    public bool AutoCheckUpdates
    {
        get => _data.AutoCheckUpdates;
        set
        {
            if (_data.AutoCheckUpdates != value)
            {
                _data.AutoCheckUpdates = value;
                Save();
                PreferencesChanged?.Invoke();
            }
        }
    }

    public IReadOnlyList<UserProfilePresetDto> CustomPresets => _data.CustomPresets;

    public IReadOnlyList<UserProfilePresetDto> GetBuiltInPresets() => new UserProfilePresetDto[]
    {
        new UserProfilePresetDto
        {
            Name = "Silent Study",
            IsBuiltIn = true,
            PowerMode = OmenPowerMode.Eco,
            ThermalMode = OmenThermalMode.Quiet,
            ManualFanPercent = 25,
            DynamicFanCurveEnabled = false,
            ReferenceTemp = FanReferenceTemp.Cpu,
            ZeroRpmTempC = 0,
            FanHysteresisC = 3,
            EwmaRampUp = 0.35,
            EwmaRampDown = 0.25,
            CustomPowerLimitsEnabled = true,
            Pl1Watts = 25,
            Pl2Watts = 35,
            TccOffsetC = 15,
            CpuBoostMode = CpuBoostMode.Disabled,
            GpuCoreOffsetMhz = 0,
            GpuMemOffsetMhz = 0,
            RefreshRateHz = 60,
            LightingEffect = LightingEffectMode.Static
        },
        new UserProfilePresetDto
        {
            Name = "Balanced Daily",
            IsBuiltIn = true,
            PowerMode = OmenPowerMode.Balanced,
            ThermalMode = OmenThermalMode.Auto,
            ManualFanPercent = 50,
            DynamicFanCurveEnabled = false,
            ReferenceTemp = FanReferenceTemp.Cpu,
            ZeroRpmTempC = 0,
            FanHysteresisC = 2,
            EwmaRampUp = 0.40,
            EwmaRampDown = 0.30,
            CustomPowerLimitsEnabled = false,
            Pl1Watts = 55,
            Pl2Watts = 90,
            TccOffsetC = 5,
            CpuBoostMode = CpuBoostMode.SystemDefault,
            GpuCoreOffsetMhz = 0,
            GpuMemOffsetMhz = 0,
            RefreshRateHz = 0,
            LightingEffect = LightingEffectMode.Static
        },
        new UserProfilePresetDto
        {
            Name = "Max Gaming",
            IsBuiltIn = true,
            PowerMode = OmenPowerMode.Performance,
            ThermalMode = OmenThermalMode.Auto,
            ManualFanPercent = 80,
            DynamicFanCurveEnabled = false,
            ReferenceTemp = FanReferenceTemp.Cpu,
            ZeroRpmTempC = 0,
            FanHysteresisC = 2,
            EwmaRampUp = 0.50,
            EwmaRampDown = 0.30,
            CustomPowerLimitsEnabled = true,
            Pl1Watts = 85,
            Pl2Watts = 115,
            TccOffsetC = 0,
            CpuBoostMode = CpuBoostMode.Aggressive,
            GpuCoreOffsetMhz = 0,
            GpuMemOffsetMhz = 0,
            RefreshRateHz = 0,
            LightingEffect = LightingEffectMode.Static
        },
        new UserProfilePresetDto
        {
            Name = "Cool & Quiet Gaming",
            IsBuiltIn = true,
            PowerMode = OmenPowerMode.Balanced,
            ThermalMode = OmenThermalMode.Manual,
            ManualFanPercent = 55,
            DynamicFanCurveEnabled = true,
            ReferenceTemp = FanReferenceTemp.Cpu,
            ZeroRpmTempC = 0,
            FanHysteresisC = 3,
            EwmaRampUp = 0.45,
            EwmaRampDown = 0.25,
            CustomPowerLimitsEnabled = true,
            Pl1Watts = 45,
            Pl2Watts = 60,
            TccOffsetC = 10,
            CpuBoostMode = CpuBoostMode.EfficientEnabled,
            GpuCoreOffsetMhz = 0,
            GpuMemOffsetMhz = 0,
            RefreshRateHz = 0,
            LightingEffect = LightingEffectMode.TemperatureReactive,
            CustomFanCurve = new FanCurveTableDto
            {
                CpuPoints =
                [
                    new FanCurvePointDto(40, 18),
                    new FanCurvePointDto(55, 24),
                    new FanCurvePointDto(68, 32),
                    new FanCurvePointDto(78, 38),
                    new FanCurvePointDto(88, 46),
                    new FanCurvePointDto(95, 52)
                ],
                GpuPoints =
                [
                    new FanCurvePointDto(40, 18),
                    new FanCurvePointDto(58, 26),
                    new FanCurvePointDto(70, 34),
                    new FanCurvePointDto(80, 42),
                    new FanCurvePointDto(88, 50)
                ]
            }
        }
    };

    public string GetLocalizedPresetName(UserProfilePresetDto preset) => preset.Name switch
    {
        "Silent Study" => GetString("Perf_PresetName_SilentStudy"),
        "Balanced Daily" => GetString("Perf_PresetName_BalancedDaily"),
        "Max Gaming" => GetString("Perf_PresetName_MaxGaming"),
        "Cool & Quiet Gaming" => GetString("Perf_PresetName_CoolQuietGaming"),
        _ => preset.Name
    };

    public void SaveCustomPreset(UserProfilePresetDto preset)
    {
        if (string.IsNullOrWhiteSpace(preset.Name))
        {
            return;
        }

        UserProfilePresetDto copy = ClonePreset(preset);
        copy.Name = copy.Name.Trim();
        copy.IsBuiltIn = false;

        int existingIdx = _data.CustomPresets.FindIndex(p => string.Equals(p.Name, copy.Name, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            _data.CustomPresets[existingIdx] = copy;
        }
        else
        {
            _data.CustomPresets.Add(copy);
        }

        Save();
        PreferencesChanged?.Invoke();
    }

    public bool DeleteCustomPreset(string name)
    {
        int removed = _data.CustomPresets.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            Save();
            PreferencesChanged?.Invoke();
            return true;
        }

        return false;
    }

    private static UserProfilePresetDto ClonePreset(UserProfilePresetDto src) => new()
    {
        Name = src.Name ?? string.Empty,
        IsBuiltIn = src.IsBuiltIn,
        PowerMode = src.PowerMode,
        ThermalMode = src.ThermalMode,
        ManualFanPercent = src.ManualFanPercent,
        IndependentFanControl = src.IndependentFanControl,
        ManualFan2Percent = src.ManualFan2Percent,
        DynamicFanCurveEnabled = src.DynamicFanCurveEnabled,
        ReferenceTemp = src.ReferenceTemp,
        ZeroRpmTempC = src.ZeroRpmTempC,
        FanHysteresisC = src.FanHysteresisC,
        EwmaRampUp = src.EwmaRampUp,
        EwmaRampDown = src.EwmaRampDown,
        CustomPowerLimitsEnabled = src.CustomPowerLimitsEnabled,
        Pl1Watts = src.Pl1Watts,
        Pl2Watts = src.Pl2Watts,
        TccOffsetC = src.TccOffsetC,
        CpuBoostMode = src.CpuBoostMode,
        MaxCpuStateOnBatteryPercent = src.MaxCpuStateOnBatteryPercent,
        GpuCoreOffsetMhz = src.GpuCoreOffsetMhz,
        GpuMemOffsetMhz = src.GpuMemOffsetMhz,
        GpuPowerLimitWatts = src.GpuPowerLimitWatts,
        RefreshRateHz = src.RefreshRateHz,
        FourZoneEnabled = src.FourZoneEnabled,
        FourZoneBrightness = src.FourZoneBrightness,
        LightingEffect = src.LightingEffect,
        LightingEffectSpeed = src.LightingEffectSpeed,
        FourZoneColors = src.FourZoneColors is null ? [] : [.. src.FourZoneColors],
        CustomFanCurve = src.CustomFanCurve is null
            ? null
            : new FanCurveTableDto
            {
                CpuPoints = src.CustomFanCurve.CpuPoints?.ToList() ?? [],
                GpuPoints = src.CustomFanCurve.GpuPoints?.ToList() ?? [],
                IrPoints = src.CustomFanCurve.IrPoints?.ToList() ?? []
            }
    };

    public void ApplyTheme(FrameworkElement root)
    {
        if (root is null)
        {
            return;
        }

        root.RequestedTheme = _data.ThemeMode switch
        {
            "Light" => ElementTheme.Light,
            "System" => ElementTheme.Default,
            _ => ElementTheme.Dark
        };
    }

    private static string NormalizeLanguageCode(string? cultureCode)
    {
        if (string.IsNullOrWhiteSpace(cultureCode))
        {
            return "en-US";
        }

        return cultureCode.Trim().ToLowerInvariant() switch
        {
            "tr" or "tr-tr" => "tr-TR",
            "hi" or "hi-in" => "hi-IN",
            "fr" or "fr-fr" => "fr-FR",
            "de" or "de-de" => "de-DE",
            "es" or "es-es" => "es-ES",
            "ru" or "ru-ru" => "ru-RU",
            _ => "en-US"
        };
    }

    public void SetLanguage(string cultureCode)
    {
        string normalized = NormalizeLanguageCode(cultureCode);

        bool changed = !string.Equals(_data.LanguageCode, normalized, StringComparison.OrdinalIgnoreCase);
        _data.LanguageCode = normalized;
        ApplyCulture(normalized);

        if (changed)
        {
            Save();
            PreferencesChanged?.Invoke();
        }
    }

    public string GetString(string key)
    {
        Dictionary<string, string> dict = NormalizeLanguageCode(_data.LanguageCode) switch
        {
            "tr-TR" => TurkishStrings,
            "hi-IN" => HindiStrings,
            "fr-FR" => FrenchStrings,
            "de-DE" => GermanStrings,
            "es-ES" => SpanishStrings,
            "ru-RU" => RussianStrings,
            _ => EnglishStrings
        };

        if (dict.TryGetValue(key, out string? value))
        {
            return value;
        }

        return EnglishStrings.TryGetValue(key, out string? fallback) ? fallback : key;
    }

    public double ConvertTemp(double celsius)
        => _data.UseFahrenheit ? (celsius * 9.0 / 5.0) + 32.0 : celsius;

    public string FormatTemp(double? celsius)
    {
        if (!celsius.HasValue || double.IsNaN(celsius.Value))
        {
            return "--";
        }

        string unit = _data.UseFahrenheit ? "°F" : "°C";
        return $"{Math.Round(ConvertTemp(celsius.Value)):0}{unit}";
    }

    public string ExportBackupJson(ServiceStateDto? serviceState, ChargeControlConfigDto? chargeConfig)
    {
        var snapshot = new PreferencesData
        {
            ThemeMode = _data.ThemeMode,
            LanguageCode = _data.LanguageCode,
            UseFahrenheit = _data.UseFahrenheit,
            ShowTrayIcon = _data.ShowTrayIcon,
            MinimizeToTrayOnExit = _data.MinimizeToTrayOnExit,
            LightStudioTargetPath = _data.LightStudioTargetPath,
            LightStudioHardlinkPath = _data.LightStudioHardlinkPath,
            AutoRefreshRateEnabled = _data.AutoRefreshRateEnabled,
            AcRefreshRateHz = _data.AcRefreshRateHz,
            BatteryRefreshRateHz = _data.BatteryRefreshRateHz,
            KeyboardBacklightTimeoutSeconds = _data.KeyboardBacklightTimeoutSeconds,
            HighCpuTempAlertEnabled = _data.HighCpuTempAlertEnabled,
            HighCpuTempThresholdC = _data.HighCpuTempThresholdC,
            HighGpuTempAlertEnabled = _data.HighGpuTempAlertEnabled,
            HighGpuTempThresholdC = _data.HighGpuTempThresholdC,
            HighBatteryTempAlertEnabled = _data.HighBatteryTempAlertEnabled,
            HighBatteryTempThresholdC = _data.HighBatteryTempThresholdC,
            LowBatteryAlertEnabled = _data.LowBatteryAlertEnabled,
            LowBatteryThresholdPercent = _data.LowBatteryThresholdPercent,
            WinKeyLockEnabled = _data.WinKeyLockEnabled,
            LiveTelemetryCollapsed = _data.LiveTelemetryCollapsed,
            CustomPresets = _data.CustomPresets.Select(ClonePreset).ToList()
        };

        var backup = new FullConfigBackupDto
        {
            ExportedUtc = DateTime.UtcNow,
            Preferences = snapshot,
            ServiceState = serviceState,
            ChargeConfig = chargeConfig
        };

        return JsonSerializer.Serialize(backup, BackupJsonOptions);
    }

    public bool TryImportBackupJson(
        string json,
        out ServiceStateDto? serviceState,
        out ChargeControlConfigDto? chargeConfig,
        out string? error)
    {
        serviceState = null;
        chargeConfig = null;
        try
        {
            FullConfigBackupDto? backup = JsonSerializer.Deserialize<FullConfigBackupDto>(json, BackupJsonOptions);
            if (backup?.Preferences is null)
            {
                error = "Invalid configuration backup file.";
                return false;
            }

            PreferencesData p = backup.Preferences;
            _data.ThemeMode = p.ThemeMode is "Light" or "System" ? p.ThemeMode : "Dark";
            _data.LanguageCode = NormalizeLanguageCode(p.LanguageCode);
            _data.UseFahrenheit = p.UseFahrenheit;
            _data.ShowTrayIcon = p.ShowTrayIcon;
            _data.MinimizeToTrayOnExit = p.MinimizeToTrayOnExit;
            _data.LightStudioTargetPath = string.IsNullOrWhiteSpace(p.LightStudioTargetPath) ? DefaultTargetPath : p.LightStudioTargetPath;
            _data.LightStudioHardlinkPath = string.IsNullOrWhiteSpace(p.LightStudioHardlinkPath) ? DefaultHardlinkPath : p.LightStudioHardlinkPath;
            _data.AutoRefreshRateEnabled = p.AutoRefreshRateEnabled;
            _data.AcRefreshRateHz = Math.Max(0, p.AcRefreshRateHz);
            _data.BatteryRefreshRateHz = Math.Max(0, p.BatteryRefreshRateHz);
            _data.KeyboardBacklightTimeoutSeconds = Math.Max(0, p.KeyboardBacklightTimeoutSeconds);
            _data.HighCpuTempAlertEnabled = p.HighCpuTempAlertEnabled;
            _data.HighCpuTempThresholdC = p.HighCpuTempThresholdC <= 0 ? 92.0 : Math.Clamp(p.HighCpuTempThresholdC, 60.0, 105.0);
            _data.HighGpuTempAlertEnabled = p.HighGpuTempAlertEnabled;
            _data.HighGpuTempThresholdC = p.HighGpuTempThresholdC <= 0 ? 85.0 : Math.Clamp(p.HighGpuTempThresholdC, 60.0, 100.0);
            _data.HighBatteryTempAlertEnabled = p.HighBatteryTempAlertEnabled;
            _data.HighBatteryTempThresholdC = p.HighBatteryTempThresholdC <= 0 ? 42.0 : Math.Clamp(p.HighBatteryTempThresholdC, 30.0, 60.0);
            _data.LowBatteryAlertEnabled = p.LowBatteryAlertEnabled;
            _data.LowBatteryThresholdPercent = p.LowBatteryThresholdPercent <= 0 ? 15 : Math.Clamp(p.LowBatteryThresholdPercent, 5, 50);
            _data.WinKeyLockEnabled = p.WinKeyLockEnabled;
            _data.LiveTelemetryCollapsed = p.LiveTelemetryCollapsed;
            _data.CustomPresets = p.CustomPresets is { Count: > 0 }
                ? p.CustomPresets.Where(x => x is not null && !string.IsNullOrWhiteSpace(x.Name)).Select(ClonePreset).ToList()
                : [];

            ApplyCulture(_data.LanguageCode);
            Save();
            PreferencesChanged?.Invoke();

            serviceState = backup.ServiceState;
            chargeConfig = backup.ChargeConfig;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void ApplyCulture(string cultureCode)
    {
        try
        {
            var culture = new CultureInfo(cultureCode);
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }
        catch
        {
            // Ignore invalid culture setup on stripped hosts.
        }

        try
        {
            Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = cultureCode;
        }
        catch
        {
            // Throws when running unpackaged; in-memory dictionary handles instant switching.
        }
    }

    private static string ResolveSettingsPath()
    {
        try
        {
            var localFolder = Windows.Storage.ApplicationData.Current.LocalFolder.Path;
            return Path.Combine(localFolder, "prefs.json");
        }
        catch
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VictusControlCenter");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "prefs.json");
        }
    }

    private PreferencesData LoadFromDisk()
    {
        try
        {
            string readPath = _settingsFilePath;
            if (!File.Exists(_settingsFilePath))
            {
                string? legacyPath = FindLegacyPreferencesPath();
                if (!string.IsNullOrEmpty(legacyPath))
                {
                    try
                    {
                        string? dir = Path.GetDirectoryName(_settingsFilePath);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            Directory.CreateDirectory(dir);
                        }
                        File.Copy(legacyPath, _settingsFilePath, overwrite: false);
                    }
                    catch
                    {
                        readPath = legacyPath;
                    }
                }
            }

            if (File.Exists(readPath))
            {
                string json = File.ReadAllText(readPath);
                var parsed = JsonSerializer.Deserialize<PreferencesData>(json, JsonOptions);
                if (parsed is not null)
                {
                    if (string.IsNullOrWhiteSpace(parsed.LightStudioTargetPath))
                    {
                        parsed.LightStudioTargetPath = DefaultTargetPath;
                    }
                    if (string.IsNullOrWhiteSpace(parsed.LightStudioHardlinkPath))
                    {
                        parsed.LightStudioHardlinkPath = DefaultHardlinkPath;
                    }
                    parsed.CustomPresets ??= [];
                    return parsed;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupt settings.
        }

        return new PreferencesData();
    }

    private static string? FindLegacyPreferencesPath()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string unpackagedLegacy = Path.Combine(localAppData, "OmenControlCenter", "prefs.json");
            if (File.Exists(unpackagedLegacy))
            {
                return unpackagedLegacy;
            }

            string packagesDir = Path.Combine(localAppData, "Packages");
            if (Directory.Exists(packagesDir))
            {
                foreach (string pkgDir in Directory.EnumerateDirectories(packagesDir, "OmenControlCenter.App_*"))
                {
                    string candidate = Path.Combine(pkgDir, "LocalState", "prefs.json");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
        }
        catch
        {
            // Ignore legacy probe errors.
        }

        return null;
    }

    private void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_settingsFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(_settingsFilePath, JsonSerializer.Serialize(_data, JsonOptions));
        }
        catch
        {
            // Non-fatal persistence failure.
        }
    }

    private static readonly Dictionary<string, string> EnglishStrings = new(StringComparer.Ordinal)
    {
        ["App_Title"] = "VICTUS Control Center",
        ["App_BrandPrimary"] = "VICTUS",
        ["App_BrandSubtitle"] = "Control Center",
        ["Nav_SystemVitals"] = "System Vitals",
        ["Nav_PerformanceControl"] = "Performance Control",
        ["Nav_GraphicsSwitcher"] = "Graphics Switcher",
        ["Nav_Lighting"] = "Lighting",
        ["Nav_ChargeControl"] = "Charge Control",
        ["Nav_Settings"] = "Settings",

        ["Service_Connected"] = "Service Connected",
        ["Service_Disconnected"] = "Service Offline",
        ["Service_Offline"] = "Service Offline",
        ["Theme_Dark"] = "Dark",
        ["Theme_Light"] = "Light",
        ["Tooltip_ThemeToggle"] = "Toggle Dark / Light theme",
        ["Tooltip_LanguageToggle"] = "Switch language (EN / TR)",
        ["Tooltip_Settings"] = "Settings",

        ["Tray_Open"] = "Open VICTUS Control Center",
        ["Tray_Exit"] = "Exit",

        ["Common_ActiveUpper"] = "ACTIVE",
        ["Common_ResetDefault"] = "Reset to default",
        ["Common_ResetDefaultUpper"] = "RESET TO DEFAULT",
        ["Common_Low"] = "LOW",
        ["Common_High"] = "HIGH",
        ["Common_None"] = "None",
        ["Common_Unknown"] = "Unknown",
        ["Common_UnknownError"] = "Unknown IPC error.",
        ["Common_ServiceOfflineTitle"] = "Hardware service offline",

        ["Mode_Eco"] = "Eco",
        ["Mode_Balanced"] = "Balanced",
        ["Mode_Performance"] = "Performance",
        ["Mode_Cool"] = "Cool",
        ["Mode_Quiet"] = "Quiet",
        ["Mode_Extreme"] = "Extreme",
        ["Mode_Eco_Upper"] = "ECO",
        ["Mode_Balanced_Upper"] = "BALANCED",
        ["Mode_Performance_Upper"] = "PERFORMANCE",

        ["Thermal_Auto"] = "Auto",
        ["Thermal_Max"] = "Max",
        ["Thermal_Manual"] = "Manual",
        ["Thermal_Max_Upper"] = "MAX",
        ["Thermal_Auto_Upper"] = "AUTO",
        ["Thermal_Manual_Upper"] = "MANUAL",

        ["Vitals_ModeLabel"] = "Mode",
        ["Vitals_DeviceSubtitle"] = "VICTUS by HP Gaming Laptop",
        ["Vitals_Eco"] = "ECO",
        ["Vitals_Balanced"] = "Balanced",
        ["Vitals_Performance"] = "Performance",
        ["Vitals_Temperature"] = "Temperature",
        ["Vitals_Gpu"] = "GPU",
        ["Vitals_Temp"] = "TEMP",
        ["Vitals_Utilization"] = "UTILIZATION",
        ["Vitals_Cpu"] = "CPU",
        ["Vitals_Ram"] = "MEMORY (RAM)",
        ["Vitals_SystemMemory"] = "System Memory",
        ["Vitals_Storage"] = "STORAGE",
        ["Vitals_DriveFreeFormat"] = "{0} free",
        ["Vitals_DriveTotalFormat"] = "Total: {0}",
        ["Vitals_YourSettings"] = "YOUR SETTINGS",
        ["Vitals_Fans"] = "Fans",
        ["Vitals_ClickConfigurePerf"] = "Click to configure Performance Control →",
        ["Vitals_ServiceChecking"] = "Hardware service: checking...",
        ["Vitals_ServiceConnected"] = "Hardware service: connected",
        ["Vitals_ServiceWarning"] = "Hardware notice:",
        ["Vitals_ServiceOffline"] = "Hardware service offline (start VICTUS Control Service for fan and power control).",
        ["Vitals_PerfControlTitle"] = "Performance Control",
        ["Vitals_Network"] = "NETWORK",
        ["Vitals_Download"] = "DOWNLOAD",
        ["Vitals_Upload"] = "UPLOAD",
        ["Vitals_UploadSpeed"] = "Upload Speed",
        ["Vitals_DownloadSpeed"] = "Download Speed",
        ["Vitals_TopProcesses"] = "TOP PROCESSES",
        ["Vitals_OpenTaskManager"] = "Open Task Manager",
        ["Vitals_ColName"] = "Name",
        ["Vitals_ColProcess"] = "PROCESS",
        ["Vitals_ColCpu"] = "CPU",
        ["Vitals_ColGpu"] = "GPU",
        ["Vitals_ColRam"] = "RAM",
        ["Vitals_ColAction"] = "ACTION",
        ["Vitals_EndProcess"] = "End",
        ["Vitals_Kill"] = "Kill",
        ["Vitals_KillFailed"] = "Unable to terminate process.",
        ["Vitals_Active"] = "Active",
        ["Vitals_Inactive"] = "Inactive",
        ["Vitals_GpuActive"] = "ACTIVE",
        ["Vitals_GpuIdle"] = "SLEEPING",
        ["Vitals_FreeOf"] = "free of",

        ["Perf_Subtitle"] = "Power modes, dynamic power & custom thermal fan curves",
        ["Perf_PowerMode"] = "Power Mode",
        ["Perf_PowerModeUpper"] = "POWER MODE",
        ["Perf_AutoPowerSettings"] = "Auto Power Mode Settings",
        ["Perf_AutoEcoBattery"] = "Auto ECO on battery",
        ["Perf_AutoPerfGame"] = "Auto Performance on game launch",
        ["Perf_Win11Sync"] = "Sync Windows 11 Power Mode",
        ["Perf_DynamicPower"] = "VICTUS Dynamic Power",
        ["Perf_DynamicPowerInfoTooltip"] = "About VICTUS Dynamic Power",
        ["Perf_DynamicPowerInfoTitle"] = "VICTUS Dynamic Power",
        ["Perf_DynamicPowerInfoDesc"] = "When fan control is set to Auto, Dynamic Power monitors CPU and chassis (IR) surface temperatures. Under heavy heat (chassis >= 57°C or CPU >= 93°C), it temporarily applies Cool thermal policy to reduce surface heat and thermal throttling, then restores your selected power mode once cooled (chassis <= 47°C and CPU <= 85°C).",
        ["Perf_IrBypass"] = "IR Sensor Bypass (Hall-Effect Cable Removed)",
        ["Perf_IrBypassInfoTooltip"] = "About IR Sensor Bypass",
        ["Perf_IrBypassInfoTitle"] = "IR Sensor Bypass (Hall-Effect Fix)",
        ["Perf_IrBypassInfoDesc"] = "On HP Victus/OMEN models where the Hall-effect sensor board cable has been disconnected to prevent black-screen or keyboard dropouts, the chassis IR surface sensor is also disconnected and reports invalid readings. Enabling this bypass ignores the IR sensor across CPU fallback telemetry, VICTUS Dynamic Power thresholds, and custom fan curves, and locks fan curve reference temperature to CPU/GPU.",
        ["Perf_RefIrBypassedTooltip"] = "Disabled while IR Sensor Bypass is enabled.",
        ["Perf_EcoDesc"] = "Prioritizes battery life, quiet acoustics and low power draw.",
        ["Perf_BalancedDesc"] = "Balances thermal headroom (up to 55W / 90°C) with quiet acoustics.",
        ["Perf_PerfDesc"] = "Unlocks maximum CPU/GPU boost (up to 90W / 95°C) for gaming.",
        ["Perf_PerformanceDesc"] = "Unlocks maximum CPU/GPU boost (up to 90W / 95°C) for gaming.",
        ["Perf_ThermalControl"] = "Thermal Control",
        ["Perf_ThermalControlUpper"] = "THERMAL CONTROL",
        ["Perf_FanMax"] = "MAX",
        ["Perf_FanAuto"] = "AUTO",
        ["Perf_FanManual"] = "MANUAL",
        ["Perf_SystemFan"] = "System fan (RPM)",
        ["Perf_SystemFanRpm"] = "System fan (RPM)",
        ["Perf_IndependentFans"] = "Separate Fan 1 / Fan 2",
        ["Perf_Fan1CpuRpm"] = "Fan 1 — CPU (RPM)",
        ["Perf_Fan2GpuRpm"] = "Fan 2 — GPU (RPM)",
        ["Perf_DynamicFanCurve"] = "Dynamic fan curve",
        ["Perf_ReferenceTemp"] = "Reference Temp",
        ["Perf_CurveHint"] = "Click or drag nodes on the curve to customize fan speed across temperatures.",
        ["Perf_ResetDefault"] = "Reset to default",
        ["Perf_FanCurveTitle"] = "Fan Speed Curve",
        ["Perf_SystemTemps"] = "System Temperature",
        ["Perf_CpuTemp"] = "CPU Temperature",
        ["Perf_GpuTemp"] = "GPU Temperature",
        ["Perf_CpuUtil"] = "CPU Utilization",
        ["Perf_FooterCpuTemp"] = "CPU Temp:",
        ["Perf_FooterGpuTemp"] = "GPU Temp:",
        ["Perf_FooterCpuUtil"] = "CPU Utilization:",
        ["Perf_PowerTuningTitle"] = "CPU & DISPLAY POWER TUNING",
        ["Perf_CpuBoostMode"] = "CPU Boost Mode",
        ["Perf_BoostDefault"] = "System Default",
        ["Perf_BoostDisabled"] = "Disabled",
        ["Perf_BoostEnabled"] = "Enabled",
        ["Perf_BoostEfficient"] = "Efficient Enabled",
        ["Perf_BoostAggressive"] = "Aggressive",
        ["Perf_BoostEffAggressive"] = "Efficient Aggressive",
        ["Perf_BoostDefaultDesc"] = "Uses the Windows power plan's default boost behavior without overriding it.",
        ["Perf_BoostDisabledDesc"] = "Locks CPU to base clock with Turbo Boost off. Lowest temperatures, fan noise, and power draw.",
        ["Perf_BoostEnabledDesc"] = "Allows Turbo Boost when workload demands it while keeping standard power and thermal scaling.",
        ["Perf_BoostEfficientDesc"] = "Uses Turbo Boost only when it improves energy efficiency. Great balance of performance and cooler temps.",
        ["Perf_BoostAggressiveDesc"] = "Boosts to maximum Turbo frequencies as quickly and often as thermal limits allow. Best for peak gaming/burst speed, highest heat.",
        ["Perf_BoostEffAggressiveDesc"] = "Aggressively boosts to high frequencies while respecting hardware efficiency hints. Strong performance with slightly less heat than Aggressive.",
        ["Perf_MaxCpuBattery"] = "Max CPU State on Battery",
        ["Thermal_Quiet"] = "Quiet",
        ["Thermal_Quiet_Upper"] = "QUIET",
        ["Perf_CustomPowerLimits"] = "Custom CPU Power Limits (PL1 / PL2)",
        ["Perf_Pl1Label"] = "PL1 (Sustained)",
        ["Perf_Pl2Label"] = "PL2 (Short Boost)",
        ["Perf_TccOffsetLabel"] = "TCC Offset",
        ["Perf_TccMaxTempFormat"] = "-{0}°C ({1} max)",
        ["Perf_TccZeroFormat"] = "0°C ({0} max)",
        ["Perf_EffectiveLimitsFormat"] = "Active: {0}W PL1 / {1}W PL2",
        ["Perf_AutoRefreshRate"] = "Auto Refresh Rate (AC vs. Battery)",
        ["Perf_RefreshAcHeader"] = "AC",
        ["Perf_RefreshBatteryHeader"] = "Battery",
        ["Perf_CurrentHzFormat"] = "Display: {0} Hz",
        ["Perf_RefreshAutoMax"] = "Auto (Max)",
        ["Perf_RefreshAutoMin"] = "Auto (Min)",
        ["Perf_WinKeyLock"] = "Windows Key Lock (Game Mode)",
        ["Perf_MaxFanCooldown"] = "60s Max Fan Cooldown",
        ["Perf_StopCooldownFormat"] = "Stop Cooldown ({0}s)",
        ["Vitals_PowerBattery"] = "POWER & BATTERY",
        ["Vitals_PowerSource"] = "POWER SOURCE",
        ["Vitals_PowerRate"] = "POWER RATE",
        ["Vitals_AcAdapter"] = "AC Adapter",
        ["Vitals_OnBattery"] = "On Battery",
        ["Vitals_Charging"] = "Charging",
        ["Vitals_Discharging"] = "Discharging",
        ["Vitals_Idle"] = "Idle",
        ["Perf_LiveFans"] = "Live fans:",
        ["Perf_LiveFansUnknown"] = "Live fans: -- RPM",
        ["Perf_ServiceOffline"] = "Service offline",

        ["Gpu_Title"] = "Select a GPU mode",
        ["Gpu_Hybrid"] = "Hybrid",
        ["Gpu_HybridDesc"] = "Routes display through integrated GPU for battery savings while keeping NVIDIA GPU ready for heavy workloads.",
        ["Gpu_Discrete"] = "Discrete",
        ["Gpu_DiscreteDesc"] = "Connects display directly to the dedicated NVIDIA GPU for maximum gaming performance and G-SYNC support.",
        ["Gpu_Optimus"] = "Optimus",
        ["Gpu_OptimusDesc"] = "Automatically switches active display pipeline dynamically without rebooting.",
        ["Gpu_ResetDefault"] = "RESET TO DEFAULT",
        ["Gpu_RebootPrompt"] = "A system restart is required for the GPU mode change to take effect.",
        ["Gpu_RebootNow"] = "Restart Now",

        ["Graphics_Subtitle"] = "Switch between Hybrid iGPU+dGPU routing and Discrete MUX bypass",
        ["Graphics_RestartNow"] = "Restart Now",
        ["Graphics_RestartLater"] = "Restart Later",
        ["Graphics_HybridUpper"] = "HYBRID",
        ["Graphics_HybridDesc"] = "Automatically switches between integrated Intel Iris Xe graphics for desktop/battery efficiency and the NVIDIA RTX 4060 discrete GPU for 3D workloads and games.",
        ["Graphics_HybridBullet"] = "• Recommended for daily mixed use & battery life",
        ["Graphics_DiscreteUpper"] = "DISCRETE",
        ["Graphics_DiscreteDesc"] = "Routes the internal display directly to the NVIDIA discrete GPU via the MUX switch, eliminating Optimus copy overhead for maximum FPS, lowest latency, and full G-SYNC / NVIDIA Control Panel display features.",
        ["Graphics_DiscreteBullet"] = "• Highest gaming performance; higher idle power draw",
        ["Graphics_OptimusUpper"] = "OPTIMUS",
        ["Graphics_OptimusDesc"] = "Enables Advanced Optimus dynamic display switching without requiring a system reboot when supported by the display panel.",
        ["Graphics_AdaptersUpper"] = "DETECTED DISPLAY ADAPTERS",
        ["Graphics_LoadingCapabilities"] = "Loading hardware capabilities...",
        ["Graphics_RebootNote"] = "Note: Changing MUX state on Victus 16-r0xxx requires a Windows restart to rebind the display controller.",
        ["Graphics_NoAdapters"] = "No GPU names reported by hardware service.",
        ["Graphics_ServiceNoticeTitle"] = "Hardware Service Notice",
        ["Graphics_ServiceOfflineDesc"] = "Start VictusControlCenterService (elevated) to read and change BIOS MUX graphics mode.",
        ["Graphics_ResetFailed"] = "Reset Failed",
        ["Graphics_SwitchFailed"] = "Graphics Switch Failed",
        ["Graphics_AppliedTitle"] = "Graphics Mode Applied",
        ["Graphics_AppliedNoReboot"] = "Display mode updated dynamically.",
        ["Graphics_RestartDialogTitle"] = "Restart Required",
        ["Graphics_RestartDialogBody"] = "Graphics MUX mode has been scheduled in BIOS. Your PC must restart for the change to take effect. Restart now?",
        ["Graphics_RestartFailed"] = "Restart Failed",
        ["Graphics_RestartPendingTitle"] = "Restart Pending",
        ["Graphics_RestartPendingMsg"] = "A system restart is required to apply the selected MUX graphics mode.",
        ["Graphics_IrBypassLockedTitle"] = "Discrete Graphics Enforced",
        ["Graphics_IrBypassLockedMsg"] = "IR Sensor Bypass is active, so graphics mode is locked to Discrete to avoid Hybrid MUX bugs on the embedded controller.",
        ["Perf_IrBypassDiscreteRebootBody"] = "IR Sensor Bypass enforces Discrete Graphics to avoid Hybrid MUX issues on the embedded controller. Your PC must restart for the graphics switch to take effect. Restart now?",

        ["Lighting_Title"] = "Keyboard Lighting",
        ["Lighting_Subtitle"] = "Use Windows Dynamic Lighting natively with the lighting driver, or control your 4-zone keyboard directly.",
        ["Lighting_WdlStatusTitle"] = "Windows Dynamic Lighting",
        ["Lighting_WdlEnabled"] = "Dynamic Lighting Active",
        ["Lighting_WdlDisabled"] = "Dynamic Lighting Disabled",
        ["Lighting_DeviceCount"] = "Detected Lighting Devices",
        ["Lighting_VhfDriver"] = "Keyboard Lighting Driver",
        ["Lighting_KeyboardLayout"] = "Keyboard Layout",
        ["Lighting_Installed"] = "Installed",
        ["Lighting_NotInstalled"] = "Not Installed",
        ["Lighting_LampsUnit"] = "zones",
        ["Lighting_NoLampArrayDetail"] = "No Windows Dynamic Lighting device active yet. Click 'Install / Enable Lighting Driver' if your 4-zone keyboard is not listed.",
        ["Lighting_InstallDriverBtn"] = "Install / Enable Lighting Driver",
        ["Lighting_OpenWinSettingsBtn"] = "Open Windows Dynamic Lighting Settings",
        ["Lighting_WdlApplyTitle"] = "Dynamic Lighting Quick Color",
        ["Lighting_ApplyLampArrayBtn"] = "Apply to Windows Lighting",
        ["Lighting_FallbackTitle"] = "Direct 4-Zone Keyboard Control",
        ["Lighting_FallbackNote"] = "Used when Windows Dynamic Lighting is disabled. Controls keyboard zones directly through the background service.",
        ["Lighting_KeyboardEnable"] = "Keyboard Backlight",
        ["Lighting_Brightness"] = "Brightness",
        ["Lighting_Zone1"] = "Zone 1 (Left)",
        ["Lighting_Zone2"] = "Zone 2 (Center-Left)",
        ["Lighting_Zone3"] = "Zone 3 (Center-Right)",
        ["Lighting_Zone4"] = "Zone 4 (WASD / Right)",
        ["Lighting_TimeoutTitle"] = "Keyboard Backlight Auto-Timeout",
        ["Lighting_TimeoutDesc"] = "Automatically turns off keyboard lighting after inactivity and restores it on input.",
        ["Lighting_TimeoutNever"] = "Never",
        ["Lighting_Timeout15s"] = "15 seconds",
        ["Lighting_Timeout30s"] = "30 seconds",
        ["Lighting_Timeout60s"] = "60 seconds",
        ["Lighting_Timeout120s"] = "2 minutes",
        ["Lighting_Timeout300s"] = "5 minutes",
        ["Lighting_ApplyWmiBtn"] = "Apply 4-Zone Lighting",
        ["Lighting_RefreshBtn"] = "Refresh",
        ["Lighting_Presets"] = "Quick Presets",
        ["Lighting_PresetRed"] = "OMEN Red",
        ["Lighting_PresetCyan"] = "Cyber Cyan",
        ["Lighting_PresetSunset"] = "Sunset",
        ["Lighting_PresetWhite"] = "White",
        ["Lighting_DriverInstallSuccess"] = "Keyboard lighting driver installed and enabled.",
        ["Lighting_DriverInstallFail"] = "Failed to install keyboard lighting driver.",
        ["Lighting_DriverInstallCancelled"] = "Administrator approval (UAC) was cancelled.",
        ["Lighting_LampArraySuccess"] = "Colors applied via Windows Dynamic Lighting.",
        ["Lighting_LampArrayFail"] = "Windows Dynamic Lighting update failed.",
        ["Lighting_WmiSuccess"] = "4-zone keyboard lighting applied.",
        ["Lighting_WmiFail"] = "Failed to apply 4-zone keyboard lighting.",

        ["Charge_Title"] = "Charge Control",
        ["Charge_Subtitle"] = "Manage HP BIOS battery charge thresholds, temporary bypass, thermal guard, and live battery telemetry.",
        ["Charge_SmartBypassTitle"] = "SMART CHARGE & BYPASS",
        ["Charge_SmartBypassDesc"] = "Temporarily charge to 100% or for 1 hour before traveling without changing saved thresholds.",
        ["Charge_BypassFullBtn"] = "Until 100% Full",
        ["Charge_Bypass1HourBtn"] = "Charge 1 Hour",
        ["Charge_BypassOffBtn"] = "Disable Bypass",
        ["Charge_TempLabel"] = "TEMPERATURE",
        ["Charge_HealthLabel"] = "BATTERY HEALTH",
        ["Charge_CyclesLabel"] = "CYCLE COUNT",
        ["Charge_PowerFlowLabel"] = "POWER FLOW",
        ["Charge_VoltageLabel"] = "VOLTAGE",
        ["Charge_EnergyLabel"] = "REMAINING ENERGY",
        ["Charge_CapacityCompareLabel"] = "FULL / DESIGN CAPACITY",
        ["Charge_FirmwareModeLabel"] = "BIOS / LIMITER MODE",
        ["Charge_AboTitle"] = "HP Adaptive Battery Optimizer",
        ["Charge_AboDesc"] = "HP BIOS built-in battery lifespan optimization and cell protection algorithm status.",
        ["Charge_LimitsTitle"] = "Charge Thresholds (Dynamic Limiting)",
        ["Charge_LimitsDesc"] = "Configure the upper stop threshold where charging stops and lower start threshold where charging resumes.",
        ["Charge_Preset60"] = "60% Max Lifespan",
        ["Charge_Preset80"] = "80% Balanced",
        ["Charge_Preset90"] = "90% Travel",
        ["Charge_StopLabel"] = "Stop Threshold (Upper)",
        ["Charge_StartLabel"] = "Start Threshold (Lower)",
        ["Charge_ApplyLimitsBtn"] = "Apply Thresholds",
        ["Charge_AdvTitle"] = "Advanced HP BIOS / Firmware Settings",
        ["Charge_AdvDesc"] = "Configure firmware battery charge behavior while running, during sleep/shutdown, and when the service stops.",
        ["Charge_RunModeLabel"] = "Active Limiting Mode (Run Mode)",
        ["Charge_RunModeDesc"] = "Inhibit (SBIS): stops charge immediately | Hold (SBTC): preserves lock",
        ["Charge_OffModeLabel"] = "Shutdown & Sleep Mode (Off Mode)",
        ["Charge_OffModeDesc"] = "Firmware mode applied before shutdown, sleep, or Fast Startup hibernate.",
        ["Charge_OffMinLabel"] = "Shutdown Auto-Charge Floor (Off Min %)",
        ["Charge_OffMinDesc"] = "Allows Auto charging at shutdown if battery is at or below this level.",
        ["Charge_StopModeLabel"] = "Service Stop Mode",
        ["Charge_PollIntervalLabel"] = "Polling Interval (Seconds)",
        ["Charge_ThermalGuardLabel"] = "Thermal Guard (Pause Charge Above Threshold)",
        ["Charge_ManualFwLabel"] = "Direct Write:",
        ["Charge_SaveAdvBtn"] = "Save Advanced Settings",
        ["Charge_ServiceUpgradeNeeded"] = "Charge Control IPC is unavailable. Please reinstall/update VictusControlCenterService as Administrator.",
        ["Charge_BypassStatusLabel"] = "Bypass Status",
        ["Charge_BypassOff"] = "Disabled",
        ["Charge_BypassUntilFull"] = "Active (Until 100%)",
        ["Charge_BypassTimedFormat"] = "Active ({0} min remaining)",
        ["Charge_BypassManual"] = "Active (Manual)",
        ["Charge_CyclesZero"] = "0 (BMS N/A)",
        ["Charge_LimitsAppliedFormat"] = "Charge thresholds applied: Stop {0}% / Start {1}%",
        ["Charge_AdvSaved"] = "Advanced charge control settings saved and applied.",
        ["Charge_BypassUpdated"] = "Smart bypass state updated.",
        ["Charge_ManualModeAppliedFormat"] = "Firmware mode set to {0}.",
        ["Charge_CommandFailed"] = "Charge control command failed.",
        ["Charge_StateThermal"] = "Thermal Limit Active",
        ["Charge_StateBypass"] = "Bypass Active",
        ["Charge_StateCharging"] = "Charging",
        ["Charge_StateFull"] = "Fully Charged",
        ["Charge_StateLimiting"] = "Limit Active (Protected)",
        ["Charge_StateBattery"] = "On Battery",
        ["Charge_AcCharging"] = "Plugged In • Charging",
        ["Charge_AcFull"] = "Plugged In • Fully Charged",
        ["Charge_AcStopped"] = "Plugged In • Charge Stopped (Protection Active)",
        ["Charge_AcBattery"] = "Running on Battery Power",
        ["Charge_FlowCharging"] = "Charging",
        ["Charge_FlowDischarging"] = "Discharging",
        ["Charge_FlowHeld"] = "AC Held",
        ["Charge_FlowIdle"] = "Idle",
        ["Charge_LimiterCharging"] = "Charging",
        ["Charge_LimiterLimiting"] = "Limiting",
        ["Charge_LimiterThermal"] = "Thermal Guard",
        ["Charge_LimiterBattery"] = "On Battery",
        ["Charge_LimiterBypass"] = "Bypassing",
        ["Charge_AboEnabledActivated"] = "Enabled • Activated",
        ["Charge_AboEnabledStandby"] = "Enabled • Standby",
        ["Charge_AboDisabled"] = "Disabled",
        ["Charge_AboActivated"] = "Activated",
        ["Charge_SvcTitle"] = "Background Windows Service & Integration",
        ["Charge_SvcDesc"] = "Battery charge control runs inside the background hardware service. Manage service state and legacy conflicts here.",
        ["Charge_SvcCheckBtn"] = "Check Status",
        ["Charge_SvcMainLabel"] = "VICTUS SERVICE",
        ["Charge_SvcPipeLabel"] = "IPC PIPE",
        ["Charge_SvcLegacyLabel"] = "LEGACY CHARGE SERVICE",
        ["Charge_SvcStartBtn"] = "Start (UAC)",
        ["Charge_SvcStopBtn"] = "Stop (UAC)",
        ["Charge_SvcRestartBtn"] = "Restart (UAC)",
        ["Charge_SvcUpdateBtn"] = "Update / Reinstall Service (UAC)",
        ["Charge_SvcDisableLegacyBtn"] = "Disable hp-charge-limit-rs (UAC)",
        ["Charge_SvcLegacyConflict"] = "Running (Conflict!)",
        ["Charge_SvcNoConflict"] = "No Conflict",
        ["Charge_SvcNotInstalled"] = "Not Installed",
        ["Charge_SvcStateRunning"] = "Running",
        ["Charge_SvcStateStopped"] = "Stopped",
        ["Charge_SvcStateStarting"] = "Starting",
        ["Charge_SvcStateStopping"] = "Stopping",
        ["Charge_SvcActionOkFormat"] = "Service action completed: {0}",
        ["Charge_SvcActionFailFormat"] = "Service action failed ({0}): {1}",
        ["Charge_TermTitle"] = "Debug & WMI Diagnostics Terminal",
        ["Charge_TermDesc"] = "Inspect live BIOS GBCC (0x2B), GBTI (0x07), HP_BIOSSetting (ABO), service state, and test commands.",
        ["Charge_TermCopyBtn"] = "Copy Log",
        ["Charge_TermClearBtn"] = "Clear",
        ["Charge_TermCheckBtn"] = "Run Full Check",
        ["Charge_TermSvcBtn"] = "Service Check",
        ["Charge_TermRunBtn"] = "Run",
        ["Charge_TermPlaceholder"] = "check | status | gbcc | gbti | abo | service | set auto|inhibit|hold | clear | help",
        ["Charge_TermReady"] = "Debug terminal ready. Type 'help' or 'check' and press Enter.",
        ["Charge_TermCopied"] = "Terminal output copied to clipboard.",

        ["Settings_Title"] = "Settings",
        ["Settings_Appearance"] = "Appearance & Language",
        ["Settings_ThemeMode"] = "Theme",
        ["Settings_ThemeDark"] = "Dark",
        ["Settings_ThemeLight"] = "Light",
        ["Settings_ThemeSystem"] = "System",
        ["Settings_Language"] = "Language",
        ["Settings_LangEn"] = "English (en-US)",
        ["Settings_LangTr"] = "Türkçe (tr-TR)",
        ["Settings_LangHi"] = "हिन्दी (hi-IN)",
        ["Settings_LangFr"] = "Français (fr-FR)",
        ["Settings_LangDe"] = "Deutsch (de-DE)",
        ["Settings_LangEs"] = "Español (es-ES)",
        ["Settings_LangRu"] = "Русский (ru-RU)",
        ["Settings_TempUnit"] = "Temperature Unit (°F)",
        ["Settings_TraySection"] = "System Tray & Window Behavior",
        ["Settings_ShowTrayIcon"] = "Show system tray icon",
        ["Settings_ShowTrayIconDesc"] = "Keep a VICTUS Control Center icon in the Windows notification area for quick access.",
        ["Settings_MinimizeToTray"] = "Minimize to tray on exit",
        ["Settings_MinimizeToTrayDesc"] = "When closing the window, hide VICTUS Control Center to the system tray instead of exiting.",
        ["Settings_StartOnStartup"] = "Start on Windows startup (in tray)",
        ["Settings_StartOnStartupDesc"] = "Automatically launch VICTUS Control Center minimized in the system tray when you sign in to Windows.",
        ["Settings_AlertsSection"] = "Thermal & Battery Alerts",
        ["Settings_AlertsDesc"] = "Show Windows notifications when CPU, GPU, or battery temperatures exceed thresholds or battery charge drops low.",
        ["Settings_HighCpuAlert"] = "High CPU Temp Alert",
        ["Settings_HighGpuAlert"] = "High GPU Temp Alert",
        ["Settings_HighBatteryTempAlert"] = "High Battery Temp Alert",
        ["Settings_LowBatteryAlert"] = "Low Battery Alert",
        ["Settings_ThresholdC"] = "Threshold (°C)",
        ["Settings_ThresholdPercent"] = "Threshold (%)",
        ["Alert_HighCpuTitle"] = "High CPU Temperature",
        ["Alert_HighCpuBody"] = "CPU temperature reached {0}.",
        ["Alert_HighGpuTitle"] = "High GPU Temperature",
        ["Alert_HighGpuBody"] = "GPU temperature reached {0}.",
        ["Alert_HighBatteryTempTitle"] = "High Battery Temperature",
        ["Alert_HighBatteryTempBody"] = "Battery temperature reached {0}.",
        ["Alert_LowBatteryTitle"] = "Low Battery",
        ["Alert_LowBatteryBody"] = "Battery charge is at {0}%.",
        ["Settings_StartupDisabledByUser"] = "Startup is disabled in Windows Settings. Please enable VICTUS Control Center under Windows Settings > Apps > Startup.",
        ["Settings_StartupDisabledByPolicy"] = "Startup is blocked by system administrator policy.",
        ["Settings_ServiceSection"] = "Background Admin Service",
        ["Settings_ServiceDesc"] = "Hardware control, fan curves, graphics switching, and driver installation run securely in the background Windows service.",
        ["Settings_InstallHint"] = "Run as Administrator in PowerShell: .\\Scripts\\Install-All.ps1 -InstallLightingDriver",
        ["Settings_CheckServiceBtn"] = "Check Connection",
        ["Settings_PipeFormat"] = "Pipe: {0} | SystemId: {1} | Model: {2} | Fans: {3} | ThermalVer: {4} | WMI Error: {5}",
        ["Settings_PipeNotResponding"] = "Pipe: {0} (not responding)",
        ["Settings_HardlinkSection"] = "Optional OMEN Light Studio Hardlink",
        ["Settings_HardlinkDesc"] = "Create an NTFS hardlink to LightStudio-ui.exe if you prefer launching OMEN Light Studio directly.",
        ["Settings_TargetPath"] = "Target LightStudio-ui.exe Path",
        ["Settings_HardlinkPath"] = "Hardlink Output Path",
        ["Settings_CreateHardlinkBtn"] = "Create Hardlink",
        ["Settings_LaunchHardlinkBtn"] = "Launch Light Studio",
        ["Settings_HardlinkReady"] = "Hardlink exists and is ready.",
        ["Settings_HardlinkMissing"] = "Hardlink does not exist yet.",
        ["Settings_HardlinkCreated"] = "NTFS hardlink created successfully.",
        ["Settings_HardlinkFailed"] = "Hardlink creation failed.",
        ["Settings_HardlinkLaunchFailed"] = "Failed to launch Light Studio.",
        ["Settings_DebugTermTitle"] = "Debug Terminal",
        ["Settings_DebugTermDesc"] = "Run live LocalSystem service probes (BIOS WMI, thermal sensors, fan RPMs) or local PowerShell diagnostics.",
        ["Settings_DebugTermPlaceholder"] = "Type a command (temps, fan-status, state, wmi-log, test-max 1, ps <cmd>)...",
        ["Settings_DebugTermReady"] = "Ready. Service commands: help, state, caps, temps, sensors, fan-status, wmi-log, test-max, test-sw, wmi. Any other command runs via PowerShell.",
        ["Settings_DebugTermRunBtn"] = "Run",
        ["Settings_DebugTermClearBtn"] = "Clear",
        ["Settings_DebugTermCopyBtn"] = "Copy",
        ["Settings_DebugTermCopied"] = "Terminal output copied to clipboard.",
        ["Settings_BackupSection"] = "Backup & Restore Configuration",
        ["Settings_BackupDesc"] = "Export or import your app preferences, fan curves, CPU power tuning, keyboard lighting, and charge thresholds to a JSON file.",
        ["Settings_ExportConfigBtn"] = "Export Config",
        ["Settings_ImportConfigBtn"] = "Import Config",
        ["Settings_ExportSuccess"] = "Configuration exported to {0}.",
        ["Settings_ImportSuccess"] = "Configuration imported and applied.",
        ["Settings_ImportFailed"] = "Failed to import configuration.",

        ["Vitals_GpuClickHint"] = "Click box for iGPU & dGPU details ▾",
        ["Vitals_CoresHint"] = "Cores ▾",
        ["Vitals_GpuDetailsTitle"] = "GPU & iGPU TELEMETRY",
        ["Vitals_DgpuSectionLabel"] = "DISCRETE GPU (NVIDIA / dGPU)",
        ["Vitals_IgpuSectionLabel"] = "INTEGRATED GPU (iGPU)",
        ["Vitals_DiscreteGpuFallback"] = "Discrete GPU",
        ["Vitals_TempPrefixFormat"] = "Temp: {0}",
        ["Vitals_TempUnknown"] = "Temp: --",
        ["Vitals_LoadFormat"] = "Load: {0}%",
        ["Vitals_LoadIdle"] = "Load: Idle",
        ["Vitals_DgpuExtraFormat"] = "Power: {0} · VRAM: {1} · Core: {2} · Mem: {3}",
        ["Vitals_LiveChartsTitle"] = "LIVE TELEMETRY (60s)",
        ["Vitals_HideCharts"] = "Hide ▴",
        ["Vitals_ShowCharts"] = "Show ▾",
        ["Vitals_ChartCpuLabel"] = "CPU TEMP & LOAD",
        ["Vitals_ChartGpuLabel"] = "GPU TEMP & POWER",
        ["Vitals_ChartFanLabel"] = "FAN SPEED (RPM)",
        ["Vitals_CpuCoresTitle"] = "CPU CORE TEMPERATURES",
        ["Vitals_SourceFormat"] = "Source: {0}",
        ["Vitals_SourceUnknown"] = "Source: --",
        ["Vitals_CpuCoresEmpty"] = "Per-core DTS readings require the PawnIO driver (or HWiNFO64 Shared Memory).",
        ["Vitals_CorePrefix"] = "Core #",

        ["Charge_AboEnableBtn"] = "Enable",
        ["Charge_AboDisableBtn"] = "Disable",
        ["Charge_AboEnabledMsg"] = "HP Adaptive Battery Optimizer enabled in BIOS.",
        ["Charge_AboDisabledMsg"] = "HP Adaptive Battery Optimizer disabled in BIOS.",
        ["Charge_CalTitle"] = "BATTERY CALIBRATION",
        ["Charge_CalDesc"] = "Recalibrate the battery fuel gauge by charging to 100%, discharging on battery to a target %, and recharging to 100%. Normal charge limits are temporarily bypassed and automatically restored.",
        ["Charge_CalTargetLabel"] = "Target Discharge Threshold (%)",
        ["Charge_CalStartBtn"] = "Start Calibration",
        ["Charge_CalCancelBtn"] = "Cancel",
        ["Charge_CalPhase_Idle"] = "Idle",
        ["Charge_CalPhase_Charging"] = "Charging to 100%",
        ["Charge_CalPhase_Unplug"] = "Unplug AC",
        ["Charge_CalPhase_Discharging"] = "Discharging",
        ["Charge_CalPhase_PlugIn"] = "Plug In AC",
        ["Charge_CalPhase_Recharging"] = "Recharging to 100%",
        ["Charge_CalPhase_Completed"] = "Completed",
        ["Charge_CalPhase_Cancelled"] = "Cancelled",
        ["Charge_CalMsg_Idle"] = "Ready to calibrate. Keep AC plugged in to begin.",
        ["Charge_CalMsg_ChargingAc"] = "Charging to 100% ({0}%). Charge limit temporarily bypassed.",
        ["Charge_CalMsg_ChargingNoAc"] = "Plug in the AC adapter to charge to 100% ({0}%).",
        ["Charge_CalMsg_Unplug"] = "Battery reached {0}%. Unplug the AC adapter to discharge to {1}%.",
        ["Charge_CalMsg_Discharging"] = "Discharging to {0}% (currently {1}%).",
        ["Charge_CalMsg_DischargingAc"] = "AC adapter detected at {0}%. Unplug AC to continue discharging to {1}%.",
        ["Charge_CalMsg_PlugIn"] = "Target {0}% reached ({1}%). Plug in the AC adapter to recharge to 100%.",
        ["Charge_CalMsg_RechargingAc"] = "Recharging to 100% ({0}%). Charge limit temporarily bypassed.",
        ["Charge_CalMsg_RechargingNoAc"] = "AC unplugged at {0}%. Plug in the AC adapter to finish recharging to 100%.",
        ["Charge_CalMsg_Completed"] = "Calibration complete! Normal charge limits restored.",
        ["Charge_CalMsg_Cancelled"] = "Calibration cancelled. Normal charge limits restored.",
        ["Charge_CalResultFormat"] = "Full Charge Capacity: {0:N0} mWh -> {1:N0} mWh ({2}{3:N0} mWh)",
        ["Charge_CalHealthPartFormat"] = " | Health: {0:0.0}% -> {1:0.0}%",
        ["Charge_CalBaselineFormat"] = "Baseline Full Charge Capacity: {0:N0} mWh",
        ["Charge_CalBaselineHealthFormat"] = " ({0:0.0}% health)",
        ["Charge_CalStartedFormat"] = "Battery calibration started (target discharge: {0}%).",
        ["Charge_CalCancelledMsg"] = "Battery calibration cancelled. Normal charge limits restored.",

        ["Tray_PowerMode"] = "Power Mode",
        ["Tray_ThermalMode"] = "Thermal Mode",
        ["Tray_ChargeBypass"] = "Charge Bypass",
        ["Tray_FanPurgeStart"] = "Start 60s Max-Fan Purge",
        ["Tray_FanPurgeStopFormat"] = "Stop Max-Fan Purge ({0}s)",
        ["Charge_Bypass2HoursBtn"] = "Charge 2 Hours",

        ["Vitals_CpuPkgPowerFormat"] = "Pkg: {0:0.0} W",
        ["Vitals_CpuClockFormat"] = "Clock: {0:0.00} GHz",
        ["Vitals_CpuTjMaxFormat"] = "TjMax Δ: {0:0}°C",
        ["Vitals_ThrottleOk"] = "Nominal",
        ["Vitals_ThrottleThermal"] = "THERMAL THROTTLE",
        ["Vitals_ThrottlePower"] = "POWER LIMIT",
        ["Vitals_ThrottleCurrent"] = "CURRENT LIMIT",
        ["Vitals_SessionStatsTitle"] = "SESSION MIN / AVG / MAX",
        ["Vitals_SessionStatsFormat"] = "CPU: {0} | GPU: {1} | Pkg: {2} | Fan: {3}",
        ["Vitals_ResetStatsBtn"] = "Reset Stats",
        ["Vitals_RecordCsvBtn"] = "Record CSV",
        ["Vitals_StopCsvBtn"] = "Stop CSV",
        ["Vitals_CsvRecordingFormat"] = "Recording: {0}",
        ["Vitals_CsvSavedFormat"] = "Saved telemetry log: {0}",
        ["Vitals_SmartHealthFormat"] = "{0} · {1} · Health: {2} · TBW: {3}",
        ["Vitals_BattEtaToLimitFormat"] = "ETA to limit: {0}",
        ["Vitals_BattEtaRemainingFormat"] = "Remaining: {0}",
        ["Vitals_TopProcsTitle"] = "TOP PROCESSES & dGPU ACTIVITY",
        ["Vitals_TopProcsEmpty"] = "Expand to sample live CPU, RAM, and NVIDIA dGPU process activity.",
        ["Vitals_DgpuBadgeFormat"] = "dGPU · {0:0} MB",

        ["Perf_QuickProfilesTitle"] = "QUICK PROFILES & CUSTOM PRESETS",
        ["Perf_SavePresetBtn"] = "Save Current",
        ["Perf_SavePresetDialogTitle"] = "Save Custom Profile Preset",
        ["Perf_SavePresetNamePlaceholder"] = "Enter preset name (e.g., Competitive FPS)",
        ["Perf_PresetAppliedFormat"] = "Applied preset: {0}",
        ["Perf_PresetSavedFormat"] = "Saved custom preset: {0}",
        ["Perf_PresetDeletedFormat"] = "Deleted custom preset: {0}",
        ["Perf_AdvancedThermalExpander"] = "Advanced Fan Hysteresis & Zero-RPM Control",
        ["Perf_ZeroRpmLabel"] = "Zero-RPM Fan Stop Temp",
        ["Perf_ZeroRpmOff"] = "Off (Always Spinning)",
        ["Perf_HysteresisLabel"] = "Thermal Hysteresis (°C)",
        ["Perf_RampUpLabel"] = "EWMA Ramp-Up Gain",
        ["Perf_RampDownLabel"] = "EWMA Ramp-Down Gain",
        ["Perf_RampUpInfoTooltip"] = "About EWMA Ramp-Up Gain",
        ["Perf_RampUpInfoDesc"] = "Controls how fast the smoothed control temperature rises when CPU/GPU temperature spikes (0.15 = smooth out brief bursts, 0.80 = instant fan ramp-up).",
        ["Perf_RampDownInfoTooltip"] = "About EWMA Ramp-Down Gain",
        ["Perf_RampDownInfoDesc"] = "Controls how quickly the smoothed temperature falls after a load ends (0.10 = fans cool down gradually without hunting, 0.60 = fans spin down rapidly).",
        ["Perf_ApplyAdvancedThermalBtn"] = "Apply Curve Tuning",
        ["Perf_LiveCpuTelemetryFormat"] = "Pkg: {0} W · Peak Clock: {1} GHz · Effective PL1: {2} · Status: {3}",
        ["Perf_GpuTuningTitle"] = "NVIDIA dGPU CLOCK & POWER TUNING (NVML)",
        ["Perf_GpuWakeBtn"] = "Wake & Refresh dGPU",
        ["Perf_GpuSleepingMsg"] = "NVIDIA dGPU is sleeping in D3cold to save power. Click 'Wake & Refresh dGPU' to query offsets.",
        ["Perf_GpuCoreOffsetLabel"] = "Core Clock Offset (MHz)",
        ["Perf_GpuMemOffsetLabel"] = "Memory Clock Offset (MHz)",
        ["Perf_GpuPowerLimitLabel"] = "GPU Power Limit (W)",
        ["Perf_GpuApplyBtn"] = "Apply GPU Tuning",
        ["Perf_GpuResetBtn"] = "Reset GPU Offsets",
        ["Perf_GpuAppliedMsg"] = "GPU clock/power tuning updated.",
        ["Perf_GpuPStateFormat"] = "{0} · {1} · Throttle: {2}",
        ["Perf_BiosSwitchesTitle"] = "HP BIOS HARDWARE SWITCHES",
        ["Perf_BiosSwitchesEmpty"] = "No writable InstrumentedBIOS toggles exposed on this firmware.",
        ["Perf_BiosReadOnlyTag"] = "Read-Only in BIOS",
        ["Perf_BiosToggleUpdated"] = "BIOS hardware switch updated.",

        ["Charge_EtaToLimitFormat"] = "ETA to limit: ~{0}",
        ["Charge_EtaRemainingFormat"] = "Battery remaining: ~{0}",
        ["Charge_HistoryTitle"] = "BATTERY HEALTH & WEAR TREND",
        ["Charge_HistoryDesc"] = "Daily logged full-charge capacity vs. design capacity over time.",
        ["Charge_HistoryEmpty"] = "At least 2 daily snapshots are needed to plot the long-term battery health trend.",
        ["Charge_HistorySummaryFormat"] = "{0} days logged · Latest: {1:0.0}% ({2} cycles)",

        ["Lighting_EffectModeLabel"] = "Dynamic Effect Mode",
        ["Lighting_EffectSpeedLabel"] = "Animation Speed",
        ["Lighting_Effect_Static"] = "Static Color",
        ["Lighting_Effect_Breathing"] = "Breathing",
        ["Lighting_Effect_ColorCycle"] = "Color Cycle",
        ["Lighting_Effect_Temperature"] = "CPU/GPU Temperature Reactive",
        ["Lighting_Effect_Battery"] = "Battery Level Indicator",
        ["Lighting_SeparateAcBatt"] = "Separate AC & Battery Brightness",
        ["Lighting_AcBrightness"] = "AC Power Brightness",
        ["Lighting_BattBrightness"] = "Battery Brightness",
        ["Lighting_AutoOffLowBatt"] = "Auto-Off Backlight on Low Battery",
        ["Lighting_LowBattThreshold"] = "Low Battery Off Threshold",

        ["Common_Failed"] = "Failed",
        ["Common_EtaHoursMinsFormat"] = "{0}h {1:D2}m",
        ["Common_EtaMinsFormat"] = "{0}m",
        ["Common_SecondsShortFormat"] = "{0}s",

        ["Vitals_CpuPowerClockFallback"] = "Pkg: -- W · Clock: -- GHz",
        ["Vitals_ThrottleTcc"] = "TCC CEILING",

        ["Perf_PresetName_SilentStudy"] = "Silent Study",
        ["Perf_PresetName_BalancedDaily"] = "Balanced Daily",
        ["Perf_PresetName_MaxGaming"] = "Max Gaming",
        ["Perf_PresetName_CoolQuietGaming"] = "Cool & Quiet Gaming",
        ["Perf_GpuD3ColdBadge"] = "D3cold",
        ["Perf_GpuThrottle_None"] = "None",
        ["Perf_GpuThrottle_Idle"] = "GPU Idle",
        ["Perf_GpuThrottle_PowerLimit"] = "Power Limit",
        ["Perf_GpuThrottle_Thermal"] = "Thermal",
        ["Perf_GpuThrottle_HwSlowdown"] = "HW Slowdown",
        ["Perf_GpuThrottle_PowerBrake"] = "Power Brake",
        ["Perf_GpuThrottle_AppClock"] = "App Clock",
        ["Perf_GpuThrottle_Suspended"] = "Idle / Suspended",
        ["Perf_BiosKey_ActionKeys"] = "Action Keys Mode (Fn Lock)",
        ["Perf_BiosKey_FanAlwaysOn"] = "Fan Always On (AC)",
        ["Perf_BiosKey_UsbCharging"] = "USB Charging When Off",
        ["Perf_BiosVal_Enabled"] = "Enabled",
        ["Perf_BiosVal_Disabled"] = "Disabled",

        ["Charge_FwMode_InhibitRun"] = "Inhibit (0x0500 - SBIS)",
        ["Charge_FwMode_HoldRun"] = "Hold (0x0300 - SBTC)",
        ["Charge_FwMode_Hold"] = "Hold (SBTC)",
        ["Charge_FwMode_Auto"] = "Auto (Normal Charge)",
        ["Charge_FwMode_Inhibit"] = "Inhibit (SBIS)",
        ["Charge_FwMode_Keep"] = "Keep (Leave Unchanged)",
        ["Charge_FwBtn_Auto"] = "Auto (0x0000)",
        ["Charge_FwBtn_Inhibit"] = "Inhibit (0x0500)",
        ["Charge_FwBtn_Hold"] = "Hold (0x0300)",
        ["Charge_FwReported_Auto"] = "Auto",
        ["Charge_FwReported_Inhibit"] = "Inhibit",
        ["Charge_FwReported_Hold"] = "Hold",

        ["Lighting_KbType_Normal"] = "Single-Color Backlit",
        ["Lighting_KbType_FourZoneWithNumpad"] = "4-Zone RGB (with Numpad)",
        ["Lighting_KbType_FourZoneWithoutNumpad"] = "4-Zone RGB (Tenkeyless)",
        ["Lighting_KbType_Rgb"] = "Per-Key RGB",
        ["Lighting_KbType_OneZoneWithNumpad"] = "1-Zone RGB (with Numpad)",
        ["Lighting_KbType_OneZoneWithoutNumpad"] = "1-Zone RGB (Tenkeyless)",

        ["Error_ServiceUnreachable"] = "Background control service is not running or unreachable.",

        ["Vitals_DeviceSpecsTitle"] = "DEVICE & HARDWARE SPECS",
        ["Vitals_CopySpecsBtn"] = "Copy",
        ["Vitals_CopiedSpecsBtn"] = "Copied",
        ["Vitals_SpecProcessor"] = "Processor",
        ["Vitals_SpecRam"] = "Installed RAM",
        ["Vitals_SpecGraphics"] = "Graphics card",
        ["Vitals_SpecStorage"] = "Storage",
        ["Vitals_SpecDeviceName"] = "Device name",
        ["Vitals_SpecLaptopModel"] = "Laptop model",
        ["Vitals_SpecBiosVersion"] = "BIOS version",
        ["Vitals_SpecOsAppVersion"] = "OS / App version",
        ["Perf_RyzenTuningToggle"] = "AMD Ryzen SMU Power & Curve Tuning",
        ["Perf_RyzenStapmLabel"] = "STAPM (Sustained)",
        ["Perf_RyzenSlowPptLabel"] = "Slow PPT (Sustained)",
        ["Perf_RyzenFastPptLabel"] = "Fast PPT (Boost)",
        ["Perf_RyzenTctlLabel"] = "Tctl Thermal Limit",
        ["Perf_RyzenCoLabel"] = "Curve Optimizer (All-Core)",
        ["Perf_RyzenSmuReadyFormat"] = "SMU Ready ({0})",
        ["Perf_RyzenSmuUnavailable"] = "SMU Unavailable",
        ["Perf_RyzenCoLocked"] = "Curve Optimizer unsupported on this SMU",
        ["Perf_RyzenLiveStatusFormat"] = "SMU: {0}",
        ["Settings_QuietHoursSection"] = "Quiet Hours & Night Schedule",
        ["Settings_QuietHoursDesc"] = "Automatically switch to the Silent Study profile (Eco power, Quiet fans, 25W/35W limits, boost off, 60Hz) and dim or turn off keyboard lighting during scheduled night hours without overwriting your saved profile.",
        ["Settings_QuietHoursEnable"] = "Enable Quiet Hours schedule",
        ["Settings_QuietHoursStart"] = "Start time",
        ["Settings_QuietHoursEnd"] = "End time",
        ["Settings_QuietHoursForceFan"] = "Enforce Silent Study profile during Quiet Hours",
        ["Settings_QuietHoursDimLighting"] = "Dim or disable keyboard lighting during Quiet Hours",
        ["Settings_QuietHoursBrightness"] = "Quiet Hours keyboard brightness",
        ["Settings_QuietHoursBrightnessOff"] = "Off (0%)",
        ["Settings_QuietHoursOff"] = "Off",
        ["Settings_QuietHoursActive"] = "Active Now",
        ["Settings_QuietHoursScheduled"] = "Scheduled",
        ["Settings_AutoCalSection"] = "Scheduled Battery Calibration",
        ["Settings_AutoCalDesc"] = "Automatically recalibrate the battery fuel gauge on a weekly or monthly schedule so the Battery Health & Wear Trend stays accurate even with Battery Protection enabled.",
        ["Settings_AutoCalEnable"] = "Enable Scheduled Battery Calibration",
        ["Settings_AutoCalMode"] = "Calibration Mode",
        ["Settings_AutoCalModeTopUp"] = "Auto Top-Up to 100% (Unattended)",
        ["Settings_AutoCalModeGuided"] = "Full Guided (100% -> Target % -> 100%)",
        ["Settings_AutoCalFrequency"] = "Frequency",
        ["Settings_AutoCalFreqWeekly"] = "Weekly",
        ["Settings_AutoCalFreqBiWeekly"] = "Every 2 Weeks",
        ["Settings_AutoCalFreqMonthly"] = "Monthly",
        ["Settings_AutoCalDay"] = "Preferred Day",
        ["Settings_AutoCalTime"] = "Preferred Time",
        ["Settings_AutoCalTarget"] = "Target Discharge Threshold (%)",
        ["Settings_AutoCalRunNowBtn"] = "Run Calibration Now",
        ["Settings_AutoCalSkipNextBtn"] = "Skip Next Scheduled",
        ["Settings_AutoCalBadgeOff"] = "Off",
        ["Settings_AutoCalBadgeScheduled"] = "Scheduled",
        ["Settings_AutoCalBadgeRunning"] = "Running",
        ["Settings_AutoCalBadgeDeferred"] = "Deferred",
        ["Settings_AutoCalSummaryFormat"] = "Last calibrated: {0} · Next scheduled: {1}",
        ["Settings_AutoCalNever"] = "Never",
        ["Settings_AutoCalNone"] = "None",
        ["Settings_AutoCalDeferOnBattery"] = "Waiting for AC adapter",
        ["Settings_AutoCalDeferThermal"] = "Deferred due to battery thermal guard",
        ["Settings_AutoCalDeferQuietHours"] = "Deferred until Quiet Hours ends",
        ["Settings_AutoCalDeferBypass"] = "Deferred while smart charge bypass is active",
        ["Settings_AutoCalSkippedMsg"] = "Next scheduled battery calibration skipped.",
        ["Settings_AutoCalStartedMsg"] = "Battery calibration started.",
        ["Day_Sunday"] = "Sunday",
        ["Day_Monday"] = "Monday",
        ["Day_Tuesday"] = "Tuesday",
        ["Day_Wednesday"] = "Wednesday",
        ["Day_Thursday"] = "Thursday",
        ["Day_Friday"] = "Friday",
        ["Day_Saturday"] = "Saturday",
        ["Charge_CalPhase_Stabilizing"] = "Stabilizing (100%)",
        ["Charge_CalMsg_Stabilizing"] = "Battery reached {0}%. Holding at 100% briefly so the fuel gauge refreshes capacity.",
        ["Alert_CalStartedTitle"] = "Scheduled Battery Calibration Started",
        ["Alert_CalStartedBody"] = "Charge limits are temporarily bypassed to recalibrate the battery fuel gauge.",
        ["Alert_CalUnplugTitle"] = "Battery Calibration: Unplug AC",
        ["Alert_CalUnplugBody"] = "Battery reached 100%. Unplug your AC adapter to discharge down to {0}%.",
        ["Alert_CalPlugInTitle"] = "Battery Calibration: Plug In AC",
        ["Alert_CalPlugInBody"] = "Target reached ({0}%). Plug your AC adapter back in to recharge to 100%.",
        ["Alert_CalCompletedTitle"] = "Battery Calibration Complete",
        ["Alert_CalCompletedBody"] = "Health updated ({0}) and normal battery charge protection restored.",
        ["Tooltip_SettingsUpdateAvailable"] = "Settings · Update available (v{0})",
        ["Settings_UpdatesSection"] = "App Updates",
        ["Settings_UpdatesDesc"] = "Check GitHub Releases for new versions, verify SHA-256 checksums, and install both the service and app with one-click UAC elevation.",
        ["Settings_AutoCheckUpdates"] = "Automatically check for updates on startup",
        ["Settings_CheckUpdatesBtn"] = "Check for Updates",
        ["Settings_InstallUpdateBtn"] = "Download & Install Update (UAC)",
        ["Settings_OpenReleaseBtn"] = "View on GitHub",
        ["Settings_UpdateBadgeCurrentFormat"] = "v{0}",
        ["Settings_UpdateBadgeAvailableFormat"] = "Update: v{0}",
        ["Settings_UpdateBadgeUpToDate"] = "Up to date",
        ["Settings_UpdateChecking"] = "Checking GitHub Releases for updates...",
        ["Settings_UpdateUpToDateFormat"] = "You are running the latest version (v{0}).",
        ["Settings_UpdateAvailableFormat"] = "Version v{0} is available (installed: v{1}).",
        ["Settings_UpdateNoReleases"] = "No published GitHub Releases found yet (installed: v{0}).",
        ["Settings_UpdateCheckFailedFormat"] = "Could not check for updates: {0}",
        ["Settings_UpdateDownloadingFormat"] = "Downloading update ({0:0}%)... {1}",
        ["Settings_UpdateVerifying"] = "Verifying SHA-256 checksum and extracting update...",
        ["Settings_UpdateUacLaunched"] = "Elevated installer launched. Follow the installer window to complete the update.",
        ["Settings_UpdateUacCancelled"] = "Administrator approval (UAC) was cancelled.",
        ["Settings_UpdateInstallFailedFormat"] = "Update failed: {0}",
    };

    private static readonly Dictionary<string, string> TurkishStrings = new(StringComparer.Ordinal)
    {
        ["App_Title"] = "VICTUS Control Center",
        ["App_BrandPrimary"] = "VICTUS",
        ["App_BrandSubtitle"] = "Control Center",
        ["Nav_SystemVitals"] = "Sistem Değerleri",
        ["Nav_PerformanceControl"] = "Performans Kontrolü",
        ["Nav_GraphicsSwitcher"] = "Grafik Değiştirici",
        ["Nav_Lighting"] = "Aydınlatma",
        ["Nav_ChargeControl"] = "Şarj Kontrol",
        ["Nav_Settings"] = "Ayarlar",

        ["Service_Connected"] = "Servis Bağlı",
        ["Service_Disconnected"] = "Servis Çevrimdışı",
        ["Service_Offline"] = "Servis Çevrimdışı",
        ["Theme_Dark"] = "Koyu",
        ["Theme_Light"] = "Açık",
        ["Tooltip_ThemeToggle"] = "Koyu / Açık temayı değiştir",
        ["Tooltip_LanguageToggle"] = "Dili değiştir (EN / TR)",
        ["Tooltip_Settings"] = "Ayarlar",

        ["Tray_Open"] = "VICTUS Control Center'ı Aç",
        ["Tray_Exit"] = "Çıkış",

        ["Common_ActiveUpper"] = "AKTİF",
        ["Common_ResetDefault"] = "Varsayılana sıfırla",
        ["Common_ResetDefaultUpper"] = "VARSAYILANA SIFIRLA",
        ["Common_Low"] = "DÜŞÜK",
        ["Common_High"] = "YÜKSEK",
        ["Common_None"] = "Yok",
        ["Common_Unknown"] = "Bilinmiyor",
        ["Common_UnknownError"] = "Bilinmeyen IPC hatası.",
        ["Common_ServiceOfflineTitle"] = "Donanım servisi çevrimdışı",

        ["Mode_Eco"] = "Eco",
        ["Mode_Balanced"] = "Dengeli",
        ["Mode_Performance"] = "Performans",
        ["Mode_Cool"] = "Serin",
        ["Mode_Quiet"] = "Sessiz",
        ["Mode_Extreme"] = "Ekstrem",
        ["Mode_Eco_Upper"] = "ECO",
        ["Mode_Balanced_Upper"] = "DENGELİ",
        ["Mode_Performance_Upper"] = "PERFORMANS",

        ["Thermal_Auto"] = "Otomatik",
        ["Thermal_Max"] = "Maks",
        ["Thermal_Manual"] = "Manuel",
        ["Thermal_Max_Upper"] = "MAKS",
        ["Thermal_Auto_Upper"] = "OTO",
        ["Thermal_Manual_Upper"] = "MANUEL",

        ["Vitals_ModeLabel"] = "Mod",
        ["Vitals_DeviceSubtitle"] = "VICTUS by HP Oyun Dizüstü Bilgisayarı",
        ["Vitals_Eco"] = "ECO",
        ["Vitals_Balanced"] = "Dengeli",
        ["Vitals_Performance"] = "Performans",
        ["Vitals_Temperature"] = "Sıcaklık",
        ["Vitals_Gpu"] = "GPU",
        ["Vitals_Temp"] = "SICAKLIK",
        ["Vitals_Utilization"] = "KULLANIM",
        ["Vitals_Cpu"] = "CPU",
        ["Vitals_Ram"] = "BELLEK (RAM)",
        ["Vitals_SystemMemory"] = "Sistem Belleği",
        ["Vitals_Storage"] = "DEPOLAMA",
        ["Vitals_DriveFreeFormat"] = "{0} boş",
        ["Vitals_DriveTotalFormat"] = "Toplam: {0}",
        ["Vitals_YourSettings"] = "AYARLARINIZ",
        ["Vitals_Fans"] = "Fanlar",
        ["Vitals_ClickConfigurePerf"] = "Performans Kontrolünü yapılandırmak için tıklayın →",
        ["Vitals_ServiceChecking"] = "Donanım servisi: kontrol ediliyor...",
        ["Vitals_ServiceConnected"] = "Donanım servisi: bağlı",
        ["Vitals_ServiceWarning"] = "Donanım uyarısı:",
        ["Vitals_ServiceOffline"] = "Donanım servisi çevrimdışı (fan ve güç kontrolü için VICTUS Kontrol Servisini başlatın).",
        ["Vitals_PerfControlTitle"] = "Performans Kontrolü",
        ["Vitals_Network"] = "AĞ",
        ["Vitals_Download"] = "İNDİRME",
        ["Vitals_Upload"] = "YÜKLEME",
        ["Vitals_UploadSpeed"] = "Yükleme Hızı",
        ["Vitals_DownloadSpeed"] = "İndirme Hızı",
        ["Vitals_TopProcesses"] = "EN ÇOK KAYNAK KULLANAN İŞLEMLER",
        ["Vitals_OpenTaskManager"] = "Görev Yöneticisini Aç",
        ["Vitals_ColName"] = "Ad",
        ["Vitals_ColProcess"] = "İŞLEM",
        ["Vitals_ColCpu"] = "CPU",
        ["Vitals_ColGpu"] = "GPU",
        ["Vitals_ColRam"] = "RAM",
        ["Vitals_ColAction"] = "EYLEM",
        ["Vitals_EndProcess"] = "Sonlandır",
        ["Vitals_Kill"] = "Sonlandır",
        ["Vitals_KillFailed"] = "İşlem sonlandırılamadı.",
        ["Vitals_Active"] = "Aktif",
        ["Vitals_Inactive"] = "Pasif",
        ["Vitals_GpuActive"] = "AKTİF",
        ["Vitals_GpuIdle"] = "UYKUDA",
        ["Vitals_FreeOf"] = "boş / toplam",

        ["Perf_Subtitle"] = "Güç modları, dinamik güç ve özel termal fan eğrileri",
        ["Perf_PowerMode"] = "Güç Modu",
        ["Perf_PowerModeUpper"] = "GÜÇ MODU",
        ["Perf_AutoPowerSettings"] = "Otomatik Güç Modu Ayarları",
        ["Perf_AutoEcoBattery"] = "Pilde otomatik ECO",
        ["Perf_AutoPerfGame"] = "Oyun açılışında otomatik Performans",
        ["Perf_Win11Sync"] = "Windows 11 Güç Modu Eşitle",
        ["Perf_DynamicPower"] = "VICTUS Dinamik Güç",
        ["Perf_DynamicPowerInfoTooltip"] = "VICTUS Dinamik Güç Hakkında",
        ["Perf_DynamicPowerInfoTitle"] = "VICTUS Dinamik Güç",
        ["Perf_DynamicPowerInfoDesc"] = "Fan kontrolü Otomatik (AUTO) moddayken CPU ve kasa (IR) yüzey sıcaklıklarını izler. Aşırı ısınma durumunda (kasa >= 57°C veya CPU >= 93°C), yüzey ısısını ve termal kısılmayı azaltmak için geçici olarak Serin (Cool) termal politikasını uygular; sıcaklıklar düştüğünde (kasa <= 47°C ve CPU <= 85°C) seçtiğiniz güç modunu otomatik olarak geri yükler.",
        ["Perf_IrBypass"] = "IR Sensör Bypass (Hall-Effect Kablosu Sökülü)",
        ["Perf_IrBypassInfoTooltip"] = "IR Sensör Bypass Hakkında",
        ["Perf_IrBypassInfoTitle"] = "IR Sensör Bypass (Hall-Effect Çözümü)",
        ["Perf_IrBypassInfoDesc"] = "Ekran veya klavye kesintilerini önlemek için Hall-effect sensör kartı kablosu sökülen HP Victus/OMEN modellerinde kasa IR yüzey sensörü de devre dışı kalır ve hatalı sıcaklık bildirir. Bu bypass açıldığında IR sensörü CPU yedek telemetrisinde, VICTUS Dinamik Güç eşiklerinde ve özel fan eğrisinde yoksayılır; fan eğrisi referans sıcaklığı CPU/GPU ile sınırlandırılır.",
        ["Perf_RefIrBypassedTooltip"] = "IR Sensör Bypass etkinken devre dışıdır.",
        ["Perf_EcoDesc"] = "Pil ömrüne, sessiz çalışmaya ve düşük güç tüketimine öncelik verir.",
        ["Perf_BalancedDesc"] = "Sıcaklık dengesini (55W'a kadar / 90°C) sessiz çalışmayla dengeler.",
        ["Perf_PerfDesc"] = "Oyunlar için maksimum CPU/GPU performansını (90W'a kadar / 95°C) açar.",
        ["Perf_PerformanceDesc"] = "Oyunlar için maksimum CPU/GPU performansını (90W'a kadar / 95°C) açar.",
        ["Perf_ThermalControl"] = "Termal Kontrol",
        ["Perf_ThermalControlUpper"] = "TERMAL KONTROL",
        ["Perf_FanMax"] = "MAKS",
        ["Perf_FanAuto"] = "OTO",
        ["Perf_FanManual"] = "MANUEL",
        ["Perf_SystemFan"] = "Sistem fanı (RPM)",
        ["Perf_SystemFanRpm"] = "Sistem fanı (RPM)",
        ["Perf_IndependentFans"] = "Fan 1 / Fan 2 ayrı kontrol",
        ["Perf_Fan1CpuRpm"] = "Fan 1 — CPU (RPM)",
        ["Perf_Fan2GpuRpm"] = "Fan 2 — GPU (RPM)",
        ["Perf_DynamicFanCurve"] = "Dinamik fan eğrisi",
        ["Perf_ReferenceTemp"] = "Referans Sıcaklık",
        ["Perf_CurveHint"] = "Sıcaklıklara göre fan hızını özelleştirmek için eğrideki noktaları tıklayın veya sürükleyin.",
        ["Perf_ResetDefault"] = "Varsayılana sıfırla",
        ["Perf_FanCurveTitle"] = "Fan Hız Eğrisi",
        ["Perf_SystemTemps"] = "Sistem Sıcaklığı",
        ["Perf_CpuTemp"] = "CPU Sıcaklığı",
        ["Perf_GpuTemp"] = "GPU Sıcaklığı",
        ["Perf_CpuUtil"] = "CPU Kullanımı",
        ["Perf_FooterCpuTemp"] = "CPU Sıcaklığı:",
        ["Perf_FooterGpuTemp"] = "GPU Sıcaklığı:",
        ["Perf_FooterCpuUtil"] = "CPU Kullanımı:",
        ["Perf_PowerTuningTitle"] = "CPU VE EKRAN GÜÇ AYARLARI",
        ["Perf_CpuBoostMode"] = "CPU Boost Modu",
        ["Perf_BoostDefault"] = "Sistem Varsayılanı",
        ["Perf_BoostDisabled"] = "Kapalı",
        ["Perf_BoostEnabled"] = "Etkin",
        ["Perf_BoostEfficient"] = "Verimli Etkin",
        ["Perf_BoostAggressive"] = "Agresif",
        ["Perf_BoostEffAggressive"] = "Verimli Agresif",
        ["Perf_BoostDefaultDesc"] = "Windows güç planının varsayılan boost davranışını değiştirmeden kullanır.",
        ["Perf_BoostDisabledDesc"] = "Turbo Boost'u kapatarak CPU'yu temel saat hızında tutar. En düşük sıcaklık, fan sesi ve güç tüketimi.",
        ["Perf_BoostEnabledDesc"] = "İş yükü gerektirdiğinde standart güç ve termal ölçeklemeyi koruyarak Turbo Boost'a izin verir.",
        ["Perf_BoostEfficientDesc"] = "Turbo Boost'u yalnızca enerji verimliliğini artırdığında kullanır. Performans ve serin çalışma arasında iyi denge.",
        ["Perf_BoostAggressiveDesc"] = "Termal sınırlar izin verdiği sürece en yüksek Turbo frekanslarına hızla çıkar. En yüksek oyun/anlık performans, en fazla ısı.",
        ["Perf_BoostEffAggressiveDesc"] = "Donanım verimlilik ipuçlarını dikkate alarak yüksek frekanslara agresif biçimde çıkar. Agresif moda yakın performans, biraz daha düşük ısı.",
        ["Perf_MaxCpuBattery"] = "Pilde Maksimum CPU Durumu",
        ["Thermal_Quiet"] = "Sessiz",
        ["Thermal_Quiet_Upper"] = "SESSİZ",
        ["Perf_CustomPowerLimits"] = "Özel CPU Güç Limitleri (PL1 / PL2)",
        ["Perf_Pl1Label"] = "PL1 (Sürekli Güç)",
        ["Perf_Pl2Label"] = "PL2 (Kısa Süreli Boost)",
        ["Perf_TccOffsetLabel"] = "TCC Ofseti (Maks. Sıcaklık)",
        ["Perf_TccMaxTempFormat"] = "-{0}°C (Maks. {1})",
        ["Perf_TccZeroFormat"] = "0°C (Maks. {0})",
        ["Perf_EffectiveLimitsFormat"] = "Aktif: {0}W PL1 / {1}W PL2",
        ["Perf_AutoRefreshRate"] = "Otomatik Yenileme Hızı (Priz / Pil)",
        ["Perf_RefreshAcHeader"] = "Priz",
        ["Perf_RefreshBatteryHeader"] = "Pil",
        ["Perf_CurrentHzFormat"] = "Ekran: {0} Hz",
        ["Perf_RefreshAutoMax"] = "Otomatik (Maks)",
        ["Perf_RefreshAutoMin"] = "Otomatik (Min)",
        ["Perf_WinKeyLock"] = "Windows Tuşu Kilidi (Oyun Modu)",
        ["Perf_MaxFanCooldown"] = "60 sn Maks Fan Soğutma",
        ["Perf_StopCooldownFormat"] = "Soğutmayı Durdur ({0} sn)",
        ["Vitals_PowerBattery"] = "GÜÇ VE BATARYA",
        ["Vitals_PowerSource"] = "GÜÇ KAYNAĞI",
        ["Vitals_PowerRate"] = "GÜÇ AKIŞI",
        ["Vitals_AcAdapter"] = "AC Adaptör",
        ["Vitals_OnBattery"] = "Pil Gücünde",
        ["Vitals_Charging"] = "Şarj Oluyor",
        ["Vitals_Discharging"] = "Deşarj Oluyor",
        ["Vitals_Idle"] = "Boşta",
        ["Perf_LiveFans"] = "Anlık fanlar:",
        ["Perf_LiveFansUnknown"] = "Anlık fanlar: -- RPM",
        ["Perf_ServiceOffline"] = "Servis çevrimdışı",

        ["Gpu_Title"] = "Bir GPU modu seçin",
        ["Gpu_Hybrid"] = "Hibrit",
        ["Gpu_HybridDesc"] = "Pil tasarrufu için görüntüyü dahili GPU üzerinden yönlendirir, ağır işlerde NVIDIA GPU'yu hazır tutar.",
        ["Gpu_Discrete"] = "Ayrık (Discrete)",
        ["Gpu_DiscreteDesc"] = "Maksimum oyun performansı ve G-SYNC desteği için ekranı doğrudan NVIDIA GPU'ya bağlar.",
        ["Gpu_Optimus"] = "Optimus",
        ["Gpu_OptimusDesc"] = "Yeniden başlatma gerektirmeden etkin görüntü hattını dinamik olarak değiştirir.",
        ["Gpu_ResetDefault"] = "VARSAYILANA SIFIRLA",
        ["Gpu_RebootPrompt"] = "GPU modu değişikliğinin geçerli olması için sistemin yeniden başlatılması gerekiyor.",
        ["Gpu_RebootNow"] = "Şimdi Yeniden Başlat",

        ["Graphics_Subtitle"] = "Hibrit iGPU+dGPU yönlendirmesi ile Ayrık (Discrete) MUX bypass arasında geçiş yapın",
        ["Graphics_RestartNow"] = "Şimdi Yeniden Başlat",
        ["Graphics_RestartLater"] = "Daha Sonra Başlat",
        ["Graphics_HybridUpper"] = "HİBRİT",
        ["Graphics_HybridDesc"] = "Masaüstü ve pil verimliliği için dahili Intel Iris Xe grafikleri ile 3D iş yükleri ve oyunlar için NVIDIA RTX 4060 ayrık GPU arasında otomatik geçiş yapar.",
        ["Graphics_HybridBullet"] = "• Günlük karma kullanım ve pil ömrü için önerilir",
        ["Graphics_DiscreteUpper"] = "AYRIK (DISCRETE)",
        ["Graphics_DiscreteDesc"] = "Dahili ekranı MUX anahtarı üzerinden doğrudan NVIDIA ayrık GPU'ya yönlendirir; Optimus kopyalama yükünü ortadan kaldırarak maksimum FPS, en düşük gecikme ve tam G-SYNC / NVIDIA Denetim Masası desteği sağlar.",
        ["Graphics_DiscreteBullet"] = "• En yüksek oyun performansı; boşta daha yüksek güç tüketimi",
        ["Graphics_OptimusUpper"] = "OPTIMUS",
        ["Graphics_OptimusDesc"] = "Ekran paneli desteklediğinde sistem yeniden başlatması gerektirmeden Advanced Optimus dinamik ekran geçişini etkinleştirir.",
        ["Graphics_AdaptersUpper"] = "ALGILANAN GÖRÜNTÜ BAĞDAŞTIRICILARI",
        ["Graphics_LoadingCapabilities"] = "Donanım yetenekleri yükleniyor...",
        ["Graphics_RebootNote"] = "Not: Victus 16-r0xxx modelinde MUX durumunu değiştirmek ekran denetleyicisini yeniden bağlamak için Windows'un yeniden başlatılmasını gerektirir.",
        ["Graphics_NoAdapters"] = "Donanım servisi tarafından GPU adı bildirilmedi.",
        ["Graphics_ServiceNoticeTitle"] = "Donanım Servisi Uyarısı",
        ["Graphics_ServiceOfflineDesc"] = "BIOS MUX grafik modunu okumak ve değiştirmek için yükseltilmiş VictusControlCenterService servisini başlatın.",
        ["Graphics_ResetFailed"] = "Sıfırlama Başarısız",
        ["Graphics_SwitchFailed"] = "Grafik Geçişi Başarısız",
        ["Graphics_AppliedTitle"] = "Grafik Modu Uygulandı",
        ["Graphics_AppliedNoReboot"] = "Görüntü modu dinamik olarak güncellendi.",
        ["Graphics_RestartDialogTitle"] = "Yeniden Başlatma Gerekli",
        ["Graphics_RestartDialogBody"] = "Grafik MUX modu BIOS'ta planlandı. Değişikliğin geçerli olması için bilgisayarınızın yeniden başlatılması gerekiyor. Şimdi yeniden başlatılsın mı?",
        ["Graphics_RestartFailed"] = "Yeniden Başlatma Başarısız",
        ["Graphics_RestartPendingTitle"] = "Yeniden Başlatma Bekleniyor",
        ["Graphics_RestartPendingMsg"] = "Seçilen MUX grafik modunu uygulamak için sistemin yeniden başlatılması gerekiyor.",
        ["Graphics_IrBypassLockedTitle"] = "Ayrık (Discrete) Grafik Zorunlu",
        ["Graphics_IrBypassLockedMsg"] = "IR Sensör Bypass etkin olduğu için gömülü denetleyicideki Hybrid grafik geçiş hatalarını önlemek amacıyla grafik modu Ayrık (Discrete) olarak kilitlendi.",
        ["Perf_IrBypassDiscreteRebootBody"] = "IR Sensör Bypass, gömülü denetleyicideki Hybrid grafik geçiş hatalarını önlemek için Ayrık (Discrete) grafik modunu zorunlu kılar. Değişikliğin geçerli olması için bilgisayarın yeniden başlatılması gerekiyor. Şimdi yeniden başlatılsın mı?",

        ["Lighting_Title"] = "Klavye Aydınlatması",
        ["Lighting_Subtitle"] = "Aydınlatma sürücüsü ile Windows Dinamik Aydınlatma'yı yerel olarak kullanın veya 4 bölgeli klavyenizi doğrudan kontrol edin.",
        ["Lighting_WdlStatusTitle"] = "Windows Dinamik Aydınlatma",
        ["Lighting_WdlEnabled"] = "Dinamik Aydınlatma Etkin",
        ["Lighting_WdlDisabled"] = "Dinamik Aydınlatma Kapalı",
        ["Lighting_DeviceCount"] = "Algılanan Aydınlatma Cihazları",
        ["Lighting_VhfDriver"] = "Klavye Aydınlatma Sürücüsü",
        ["Lighting_KeyboardLayout"] = "Klavye Düzeni",
        ["Lighting_Installed"] = "Yüklü",
        ["Lighting_NotInstalled"] = "Yüklü Değil",
        ["Lighting_LampsUnit"] = "bölge",
        ["Lighting_NoLampArrayDetail"] = "Henüz etkin Windows Dinamik Aydınlatma cihazı yok. 4 bölgeli klavyeniz listelenmiyorsa 'Aydınlatma Sürücüsünü Kur / Etkinleştir' düğmesine tıklayın.",
        ["Lighting_InstallDriverBtn"] = "Aydınlatma Sürücüsünü Kur / Etkinleştir",
        ["Lighting_OpenWinSettingsBtn"] = "Windows Dinamik Aydınlatma Ayarlarını Aç",
        ["Lighting_WdlApplyTitle"] = "Dinamik Aydınlatma Hızlı Renk",
        ["Lighting_ApplyLampArrayBtn"] = "Windows Aydınlatmasına Uygula",
        ["Lighting_FallbackTitle"] = "Doğrudan 4 Bölgeli Klavye Kontrolü",
        ["Lighting_FallbackNote"] = "Windows Dinamik Aydınlatma kapalıyken kullanılır. Klavye bölgelerini arka plan servisi üzerinden doğrudan kontrol eder.",
        ["Lighting_KeyboardEnable"] = "Klavye Arka Işığı",
        ["Lighting_Brightness"] = "Parlaklık",
        ["Lighting_Zone1"] = "Bölge 1 (Sol)",
        ["Lighting_Zone2"] = "Bölge 2 (Orta-Sol)",
        ["Lighting_Zone3"] = "Bölge 3 (Orta-Sağ)",
        ["Lighting_Zone4"] = "Bölge 4 (WASD / Sağ)",
        ["Lighting_TimeoutTitle"] = "Klavye Aydınlatması Otomatik Zaman Aşımı",
        ["Lighting_TimeoutDesc"] = "Hareketsizlik sonrası klavye ışığını otomatik kapatır, giriş yapıldığında geri açar.",
        ["Lighting_TimeoutNever"] = "Hiçbir Zaman",
        ["Lighting_Timeout15s"] = "15 saniye",
        ["Lighting_Timeout30s"] = "30 saniye",
        ["Lighting_Timeout60s"] = "60 saniye",
        ["Lighting_Timeout120s"] = "2 dakika",
        ["Lighting_Timeout300s"] = "5 dakika",
        ["Lighting_ApplyWmiBtn"] = "4-Bölge Aydınlatmayı Uygula",
        ["Lighting_RefreshBtn"] = "Yenile",
        ["Lighting_Presets"] = "Hızlı Önayarlar",
        ["Lighting_PresetRed"] = "OMEN Kızılı",
        ["Lighting_PresetCyan"] = "Siber Camgöbeği",
        ["Lighting_PresetSunset"] = "Gün Batımı",
        ["Lighting_PresetWhite"] = "Beyaz",
        ["Lighting_DriverInstallSuccess"] = "Klavye aydınlatma sürücüsü kuruldu ve etkinleştirildi.",
        ["Lighting_DriverInstallFail"] = "Klavye aydınlatma sürücüsü kurulamadı.",
        ["Lighting_DriverInstallCancelled"] = "Yönetici onayı (UAC) iptal edildi.",
        ["Lighting_LampArraySuccess"] = "Renkler Windows Dinamik Aydınlatma üzerinden uygulandı.",
        ["Lighting_LampArrayFail"] = "Windows Dinamik Aydınlatma güncellenemedi.",
        ["Lighting_WmiSuccess"] = "4 bölgeli klavye aydınlatması uygulandı.",
        ["Lighting_WmiFail"] = "4 bölgeli klavye aydınlatması uygulanamadı.",

        ["Charge_Title"] = "Şarj Kontrol",
        ["Charge_Subtitle"] = "HP BIOS batarya şarj eşiklerini, geçici bypass'ı, termal korumayı ve canlı batarya verilerini yönetin.",
        ["Charge_SmartBypassTitle"] = "AKILLI ŞARJ VE GEÇİCİ BYPASS",
        ["Charge_SmartBypassDesc"] = "Seyahat öncesinde kayıtlı sınırları değiştirmeden tek seferlik %100 doldurun veya 1 saat şarj edin.",
        ["Charge_BypassFullBtn"] = "%100 Dolana Kadar",
        ["Charge_Bypass1HourBtn"] = "1 Saat Şarj Et",
        ["Charge_BypassOffBtn"] = "Bypass'ı Kapat",
        ["Charge_TempLabel"] = "SICAKLIK",
        ["Charge_HealthLabel"] = "BATARYA SAĞLIĞI",
        ["Charge_CyclesLabel"] = "ŞARJ DÖNGÜSÜ",
        ["Charge_PowerFlowLabel"] = "GÜÇ AKIŞI",
        ["Charge_VoltageLabel"] = "VOLTAJ",
        ["Charge_EnergyLabel"] = "KALAN ENERJİ",
        ["Charge_CapacityCompareLabel"] = "TAM / TASARIM KAPASİTESİ",
        ["Charge_FirmwareModeLabel"] = "BIOS / SINIRLAYICI MODU",
        ["Charge_AboTitle"] = "HP Adaptive Battery Optimizer",
        ["Charge_AboDesc"] = "HP BIOS yerleşik batarya ömrü optimizasyonu ve hücre koruma algoritması durumu.",
        ["Charge_LimitsTitle"] = "Şarj Eşikleri (Dinamik Sınırlandırma)",
        ["Charge_LimitsDesc"] = "Şarjın durdurulacağı üst sınırı ve tekrar başlayacağı alt sınırı yapılandırın.",
        ["Charge_Preset60"] = "%60 Maks. Ömür",
        ["Charge_Preset80"] = "%80 Dengeli",
        ["Charge_Preset90"] = "%90 Seyahat",
        ["Charge_StopLabel"] = "Durdurma Eşiği (Üst)",
        ["Charge_StartLabel"] = "Başlatma Eşiği (Alt)",
        ["Charge_ApplyLimitsBtn"] = "Eşikleri Uygula",
        ["Charge_AdvTitle"] = "Gelişmiş HP BIOS / Firmware Ayarları",
        ["Charge_AdvDesc"] = "Çalışırken, uyku/kapanış sırasında ve servis durdurulduğunda pil şarj davranışını yapılandırın.",
        ["Charge_RunModeLabel"] = "Çalışma Sınırlama Modu (Run Mode)",
        ["Charge_RunModeDesc"] = "Inhibit (SBIS): şarjı anında keser | Hold (SBTC): kilidi korur",
        ["Charge_OffModeLabel"] = "Kapanış ve Uyku Modu (Off Mode)",
        ["Charge_OffModeDesc"] = "Kapanış, uyku veya Hızlı Başlatma öncesinde uygulanan firmware modu.",
        ["Charge_OffMinLabel"] = "Kapanış Alt Şarj Sınırı (Off Min %)",
        ["Charge_OffMinDesc"] = "Kapanışta batarya bu değerin altındaysa otomatik şarja izin verir.",
        ["Charge_StopModeLabel"] = "Servis Durdurma Modu",
        ["Charge_PollIntervalLabel"] = "Kontrol Aralığı (Saniye)",
        ["Charge_ThermalGuardLabel"] = "Termal Koruma (Eşik Üzerinde Şarjı Durdur)",
        ["Charge_ManualFwLabel"] = "Doğrudan Yaz:",
        ["Charge_SaveAdvBtn"] = "Gelişmiş Ayarları Kaydet",
        ["Charge_ServiceUpgradeNeeded"] = "Şarj Kontrol IPC yanıt vermiyor. Lütfen VictusControlCenterService servisini Yönetici olarak güncelleyin/yeniden başlatın.",
        ["Charge_BypassStatusLabel"] = "Bypass Durumu",
        ["Charge_BypassOff"] = "Devre Dışı",
        ["Charge_BypassUntilFull"] = "Etkin (%100'e Kadar)",
        ["Charge_BypassTimedFormat"] = "Etkin ({0} dk kaldı)",
        ["Charge_BypassManual"] = "Etkin (Manuel)",
        ["Charge_CyclesZero"] = "0 (BMS Bildirmiyor)",
        ["Charge_LimitsAppliedFormat"] = "Şarj eşikleri uygulandı: Üst %{0} / Alt %{1}",
        ["Charge_AdvSaved"] = "Gelişmiş şarj kontrol ayarları kaydedildi ve uygulandı.",
        ["Charge_BypassUpdated"] = "Akıllı bypass durumu güncellendi.",
        ["Charge_ManualModeAppliedFormat"] = "Firmware modu {0} olarak ayarlandı.",
        ["Charge_CommandFailed"] = "Şarj kontrol komutu başarısız oldu.",
        ["Charge_StateThermal"] = "Termal Koruma Aktif",
        ["Charge_StateBypass"] = "Bypass Aktif",
        ["Charge_StateCharging"] = "Şarj Oluyor",
        ["Charge_StateFull"] = "Tam Dolu",
        ["Charge_StateLimiting"] = "Sınır Aktif (Korunuyor)",
        ["Charge_StateBattery"] = "Pilde Çalışıyor",
        ["Charge_AcCharging"] = "Prize Takılı • Şarj Oluyor",
        ["Charge_AcFull"] = "Prize Takılı • Tam Dolu",
        ["Charge_AcStopped"] = "Prize Takılı • Şarj Durduruldu (Koruma Aktif)",
        ["Charge_AcBattery"] = "Pilde Çalışıyor",
        ["Charge_FlowCharging"] = "Şarj",
        ["Charge_FlowDischarging"] = "Deşarj",
        ["Charge_FlowHeld"] = "Prizde Korunuyor",
        ["Charge_FlowIdle"] = "Boşta",
        ["Charge_LimiterCharging"] = "Şarj Oluyor",
        ["Charge_LimiterLimiting"] = "Sınırlandırılıyor",
        ["Charge_LimiterThermal"] = "Termal Koruma",
        ["Charge_LimiterBattery"] = "Pilde",
        ["Charge_LimiterBypass"] = "Bypass",
        ["Charge_AboEnabledActivated"] = "Açık • Devrede",
        ["Charge_AboEnabledStandby"] = "Açık • Beklemede",
        ["Charge_AboDisabled"] = "Kapalı",
        ["Charge_AboActivated"] = "Devrede",
        ["Charge_SvcTitle"] = "Windows Arka Plan Servisi ve Durumu",
        ["Charge_SvcDesc"] = "Pil şarj kontrolü arka plan donanım servisi içinde çalışır. Servis durumunu ve eski servis çakışmalarını buradan yönetin.",
        ["Charge_SvcCheckBtn"] = "Durumu Kontrol Et",
        ["Charge_SvcMainLabel"] = "VICTUS SERVİSİ",
        ["Charge_SvcPipeLabel"] = "IPC KANALI",
        ["Charge_SvcLegacyLabel"] = "ESKİ ŞARJ SERVİSİ",
        ["Charge_SvcStartBtn"] = "Başlat (UAC)",
        ["Charge_SvcStopBtn"] = "Durdur (UAC)",
        ["Charge_SvcRestartBtn"] = "Yeniden Başlat (UAC)",
        ["Charge_SvcUpdateBtn"] = "Servisi Kur / Güncelle (UAC)",
        ["Charge_SvcDisableLegacyBtn"] = "hp-charge-limit-rs'i Devre Dışı Bırak (UAC)",
        ["Charge_SvcLegacyConflict"] = "Çalışıyor (Çakışma!)",
        ["Charge_SvcNoConflict"] = "Çakışma Yok",
        ["Charge_SvcNotInstalled"] = "Kurulu Değil",
        ["Charge_SvcStateRunning"] = "Çalışıyor",
        ["Charge_SvcStateStopped"] = "Durduruldu",
        ["Charge_SvcStateStarting"] = "Başlatılıyor",
        ["Charge_SvcStateStopping"] = "Durduruluyor",
        ["Charge_SvcActionOkFormat"] = "Servis işlemi tamamlandı: {0}",
        ["Charge_SvcActionFailFormat"] = "Servis işlemi başarısız ({0}): {1}",
        ["Charge_TermTitle"] = "Hata Ayıklama ve WMI Tanılama Terminali",
        ["Charge_TermDesc"] = "Canlı BIOS GBCC (0x2B), GBTI (0x07), HP_BIOSSetting (ABO), servis durumu ve test komutlarını çalıştırın.",
        ["Charge_TermCopyBtn"] = "Günlüğü Kopyala",
        ["Charge_TermClearBtn"] = "Temizle",
        ["Charge_TermCheckBtn"] = "Tam Kontrol Çalıştır",
        ["Charge_TermSvcBtn"] = "Servis Kontrolü",
        ["Charge_TermRunBtn"] = "Çalıştır",
        ["Charge_TermPlaceholder"] = "check | status | gbcc | gbti | abo | service | set auto|inhibit|hold | clear | help",
        ["Charge_TermReady"] = "Debug terminali hazır. 'help' veya 'check' yazıp Enter'a basın.",
        ["Charge_TermCopied"] = "Terminal çıktısı panoya kopyalandı.",

        ["Settings_Title"] = "Ayarlar",
        ["Settings_Appearance"] = "Görünüm ve Dil",
        ["Settings_ThemeMode"] = "Tema",
        ["Settings_ThemeDark"] = "Koyu",
        ["Settings_ThemeLight"] = "Açık",
        ["Settings_ThemeSystem"] = "Sistem",
        ["Settings_Language"] = "Dil",
        ["Settings_LangEn"] = "English (en-US)",
        ["Settings_LangTr"] = "Türkçe (tr-TR)",
        ["Settings_LangHi"] = "हिन्दी (hi-IN)",
        ["Settings_LangFr"] = "Français (fr-FR)",
        ["Settings_LangDe"] = "Deutsch (de-DE)",
        ["Settings_LangEs"] = "Español (es-ES)",
        ["Settings_LangRu"] = "Русский (ru-RU)",
        ["Settings_TempUnit"] = "Sıcaklık Birimi (°F)",
        ["Settings_TraySection"] = "Sistem Tepsisi ve Pencere Davranışı",
        ["Settings_ShowTrayIcon"] = "Sistem tepsisi simgesini göster",
        ["Settings_ShowTrayIconDesc"] = "Hızlı erişim için Windows bildirim alanında VICTUS Control Center simgesini gösterir.",
        ["Settings_MinimizeToTray"] = "Kapatınca sistem tepsisine küçült",
        ["Settings_MinimizeToTrayDesc"] = "Pencere kapatıldığında uygulamadan çıkmak yerine sistem tepsisine gizler.",
        ["Settings_StartOnStartup"] = "Windows başlangıcında başlat (sistem tepsisinde)",
        ["Settings_StartOnStartupDesc"] = "Windows oturumu açıldığında VICTUS Control Center'ı otomatik olarak sistem tepsisinde simge durumunda başlatır.",
        ["Settings_AlertsSection"] = "Termal ve Batarya Uyarıları",
        ["Settings_AlertsDesc"] = "CPU, GPU veya batarya sıcaklığı eşiği aştığında ya da şarj seviyesi düştüğünde Windows bildirimi gösterir.",
        ["Settings_HighCpuAlert"] = "Yüksek CPU Sıcaklığı Uyarısı",
        ["Settings_HighGpuAlert"] = "Yüksek GPU Sıcaklığı Uyarısı",
        ["Settings_HighBatteryTempAlert"] = "Yüksek Batarya Sıcaklığı Uyarısı",
        ["Settings_LowBatteryAlert"] = "Düşük Batarya Uyarısı",
        ["Settings_ThresholdC"] = "Eşik (°C)",
        ["Settings_ThresholdPercent"] = "Eşik (%)",
        ["Alert_HighCpuTitle"] = "Yüksek CPU Sıcaklığı",
        ["Alert_HighCpuBody"] = "CPU sıcaklığı {0} seviyesine ulaştı.",
        ["Alert_HighGpuTitle"] = "Yüksek GPU Sıcaklığı",
        ["Alert_HighGpuBody"] = "GPU sıcaklığı {0} seviyesine ulaştı.",
        ["Alert_HighBatteryTempTitle"] = "Yüksek Batarya Sıcaklığı",
        ["Alert_HighBatteryTempBody"] = "Batarya sıcaklığı {0} seviyesine ulaştı.",
        ["Alert_LowBatteryTitle"] = "Düşük Batarya",
        ["Alert_LowBatteryBody"] = "Batarya şarjı %{0} seviyesinde.",
        ["Settings_StartupDisabledByUser"] = "Başlangıçta çalıştırma Windows Ayarları'nda devre dışı bırakılmış. Lütfen Windows Ayarları > Uygulamalar > Başlangıç altından etkinleştirin.",
        ["Settings_StartupDisabledByPolicy"] = "Başlangıçta çalıştırma sistem yöneticisi ilkesi tarafından engellenmiş.",
        ["Settings_ServiceSection"] = "Arka Plan Yönetici Servisi",
        ["Settings_ServiceDesc"] = "Donanım kontrolü, fan eğrileri, grafik geçişi ve sürücü kurulumu arka plandaki Windows servisinde güvenli şekilde çalışır.",
        ["Settings_InstallHint"] = "PowerShell'de Yönetici olarak çalıştırın: .\\Scripts\\Install-All.ps1 -InstallLightingDriver",
        ["Settings_CheckServiceBtn"] = "Bağlantıyı Kontrol Et",
        ["Settings_PipeFormat"] = "Kanal: {0} | Sistem: {1} | Model: {2} | Fan: {3} | TermalSürüm: {4} | WMI Hatası: {5}",
        ["Settings_PipeNotResponding"] = "Kanal: {0} (yanıt vermiyor)",
        ["Settings_HardlinkSection"] = "İsteğe Bağlı OMEN Light Studio Hardlink",
        ["Settings_HardlinkDesc"] = "OMEN Light Studio'yu doğrudan başlatmak isterseniz LightStudio-ui.exe için NTFS hardlink oluşturun.",
        ["Settings_TargetPath"] = "Hedef LightStudio-ui.exe Yolu",
        ["Settings_HardlinkPath"] = "Hardlink Çıktı Yolu",
        ["Settings_CreateHardlinkBtn"] = "Hardlink Oluştur",
        ["Settings_LaunchHardlinkBtn"] = "Light Studio'yu Başlat",
        ["Settings_HardlinkReady"] = "Hardlink mevcut ve hazır.",
        ["Settings_HardlinkMissing"] = "Hardlink henüz oluşturulmadı.",
        ["Settings_HardlinkCreated"] = "NTFS hardlink başarıyla oluşturuldu.",
        ["Settings_HardlinkFailed"] = "Hardlink oluşturma başarısız oldu.",
        ["Settings_HardlinkLaunchFailed"] = "Light Studio başlatılamadı.",
        ["Settings_DebugTermTitle"] = "Hata Ayıklama Terminali",
        ["Settings_DebugTermDesc"] = "Canlı LocalSystem servis taramalarını (BIOS WMI, sıcaklık sensörleri, fan RPM) veya yerel PowerShell komutlarını çalıştırın.",
        ["Settings_DebugTermPlaceholder"] = "Komut yazın (temps, fan-status, state, wmi-log, test-max 1, ps <komut>)...",
        ["Settings_DebugTermReady"] = "Hazır. Servis komutları: help, state, caps, temps, sensors, fan-status, wmi-log, test-max, test-sw, wmi. Diğer komutlar PowerShell ile çalışır.",
        ["Settings_DebugTermRunBtn"] = "Çalıştır",
        ["Settings_DebugTermClearBtn"] = "Temizle",
        ["Settings_DebugTermCopyBtn"] = "Kopyala",
        ["Settings_DebugTermCopied"] = "Terminal çıktısı panoya kopyalandı.",
        ["Settings_BackupSection"] = "Yapılandırmayı Yedekle ve Geri Yükle",
        ["Settings_BackupDesc"] = "Uygulama tercihlerinizi, fan eğrilerini, CPU güç ayarlarını, klavye aydınlatmasını ve şarj eşiklerini JSON dosyasına aktarın veya geri yükleyin.",
        ["Settings_ExportConfigBtn"] = "Ayarları Dışa Aktar",
        ["Settings_ImportConfigBtn"] = "Ayarları İçe Aktar",
        ["Settings_ExportSuccess"] = "Yapılandırma şu dosyaya aktarıldı: {0}.",
        ["Settings_ImportSuccess"] = "Yapılandırma içe aktarıldı ve uygulandı.",
        ["Settings_ImportFailed"] = "Yapılandırma içe aktarılamadı.",

        ["Vitals_GpuClickHint"] = "iGPU ve dGPU detayları için kutuya tıklayın ▾",
        ["Vitals_CoresHint"] = "Çekirdekler ▾",
        ["Vitals_GpuDetailsTitle"] = "GPU ve iGPU TELEMETRİ",
        ["Vitals_DgpuSectionLabel"] = "HARİCİ GPU (NVIDIA / dGPU)",
        ["Vitals_IgpuSectionLabel"] = "DAHİLİ GPU (iGPU)",
        ["Vitals_DiscreteGpuFallback"] = "Harici GPU",
        ["Vitals_TempPrefixFormat"] = "Sıcaklık: {0}",
        ["Vitals_TempUnknown"] = "Sıcaklık: --",
        ["Vitals_LoadFormat"] = "Yük: %{0}",
        ["Vitals_LoadIdle"] = "Yük: Boşta",
        ["Vitals_DgpuExtraFormat"] = "Güç: {0} · VRAM: {1} · Çekirdek: {2} · Bellek: {3}",
        ["Vitals_LiveChartsTitle"] = "CANLI TELEMETRİ (60 sn)",
        ["Vitals_HideCharts"] = "Gizle ▴",
        ["Vitals_ShowCharts"] = "Göster ▾",
        ["Vitals_ChartCpuLabel"] = "CPU SICAKLIĞI VE YÜK",
        ["Vitals_ChartGpuLabel"] = "GPU SICAKLIĞI VE GÜÇ",
        ["Vitals_ChartFanLabel"] = "FAN HIZI (RPM)",
        ["Vitals_CpuCoresTitle"] = "CPU ÇEKİRDEK SICAKLIKLARI",
        ["Vitals_SourceFormat"] = "Kaynak: {0}",
        ["Vitals_SourceUnknown"] = "Kaynak: --",
        ["Vitals_CpuCoresEmpty"] = "Çekirdek bazlı DTS okumaları için PawnIO sürücüsü (veya HWiNFO64 Paylaşımlı Bellek) gerekir.",
        ["Vitals_CorePrefix"] = "Çekirdek #",

        ["Charge_AboEnableBtn"] = "Etkinleştir",
        ["Charge_AboDisableBtn"] = "Devre Dışı Bırak",
        ["Charge_AboEnabledMsg"] = "HP Adaptive Battery Optimizer BIOS üzerinde etkinleştirildi.",
        ["Charge_AboDisabledMsg"] = "HP Adaptive Battery Optimizer BIOS üzerinde devre dışı bırakıldı.",
        ["Charge_CalTitle"] = "BATARYA KALİBRASYONU",
        ["Charge_CalDesc"] = "Bataryayı %100'e şarj ederek, bataryada hedef yüzdeye kadar deşarj edip tekrar %100'e şarj ederek batarya göstergesini kalibre edin. Normal şarj limitleri geçici olarak devre dışı bırakılır ve işlem sonunda otomatik geri yüklenir.",
        ["Charge_CalTargetLabel"] = "Hedef Deşarj Eşiği (%)",
        ["Charge_CalStartBtn"] = "Kalibrasyonu Başlat",
        ["Charge_CalCancelBtn"] = "İptal",
        ["Charge_CalPhase_Idle"] = "Boşta",
        ["Charge_CalPhase_Charging"] = "%100'e Şarj Ediliyor",
        ["Charge_CalPhase_Unplug"] = "Adaptörü Çıkarın",
        ["Charge_CalPhase_Discharging"] = "Deşarj Oluyor",
        ["Charge_CalPhase_PlugIn"] = "Adaptörü Takın",
        ["Charge_CalPhase_Recharging"] = "Yeniden %100'e Şarj",
        ["Charge_CalPhase_Completed"] = "Tamamlandı",
        ["Charge_CalPhase_Cancelled"] = "İptal Edildi",
        ["Charge_CalMsg_Idle"] = "Kalibrasyona hazır. Başlamak için AC adaptörünü takılı tutun.",
        ["Charge_CalMsg_ChargingAc"] = "%100'e şarj ediliyor (%{0}). Şarj limiti geçici olarak devre dışı.",
        ["Charge_CalMsg_ChargingNoAc"] = "%100'e şarj etmek için AC adaptörünü takın (%{0}).",
        ["Charge_CalMsg_Unplug"] = "Batarya %{0} seviyesine ulaştı. %{1} seviyesine deşarj etmek için AC adaptörünü çıkarın.",
        ["Charge_CalMsg_Discharging"] = "%{0} seviyesine deşarj ediliyor (şu an %{1}).",
        ["Charge_CalMsg_DischargingAc"] = "%{0} seviyesinde AC adaptörü algılandı. %{1} seviyesine deşarja devam etmek için adaptörü çıkarın.",
        ["Charge_CalMsg_PlugIn"] = "Hedef %{0} seviyesine ulaşıldı (%{1}). %100'e yeniden şarj etmek için AC adaptörünü takın.",
        ["Charge_CalMsg_RechargingAc"] = "Yeniden %100'e şarj ediliyor (%{0}). Şarj limiti geçici olarak devre dışı.",
        ["Charge_CalMsg_RechargingNoAc"] = "%{0} seviyesinde adaptör çıkarıldı. %100 şarjı tamamlamak için AC adaptörünü takın.",
        ["Charge_CalMsg_Completed"] = "Kalibrasyon tamamlandı! Normal şarj limitleri geri yüklendi.",
        ["Charge_CalMsg_Cancelled"] = "Kalibrasyon iptal edildi. Normal şarj limitleri geri yüklendi.",
        ["Charge_CalResultFormat"] = "Tam Şarj Kapasitesi: {0:N0} mWh -> {1:N0} mWh ({2}{3:N0} mWh)",
        ["Charge_CalHealthPartFormat"] = " | Sağlık: %{0:0.0} -> %{1:0.0}",
        ["Charge_CalBaselineFormat"] = "Başlangıç Tam Şarj Kapasitesi: {0:N0} mWh",
        ["Charge_CalBaselineHealthFormat"] = " (%{0:0.0} sağlık)",
        ["Charge_CalStartedFormat"] = "Batarya kalibrasyonu başlatıldı (hedef deşarj: %{0}).",
        ["Charge_CalCancelledMsg"] = "Batarya kalibrasyonu iptal edildi. Normal şarj limitleri geri yüklendi.",

        ["Tray_PowerMode"] = "Güç Modu",
        ["Tray_ThermalMode"] = "Termal Mod",
        ["Tray_ChargeBypass"] = "Şarj Bypass",
        ["Tray_FanPurgeStart"] = "60 sn Maks Fan Temizliği Başlat",
        ["Tray_FanPurgeStopFormat"] = "Maks Fan Temizliğini Durdur ({0} sn)",
        ["Charge_Bypass2HoursBtn"] = "2 Saat Şarj Et",

        ["Vitals_CpuPkgPowerFormat"] = "Paket: {0:0.0} W",
        ["Vitals_CpuClockFormat"] = "Saat: {0:0.00} GHz",
        ["Vitals_CpuTjMaxFormat"] = "TjMax Δ: {0:0}°C",
        ["Vitals_ThrottleOk"] = "Normal",
        ["Vitals_ThrottleThermal"] = "TERMAL KISIT",
        ["Vitals_ThrottlePower"] = "GÜÇ LİMİTİ",
        ["Vitals_ThrottleCurrent"] = "AKIM LİMİTİ",
        ["Vitals_SessionStatsTitle"] = "OTURUM MİN / ORT / MAKS",
        ["Vitals_SessionStatsFormat"] = "CPU: {0} | GPU: {1} | Paket: {2} | Fan: {3}",
        ["Vitals_ResetStatsBtn"] = "İstatistikleri Sıfırla",
        ["Vitals_RecordCsvBtn"] = "CSV Kaydet",
        ["Vitals_StopCsvBtn"] = "Kaydı Durdur",
        ["Vitals_CsvRecordingFormat"] = "Kaydediliyor: {0}",
        ["Vitals_CsvSavedFormat"] = "Telemetri günlüğü kaydedildi: {0}",
        ["Vitals_SmartHealthFormat"] = "{0} · {1} · Sağlık: {2} · TBW: {3}",
        ["Vitals_BattEtaToLimitFormat"] = "Limiti doldurma süresi: {0}",
        ["Vitals_BattEtaRemainingFormat"] = "Kalan süre: {0}",
        ["Vitals_TopProcsTitle"] = "EN ÇOK KAYNAK KULLANANLAR VE dGPU ETKİNLİĞİ",
        ["Vitals_TopProcsEmpty"] = "Canlı CPU, RAM ve NVIDIA dGPU süreç etkinliğini örneklemek için genişletin.",
        ["Vitals_DgpuBadgeFormat"] = "dGPU · {0:0} MB",

        ["Perf_QuickProfilesTitle"] = "HIZLI PROFİLLER VE ÖZEL ÖN AYARLAR",
        ["Perf_SavePresetBtn"] = "Mevcut Ayarı Kaydet",
        ["Perf_SavePresetDialogTitle"] = "Özel Profil Ön Ayarı Kaydet",
        ["Perf_SavePresetNamePlaceholder"] = "Ön ayar adı girin (ör. Rekabetçi FPS)",
        ["Perf_PresetAppliedFormat"] = "Ön ayar uygulandı: {0}",
        ["Perf_PresetSavedFormat"] = "Özel ön ayar kaydedildi: {0}",
        ["Perf_PresetDeletedFormat"] = "Özel ön ayar silindi: {0}",
        ["Perf_AdvancedThermalExpander"] = "Gelişmiş Fan Histerezis ve Zero-RPM Kontrolü",
        ["Perf_ZeroRpmLabel"] = "Zero-RPM Fan Durdurma Sıcaklığı",
        ["Perf_ZeroRpmOff"] = "Kapalı (Sürekli Döner)",
        ["Perf_HysteresisLabel"] = "Termal Histerezis (°C)",
        ["Perf_RampUpLabel"] = "EWMA Hızlanma Katsayısı",
        ["Perf_RampDownLabel"] = "EWMA Yavaşlama Katsayısı",
        ["Perf_RampUpInfoTooltip"] = "EWMA Yükseliş Kazancı Hakkında",
        ["Perf_RampUpInfoDesc"] = "CPU/GPU sıcaklığı aniden yükseldiğinde yumuşatılmış kontrol sıcaklığının ne kadar hızlı artacağını belirler (0,15 = kısa süreli sıçramaları filtreler, 0,80 = fanları anında hızlandırır).",
        ["Perf_RampDownInfoTooltip"] = "EWMA Düşüş Kazancı Hakkında",
        ["Perf_RampDownInfoDesc"] = "Yük sona erdikten sonra yumuşatılmış sıcaklığın ne kadar hızlı düşeceğini belirler (0,10 = fanlar dalgalanmadan kademeli olarak yavaşlar, 0,60 = fan devri hızla düşer).",
        ["Perf_ApplyAdvancedThermalBtn"] = "Eğri Ayarını Uygula",
        ["Perf_LiveCpuTelemetryFormat"] = "Paket: {0} W · Tepe Saat: {1} GHz · Etkin PL1: {2} · Durum: {3}",
        ["Perf_GpuTuningTitle"] = "NVIDIA dGPU FREKANS VE GÜÇ AYARI (NVML)",
        ["Perf_GpuWakeBtn"] = "dGPU'yu Uyandır ve Yenile",
        ["Perf_GpuSleepingMsg"] = "NVIDIA dGPU güç tasarrufu için D3cold uykusunda. Ofsetleri okumak için 'dGPU'yu Uyandır ve Yenile'ye tıklayın.",
        ["Perf_GpuCoreOffsetLabel"] = "Çekirdek Saat Ofseti (MHz)",
        ["Perf_GpuMemOffsetLabel"] = "Bellek Saat Ofseti (MHz)",
        ["Perf_GpuPowerLimitLabel"] = "GPU Güç Limiti (W)",
        ["Perf_GpuApplyBtn"] = "GPU Ayarını Uygula",
        ["Perf_GpuResetBtn"] = "GPU Ofsetlerini Sıfırla",
        ["Perf_GpuAppliedMsg"] = "GPU saat/güç ayarı güncellendi.",
        ["Perf_GpuPStateFormat"] = "{0} · {1} · Kısıt: {2}",
        ["Perf_BiosSwitchesTitle"] = "HP BIOS DONANIM ANAHTARLARI",
        ["Perf_BiosSwitchesEmpty"] = "Bu BIOS sürümünde yazılabilir InstrumentedBIOS anahtarı bulunamadı.",
        ["Perf_BiosReadOnlyTag"] = "BIOS'ta Salt Okunur",
        ["Perf_BiosToggleUpdated"] = "BIOS donanım anahtarı güncellendi.",

        ["Charge_EtaToLimitFormat"] = "Limite kalan süre: ~{0}",
        ["Charge_EtaRemainingFormat"] = "Tahmini pil süresi: ~{0}",
        ["Charge_HistoryTitle"] = "BATARYA SAĞLIK VE AŞINMA TRENDİ",
        ["Charge_HistoryDesc"] = "Zaman içinde günlük kaydedilen tam şarj kapasitesi ve tasarım kapasitesi oranı.",
        ["Charge_HistoryEmpty"] = "Uzun vadeli pil sağlığı grafiği için en az 2 günlük kayıt gereklidir.",
        ["Charge_HistorySummaryFormat"] = "{0} gün kaydedildi · Son: %{1:0.0} ({2} döngü)",

        ["Lighting_EffectModeLabel"] = "Dinamik Efekt Modu",
        ["Lighting_EffectSpeedLabel"] = "Animasyon Hızı",
        ["Lighting_Effect_Static"] = "Sabit Renk",
        ["Lighting_Effect_Breathing"] = "Nefes Alma",
        ["Lighting_Effect_ColorCycle"] = "Renk Döngüsü",
        ["Lighting_Effect_Temperature"] = "CPU/GPU Sıcaklığına Duyarlı",
        ["Lighting_Effect_Battery"] = "Pil Seviyesi Göstergesi",
        ["Lighting_SeparateAcBatt"] = "Ayrı AC ve Batarya Parlaklığı",
        ["Lighting_AcBrightness"] = "AC Gücünde Parlaklık",
        ["Lighting_BattBrightness"] = "Bataryada Parlaklık",
        ["Lighting_AutoOffLowBatt"] = "Düşük Bataryada Otomatik Kapat",
        ["Lighting_LowBattThreshold"] = "Düşük Batarya Kapatma Eşiği",

        ["Common_Failed"] = "Başarısız",
        ["Common_EtaHoursMinsFormat"] = "{0}sa {1:D2}dk",
        ["Common_EtaMinsFormat"] = "{0}dk",
        ["Common_SecondsShortFormat"] = "{0}sn",

        ["Vitals_CpuPowerClockFallback"] = "Paket: -- W · Saat: -- GHz",
        ["Vitals_ThrottleTcc"] = "TCC TAVANI",

        ["Perf_PresetName_SilentStudy"] = "Sessiz Çalışma",
        ["Perf_PresetName_BalancedDaily"] = "Günlük Dengeli",
        ["Perf_PresetName_MaxGaming"] = "Maksimum Oyun",
        ["Perf_PresetName_CoolQuietGaming"] = "Serin ve Sessiz Oyun",
        ["Perf_GpuD3ColdBadge"] = "D3cold (Uyku)",
        ["Perf_GpuThrottle_None"] = "Yok",
        ["Perf_GpuThrottle_Idle"] = "GPU Boşta",
        ["Perf_GpuThrottle_PowerLimit"] = "Güç Limiti",
        ["Perf_GpuThrottle_Thermal"] = "Termal",
        ["Perf_GpuThrottle_HwSlowdown"] = "Donanım Yavaşlaması",
        ["Perf_GpuThrottle_PowerBrake"] = "Güç Freni",
        ["Perf_GpuThrottle_AppClock"] = "Uygulama Saati",
        ["Perf_GpuThrottle_Suspended"] = "Boşta / Askıda",
        ["Perf_BiosKey_ActionKeys"] = "İşlem Tuşları Modu (Fn Kilidi)",
        ["Perf_BiosKey_FanAlwaysOn"] = "Fan Her Zaman Açık (AC)",
        ["Perf_BiosKey_UsbCharging"] = "Kapalıyken USB Şarj",
        ["Perf_BiosVal_Enabled"] = "Etkin",
        ["Perf_BiosVal_Disabled"] = "Devre Dışı",

        ["Charge_FwMode_InhibitRun"] = "Engelle (0x0500 - SBIS)",
        ["Charge_FwMode_HoldRun"] = "Sabit Tut (0x0300 - SBTC)",
        ["Charge_FwMode_Hold"] = "Sabit Tut (SBTC)",
        ["Charge_FwMode_Auto"] = "Otomatik (Normal Şarj)",
        ["Charge_FwMode_Inhibit"] = "Engelle (SBIS)",
        ["Charge_FwMode_Keep"] = "Koru (Değiştirme)",
        ["Charge_FwBtn_Auto"] = "Otomatik (0x0000)",
        ["Charge_FwBtn_Inhibit"] = "Engelle (0x0500)",
        ["Charge_FwBtn_Hold"] = "Sabit Tut (0x0300)",
        ["Charge_FwReported_Auto"] = "Otomatik",
        ["Charge_FwReported_Inhibit"] = "Engelle",
        ["Charge_FwReported_Hold"] = "Sabit Tut",

        ["Lighting_KbType_Normal"] = "Tek Renk Aydınlatmalı",
        ["Lighting_KbType_FourZoneWithNumpad"] = "4 Bölgeli RGB (Sayısal Tuş Takımlı)",
        ["Lighting_KbType_FourZoneWithoutNumpad"] = "4 Bölgeli RGB (Sayısal Tuş Takımsız)",
        ["Lighting_KbType_Rgb"] = "Tuş Bazlı RGB",
        ["Lighting_KbType_OneZoneWithNumpad"] = "Tek Bölgeli RGB (Sayısal Tuş Takımlı)",
        ["Lighting_KbType_OneZoneWithoutNumpad"] = "Tek Bölgeli RGB (Sayısal Tuş Takımsız)",

        ["Error_ServiceUnreachable"] = "Arka plan kontrol servisi çalışmıyor veya erişilemiyor.",

        ["Vitals_DeviceSpecsTitle"] = "CİHAZ VE DONANIM ÖZELLİKLERİ",
        ["Vitals_CopySpecsBtn"] = "Kopyala",
        ["Vitals_CopiedSpecsBtn"] = "Kopyalandı",
        ["Vitals_SpecProcessor"] = "İşlemci",
        ["Vitals_SpecRam"] = "Takılı RAM",
        ["Vitals_SpecGraphics"] = "Grafik kartı",
        ["Vitals_SpecStorage"] = "Depolama",
        ["Vitals_SpecDeviceName"] = "Cihaz adı",
        ["Vitals_SpecLaptopModel"] = "Dizüstü bilgisayar modeli",
        ["Vitals_SpecBiosVersion"] = "BIOS sürümü",
        ["Vitals_SpecOsAppVersion"] = "İşletim Sistemi / Uygulama sürümü",
        ["Perf_RyzenTuningToggle"] = "AMD Ryzen SMU Güç ve Eğri Ayarı",
        ["Perf_RyzenStapmLabel"] = "STAPM (Sürekli)",
        ["Perf_RyzenSlowPptLabel"] = "Yavaş PPT (Sürekli)",
        ["Perf_RyzenFastPptLabel"] = "Hızlı PPT (Boost)",
        ["Perf_RyzenTctlLabel"] = "Tctl Sıcaklık Limiti",
        ["Perf_RyzenCoLabel"] = "Curve Optimizer (Tüm Çekirdekler)",
        ["Perf_RyzenSmuReadyFormat"] = "SMU Hazır ({0})",
        ["Perf_RyzenSmuUnavailable"] = "SMU Kullanılamıyor",
        ["Perf_RyzenCoLocked"] = "Curve Optimizer bu SMU üzerinde desteklenmiyor",
        ["Perf_RyzenLiveStatusFormat"] = "SMU: {0}",
        ["Settings_QuietHoursSection"] = "Sessiz Saatler ve Gece Programı",
        ["Settings_QuietHoursDesc"] = "Kayıtlı profilinizi değiştirmeden belirlenen gece saatlerinde otomatik olarak Sessiz Çalışma profiline geçer (Eco güç, Sessiz fan, 25W/35W limit, boost kapalı, 60Hz) ve klavye aydınlatmasını kısar veya kapatır.",
        ["Settings_QuietHoursEnable"] = "Sessiz Saatler programını etkinleştir",
        ["Settings_QuietHoursStart"] = "Başlangıç saati",
        ["Settings_QuietHoursEnd"] = "Bitiş saati",
        ["Settings_QuietHoursForceFan"] = "Sessiz Saatlerde Sessiz Çalışma profilini zorla",
        ["Settings_QuietHoursDimLighting"] = "Sessiz Saatlerde klavye aydınlatmasını kıs veya kapat",
        ["Settings_QuietHoursBrightness"] = "Sessiz Saatler klavye parlaklığı",
        ["Settings_QuietHoursBrightnessOff"] = "Kapalı (%0)",
        ["Settings_QuietHoursOff"] = "Kapalı",
        ["Settings_QuietHoursActive"] = "Şu An Etkin",
        ["Settings_QuietHoursScheduled"] = "Zamanlandı",
        ["Settings_AutoCalSection"] = "Zamanlanmış Batarya Kalibrasyonu",
        ["Settings_AutoCalDesc"] = "Batarya Koruma etkinken bile Batarya Sağlığı ve Aşınma Eğilimi grafiğinin doğru kalması için haftalık veya aylık takvimle yakıt göstergesini otomatik kalibre eder.",
        ["Settings_AutoCalEnable"] = "Zamanlanmış Batarya Kalibrasyonunu Etkinleştir",
        ["Settings_AutoCalMode"] = "Kalibrasyon Modu",
        ["Settings_AutoCalModeTopUp"] = "%100'e Otomatik Tamamlama (Katılımsız)",
        ["Settings_AutoCalModeGuided"] = "Tam Rehberli (%100 -> Hedef % -> %100)",
        ["Settings_AutoCalFrequency"] = "Sıklık",
        ["Settings_AutoCalFreqWeekly"] = "Haftalık",
        ["Settings_AutoCalFreqBiWeekly"] = "2 Haftada Bir",
        ["Settings_AutoCalFreqMonthly"] = "Aylık",
        ["Settings_AutoCalDay"] = "Tercih Edilen Gün",
        ["Settings_AutoCalTime"] = "Tercih Edilen Saat",
        ["Settings_AutoCalTarget"] = "Hedef Deşarj Eşiği (%)",
        ["Settings_AutoCalRunNowBtn"] = "Kalibrasyonu Şimdi Başlat",
        ["Settings_AutoCalSkipNextBtn"] = "Sonrakini Atla",
        ["Settings_AutoCalBadgeOff"] = "Kapalı",
        ["Settings_AutoCalBadgeScheduled"] = "Zamanlandı",
        ["Settings_AutoCalBadgeRunning"] = "Çalışıyor",
        ["Settings_AutoCalBadgeDeferred"] = "Ertelendi",
        ["Settings_AutoCalSummaryFormat"] = "Son kalibrasyon: {0} · Sonraki: {1}",
        ["Settings_AutoCalNever"] = "Hiçbiri",
        ["Settings_AutoCalNone"] = "Yok",
        ["Settings_AutoCalDeferOnBattery"] = "AC adaptör bekleniyor",
        ["Settings_AutoCalDeferThermal"] = "Batarya termal koruması nedeniyle ertelendi",
        ["Settings_AutoCalDeferQuietHours"] = "Sessiz Saatler bitene kadar ertelendi",
        ["Settings_AutoCalDeferBypass"] = "Akıllı şarj bypass etkinken ertelendi",
        ["Settings_AutoCalSkippedMsg"] = "Bir sonraki zamanlanmış batarya kalibrasyonu atlandı.",
        ["Settings_AutoCalStartedMsg"] = "Batarya kalibrasyonu başlatıldı.",
        ["Day_Sunday"] = "Pazar",
        ["Day_Monday"] = "Pazartesi",
        ["Day_Tuesday"] = "Salı",
        ["Day_Wednesday"] = "Çarşamba",
        ["Day_Thursday"] = "Perşembe",
        ["Day_Friday"] = "Cuma",
        ["Day_Saturday"] = "Cumartesi",
        ["Charge_CalPhase_Stabilizing"] = "Sabitleniyor (%100)",
        ["Charge_CalMsg_Stabilizing"] = "Batarya %{0} seviyesine ulaştı. Kapasite okumasının yenilenmesi için kısa süre %100'de tutuluyor.",
        ["Alert_CalStartedTitle"] = "Zamanlanmış Batarya Kalibrasyonu Başladı",
        ["Alert_CalStartedBody"] = "Batarya göstergesini kalibre etmek için şarj sınırları geçici olarak devre dışı bırakıldı.",
        ["Alert_CalUnplugTitle"] = "Batarya Kalibrasyonu: Adaptörü Çıkarın",
        ["Alert_CalUnplugBody"] = "Batarya %100'e ulaştı. %{0} seviyesine inmek için AC adaptörü çıkarın.",
        ["Alert_CalPlugInTitle"] = "Batarya Kalibrasyonu: Adaptörü Takın",
        ["Alert_CalPlugInBody"] = "Hedefe ulaşıldı (%{0}). %100'e doldurmak için AC adaptörü yeniden takın.",
        ["Alert_CalCompletedTitle"] = "Batarya Kalibrasyonu Tamamlandı",
        ["Alert_CalCompletedBody"] = "Sağlık güncellendi ({0}) ve normal şarj koruma sınırları geri yüklendi.",
        ["Tooltip_SettingsUpdateAvailable"] = "Ayarlar · Güncelleme mevcut (v{0})",
        ["Settings_UpdatesSection"] = "Uygulama Güncellemeleri",
        ["Settings_UpdatesDesc"] = "GitHub Releases üzerinden yeni sürümleri denetleyin, SHA-256 doğrulaması yapın ve tek tıkla UAC onayıyla servis ile uygulamayı güncelleyin.",
        ["Settings_AutoCheckUpdates"] = "Başlangıçta güncellemeleri otomatik denetle",
        ["Settings_CheckUpdatesBtn"] = "Güncellemeleri Denetle",
        ["Settings_InstallUpdateBtn"] = "Güncellemeyi İndir ve Kur (UAC)",
        ["Settings_OpenReleaseBtn"] = "GitHub'da Görüntüle",
        ["Settings_UpdateBadgeCurrentFormat"] = "v{0}",
        ["Settings_UpdateBadgeAvailableFormat"] = "Güncelleme: v{0}",
        ["Settings_UpdateBadgeUpToDate"] = "Güncel",
        ["Settings_UpdateChecking"] = "GitHub Releases üzerinden güncellemeler denetleniyor...",
        ["Settings_UpdateUpToDateFormat"] = "En güncel sürümü kullanıyorsunuz (v{0}).",
        ["Settings_UpdateAvailableFormat"] = "v{0} sürümü yayınlandı (kurulu: v{1}).",
        ["Settings_UpdateNoReleases"] = "Henüz yayınlanmış GitHub sürümü bulunamadı (kurulu: v{0}).",
        ["Settings_UpdateCheckFailedFormat"] = "Güncellemeler denetlenemedi: {0}",
        ["Settings_UpdateDownloadingFormat"] = "Güncelleme indiriliyor (%{0:0})... {1}",
        ["Settings_UpdateVerifying"] = "SHA-256 doğrulaması yapılıyor ve paket çıkarılıyor...",
        ["Settings_UpdateUacLaunched"] = "Yönetici kurulum penceresi başlatıldı. Güncellemeyi tamamlamak için kurulum penceresini izleyin.",
        ["Settings_UpdateUacCancelled"] = "Yönetici onayı (UAC) iptal edildi.",
        ["Settings_UpdateInstallFailedFormat"] = "Güncelleme başarısız oldu: {0}",
    };
}
