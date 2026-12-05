using System.Management;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

public readonly record struct WmiCommandResult(bool Success, int ReturnCode, byte[] Data, string? Error);

/// <summary>
/// Direct ACPI-WMI client targeting root\wmi hpqBIntM (ACPI\PNP0C14\0_0) via hpqBIOSInt128.
/// </summary>
public sealed class BiosWmiClient : IDisposable
{
    private const string WmiNamespace = @"\\.\root\wmi";
    private const string InstancePath = @"hpqBIntM.InstanceName='ACPI\PNP0C14\0_0'";

    public const int CommandPerformance = 0x20008;
    public const int CommandLighting = 0x20009;
    public const int CommandGraphicsGet = 0x00001;
    public const int CommandGraphicsSet = 0x00002;

    public const int SubGetNumOfFan = 0x10;
    public const int SubSetFanMode = 0x1A;
    public const int SubGetSensorValue = 0x23;
    public const int SubGetMaxFan = 0x26;
    public const int SubSetMaxFan = 0x27;
    public const int SubSystemDesignData = 0x28;
    public const int SubGetKeyboardType = 0x2B;
    public const int SubGetFanLevel = 0x2D;
    public const int SubSetSwFanControlLevel = 0x2E;
    public const int SubGetFanTable = 0x2F;
    public const int SubSetPowerLimit = 0x29;
    public const int SubGetPowerData = 0x2A;
    public const int SubSetExtendedPowerLimit = 0x37;

    public const int SubLightingPlatformInfo = 0x01;
    public const int SubLightingGetZoneColors = 0x02;
    public const int SubLightingSetZoneColors = 0x03;
    public const int SubLightingStatus = 0x04;
    public const int SubLightingSetBrightness = 0x05;

    public const int SubGraphicsMode = 0x52;

    private static readonly byte[] SecuSignature = [(byte)'S', (byte)'E', (byte)'C', (byte)'U'];

    private static readonly HashSet<string> LegacyThermalPolicyV0Ssids = new(StringComparer.OrdinalIgnoreCase)
    {
        "8607", "8746", "8747", "8748", "8749", "874A"
    };

    private readonly record struct WmiTraceEntry(
        DateTime Timestamp,
        string MethodName,
        uint Command,
        uint CommandType,
        int InputLen,
        byte[] InputPreviewBytes,
        bool Success,
        int ReturnCode,
        int OutputLen,
        byte[] OutputPreviewBytes,
        string? Error)
    {
        public string FormatLine()
        {
            string inHex = FormatHexPreview(InputPreviewBytes, InputLen);
            string outHex = FormatHexPreview(OutputPreviewBytes, OutputLen);
            return $"{Timestamp:HH:mm:ss.fff} {MethodName} 0x{Command:X}/0x{CommandType:X2} in({InputLen})=[{inHex}] => ok={Success} rc={ReturnCode} out({OutputLen})=[{outHex}]"
                + (string.IsNullOrEmpty(Error) ? string.Empty : $" err={Error}");
        }
    }

    private readonly object _wmiLock = new();
    private readonly Queue<WmiTraceEntry> _recentTraces = new();
    private readonly Queue<WmiTraceEntry> _writeTraces = new();
    private ManagementScope? _cachedScope;
    private ManagementObject? _cachedInstance;
    private ManagementClass? _cachedInClass;
    private bool _powerLimitWmiUnsupported;

    private string? _lastWmiError;

    public string? LastWmiError
    {
        get => Volatile.Read(ref _lastWmiError);
        internal set => Volatile.Write(ref _lastWmiError, value);
    }

