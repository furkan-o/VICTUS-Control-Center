using System.Text.Json;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

/// <summary>
/// Persisted backend settings stored under %ProgramData%\VictusControlCenter\service-settings.json.
/// </summary>
public sealed class PersistedServiceSettings
{
    public OmenPowerMode PowerMode { get; set; } = OmenPowerMode.Balanced;
    public OmenThermalMode ThermalMode { get; set; } = OmenThermalMode.Auto;
    public int ManualFanPercent { get; set; } = 50;
    public bool IndependentFanControl { get; set; }
    public int ManualFan2Percent { get; set; } = 50;
    public bool DynamicFanCurveEnabled { get; set; }
    public FanReferenceTemp ReferenceTemp { get; set; } = FanReferenceTemp.Cpu;
    public FanCurveTableDto? CustomFanCurve { get; set; }
    public bool DynamicPowerEnabled { get; set; }
    public bool BypassIrSensor { get; set; }
    public bool AutoEcoOnBattery { get; set; }
    public bool AutoPerformanceOnGame { get; set; }
    public bool Win11PowerModeSync { get; set; } = true;
    public bool FourZoneEnabled { get; set; } = true;
    public int FourZoneBrightness { get; set; } = 100;
    public List<uint> FourZoneColors { get; set; } = [];
    public CpuBoostMode CpuBoostMode { get; set; } = CpuBoostMode.SystemDefault;
    public int MaxCpuStateOnBatteryPercent { get; set; } = 100;
    public bool CustomPowerLimitsEnabled { get; set; }
    public int Pl1Watts { get; set; } = 55;
    public int Pl2Watts { get; set; } = 90;
    public int TccOffsetC { get; set; }
    public bool RyzenTuningEnabled { get; set; }
    public int RyzenStapmWatts { get; set; } = 45;
    public int RyzenFastPptWatts { get; set; } = 65;
    public int RyzenSlowPptWatts { get; set; } = 54;
    public int RyzenTctlTempC { get; set; } = 95;
    public int RyzenCurveOptimizerAllCore { get; set; }
    public QuietHoursConfigDto QuietHours { get; set; } = new();
    public int ZeroRpmTempC { get; set; }
    public int FanHysteresisC { get; set; } = 2;
    public double EwmaRampUp { get; set; } = 0.40;
    public double EwmaRampDown { get; set; } = 0.30;
    public LightingEffectMode LightingEffect { get; set; } = LightingEffectMode.Static;
    public int LightingEffectSpeed { get; set; } = 50;
    public bool SeparateAcBatteryBrightness { get; set; }
    public int AcBrightness { get; set; } = 100;
    public int BatteryBrightness { get; set; } = 50;
    public bool AutoOffLightingOnLowBattery { get; set; }
    public int LowBatteryLightingThresholdPercent { get; set; } = 20;
    public int GpuCoreOffsetMhz { get; set; }
    public int GpuMemOffsetMhz { get; set; }
    public int? GpuPowerLimitWatts { get; set; }
    public GpuMuxMode? PendingMuxTarget { get; set; }
    public DateTime? PendingMuxChangedBootUtc { get; set; }
    public ChargeControlConfigDto? ChargeConfig { get; set; }
}

/// <summary>
/// Thread-safe JSON file store for service settings in ProgramData.
/// </summary>
public sealed class ServiceSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _lock = new();
    private readonly string _settingsPath;
    private readonly string? _legacySettingsPath;

    public ServiceSettingsStore(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            _settingsPath = customPath;
        }
        else
        {
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            _settingsPath = Path.Combine(programData, "VictusControlCenter", "service-settings.json");
            _legacySettingsPath = Path.Combine(programData, "OmenControlCenter", "service-settings.json");
        }
    }

    public PersistedServiceSettings Load() => Load(out _);

    public PersistedServiceSettings Load(out bool isFirstRun)
    {
        lock (_lock)
        {
            isFirstRun = false;
            try
            {
                string readPath = _settingsPath;
                if (!File.Exists(_settingsPath) && !string.IsNullOrEmpty(_legacySettingsPath) && File.Exists(_legacySettingsPath))
                {
                    try
                    {
                        string? dir = Path.GetDirectoryName(_settingsPath);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            Directory.CreateDirectory(dir);
                        }
                        File.Copy(_legacySettingsPath, _settingsPath, overwrite: false);
                    }
                    catch
                    {
                        readPath = _legacySettingsPath;
                    }
                }

                if (!File.Exists(readPath))
                {
                    isFirstRun = true;
                    return new PersistedServiceSettings();
                }

                string json = File.ReadAllText(readPath);
                return JsonSerializer.Deserialize<PersistedServiceSettings>(json, JsonOptions)
                    ?? new PersistedServiceSettings();
            }
            catch
            {
                return new PersistedServiceSettings();
            }
        }
    }

    public void Save(PersistedServiceSettings settings)
    {
        lock (_lock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_settingsPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonSerializer.Serialize(settings, JsonOptions);
                string tempPath = _settingsPath + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _settingsPath, overwrite: true);
            }
            catch
            {
                // Avoid crashing service loop on transient disk issues.
            }
        }
    }
}
