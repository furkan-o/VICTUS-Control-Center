namespace VictusControlCenter.Contracts;

/// <summary>
/// IPC endpoint constants shared between the WinUI 3 app and the elevated background service.
/// </summary>
public static class IpcConstants
{
    public const string PipeName = "OmenControlService_IPC";

    public const string CommandGetCapabilities = "GetCapabilities";
    public const string CommandGetState = "GetState";
    public const string CommandSetPowerMode = "SetPowerMode";
    public const string CommandSetThermalControl = "SetThermalControl";
    public const string CommandSetGraphicsMode = "SetGraphicsMode";
    public const string CommandSetFourZoneLighting = "SetFourZoneLighting";
    public const string CommandSetDynamicPower = "SetDynamicPower";
    public const string CommandSetIrSensorBypass = "SetIrSensorBypass";
    public const string CommandResetToDefault = "ResetToDefault";
    public const string CommandGetChargeStatus = "GetChargeStatus";
    public const string CommandSetChargeConfig = "SetChargeConfig";
    public const string CommandSetChargeBypass = "SetChargeBypass";
    public const string CommandSetChargeMode = "SetChargeMode";
    public const string CommandSetBatteryCalibration = "SetBatteryCalibration";
    public const string CommandSetAdaptiveBatteryOptimizer = "SetAdaptiveBatteryOptimizer";
    public const string CommandRunChargeDiagnostics = "RunChargeDiagnostics";
    public const string CommandRunDebugCommand = "RunDebugCommand";
    public const string CommandSetCpuPowerTuning = "SetCpuPowerTuning";
}

public sealed record DebugCommandRequest(string CommandLine);

public sealed record DebugCommandResponse(bool Success, string Output, string? Error = null);

/// <summary>
/// Envelope sent over the named pipe from client to service.
/// </summary>
public sealed record IpcRequest(string Command, string? PayloadJson = null);

/// <summary>
/// Envelope returned over the named pipe from service to client.
/// </summary>
public sealed record IpcResponse(bool Success, string? Error = null, string? PayloadJson = null);

/// <summary>
/// Static and detected hardware capabilities reported by the elevated control service.
/// </summary>
public sealed class HardwareCapabilitiesDto
{
    public string SystemId { get; set; } = string.Empty;
    public string SystemSku { get; set; } = string.Empty;
    public string SystemModel { get; set; } = string.Empty;
    public string ModelName { get; set; } = string.Empty;
    public string CpuName { get; set; } = string.Empty;
    public List<string> GpuNames { get; set; } = [];
    public int NumFans { get; set; }
    public int ThermalPolicyVersion { get; set; }
    public bool Is3Fan { get; set; }
    public List<OmenPowerMode> SupportedPowerModes { get; set; } = [];
    public List<GpuMuxMode> SupportedGpuModes { get; set; } = [];
    public bool GpuSwitchNeedsReboot { get; set; }
    public KeyboardLightingType KeyboardType { get; set; } = KeyboardLightingType.Unknown;
    public bool SupportsFourZoneWmi { get; set; }
    public bool OmenLightingDriverInstalled { get; set; }
    public int LampArrayDeviceCount { get; set; }
}

/// <summary>
/// Live telemetry, thermal/power configuration, and lighting state snapshot.
/// </summary>
public sealed class ServiceStateDto
{
    public OmenPowerMode PowerMode { get; set; } = OmenPowerMode.Balanced;
    public OmenThermalMode ThermalMode { get; set; } = OmenThermalMode.Auto;
    public int ManualFanPercent { get; set; } = 50;
    public bool IndependentFanControl { get; set; }
    public int ManualFan2Percent { get; set; } = 50;
    public bool DynamicFanCurveEnabled { get; set; }
    public FanReferenceTemp ReferenceTemp { get; set; } = FanReferenceTemp.Cpu;
    public FanCurveTableDto CustomFanCurve { get; set; } = new();
    public bool DynamicPowerEnabled { get; set; }
    public bool BypassIrSensor { get; set; }
    public bool AutoEcoOnBattery { get; set; }
    public bool AutoPerformanceOnGame { get; set; }
    public bool Win11PowerModeSync { get; set; } = true;
    public List<int> CurrentFanRpms { get; set; } = [];
    public List<FanTableLevelDto> FanTableLevels { get; set; } = [];
    public double? CpuTempC { get; set; }
    public double? GpuTempC { get; set; }
    public double? IgpuTempC { get; set; }
    public double? IgpuLoadPercent { get; set; }
    public double? DgpuLoadPercent { get; set; }
    public double? IrTempC { get; set; }
    public double? AmbientTempC { get; set; }
    public string? CpuTempSource { get; set; }
    public List<CpuCoreTempDto> CpuCoreTemps { get; set; } = [];
    public GpuMuxMode CurrentGpuMuxMode { get; set; } = GpuMuxMode.Unknown;
    public bool PendingRebootForMux { get; set; }
    public bool FourZoneEnabled { get; set; }
    public int FourZoneBrightness { get; set; } = 100;
    public List<uint> FourZoneColors { get; set; } = [];
    public CpuBoostMode CpuBoostMode { get; set; } = CpuBoostMode.SystemDefault;
    public int MaxCpuStateOnBatteryPercent { get; set; } = 100;
    public bool CustomPowerLimitsEnabled { get; set; }
    public int Pl1Watts { get; set; } = 55;
    public int Pl2Watts { get; set; } = 90;
    public int TccOffsetC { get; set; }
    public int? EffectivePl1Watts { get; set; }
    public string? LastWmiError { get; set; }
}

