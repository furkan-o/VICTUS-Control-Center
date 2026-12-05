using System.Text.Json.Serialization;

namespace VictusControlCenter.Contracts;

/// <summary>
/// Source-generated System.Text.Json context eliminating runtime reflection across Named Pipe IPC.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(DebugCommandRequest))]
[JsonSerializable(typeof(DebugCommandResponse))]
[JsonSerializable(typeof(HardwareCapabilitiesDto))]
[JsonSerializable(typeof(ServiceStateDto))]
[JsonSerializable(typeof(DashboardSnapshotDto))]
[JsonSerializable(typeof(SetCpuPowerTuningRequest))]
[JsonSerializable(typeof(SetPowerModeRequest))]
[JsonSerializable(typeof(SetThermalControlRequest))]
[JsonSerializable(typeof(SetGraphicsModeRequest))]
[JsonSerializable(typeof(SetFourZoneLightingRequest))]
[JsonSerializable(typeof(FanCurvePointDto))]
[JsonSerializable(typeof(CpuCoreTempDto))]
[JsonSerializable(typeof(FanCurveTableDto))]
[JsonSerializable(typeof(FanTableLevelDto))]
[JsonSerializable(typeof(StorageHealthDto))]
[JsonSerializable(typeof(ChargeControlConfigDto))]
[JsonSerializable(typeof(AutoCalibrationScheduleDto))]
[JsonSerializable(typeof(ChargeBypassRequestDto))]
[JsonSerializable(typeof(SetChargeModeRequestDto))]
[JsonSerializable(typeof(SetAdaptiveBatteryOptimizerRequestDto))]
[JsonSerializable(typeof(BatteryCalibrationRequestDto))]
[JsonSerializable(typeof(BatteryCalibrationStatusDto))]
[JsonSerializable(typeof(ChargeControlStatusDto))]
[JsonSerializable(typeof(ChargeDiagnosticItemDto))]
[JsonSerializable(typeof(ChargeDiagnosticsReportDto))]
[JsonSerializable(typeof(StartFanPurgeRequest))]
[JsonSerializable(typeof(UserSessionStateRequest))]
[JsonSerializable(typeof(GpuTuningStatusDto))]
[JsonSerializable(typeof(SetGpuTuningRequest))]
[JsonSerializable(typeof(DgpuProcessDto))]
[JsonSerializable(typeof(List<DgpuProcessDto>))]
[JsonSerializable(typeof(BiosToggleItemDto))]
[JsonSerializable(typeof(List<BiosToggleItemDto>))]
[JsonSerializable(typeof(SetBiosToggleRequest))]
[JsonSerializable(typeof(BatteryHealthHistoryEntryDto))]
[JsonSerializable(typeof(List<BatteryHealthHistoryEntryDto>))]
[JsonSerializable(typeof(UserProfilePresetDto))]
[JsonSerializable(typeof(List<UserProfilePresetDto>))]
[JsonSerializable(typeof(QuietHoursConfigDto))]
public sealed partial class IpcJsonContext : JsonSerializerContext
{
}
