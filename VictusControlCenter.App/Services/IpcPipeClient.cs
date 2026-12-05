using System.Buffers;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Named-pipe client communicating with the elevated Victus Control Center Windows service.
/// </summary>
public sealed class IpcPipeClient
{
    private const int ConnectTimeoutMs = 1500;

    private volatile bool _isConnected;

    public bool IsConnected => _isConnected;

    public Task<HardwareCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct = default)
        => SendQueryAsync(IpcConstants.CommandGetCapabilities, null, IpcJsonContext.Default.HardwareCapabilitiesDto, ct);

    public Task<ServiceStateDto?> GetStateAsync(CancellationToken ct = default)
        => SendQueryAsync(IpcConstants.CommandGetState, null, IpcJsonContext.Default.ServiceStateDto, ct);

    public Task<DashboardSnapshotDto?> GetDashboardSnapshotAsync(CancellationToken ct = default)
        => SendQueryAsync(IpcConstants.CommandGetDashboardSnapshot, null, IpcJsonContext.Default.DashboardSnapshotDto, ct);

    public Task<(bool Success, string? Error)> SetPowerModeAsync(SetPowerModeRequest req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetPowerMode, req, IpcJsonContext.Default.SetPowerModeRequest, ct);

    public Task<(bool Success, string? Error)> SetDynamicPowerAsync(bool enabled, CancellationToken ct = default)
        => SendBoolCommandAsync(IpcConstants.CommandSetDynamicPower, enabled, ct);

    public Task<(bool Success, string? Error)> SetIrSensorBypassAsync(bool enabled, CancellationToken ct = default)
        => SendBoolCommandAsync(IpcConstants.CommandSetIrSensorBypass, enabled, ct);

    public Task<(bool Success, string? Error)> SetThermalControlAsync(SetThermalControlRequest req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetThermalControl, req, IpcJsonContext.Default.SetThermalControlRequest, ct);

    public Task<(bool Success, string? Error)> StartFanPurgeAsync(int durationSeconds = 60, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandStartFanPurge, new StartFanPurgeRequest(durationSeconds), IpcJsonContext.Default.StartFanPurgeRequest, ct);

    public Task<(bool Success, string? Error)> StopFanPurgeAsync(bool restorePreviousMode = true, CancellationToken ct = default)
        => SendBoolCommandAsync(IpcConstants.CommandStopFanPurge, restorePreviousMode, ct);

    public Task<(bool Success, string? Error)> SetUserSessionStateAsync(bool isFullscreenActive, bool isUserIdle, CancellationToken ct = default)
        => SendCommandAsync(
            IpcConstants.CommandSetUserSessionState,
            new UserSessionStateRequest(isFullscreenActive, isUserIdle),
            IpcJsonContext.Default.UserSessionStateRequest,
            ct);

    public Task<(bool Success, string? Error)> SetGraphicsModeAsync(SetGraphicsModeRequest req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetGraphicsMode, req, IpcJsonContext.Default.SetGraphicsModeRequest, ct);

    public Task<GpuTuningStatusDto?> GetGpuTuningAsync(bool forceWake = false, CancellationToken ct = default)
        => SendQueryAsync(IpcConstants.CommandGetGpuTuning, forceWake ? "true" : "false", IpcJsonContext.Default.GpuTuningStatusDto, ct);

    public Task<(bool Success, string? Error, GpuTuningStatusDto? Status)> SetGpuTuningAsync(SetGpuTuningRequest req, CancellationToken ct = default)
        => SendCommandWithResultAsync(
            IpcConstants.CommandSetGpuTuning,
            req,
            IpcJsonContext.Default.SetGpuTuningRequest,
            IpcJsonContext.Default.GpuTuningStatusDto,
            ct);

    public Task<List<DgpuProcessDto>?> GetDgpuProcessesAsync(CancellationToken ct = default)
        => SendQueryAsync(IpcConstants.CommandGetDgpuProcesses, null, IpcJsonContext.Default.ListDgpuProcessDto, ct);

    public Task<List<BiosToggleItemDto>?> GetBiosTogglesAsync(bool forceRefresh = false, CancellationToken ct = default)
        => SendQueryAsync(IpcConstants.CommandGetBiosToggles, forceRefresh ? "true" : "false", IpcJsonContext.Default.ListBiosToggleItemDto, ct);

    public Task<(bool Success, string? Error, List<BiosToggleItemDto>? Items)> SetBiosToggleAsync(SetBiosToggleRequest req, CancellationToken ct = default)
        => SendCommandWithResultAsync(
            IpcConstants.CommandSetBiosToggle,
            req,
            IpcJsonContext.Default.SetBiosToggleRequest,
            IpcJsonContext.Default.ListBiosToggleItemDto,
            ct);

    public Task<(bool Success, string? Error)> SetFourZoneLightingAsync(SetFourZoneLightingRequest req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetFourZoneLighting, req, IpcJsonContext.Default.SetFourZoneLightingRequest, ct);

    public Task<(bool Success, string? Error)> SetLightingIdlePauseAsync(bool paused, CancellationToken ct = default)
        => SendBoolCommandAsync(IpcConstants.CommandSetLightingIdlePause, paused, ct);

    public Task<(bool Success, string? Error)> SetCpuPowerTuningAsync(SetCpuPowerTuningRequest req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetCpuPowerTuning, req, IpcJsonContext.Default.SetCpuPowerTuningRequest, ct);

    public Task<(bool Success, string? Error)> ResetToDefaultAsync(string scope, CancellationToken ct = default)
        => SendRawCommandAsync(IpcConstants.CommandResetToDefault, scope, ct);

    public Task<ChargeControlStatusDto?> GetChargeStatusAsync(CancellationToken ct = default)
        => SendQueryAsync(IpcConstants.CommandGetChargeStatus, null, IpcJsonContext.Default.ChargeControlStatusDto, ct);

    public Task<List<BatteryHealthHistoryEntryDto>?> GetBatteryHistoryAsync(CancellationToken ct = default)
        => SendQueryAsync(IpcConstants.CommandGetBatteryHistory, null, IpcJsonContext.Default.ListBatteryHealthHistoryEntryDto, ct);

    public Task<(bool Success, string? Error)> SetChargeConfigAsync(ChargeControlConfigDto req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetChargeConfig, req, IpcJsonContext.Default.ChargeControlConfigDto, ct);

    public Task<(bool Success, string? Error)> SetChargeBypassAsync(ChargeBypassRequestDto req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetChargeBypass, req, IpcJsonContext.Default.ChargeBypassRequestDto, ct);

    public Task<(bool Success, string? Error)> SetChargeModeAsync(SetChargeModeRequestDto req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetChargeMode, req, IpcJsonContext.Default.SetChargeModeRequestDto, ct);

    public Task<(bool Success, string? Error)> SetBatteryCalibrationAsync(BatteryCalibrationRequestDto req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetBatteryCalibration, req, IpcJsonContext.Default.BatteryCalibrationRequestDto, ct);

    public Task<(bool Success, string? Error)> SetAdaptiveBatteryOptimizerAsync(SetAdaptiveBatteryOptimizerRequestDto req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetAdaptiveBatteryOptimizer, req, IpcJsonContext.Default.SetAdaptiveBatteryOptimizerRequestDto, ct);

    public Task<ChargeDiagnosticsReportDto?> RunChargeDiagnosticsAsync(CancellationToken ct = default)
        => SendQueryAsync(IpcConstants.CommandRunChargeDiagnostics, null, IpcJsonContext.Default.ChargeDiagnosticsReportDto, ct);

    public async Task<DebugCommandResponse> RunDebugCommandAsync(string commandLine, CancellationToken ct = default)
    {
        string json = JsonSerializer.Serialize(new DebugCommandRequest(commandLine), IpcJsonContext.Default.DebugCommandRequest);
        var resp = await SendAsync(IpcConstants.CommandRunDebugCommand, json, ct).ConfigureAwait(false);
        if (resp is null)
        {
            return new DebugCommandResponse(false, string.Empty, "Service pipe is unavailable.");
        }

        if (!string.IsNullOrWhiteSpace(resp.PayloadJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize(resp.PayloadJson, IpcJsonContext.Default.DebugCommandResponse);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
            catch
            {
                // Fall back to top-level IpcResponse error.
            }
        }

        return new DebugCommandResponse(resp.Success, string.Empty, resp.Error);
    }

    public Task<(bool Success, string? Error)> InstallOmenLightingDriverAsync(CancellationToken ct = default)
        => SendRawCommandAsync(IpcConstants.CommandInstallOmenLightingDriver, null, ct);

    public Task<(bool Success, string? Error)> RebootSystemAsync(CancellationToken ct = default)
        => SendRawCommandAsync(IpcConstants.CommandRebootSystem, null, ct);

    public Task<(bool Success, string? Error)> SetQuietHoursAsync(QuietHoursConfigDto req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetQuietHours, req, IpcJsonContext.Default.QuietHoursConfigDto, ct);

    private async Task<TResult?> SendQueryAsync<TResult>(
        string command,
        string? payloadJson,
        JsonTypeInfo<TResult> responseTypeInfo,
        CancellationToken ct)
    {
        var resp = await SendAsync(command, payloadJson, ct).ConfigureAwait(false);
        if (resp is not { Success: true } || string.IsNullOrWhiteSpace(resp.PayloadJson))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize(resp.PayloadJson, responseTypeInfo);
        }
        catch
        {
            return default;
        }
    }

    private Task<(bool Success, string? Error)> SendCommandAsync<TPayload>(
        string command,
        TPayload payload,
        JsonTypeInfo<TPayload> typeInfo,
        CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(payload, typeInfo);
        return SendRawCommandAsync(command, json, ct);
    }

    private Task<(bool Success, string? Error)> SendBoolCommandAsync(string command, bool value, CancellationToken ct)
        => SendRawCommandAsync(command, value ? "true" : "false", ct);

    private async Task<(bool Success, string? Error)> SendRawCommandAsync(string command, string? payloadJson, CancellationToken ct)
    {
        var resp = await SendAsync(command, payloadJson, ct).ConfigureAwait(false);
        return resp is null
            ? (false, AppServiceLocator.Preferences.GetString("Error_ServiceUnreachable"))
            : (resp.Success, resp.Error);
    }

    private async Task<(bool Success, string? Error, TResult? Result)> SendCommandWithResultAsync<TPayload, TResult>(
        string command,
        TPayload payload,
        JsonTypeInfo<TPayload> requestTypeInfo,
        JsonTypeInfo<TResult> responseTypeInfo,
        CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(payload, requestTypeInfo);
        var resp = await SendAsync(command, json, ct).ConfigureAwait(false);
        if (resp is null)
        {
            return (false, AppServiceLocator.Preferences.GetString("Error_ServiceUnreachable"), default);
        }

        TResult? result = default;
        if (!string.IsNullOrWhiteSpace(resp.PayloadJson))
        {
            try
            {
                result = JsonSerializer.Deserialize(resp.PayloadJson, responseTypeInfo);
            }
            catch
            {
                result = default;
            }
        }

        return (resp.Success, resp.Error, result);
    }

    private async Task<IpcResponse?> SendAsync(string command, string? payloadJson, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            using var pipe = new NamedPipeClientStream(
                ".",
                IpcConstants.PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            CancellationToken ioCt = timeoutCts.Token;

            await pipe.ConnectAsync(ConnectTimeoutMs, ioCt).ConfigureAwait(false);
            pipe.ReadMode = PipeTransmissionMode.Message;

            string reqJson = JsonSerializer.Serialize(new IpcRequest(command, payloadJson), IpcJsonContext.Default.IpcRequest);
            byte[] reqBytes = Encoding.UTF8.GetBytes(reqJson);
            await pipe.WriteAsync(reqBytes, ioCt).ConfigureAwait(false);
            await pipe.FlushAsync(ioCt).ConfigureAwait(false);

            const int MaxResponseBytes = 4 * 1024 * 1024;
            using var ms = new MemoryStream();
            do
            {
                int read = await pipe.ReadAsync(buffer.AsMemory(), ioCt).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                if (ms.Length + read > MaxResponseBytes)
                {
                    _isConnected = false;
                    return null;
                }

                ms.Write(buffer, 0, read);
            }
            while (!pipe.IsMessageComplete);

            string respJson = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            if (string.IsNullOrWhiteSpace(respJson))
            {
                _isConnected = false;
                return null;
            }

            var response = JsonSerializer.Deserialize(respJson, IpcJsonContext.Default.IpcResponse);
            _isConnected = response is not null;
            return response;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _isConnected = false;
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