    public IReadOnlyList<string> GetRecentWmiLogs()
    {
        lock (_wmiLock)
        {
            var lines = new List<string>(_writeTraces.Count + _recentTraces.Count + 4);
            lines.Add("=== WRITE / NON-POLL WMI CALLS ===");
            if (_writeTraces.Count == 0)
            {
                lines.Add("(none)");
            }
            else
            {
                foreach (WmiTraceEntry entry in _writeTraces)
                {
                    lines.Add(entry.FormatLine());
                }
            }

            lines.Add("=== RECENT WMI CALLS ===");
            if (_recentTraces.Count == 0)
            {
                lines.Add("(none)");
            }
            else
            {
                foreach (WmiTraceEntry entry in _recentTraces)
                {
                    lines.Add(entry.FormatLine());
                }
            }

            return lines;
        }
    }

    public void ClearWmiLogs()
    {
        lock (_wmiLock)
        {
            _recentTraces.Clear();
            _writeTraces.Clear();
        }
    }

    public void WarmUpConnection()
    {
        lock (_wmiLock)
        {
            try
            {
                EnsureConnectedLocked();
            }
            catch
            {
                ResetCachedConnectionLocked();
            }
        }
    }

    public WmiCommandResult InvokeBios(int command, int commandType, byte[]? inputData = null) =>
        InvokeBiosMethod((uint)command, (uint)commandType, inputData, "hpqBIOSInt128");

    public WmiCommandResult InvokeBiosMethod(uint command, uint commandType, byte[]? inputData, string methodName)
    {
        lock (_wmiLock)
        {
            byte[] payload = inputData ?? [];
            Exception? lastEx = null;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var (_, targetInstance, inClass) = EnsureConnectedLocked();
                    if (targetInstance is null || inClass is null)
                    {
                        const string notFound = "No hpqBIntM WMI instance available.";
                        LastWmiError = notFound;
                        RecordTrace(methodName, command, commandType, payload, false, -1, [], notFound);
                        return new WmiCommandResult(false, -1, [], notFound);
                    }

                    using var reqInstance = inClass.CreateInstance();
                    reqInstance["Sign"] = SecuSignature;
                    reqInstance["Command"] = (int)command;
                    reqInstance["CommandType"] = (int)commandType;
                    reqInstance["Size"] = payload.Length;
                    reqInstance["hpqBData"] = payload;

                    using var inParams = targetInstance.GetMethodParameters(methodName);
                    inParams["InData"] = reqInstance;

                    var invokeOpts = new InvokeMethodOptions { Timeout = TimeSpan.FromSeconds(10) };
                    using ManagementBaseObject? outParams = targetInstance.InvokeMethod(methodName, inParams, invokeOpts);
                    if (outParams?["OutData"] is not ManagementBaseObject reply)
                    {
                        string err = $"BIOS WMI {methodName} 0x{command:X}/0x{commandType:X2} returned null OutData.";
                        LastWmiError = err;
                        RecordTrace(methodName, command, commandType, payload, false, -1, [], err);
                        return new WmiCommandResult(false, -1, [], err);
                    }

                    using (reply)
                    {
                        int returnCode = Convert.ToInt32(reply["rwReturnCode"] ?? 0);
                        byte[] data = string.Equals(methodName, "hpqBIOSInt0", StringComparison.Ordinal)
                            ? []
                            : (reply["Data"] as byte[] ?? []);

                        if (returnCode != 0)
                        {
                            string err = $"BIOS WMI {methodName} 0x{command:X}/0x{commandType:X2} returned code {returnCode}.";
                            LastWmiError = err;
                            RecordTrace(methodName, command, commandType, payload, false, returnCode, data, err);
                            return new WmiCommandResult(false, returnCode, data, err);
                        }

                        LastWmiError = null;
                        RecordTrace(methodName, command, commandType, payload, true, returnCode, data, null);
                        return new WmiCommandResult(true, returnCode, data, null);
                    }
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    ResetCachedConnectionLocked();
                }
            }