/// <summary>
/// Request payload to configure Windows Processor Boost Mode and battery max CPU state.
/// </summary>
public sealed class SetCpuPowerTuningRequest
{
    public CpuBoostMode CpuBoostMode { get; set; } = CpuBoostMode.SystemDefault;
    public int MaxCpuStateOnBatteryPercent { get; set; } = 100;
    public bool? CustomPowerLimitsEnabled { get; set; }
    public int? Pl1Watts { get; set; }
    public int? Pl2Watts { get; set; }
    public int? TccOffsetC { get; set; }
}

/// <summary>
/// Request payload to switch OMEN power mode and optional automation flags.
/// </summary>
public sealed class SetPowerModeRequest
{
    public OmenPowerMode PowerMode { get; set; } = OmenPowerMode.Balanced;
    public bool? DynamicPowerEnabled { get; set; }
    public bool? BypassIrSensor { get; set; }
    public bool? AutoEcoOnBattery { get; set; }
    public bool? AutoPerformanceOnGame { get; set; }
    public bool? Win11PowerModeSync { get; set; }
}

/// <summary>
/// Request payload to apply thermal fan mode, manual slider percentage, or custom fan curve.
/// </summary>
public sealed class SetThermalControlRequest
{
    public OmenThermalMode ThermalMode { get; set; } = OmenThermalMode.Auto;
    public int ManualFanPercent { get; set; } = 50;
    public bool IndependentFanControl { get; set; }
    public int ManualFan2Percent { get; set; } = 50;
    public bool DynamicFanCurveEnabled { get; set; }
    public FanReferenceTemp ReferenceTemp { get; set; } = FanReferenceTemp.Cpu;
    public bool? BypassIrSensor { get; set; }
    public FanCurveTableDto? CustomFanCurve { get; set; }
}

/// <summary>
/// Request payload to switch GPU MUX mode.
/// </summary>
public sealed class SetGraphicsModeRequest
{
    public GpuMuxMode Mode { get; set; } = GpuMuxMode.Hybrid;
}

/// <summary>
/// Request payload to configure 4-zone WMI keyboard lighting when Dynamic Lighting is off.
/// </summary>
public sealed class SetFourZoneLightingRequest
{
    public bool Enabled { get; set; } = true;
    public int Brightness { get; set; } = 100;
    public List<uint> ZoneColors { get; set; } = [];
}

/// <summary>
/// Single temperature-to-fan-speed point on a custom fan curve.
/// </summary>
public sealed record FanCurvePointDto(int TemperatureC, int SpeedKrpm);

public sealed record CpuCoreTempDto(string Name, double TempC);

/// <summary>
/// Per-sensor custom fan curve points matching OMEN SwFanControlCustomFanCurve.
/// </summary>
public sealed class FanCurveTableDto
{
    public List<FanCurvePointDto> CpuPoints { get; set; } = [];
    public List<FanCurvePointDto> GpuPoints { get; set; } = [];
    public List<FanCurvePointDto> IrPoints { get; set; } = [];
}

/// <summary>
/// Single discrete entry parsed from BIOS WMI GetFanTable (0x20008 / 0x2F).
/// </summary>
public sealed class FanTableLevelDto
{
    public int LevelIndex { get; set; }
    public List<int> FanRpms { get; set; } = [];
    public int NoiseDb { get; set; }
}

