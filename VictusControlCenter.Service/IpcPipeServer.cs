using System.Buffers;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

/// <summary>
/// Asynchronous Named Pipe server allowing standard-user WinUI 3 MSIX clients to access LocalSystem hardware control.
/// </summary>
public sealed class IpcPipeServer : IDisposable
{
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
            catch (ObjectDisposedException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                try
                {
                    await Task.Delay(250, ct);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reqCts.CancelAfter(TimeSpan.FromSeconds(30));

                string requestJson = await ReadMessageAsync(pipe, reqCts.Token);
                if (string.IsNullOrWhiteSpace(requestJson))
                {
                    return;
                }

                IpcRequest? request = JsonSerializer.Deserialize(requestJson, IpcJsonContext.Default.IpcRequest);
                bool isClientAdmin = false;
                if (request is not null && RequiresElevationForCommand(request))
                {
                    isClientAdmin = IsClientAdministrator(pipe);
                }

                IpcResponse response = request is null
                    ? new IpcResponse(false, "Malformed IPC request.")
                    : DispatchCommand(request, isClientAdmin);

                byte[] responseBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response, IpcJsonContext.Default.IpcResponse));
                await pipe.WriteAsync(responseBytes, reqCts.Token);
                await pipe.FlushAsync(reqCts.Token);
            }
            catch
            {
                // Ignore disconnected/cancelled client pipes.
            }
        }
    }

    private static bool RequiresElevationForCommand(IpcRequest request)
    {
        if (request.Command == IpcConstants.CommandInstallOmenLightingDriver)
        {
            return true;
        }

        if (request.Command == IpcConstants.CommandRunDebugCommand)
        {
            DebugCommandRequest? req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.DebugCommandRequest);
            string firstToken = (req?.CommandLine ?? string.Empty)
                .Trim()
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? string.Empty;
            return firstToken.Equals("wmi", StringComparison.OrdinalIgnoreCase) ||
                   firstToken.StartsWith("test-", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsClientAdministrator(NamedPipeServerStream pipe)
    {
        bool isAdmin = false;
        try
        {
            pipe.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
            });
        }
        catch
        {
            isAdmin = false;
        }
        return isAdmin;
    }

    private IpcResponse DispatchCommand(IpcRequest request, bool isClientAdmin)
    {
        try
        {
            switch (request.Command)
            {
                case IpcConstants.CommandGetCapabilities:
                {
                    HardwareCapabilitiesDto caps = _engine.GetCapabilities();
                    return new IpcResponse(true, null, JsonSerializer.Serialize(caps, IpcJsonContext.Default.HardwareCapabilitiesDto));
                }

                case IpcConstants.CommandGetState:
                {
                    ServiceStateDto state = _engine.GetState();
                    return new IpcResponse(true, null, JsonSerializer.Serialize(state, IpcJsonContext.Default.ServiceStateDto));
                }

                case IpcConstants.CommandGetDashboardSnapshot:
                {
                    DashboardSnapshotDto snapshot = _engine.GetDashboardSnapshot();
                    return new IpcResponse(true, null, JsonSerializer.Serialize(snapshot, IpcJsonContext.Default.DashboardSnapshotDto));
                }

                case IpcConstants.CommandSetPowerMode:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.SetPowerModeRequest);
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
                            var powerReq = DeserializePayload(trimmed, IpcJsonContext.Default.SetPowerModeRequest);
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
                            var powerReq = DeserializePayload(trimmed, IpcJsonContext.Default.SetPowerModeRequest);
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
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.SetThermalControlRequest);
                    if (req is null) return new IpcResponse(false, "Invalid SetThermalControl payload.");
                    var (ok, err) = _engine.SetThermalControl(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandStartFanPurge:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.StartFanPurgeRequest)
                              ?? new StartFanPurgeRequest(60);
                    var (ok, err) = _engine.StartFanPurge(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandStopFanPurge:
                {
                    bool restorePrevious = ParseBoolPayload(request.PayloadJson, defaultValue: true);
                    var (ok, err) = _engine.StopFanPurge(restorePrevious);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetUserSessionState:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.UserSessionStateRequest);
                    if (req is null) return new IpcResponse(false, "Invalid SetUserSessionState payload.");
                    var (ok, err) = _engine.SetUserSessionState(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetGraphicsMode:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.SetGraphicsModeRequest);
                    if (req is null) return new IpcResponse(false, "Invalid SetGraphicsMode payload.");
                    var (ok, err) = _engine.SetGraphicsMode(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandGetGpuTuning:
                {
                    bool forceWake = ParseBoolPayload(request.PayloadJson, defaultValue: false);
                    GpuTuningStatusDto status = _engine.GetGpuTuning(forceWake);
                    return new IpcResponse(true, null, JsonSerializer.Serialize(status, IpcJsonContext.Default.GpuTuningStatusDto));
                }

                case IpcConstants.CommandSetGpuTuning:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.SetGpuTuningRequest);
                    if (req is null) return new IpcResponse(false, "Invalid SetGpuTuning payload.");
                    var (ok, err, status) = _engine.SetGpuTuning(req);
                    return new IpcResponse(ok, err, JsonSerializer.Serialize(status, IpcJsonContext.Default.GpuTuningStatusDto));
                }

                case IpcConstants.CommandGetDgpuProcesses:
                {
                    List<DgpuProcessDto> procs = _engine.GetDgpuProcesses();
                    return new IpcResponse(true, null, JsonSerializer.Serialize(procs, IpcJsonContext.Default.ListDgpuProcessDto));
                }

                case IpcConstants.CommandGetBiosToggles:
                {
                    bool forceRefresh = ParseBoolPayload(request.PayloadJson, defaultValue: false);
                    List<BiosToggleItemDto> toggles = _engine.GetBiosToggles(forceRefresh);
                    return new IpcResponse(true, null, JsonSerializer.Serialize(toggles, IpcJsonContext.Default.ListBiosToggleItemDto));
                }

                case IpcConstants.CommandSetBiosToggle:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.SetBiosToggleRequest);
                    if (req is null) return new IpcResponse(false, "Invalid SetBiosToggle payload.");
                    var (ok, err, items) = _engine.SetBiosToggle(req);
                    return new IpcResponse(ok, err, JsonSerializer.Serialize(items, IpcJsonContext.Default.ListBiosToggleItemDto));
                }

                case IpcConstants.CommandSetFourZoneLighting:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.SetFourZoneLightingRequest);
                    if (req is null) return new IpcResponse(false, "Invalid SetFourZoneLighting payload.");
                    var (ok, err) = _engine.SetFourZoneLighting(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetLightingIdlePause:
                {
                    bool paused = ParseBoolPayload(request.PayloadJson, defaultValue: false);
                    var (ok, err) = _engine.SetLightingIdlePause(paused);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetCpuPowerTuning:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.SetCpuPowerTuningRequest);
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
                    return new IpcResponse(true, null, JsonSerializer.Serialize(status, IpcJsonContext.Default.ChargeControlStatusDto));
                }

                case IpcConstants.CommandGetBatteryHistory:
                {
                    List<BatteryHealthHistoryEntryDto> history = _engine.GetBatteryHistory();
                    return new IpcResponse(true, null, JsonSerializer.Serialize(history, IpcJsonContext.Default.ListBatteryHealthHistoryEntryDto));
                }

                case IpcConstants.CommandSetChargeConfig:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.ChargeControlConfigDto);
                    if (req is null) return new IpcResponse(false, "Invalid SetChargeConfig payload.");
                    var (ok, err) = _engine.SetChargeConfig(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetChargeBypass:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.ChargeBypassRequestDto);
                    if (req is null) return new IpcResponse(false, "Invalid SetChargeBypass payload.");
                    var (ok, err) = _engine.SetChargeBypass(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetBatteryCalibration:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.BatteryCalibrationRequestDto);
                    if (req is null) return new IpcResponse(false, "Invalid SetBatteryCalibration payload.");
                    var (ok, err) = _engine.SetBatteryCalibration(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetAdaptiveBatteryOptimizer:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.SetAdaptiveBatteryOptimizerRequestDto);
                    if (req is null) return new IpcResponse(false, "Invalid SetAdaptiveBatteryOptimizer payload.");
                    var (ok, err) = _engine.SetAdaptiveBatteryOptimizer(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetChargeMode:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.SetChargeModeRequestDto);
                    if (req is null) return new IpcResponse(false, "Invalid SetChargeMode payload.");
                    var (ok, err) = _engine.SetChargeMode(req);
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandRunChargeDiagnostics:
                {
                    ChargeDiagnosticsReportDto report = _engine.RunChargeDiagnostics();
                    return new IpcResponse(true, null, JsonSerializer.Serialize(report, IpcJsonContext.Default.ChargeDiagnosticsReportDto));
                }

                case IpcConstants.CommandRunDebugCommand:
                {
                    DebugCommandRequest? req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.DebugCommandRequest);
                    string cmdLine = req?.CommandLine ?? string.Empty;
                    string firstToken = cmdLine.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
                    if (!isClientAdmin && (firstToken.Equals("wmi", StringComparison.OrdinalIgnoreCase) || firstToken.StartsWith("test-", StringComparison.OrdinalIgnoreCase)))
                    {
                        var denied = new DebugCommandResponse(false, string.Empty, "Administrator privileges required for raw WMI / test commands.");
                        return new IpcResponse(false, denied.Error, JsonSerializer.Serialize(denied, IpcJsonContext.Default.DebugCommandResponse));
                    }

                    DebugCommandResponse result = _engine.RunDebugCommand(cmdLine);
                    return new IpcResponse(result.Success, result.Error, JsonSerializer.Serialize(result, IpcJsonContext.Default.DebugCommandResponse));
                }

                case IpcConstants.CommandInstallOmenLightingDriver:
                {
                    if (!isClientAdmin)
                    {
                        return new IpcResponse(false, "Administrator privileges required to install the OMENLighting driver.");
                    }

                    var (ok, err) = _engine.InstallOmenLightingDriver();
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandRebootSystem:
                {
                    var (ok, err) = _engine.RebootSystem();
                    return new IpcResponse(ok, err);
                }

                case IpcConstants.CommandSetQuietHours:
                {
                    var req = DeserializePayload(request.PayloadJson, IpcJsonContext.Default.QuietHoursConfigDto);
                    if (req is null) return new IpcResponse(false, "Invalid SetQuietHours payload.");
                    var (ok, err) = _engine.SetQuietHours(req);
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

    private static T? DeserializePayload<T>(string? payloadJson, JsonTypeInfo<T> typeInfo) where T : class
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        return JsonSerializer.Deserialize(payloadJson, typeInfo);
    }

    private static bool ParseBoolPayload(string? payloadJson, bool defaultValue = false)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return defaultValue;
        }

        string trimmed = payloadJson.Trim();
        if (bool.TryParse(trimmed, out bool parsedBool))
        {
            return parsedBool;
        }

        try
        {
            return JsonSerializer.Deserialize(trimmed, IpcJsonContext.Default.Boolean);
        }
        catch
        {
            return defaultValue;
        }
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
            return JsonSerializer.Deserialize(trimmed, IpcJsonContext.Default.String) ?? "All";
        }

        return trimmed;
    }

    private const int MaxMessageBytes = 256 * 1024;

    private static async Task<string> ReadMessageAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            using var ms = new MemoryStream();
            do
            {
                int read = await pipe.ReadAsync(buffer.AsMemory(), ct);
                if (read == 0)
                {
                    break;
                }
                if (ms.Length + read > MaxMessageBytes)
                {
                    throw new InvalidDataException($"IPC message exceeded {MaxMessageBytes} bytes.");
                }
                ms.Write(buffer, 0, read);
            }
            while (!pipe.IsMessageComplete);

            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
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