            string failErr = $"BIOS WMI {methodName} 0x{command:X}/0x{commandType:X2} failed: {lastEx?.Message}";
            LastWmiError = failErr;
            RecordTrace(methodName, command, commandType, payload, false, -1, [], failErr);
            return new WmiCommandResult(false, -1, [], failErr);
        }
    }

    private (ManagementScope Scope, ManagementObject? Instance, ManagementClass? InClass) EnsureConnectedLocked()
    {
        if (_cachedScope is { IsConnected: true } && _cachedInstance is not null && _cachedInClass is not null)
        {
            return (_cachedScope, _cachedInstance, _cachedInClass);
        }

        ResetCachedConnectionLocked();

        var scope = new ManagementScope(WmiNamespace);
        scope.Connect();

        var getOpts = new ObjectGetOptions(null, TimeSpan.FromSeconds(5), useAmendedQualifiers: false);
        ManagementObject? targetInstance = null;
        try
        {
            targetInstance = new ManagementObject(scope, new ManagementPath(InstancePath), getOpts);
            targetInstance.Get();
        }
        catch
        {
            targetInstance?.Dispose();
            targetInstance = null;
        }

        if (targetInstance is null)
        {
            using var searcher = new ManagementObjectSearcher(scope, new SelectQuery("hpqBIntM"));
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                targetInstance = obj;
                break;
            }
        }

        if (targetInstance is null)
        {
            return (scope, null, null);
        }

        var inClass = new ManagementClass(scope, new ManagementPath("hpqBDataIn"), getOpts);
        _cachedScope = scope;
        _cachedInstance = targetInstance;
        _cachedInClass = inClass;
        return (scope, targetInstance, inClass);
    }

    private void ResetCachedConnectionLocked()
    {
        try { _cachedInClass?.Dispose(); } catch { }
        try { _cachedInstance?.Dispose(); } catch { }
        _cachedInClass = null;
        _cachedInstance = null;
        _cachedScope = null;
    }

    private void RecordTrace(
        string methodName,
        uint command,
        uint commandType,
        byte[] input,
        bool success,
        int returnCode,
        byte[] output,
        string? error)
    {
        int inCopyLen = Math.Min(input.Length, 12);
        byte[] inPreview = inCopyLen > 0 ? input.AsSpan(0, inCopyLen).ToArray() : [];
        int outCopyLen = Math.Min(output.Length, 16);
        byte[] outPreview = outCopyLen > 0 ? output.AsSpan(0, outCopyLen).ToArray() : [];

        var entry = new WmiTraceEntry(
            DateTime.Now,
            methodName,
            command,
            commandType,
            input.Length,
            inPreview,
            success,
            returnCode,
            output.Length,
            outPreview,
            error);

        _recentTraces.Enqueue(entry);
        while (_recentTraces.Count > 100)
        {
            _recentTraces.Dequeue();
        }

        bool isWriteOrMutation =
            command == CommandGraphicsSet ||
            (command == 2 && commandType == 0x2B) ||
            (command == CommandPerformance && commandType is SubSetFanMode or SubSetMaxFan or SubSetSwFanControlLevel or SubSetPowerLimit or SubSetExtendedPowerLimit) ||
            (command == CommandLighting && commandType is SubLightingSetZoneColors or SubLightingSetBrightness) ||
            !success;

        if (isWriteOrMutation)
        {
            _writeTraces.Enqueue(entry);
            while (_writeTraces.Count > 60)
            {
                _writeTraces.Dequeue();
            }
        }
    }

    private static string FormatHexPreview(byte[] previewBytes, int totalLength)
    {
        if (previewBytes.Length == 0)
        {
            return string.Empty;
        }

        string hex = BitConverter.ToString(previewBytes).Replace("-", " ");
        return totalLength > previewBytes.Length ? $"{hex} ..." : hex;
    }

    private long _lastWatchdogPingTicks = DateTime.MinValue.Ticks;

    public void EnsureFanWatchdog(bool force = false)
    {
        DateTime lastPing = new(Interlocked.Read(ref _lastWatchdogPingTicks), DateTimeKind.Utc);
        if (force || (DateTime.UtcNow - lastPing) >= TimeSpan.FromSeconds(15))
        {
            Interlocked.Exchange(ref _lastWatchdogPingTicks, DateTime.UtcNow.Ticks);
            _ = InvokeBios(CommandPerformance, SubGetNumOfFan, new byte[4]);
        }
    }

    public int GetNumOfFan()
    {
        Interlocked.Exchange(ref _lastWatchdogPingTicks, DateTime.UtcNow.Ticks);
        WmiCommandResult res = InvokeBios(CommandPerformance, SubGetNumOfFan, new byte[4]);
        if (res.Success && res.Data.Length > 0 && res.Data[0] > 0 && res.Data[0] <= 6)
        {
            return res.Data[0];
        }

        return 2;
    }

    public void Dispose()
    {
        lock (_wmiLock)
        {
            ResetCachedConnectionLocked();
        }
    }

    public byte[]? GetSystemDesignData()
    {
        WmiCommandResult res = InvokeBios(CommandPerformance, SubSystemDesignData, new byte[4]);
        return res.Success ? res.Data : null;
    }

    public int GetThermalPolicyVersion(string systemId)
    {
        if (!string.IsNullOrWhiteSpace(systemId) && LegacyThermalPolicyV0Ssids.Contains(systemId.Trim()))
        {
            return 0;
        }

        byte[]? sysDesign = GetSystemDesignData();
        if (sysDesign is { Length: > 3 })
        {
            return sysDesign[3];
        }

        return 1;
    }

    public bool SetFanMode(OmenPowerMode mode, int thermalPolicyVersion, byte arg2 = 0)
    {
        byte mappedMode = thermalPolicyVersion >= 1
            ? mode switch
            {
                OmenPowerMode.Balanced => (byte)0x30,
                OmenPowerMode.Performance => (byte)0x31,
                OmenPowerMode.Cool => (byte)0x50,
                OmenPowerMode.Quiet => (byte)0x40,
                OmenPowerMode.Extreme => (byte)0x31,
                OmenPowerMode.Eco => (byte)0x30,
                _ => (byte)0x30
            }
            : mode == OmenPowerMode.Eco ? (byte)0x00 : (byte)mode;

        byte[] input = [0xFF, mappedMode, arg2, 0x00];
        return InvokeBios(CommandPerformance, SubSetFanMode, input).Success;
    }

    public double? GetSensorValue(byte sensorId)
    {
        byte[] input = [sensorId, 0x00, 0x00, 0x00];
        WmiCommandResult res = InvokeBios(CommandPerformance, SubGetSensorValue, input);
        if (!res.Success || res.Data.Length == 0)
        {
            return null;
        }

        int value = res.Data[0];
        if (value <= 0 || value >= 125)
        {
            return null;
        }

        return value;
    }

    public double? ReadHpWmiCpuTempC(out byte[]? rawBytes)
    {
        WmiCommandResult res = InvokeBiosMethod(CommandLighting, SubLightingPlatformInfo, [], "hpqBIOSInt4");
        if (!res.Success || res.Data.Length < 2)
        {
            res = InvokeBios(CommandLighting, SubLightingPlatformInfo, []);
        }

        rawBytes = res.Success ? res.Data : null;
        if (!res.Success || res.Data.Length < 2)
        {
            return null;
        }

        int temp = res.Data[1];
        return temp >= 15 && temp <= 125 ? temp : null;
    }

    public bool? GetMaxFan()
    {
        WmiCommandResult res = InvokeBios(CommandPerformance, SubGetMaxFan, new byte[4]);
        return res.Success && res.Data.Length > 0 ? res.Data[0] != 0 : null;
    }

    public bool SetMaxFan(bool enabled)
    {
        EnsureFanWatchdog();
        byte flag = (byte)(enabled ? 1 : 0);
        WmiCommandResult res = InvokeBiosMethod(CommandPerformance, SubSetMaxFan, [flag], "hpqBIOSInt4");
        if (res.Success)
        {
            return true;
        }

        WmiCommandResult fallback4 = InvokeBiosMethod(CommandPerformance, SubSetMaxFan, [flag, 0, 0, 0], "hpqBIOSInt4");
        if (fallback4.Success)
        {
            return true;
        }

        return InvokeBios(CommandPerformance, SubSetMaxFan, [flag, 0, 0, 0]).Success;
    }

    public KeyboardLightingType GetKeyboardType()
    {
        WmiCommandResult res = InvokeBios(CommandPerformance, SubGetKeyboardType, []);
        if (res.Success && res.Data.Length > 0)
        {
            int raw = res.Data[0];
            if (Enum.IsDefined(typeof(KeyboardLightingType), raw))
            {
                return (KeyboardLightingType)raw;
            }
        }

        return KeyboardLightingType.Unknown;
    }

    public List<int> GetFanRpms(int expectedFans)
    {
        var rpms = new List<int>();
        WmiCommandResult res = InvokeBios(CommandPerformance, SubGetFanLevel, new byte[4]);
        if (!res.Success || res.Data.Length == 0)
        {
            return rpms;
        }

        int count = Math.Clamp(expectedFans, 1, Math.Min(4, res.Data.Length));
        for (int i = 0; i < count; i++)
        {
            int raw = res.Data[i];
            if (raw == 0xFF)
            {
                rpms.Add(0);
            }
            else
            {
                rpms.Add(raw < 150 ? raw * 100 : raw);
            }
        }

        return rpms;
    }

    public bool SetSwFanControlLevel(byte fan0Krpm, byte fan1Krpm, byte? fan2Krpm = null)
    {
        EnsureFanWatchdog();
        byte[] input = new byte[128];
        input[0] = fan0Krpm;
        input[1] = fan1Krpm;
        if (fan2Krpm.HasValue)
        {
            input[2] = fan2Krpm.Value;
        }

        return InvokeBiosMethod(CommandPerformance, SubSetSwFanControlLevel, input, "hpqBIOSInt4").Success;
    }

    public byte[]? GetFanTable()
    {
        WmiCommandResult res = InvokeBios(CommandPerformance, SubGetFanTable, new byte[4]);
        return res.Success && res.Data.Length > 0 ? res.Data : null;
    }

    public bool SetCpuPowerLimits(int pl1Watts, int pl2Watts)
    {
        lock (_wmiLock)
        {
            if (_powerLimitWmiUnsupported)
            {
                return false;
            }

            string? previousError = LastWmiError;
            byte pl1Byte = pl1Watts > 0 ? (byte)Math.Clamp(pl1Watts, 15, 254) : (byte)0xFF;
            byte pl2Byte = pl2Watts > 0 ? (byte)Math.Clamp(pl2Watts, 15, 254) : (byte)0xFF;

            byte[] input4 = [pl2Byte, pl1Byte, 0xFF, 0xFF];
            WmiCommandResult res4 = InvokeBiosMethod(CommandPerformance, SubSetPowerLimit, input4, "hpqBIOSInt0");
            if (!res4.Success && res4.ReturnCode != 6)
            {
                res4 = InvokeBiosMethod(CommandPerformance, SubSetPowerLimit, input4, "hpqBIOSInt4");
            }
            if (!res4.Success && res4.ReturnCode != 6)
            {
                res4 = InvokeBios(CommandPerformance, SubSetPowerLimit, input4);
            }

            if (res4.Success)
            {
                LastWmiError = previousError;
                return true;
            }

            byte[] input128 = new byte[128];
            input128[0] = 0x20;
            input128[1] = 0x00;
            input128[2] = 0xFF;
            input128[3] = 0xFF;
            ushort uPl2 = pl2Watts > 0 ? (ushort)Math.Clamp(pl2Watts, 15, 254) : (ushort)0xFFFF;
            ushort uPl1 = pl1Watts > 0 ? (ushort)Math.Clamp(pl1Watts, 15, 254) : (ushort)0xFFFF;
            input128[6] = (byte)(uPl2 & 0xFF);
            input128[7] = (byte)((uPl2 >> 8) & 0xFF);
            input128[10] = (byte)(uPl1 & 0xFF);
            input128[11] = (byte)((uPl1 >> 8) & 0xFF);

            WmiCommandResult res128 = InvokeBiosMethod(CommandPerformance, SubSetExtendedPowerLimit, input128, "hpqBIOSInt0");
            if (!res128.Success && res128.ReturnCode != 6)
            {
                res128 = InvokeBios(CommandPerformance, SubSetExtendedPowerLimit, input128);
            }

            if (res128.Success)
            {
                LastWmiError = previousError;
                return true;
            }

            if (res4.ReturnCode == 6 && res128.ReturnCode == 6)
            {
                _powerLimitWmiUnsupported = true;
            }

            LastWmiError = previousError;
            return false;
        }
    }

    public bool GetFourZonePlatformInfo()
    {
        WmiCommandResult res = InvokeBios(CommandLighting, SubLightingPlatformInfo, []);
        return res.Success && res.Data.Length > 0 && (res.Data[0] & 1) != 0;
    }

    public bool? GetFourZoneStatus()
    {
        WmiCommandResult res = InvokeBios(CommandLighting, SubLightingStatus, []);
        return res.Success && res.Data.Length > 0 ? (res.Data[0] & 0x80) != 0 : null;
    }

    public bool SetFourZoneBrightness(bool enabled, int brightnessPercent)
    {
        int clamped = Math.Clamp(brightnessPercent, 0, 100);
        // HP 4-zone EC register 0x20009/0x05 is a binary ON/OFF flag (0xE4 = ON, 0x64 = OFF).
        // PWM dimming is handled via RGB scaling in ThermalAndPowerEngine.
        byte level = (enabled && clamped > 0) ? (byte)0xE4 : (byte)0x64;
        byte[] input = [level, 0x00, 0x00, 0x00];
        return InvokeBios(CommandLighting, SubLightingSetBrightness, input).Success;
    }

    public List<uint>? GetZoneColors()
    {
        WmiCommandResult res = InvokeBios(CommandLighting, SubLightingGetZoneColors, []);
        if (!res.Success || res.Data.Length < 37)
        {
            return null;
        }

        var colors = new List<uint>(4);
        for (int z = 0; z < 4; z++)
        {
            int offset = 25 + z * 3;
            byte r = res.Data[offset];
            byte g = res.Data[offset + 1];
            byte b = res.Data[offset + 2];
            colors.Add(0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b);
        }

        return colors;
    }

    public bool SetZoneColors(IReadOnlyList<uint> zoneColors)
    {
        byte[] buffer = new byte[128];
        WmiCommandResult current = InvokeBios(CommandLighting, SubLightingGetZoneColors, []);
        if (current.Success && current.Data.Length > 0)
        {
            Buffer.BlockCopy(current.Data, 0, buffer, 0, Math.Min(current.Data.Length, buffer.Length));
        }

        Thread.Sleep(5);

        int count = Math.Min(4, zoneColors.Count);
        for (int z = 0; z < count; z++)
        {
            uint argb = zoneColors[z];
            int offset = 25 + z * 3;
            buffer[offset] = (byte)((argb >> 16) & 0xFF);
            buffer[offset + 1] = (byte)((argb >> 8) & 0xFF);
            buffer[offset + 2] = (byte)(argb & 0xFF);
        }

        return InvokeBios(CommandLighting, SubLightingSetZoneColors, buffer).Success;
    }

    public GpuMuxMode GetGraphicsMode()
    {
        WmiCommandResult res = InvokeBiosMethod(CommandGraphicsGet, SubGraphicsMode, [], "hpqBIOSInt4");
        if (TryParseGraphicsMode(res, out GpuMuxMode mode))
        {
            return mode;
        }

        WmiCommandResult fallback = InvokeBios(CommandGraphicsGet, SubGraphicsMode, []);
        return TryParseGraphicsMode(fallback, out mode) ? mode : GpuMuxMode.Unknown;
    }

    public bool SetGraphicsMode(GpuMuxMode mode, bool needsReboot)
    {
        byte modeByte = needsReboot
            ? (byte)((int)mode & 0x7F)
            : (byte)((int)mode | 0x80);
        byte[] input = [modeByte, 0x00, 0x00, 0x00];

        // Official OMEN Gaming Hub (BiosWmiCmd_Set, returnDataSize=4) invokes hpqBIOSInt4.
        WmiCommandResult res = InvokeBiosMethod(CommandGraphicsSet, SubGraphicsMode, input, "hpqBIOSInt4");
        if (AcceptGraphicsWriteOrVerify(res, mode))
        {
            return true;
        }

        WmiCommandResult fallback = InvokeBios(CommandGraphicsSet, SubGraphicsMode, input);
        return AcceptGraphicsWriteOrVerify(fallback, mode);
    }

    private static bool TryParseGraphicsMode(WmiCommandResult res, out GpuMuxMode mode)
    {
        if (res.Success && res.Data.Length > 0)
        {
            int raw = res.Data[0] & 0x7F;
            if (Enum.IsDefined(typeof(GpuMuxMode), raw))
            {
                mode = (GpuMuxMode)raw;
                return true;
            }
        }

        mode = GpuMuxMode.Unknown;
        return false;
    }

    private bool AcceptGraphicsWriteOrVerify(WmiCommandResult writeResult, GpuMuxMode targetMode)
    {
        if (writeResult.Success)
        {
            return true;
        }

        // HP BIOS SMM on platforms such as 8BBE (Victus 16-r0xxx) can return rwReturnCode=6
        // on 0x2/0x52 even after committing the new MUX mode to NVRAM (OMEN Hub itself only
        // treats returnCode == -1 as fatal). Confirm via 0x1/0x52 readback before accepting.
        if (writeResult.ReturnCode == 6)
        {
            GpuMuxMode actual = GetGraphicsMode();
            if (actual != targetMode)
            {
                Thread.Sleep(40);
                actual = GetGraphicsMode();
            }

            if (actual == targetMode)
            {
                LastWmiError = null;
                return true;
            }

            LastWmiError = $"BIOS WMI 0x{CommandGraphicsSet:X}/0x{SubGraphicsMode:X2} returned code 6 (BIOS mode remained {actual}, requested {targetMode}).";
        }

        return false;
    }

    public List<GpuMuxMode> GetSupportedGpuModes(bool includeUmaIfSupported = false)
    {
        byte[]? sysDesign = GetSystemDesignData();
        var modes = new List<GpuMuxMode>();

        if (sysDesign is { Length: > 7 })
        {
            byte mask = sysDesign[7];
            if ((mask & 0x02) != 0) modes.Add(GpuMuxMode.Hybrid);
            if ((mask & 0x04) != 0) modes.Add(GpuMuxMode.Discrete);
            if ((mask & 0x08) != 0) modes.Add(GpuMuxMode.Optimus);
            if (includeUmaIfSupported && (mask & 0x01) != 0) modes.Add(GpuMuxMode.Uma);
        }

        if (modes.Count == 0)
        {
            modes.Add(GpuMuxMode.Hybrid);
            modes.Add(GpuMuxMode.Discrete);
        }

        return modes;
    }

    public static (string SystemId, string ModelName, string SystemSku, string CpuName, List<string> GpuNames) ReadSmbiosHardwareInfo()
    {
        string systemId = string.Empty;
        string modelName = string.Empty;
        string systemSku = string.Empty;
        string cpuName = string.Empty;
        var gpuNames = new List<string>();

        try
        {
            using var boardSearcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT Product FROM Win32_BaseBoard");
            using ManagementObjectCollection boardResults = boardSearcher.Get();
            foreach (ManagementObject obj in boardResults)
            {
                using (obj)
                {
                    systemId = (obj["Product"]?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(systemId)) break;
                }
            }
        }
        catch
        {
            // Ignore SMBIOS read errors in constrained environments.
        }

        try
        {
            using var csSearcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT Model, SystemSKUNumber FROM Win32_ComputerSystem");
            using ManagementObjectCollection csResults = csSearcher.Get();
            foreach (ManagementObject obj in csResults)
            {
                using (obj)
                {
                    modelName = (obj["Model"]?.ToString() ?? string.Empty).Trim();
                    systemSku = (obj["SystemSKUNumber"]?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(modelName) || !string.IsNullOrEmpty(systemSku)) break;
                }
            }
        }
        catch
        {
            // Ignore SMBIOS read errors.
        }

        if (string.IsNullOrEmpty(modelName) || string.IsNullOrEmpty(systemSku) || string.IsNullOrEmpty(systemId))
        {
            try
            {
                using Microsoft.Win32.RegistryKey? biosKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
                if (biosKey is not null)
                {
                    if (string.IsNullOrEmpty(modelName))
                    {
                        modelName = (biosKey.GetValue("SystemProductName")?.ToString() ?? string.Empty).Trim();
                    }
                    if (string.IsNullOrEmpty(systemSku))
                    {
                        systemSku = (biosKey.GetValue("SystemSKU")?.ToString() ?? string.Empty).Trim();
                    }
                    if (string.IsNullOrEmpty(systemId))
                    {
                        systemId = (biosKey.GetValue("BaseBoardProduct")?.ToString() ?? string.Empty).Trim();
                    }
                }
            }
            catch
            {
                // Ignore registry fallback errors.
            }
        }

        try
        {
            using var cpuSearcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT Name FROM Win32_Processor");
            using ManagementObjectCollection cpuResults = cpuSearcher.Get();
            foreach (ManagementObject obj in cpuResults)
            {
                using (obj)
                {
                    cpuName = (obj["Name"]?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(cpuName)) break;
                }
            }
        }
        catch
        {
            // Ignore SMBIOS read errors.
        }

        try
        {
            using var gpuSearcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT Name FROM Win32_VideoController");
            using ManagementObjectCollection gpuResults = gpuSearcher.Get();
            foreach (ManagementObject obj in gpuResults)
            {
                using (obj)
                {
                    string name = (obj["Name"]?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(name) && !gpuNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        gpuNames.Add(name);
                    }
                }
            }
        }
        catch
        {
            // Ignore SMBIOS read errors.
        }

        return (systemId, modelName, systemSku, cpuName, gpuNames);
    }

    public static CpuVendor DetectCpuVendor(string? cpuName)
    {
        try
        {
            using Microsoft.Win32.RegistryKey? cpuKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string vendor = (cpuKey?.GetValue("VendorIdentifier")?.ToString() ?? string.Empty).Trim();
            if (vendor.Equals("GenuineIntel", StringComparison.OrdinalIgnoreCase))
            {
                return CpuVendor.Intel;
            }
            if (vendor.Equals("AuthenticAMD", StringComparison.OrdinalIgnoreCase))
            {
                return CpuVendor.Amd;
            }
        }
        catch
        {
            // Fall back to CPU name inspection.
        }

        if (!string.IsNullOrWhiteSpace(cpuName))
        {
            if (cpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase))
            {
                return CpuVendor.Intel;
            }
            if (cpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                cpuName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase))
            {
                return CpuVendor.Amd;
            }
        }

        return CpuVendor.Unknown;
    }
}
