using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Named-pipe client communicating with the elevated OMEN Control Center Windows service.
/// </summary>
public sealed class IpcPipeClient
{
    private const int ConnectTimeoutMs = 1500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private volatile bool _isConnected;

    public bool IsConnected => _isConnected;

    public async Task<HardwareCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct = default)
    {
        var resp = await SendAsync(IpcConstants.CommandGetCapabilities, null, ct).ConfigureAwait(false);
        if (resp is not { Success: true } || string.IsNullOrWhiteSpace(resp.PayloadJson))
        {
            return null;
        }

        return JsonSerializer.Deserialize<HardwareCapabilitiesDto>(resp.PayloadJson, JsonOptions);
    }

    public async Task<ServiceStateDto?> GetStateAsync(CancellationToken ct = default)
    {
        var resp = await SendAsync(IpcConstants.CommandGetState, null, ct).ConfigureAwait(false);
        if (resp is not { Success: true } || string.IsNullOrWhiteSpace(resp.PayloadJson))
        {
            return null;
        }

        return JsonSerializer.Deserialize<ServiceStateDto>(resp.PayloadJson, JsonOptions);
    }

    public Task<(bool Success, string? Error)> SetPowerModeAsync(SetPowerModeRequest req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetPowerMode, req, ct);

    public Task<(bool Success, string? Error)> SetIrSensorBypassAsync(bool enabled, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetIrSensorBypass, enabled, ct);

    public Task<(bool Success, string? Error)> SetThermalControlAsync(SetThermalControlRequest req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetThermalControl, req, ct);

    public Task<(bool Success, string? Error)> SetGraphicsModeAsync(SetGraphicsModeRequest req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetGraphicsMode, req, ct);

    public Task<(bool Success, string? Error)> SetFourZoneLightingAsync(SetFourZoneLightingRequest req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetFourZoneLighting, req, ct);

    public Task<(bool Success, string? Error)> SetCpuPowerTuningAsync(SetCpuPowerTuningRequest req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetCpuPowerTuning, req, ct);

    public Task<(bool Success, string? Error)> ResetToDefaultAsync(string scope, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandResetToDefault, scope, ct);

    public async Task<ChargeControlStatusDto?> GetChargeStatusAsync(CancellationToken ct = default)
    {
        var resp = await SendAsync(IpcConstants.CommandGetChargeStatus, null, ct).ConfigureAwait(false);
        if (resp is not { Success: true } || string.IsNullOrWhiteSpace(resp.PayloadJson))
        {
            return null;
        }

        return JsonSerializer.Deserialize<ChargeControlStatusDto>(resp.PayloadJson, JsonOptions);
    }

    public Task<(bool Success, string? Error)> SetChargeConfigAsync(ChargeControlConfigDto req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetChargeConfig, req, ct);

    public Task<(bool Success, string? Error)> SetChargeBypassAsync(ChargeBypassRequestDto req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetChargeBypass, req, ct);

    public Task<(bool Success, string? Error)> SetChargeModeAsync(SetChargeModeRequestDto req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetChargeMode, req, ct);

    public Task<(bool Success, string? Error)> SetBatteryCalibrationAsync(BatteryCalibrationRequestDto req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetBatteryCalibration, req, ct);

    public Task<(bool Success, string? Error)> SetAdaptiveBatteryOptimizerAsync(SetAdaptiveBatteryOptimizerRequestDto req, CancellationToken ct = default)
        => SendCommandAsync(IpcConstants.CommandSetAdaptiveBatteryOptimizer, req, ct);

    public async Task<ChargeDiagnosticsReportDto?> RunChargeDiagnosticsAsync(CancellationToken ct = default)
    {
        var resp = await SendAsync(IpcConstants.CommandRunChargeDiagnostics, null, ct).ConfigureAwait(false);
        if (resp is not { Success: true } || string.IsNullOrWhiteSpace(resp.PayloadJson))
        {
            return null;
        }

        return JsonSerializer.Deserialize<ChargeDiagnosticsReportDto>(resp.PayloadJson, JsonOptions);
    }

    public async Task<DebugCommandResponse> RunDebugCommandAsync(string commandLine, CancellationToken ct = default)
    {
        string json = JsonSerializer.Serialize(new DebugCommandRequest(commandLine), JsonOptions);
        var resp = await SendAsync(IpcConstants.CommandRunDebugCommand, json, ct).ConfigureAwait(false);
        if (resp is null)
        {
            return new DebugCommandResponse(false, string.Empty, "Service pipe is unavailable.");
        }

        if (!string.IsNullOrWhiteSpace(resp.PayloadJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<DebugCommandResponse>(resp.PayloadJson, JsonOptions);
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
        => SendCommandAsync<object?>("InstallOmenLightingDriver", null, ct);

    public Task<(bool Success, string? Error)> RebootSystemAsync(CancellationToken ct = default)
        => SendCommandAsync<object?>("RebootSystem", null, ct);

    private async Task<(bool Success, string? Error)> SendCommandAsync<T>(string command, T payload, CancellationToken ct)
    {
        string? json = payload is null
            ? null
            : payload is string s
                ? s
                : JsonSerializer.Serialize(payload, JsonOptions);

        var resp = await SendAsync(command, json, ct).ConfigureAwait(false);
        return resp is null
            ? (false, AppServiceLocator.Preferences.GetString("Error_ServiceUnreachable"))
            : (resp.Success, resp.Error);
    }

    private async Task<IpcResponse?> SendAsync(string command, string? payloadJson, CancellationToken ct)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(
                ".",
                IpcConstants.PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            await pipe.ConnectAsync(ConnectTimeoutMs, ct).ConfigureAwait(false);
            pipe.ReadMode = PipeTransmissionMode.Message;

            var reqJson = JsonSerializer.Serialize(new IpcRequest(command, payloadJson), JsonOptions);
            byte[] reqBytes = Encoding.UTF8.GetBytes(reqJson);
            await pipe.WriteAsync(reqBytes, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);

            using var ms = new MemoryStream();
            byte[] buffer = new byte[4096];
            do
            {
                int read = await pipe.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                ms.Write(buffer, 0, read);
            }
            while (!pipe.IsMessageComplete);

            string respJson = Encoding.UTF8.GetString(ms.ToArray());
            if (string.IsNullOrWhiteSpace(respJson))
            {
                _isConnected = false;
                return null;
            }

            var response = JsonSerializer.Deserialize<IpcResponse>(respJson, JsonOptions);
            _isConnected = response is not null;
            return response;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            _isConnected = false;
            return null;
        }
    }
}
