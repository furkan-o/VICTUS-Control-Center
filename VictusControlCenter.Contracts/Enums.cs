namespace VictusControlCenter.Contracts;

/// <summary>
/// Firmware thermal/power policy identifiers matching OMEN Gaming Hub PerformanceMode.
/// </summary>
public enum OmenPowerMode
{
    Balanced = 0,
    Performance = 1,
    Cool = 2,
    Quiet = 3,
    Extreme = 4,
    Eco = 256
}

/// <summary>
/// Fan thermal control mode matching OMEN ThermalControl.
/// </summary>
public enum OmenThermalMode
{
    Max = 0,
    Auto = 1,
    Manual = 2,
    Quiet = 3
}

/// <summary>
/// Reference temperature sensor used for custom/dynamic fan curves.
/// </summary>
public enum FanReferenceTemp
{
    Cpu = 0,
    Gpu = 1,
    Ir = 2
}

/// <summary>
/// BIOS/GPU MUX graphics mode identifiers.
/// </summary>
public enum GpuMuxMode
{
    Hybrid = 0,
    Discrete = 1,
    Optimus = 2,
    Uma = 3,
    Unknown = 255
}

/// <summary>
/// Keyboard lighting hardware layout detected via BIOS WMI (0x20008 / 0x2B).
/// </summary>
public enum KeyboardLightingType
{
    Normal = 0,
    FourZoneWithNumpad = 1,
    FourZoneWithoutNumpad = 2,
    Rgb = 3,
    OneZoneWithNumpad = 4,
    OneZoneWithoutNumpad = 5,
    Unknown = 255
}

/// <summary>
/// HP BIOS SBCC/GBCC (0x2B) battery charge control mode values.
/// </summary>
public enum BatteryChargeMode : uint
{
    Auto = 0x0000,
    Hold = 0x0300,
    Inhibit = 0x0500
}

/// <summary>
/// Firmware action applied when the limiter pauses/stops (shutdown, sleep, or service stop).
/// </summary>
public enum ChargeStopAction
{
    Auto,
    Inhibit,
    Hold,
    Keep
}

/// <summary>
/// Runtime state reported by the battery charge limiter engine.
/// </summary>
public enum ChargeLimiterState
{
    Charging,
    Limiting,
    ThermalLimiting,
    OnBattery,
    Bypassing
}

/// <summary>
/// Temporary smart bypass mode overriding saved charge thresholds.
/// </summary>
public enum ChargeBypassType
{
    Off,
    Manual,
    UntilFull,
    Timed
}

/// <summary>
/// Active phase of the battery fuel-gauge calibration cycle.
/// </summary>
public enum BatteryCalibrationPhase
{
    Idle,
    ChargingToFull,
    WaitingForUnplug,
    Discharging,
    WaitingForPlugIn,
    RechargingToFull,
    Completed,
    Cancelled,
    Stabilizing
}

/// <summary>
/// Battery calibration workflow mode: unattended top-up to 100% or full guided discharge/recharge cycle.
/// </summary>
public enum BatteryCalibrationMode
{
    TopUp100 = 0,
    FullGuided = 1
}

/// <summary>
/// Recurrence cadence for automatic scheduled battery calibration.
/// </summary>
public enum CalibrationScheduleFrequency
{
    Weekly = 0,
    BiWeekly = 1,
    Monthly = 2
}

/// <summary>
/// Windows Power Plan Processor Performance Boost Mode (SUB_PROCESSOR / PERFBOOSTMODE).
/// </summary>
public enum CpuBoostMode
{
    SystemDefault = -1,
    Disabled = 0,
    Enabled = 1,
    Aggressive = 2,
    EfficientEnabled = 3,
    EfficientAggressive = 4
}

/// <summary>
/// Dynamic/reactive 4-zone and LampArray keyboard lighting effect modes.
/// </summary>
public enum LightingEffectMode
{
    Static = 0,
    TemperatureReactive = 1,
    BatteryLevel = 2,
    Breathing = 3,
    ColorCycle = 4
}

/// <summary>
/// Active CPU throttling condition flags detected from hardware sensors and TCC settings.
/// </summary>
[Flags]
public enum CpuThrottleFlags
{
    None = 0,
    Thermal = 1,
    PowerLimit = 2,
    TccCeiling = 4
}

/// <summary>
/// Detected CPU silicon vendor for gating vendor-specific power and SMU controls.
/// </summary>
public enum CpuVendor
{
    Unknown = 0,
    Intel = 1,
    Amd = 2
}
