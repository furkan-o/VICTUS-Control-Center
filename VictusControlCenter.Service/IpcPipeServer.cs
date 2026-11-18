using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

/// <summary>
/// Asynchronous Named Pipe server allowing standard-user WinUI 3 MSIX clients to access LocalSystem hardware control.
/// </summary>
public sealed class IpcPipeServer : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ThermalAndPowerEngine _engine;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    public IpcPipeServer(ThermalAndPowerEngine engine)
    {
        _engine = engine;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token), _cts.Token);
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
            _acceptTask?.Wait(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Ignore cancellation errors on shutdown.
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        PipeSecurity security = CreatePipeSecurity();

        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    IpcConstants.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Message,
                    PipeOptions.Asynchronous,
                    inBufferSize: 0,
                    outBufferSize: 0,
                    security);

                await server.WaitForConnectionAsync(ct);
                NamedPipeServerStream connectedPipe = server;
                server = null;
                _ = Task.Run(() => HandleClientAsync(connectedPipe, ct), ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                await Task.Delay(250, ct);
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                string requestJson = await ReadMessageAsync(pipe, ct);
                if (string.IsNullOrWhiteSpace(requestJson))
                {
                    return;
                }

                IpcRequest? request = JsonSerializer.Deserialize<IpcRequest>(requestJson, JsonOptions);
                IpcResponse response = request is null
                    ? new IpcResponse(false, "Malformed IPC request.")
                    : DispatchCommand(request);

                byte[] responseBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, JsonOptions));
                await pipe.WriteAsync(responseBytes, ct);
                await pipe.FlushAsync(ct);
            }
            catch
            {
                // Ignore disconnected/cancelled client pipes.
            }
        }
    }

    private IpcResponse DispatchCommand(IpcRequest request)
    {
        try
        {
            switch (request.Command)
            {
                case IpcConstants.CommandGetCapabilities:
                {
                    HardwareCapabilitiesDto caps = _engine.GetCapabilities();
                    return new IpcResponse(true, null, JsonSerializer.Serialize(caps, JsonOptions));
                }

                case IpcConstants.CommandGetState:
                {
                    ServiceStateDto state = _engine.GetState();
                    return new IpcResponse(true, null, JsonSerializer.Serialize(state, JsonOptions));
                }

                case IpcConstants.CommandSetPowerMode:
                {
                    var req = DeserializePayload<SetPowerModeRequest>(request.PayloadJson);
                    if (req is null) return new IpcResponse(false, "Invalid SetPowerMode payload.");
                    var (ok, err) = _engine.SetPowerMode(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetDynamicPower:
                {
                    bool enabled = false;
                    if (!string.IsNullOrWhiteSpace(request.PayloadJson))
                    {
                        string trimmed = request.PayloadJson.Trim();
                        if (bool.TryParse(trimmed, out bool parsedBool))
                        {
                            enabled = parsedBool;
                        }
                        else
                        {
                            var powerReq = DeserializePayload<SetPowerModeRequest>(trimmed);
                            if (powerReq?.DynamicPowerEnabled is not null)
                            {
                                enabled = powerReq.DynamicPowerEnabled.Value;
                            }
                        }
                    }

                    var (ok, err) = _engine.SetDynamicPower(enabled);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetIrSensorBypass:
                {
                    bool enabled = false;
                    if (!string.IsNullOrWhiteSpace(request.PayloadJson))
                    {
                        string trimmed = request.PayloadJson.Trim();
                        if (bool.TryParse(trimmed, out bool parsedBool))
                        {
                            enabled = parsedBool;
                        }
                        else
                        {
                            var powerReq = DeserializePayload<SetPowerModeRequest>(trimmed);
                            if (powerReq?.BypassIrSensor is not null)
                            {
                                enabled = powerReq.BypassIrSensor.Value;
                            }
                        }
                    }

                    var (ok, err) = _engine.SetIrSensorBypass(enabled);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetThermalControl:
                {
                    var req = DeserializePayload<SetThermalControlRequest>(request.PayloadJson);
                    if (req is null) return new IpcResponse(false, "Invalid SetThermalControl payload.");
                    var (ok, err) = _engine.SetThermalControl(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetGraphicsMode:
                {
                    var req = DeserializePayload<SetGraphicsModeRequest>(request.PayloadJson);
                    if (req is null) return new IpcResponse(false, "Invalid SetGraphicsMode payload.");
                    var (ok, err) = _engine.SetGraphicsMode(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetFourZoneLighting:
                {
                    var req = DeserializePayload<SetFourZoneLightingRequest>(request.PayloadJson);
                    if (req is null) return new IpcResponse(false, "Invalid SetFourZoneLighting payload.");
                    var (ok, err) = _engine.SetFourZoneLighting(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetCpuPowerTuning:
                {
                    var req = DeserializePayload<SetCpuPowerTuningRequest>(request.PayloadJson);
                    if (req is null) return new IpcResponse(false, "Invalid SetCpuPowerTuning payload.");
                    var (ok, err) = _engine.SetCpuPowerTuning(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandResetToDefault:
                {
                    string scope = UnwrapStringPayload(request.PayloadJson);
                    var (ok, err) = _engine.ResetToDefault(scope);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandGetChargeStatus:
                {
                    ChargeControlStatusDto status = _engine.GetChargeStatus();
                    return new IpcResponse(true, null, JsonSerializer.Serialize(status, JsonOptions));
                }

                case IpcConstants.CommandSetChargeConfig:
                {
                    var req = DeserializePayload<ChargeControlConfigDto>(request.PayloadJson);
                    if (req is null) return new IpcResponse(false, "Invalid SetChargeConfig payload.");
                    var (ok, err) = _engine.SetChargeConfig(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetChargeBypass:
                {
                    var req = DeserializePayload<ChargeBypassRequestDto>(request.PayloadJson);
                    if (req is null) return new IpcResponse(false, "Invalid SetChargeBypass payload.");
                    var (ok, err) = _engine.SetChargeBypass(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetBatteryCalibration:
                {
                    var req = DeserializePayload<BatteryCalibrationRequestDto>(request.PayloadJson);
                    if (req is null) return new IpcResponse(false, "Invalid SetBatteryCalibration payload.");
                    var (ok, err) = _engine.SetBatteryCalibration(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetAdaptiveBatteryOptimizer:
                {
                    var req = DeserializePayload<SetAdaptiveBatteryOptimizerRequestDto>(request.PayloadJson);
                    if (req is null) return new IpcResponse(false, "Invalid SetAdaptiveBatteryOptimizer payload.");
                    var (ok, err) = _engine.SetAdaptiveBatteryOptimizer(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetChargeMode:
                {
                    var req = DeserializePayload<SetChargeModeRequestDto>(request.PayloadJson);
                    if (req is null) return new IpcResponse(false, "Invalid SetChargeMode payload.");
                    var (ok, err) = _engine.SetChargeMode(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandRunChargeDiagnostics:
                {
                    ChargeDiagnosticsReportDto report = _engine.RunChargeDiagnostics();
                    return new IpcResponse(true, null, JsonSerializer.Serialize(report, JsonOptions));
                }

                case IpcConstants.CommandRunDebugCommand:
                {
                    DebugCommandRequest? req = DeserializePayload<DebugCommandRequest>(request.PayloadJson);
                    DebugCommandResponse result = _engine.RunDebugCommand(req?.CommandLine ?? string.Empty);
                    return new IpcResponse(result.Success, result.Error, JsonSerializer.Serialize(result, JsonOptions));
                }

                case "InstallOmenLightingDriver":
                {
                    var (ok, err) = _engine.InstallOmenLightingDriver();
                    return new IpcResponse(ok, err);
                }

                case "RebootSystem":
                {
                    var (ok, err) = _engine.RebootSystem();
                    return new IpcResponse(ok, err);
                }

                default:
                    return new IpcResponse(false, $"Unknown IPC command: {request.Command}");
            }
        }
        catch (Exception ex)
        {
            return new IpcResponse(false, ex.Message);
        }
    }

    private static T? DeserializePayload<T>(string? payloadJson) where T : class
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        return JsonSerializer.Deserialize<T>(payloadJson, JsonOptions);
    }

    private static string UnwrapStringPayload(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return "All";
        }

        string trimmed = payloadJson.Trim();
        if (trimmed.StartsWith('"'))
        {
            return JsonSerializer.Deserialize<string>(trimmed, JsonOptions) ?? "All";
        }

        return trimmed;
    }

    private static async Task<string> ReadMessageAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        byte[] buffer = new byte[4096];
        using var ms = new MemoryStream();
        do
        {
            int read = await pipe.ReadAsync(buffer, ct);
            if (read == 0)
            {
                break;
            }
            ms.Write(buffer, 0, read);
        }
        while (!pipe.IsMessageComplete);

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        // Grant standard MSIX full-trust users ReadWrite IPC access without requiring UAC elevation.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        SecurityIdentifier? currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is not null)
        {
            security.AddAccessRule(new PipeAccessRule(
                currentUser,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }

        return security;
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
    }
}