/// <summary>
/// Persisted configuration for HP BIOS battery charge threshold limiting and thermal guard.
/// </summary>
public sealed class ChargeControlConfigDto
{
    public byte StopThreshold { get; set; } = 80;
    public byte StartThreshold { get; set; } = 70;
    public uint IntervalSeconds { get; set; } = 30;
    public BatteryChargeMode RunMode { get; set; } = BatteryChargeMode.Inhibit;
    public ChargeStopAction OffMode { get; set; } = ChargeStopAction.Hold;
    public byte OffMin { get; set; } = 40;
    public ChargeStopAction StopMode { get; set; } = ChargeStopAction.Auto;
    public bool ThermalGuardEnabled { get; set; } = true;
    public double ThermalGuardThresholdC { get; set; } = 35.0;
}

/// <summary>
/// Request payload to enable/disable temporary smart bypass.
/// </summary>
public sealed class ChargeBypassRequestDto
{
    public ChargeBypassType BypassType { get; set; } = ChargeBypassType.Off;
    public int? Minutes { get; set; }
}

/// <summary>
/// Request payload to directly write a firmware charge control mode (SBCC 0x2B).
/// </summary>
public sealed class SetChargeModeRequestDto
{
    public BatteryChargeMode Mode { get; set; } = BatteryChargeMode.Auto;
}

/// <summary>
/// Request payload to enable or disable HP Adaptive Battery Optimizer in BIOS via WMI.
/// </summary>
public sealed class SetAdaptiveBatteryOptimizerRequestDto
{
    public bool Enabled { get; set; }
}

/// <summary>
/// Request payload to start or cancel the guided battery fuel-gauge calibration cycle.
/// </summary>
public sealed class BatteryCalibrationRequestDto
{
    public bool Start { get; set; }
    public byte TargetDischargePercent { get; set; } = 10;
}

/// <summary>
/// Live progress and before/after capacity telemetry for battery calibration.
/// </summary>
public sealed class BatteryCalibrationStatusDto
{
    public BatteryCalibrationPhase Phase { get; set; } = BatteryCalibrationPhase.Idle;
    public byte TargetDischargePercent { get; set; } = 10;
    public uint? InitialFullChargeMwh { get; set; }
    public double? InitialHealthPercent { get; set; }
    public uint? FinalFullChargeMwh { get; set; }
    public double? FinalHealthPercent { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public string StatusMessage { get; set; } = string.Empty;
}

/// <summary>
/// Full live battery telemetry, BIOS charge control status, and adaptive battery optimizer snapshot.
/// </summary>
public sealed class ChargeControlStatusDto
{
    public ChargeControlConfigDto Config { get; set; } = new();
    public byte CapacityPercent { get; set; }
    public bool OnAc { get; set; }
    public bool IsCharging { get; set; }
    public bool IsDischarging { get; set; }
    public uint? VoltageMv { get; set; }
    public double? RateMw { get; set; }
    public uint? RemainingCapacityMwh { get; set; }
    public uint? FullChargeCapacityMwh { get; set; }
    public uint? DesignCapacityMwh { get; set; }
    public double? HealthPercent { get; set; }
    public double? TemperatureC { get; set; }
    public ulong? CycleCount { get; set; }
    public string? BatteryPackName { get; set; }
    public byte ReportedModeCode { get; set; } = 0xFF;
    public string ReportedModeName { get; set; } = "unknown";
    public ChargeLimiterState LimiterState { get; set; } = ChargeLimiterState.OnBattery;
    public bool? AboEnabled { get; set; }
    public bool? AboActivated { get; set; }
    public bool BypassActive { get; set; }
    public ChargeBypassType BypassMode { get; set; } = ChargeBypassType.Off;
    public int? BypassRemainingMinutes { get; set; }
    public bool WmiSupported { get; set; }
    public string? LastError { get; set; }
    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
    public BatteryCalibrationStatusDto Calibration { get; set; } = new();
}

/// <summary>
/// Single diagnostic probe check row returned to the Charge Control debug terminal.
/// </summary>
public sealed class ChargeDiagnosticItemDto
{
    public bool Passed { get; set; }
    public bool IsWarning { get; set; }
    public string Category { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
}

/// <summary>
/// Full elevated hardware, WMI, ABO, and service diagnostics report.
/// </summary>
public sealed class ChargeDiagnosticsReportDto
{
    public string ServiceStatus { get; set; } = "Unknown";
    public string LegacyServiceStatus { get; set; } = "NotInstalled";
    public bool LegacyServiceConflict { get; set; }
    public string GbccRawHex { get; set; } = string.Empty;
    public string GbtiRawHex { get; set; } = string.Empty;
    public List<string> AboRawEntries { get; set; } = [];
    public List<ChargeDiagnosticItemDto> Items { get; set; } = [];
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
}
