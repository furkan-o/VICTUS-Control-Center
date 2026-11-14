using System.Management;
using OmenControlCenter.Contracts;

namespace OmenControlCenter.Service;

public readonly record struct WmiCommandResult(bool Success, int ReturnCode, byte[] Data, string? Error);

/// <summary>
/// Direct ACPI-WMI client targeting root\wmi hpqBIntM (ACPI\PNP0C14\0_0) via hpqBIOSInt128.
/// </summary>
public sealed class BiosWmiClient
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

    private readonly object _wmiLock = new();

    public string? LastWmiError { get; private set; }

    public WmiCommandResult InvokeBios(int command, int commandType, byte[]? inputData = null)
    {
        lock (_wmiLock)
        {
            try
            {
                byte[] payload = inputData ?? [];
                var scope = new ManagementScope(WmiNamespace);
                scope.Connect();

                using var wmiObj = new ManagementObject(scope, new ManagementPath(InstancePath), null);
                using var inParams = wmiObj.GetMethodParameters("hpqBIOSInt128");
                using var inDataClass = new ManagementClass(scope, new ManagementPath("hpqBDataIn"), null);
                using var inData = inDataClass.CreateInstance();

                inData["Sign"] = SecuSignature;
                inData["Command"] = command;
                inData["CommandType"] = commandType;
                inData["Size"] = payload.Length;
                inData["hpqBData"] = payload;
                inParams["InData"] = inData;

                var invokeOpts = new InvokeMethodOptions { Timeout = TimeSpan.FromSeconds(10) };
                using ManagementBaseObject? outParams = wmiObj.InvokeMethod("hpqBIOSInt128", inParams, invokeOpts);
                if (outParams?["OutData"] is not ManagementBaseObject outData)
                {
                    string err = $"BIOS WMI 0x{command:X}/0x{commandType:X2} returned null OutData.";
                    LastWmiError = err;
                    return new WmiCommandResult(false, -1, [], err);
                }

                int returnCode = Convert.ToInt32(outData["rwReturnCode"]);
                byte[] data = outData["Data"] as byte[] ?? [];

                if (returnCode != 0)
                {
                    string err = $"BIOS WMI 0x{command:X}/0x{commandType:X2} returned code {returnCode}.";
                    LastWmiError = err;
                    return new WmiCommandResult(false, returnCode, data, err);
                }

                LastWmiError = null;
                return new WmiCommandResult(true, returnCode, data, null);
            }
            catch (Exception ex)
            {
                string err = $"BIOS WMI 0x{command:X}/0x{commandType:X2} failed: {ex.Message}";
                LastWmiError = err;
                return new WmiCommandResult(false, -1, [], err);
            }
        }
    }

    public WmiCommandResult InvokeBiosMethod(uint command, uint commandType, byte[]? inputData, string methodName)
    {
        lock (_wmiLock)
        {
            try
            {
                byte[] payload = inputData ?? [];
                var scope = new ManagementScope(WmiNamespace);
                scope.Connect();

                ManagementObject? targetInstance = null;
                try
                {
                    targetInstance = new ManagementObject(scope, new ManagementPath(InstancePath), null);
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
                    const string notFound = "No hpqBIntM WMI instance available.";
                    LastWmiError = notFound;
                    return new WmiCommandResult(false, -1, [], notFound);
                }

                using (targetInstance)
                {
                    using var inClass = new ManagementClass(scope, new ManagementPath("hpqBDataIn"), null);
                    using var reqInstance = inClass.CreateInstance();
                    reqInstance["Sign"] = SecuSignature;
                    reqInstance["Command"] = command;
                    reqInstance["CommandType"] = commandType;
                    reqInstance["Size"] = (uint)payload.Length;
                    if (payload.Length > 0)
                    {
                        reqInstance["hpqBData"] = payload;
                    }

                    using var interfaceClass = new ManagementClass(scope, new ManagementPath("hpqBIntM"), null);
                    using var inParams = interfaceClass.GetMethodParameters(methodName);
                    inParams["InData"] = reqInstance;

                    var invokeOpts = new InvokeMethodOptions { Timeout = TimeSpan.FromSeconds(10) };
                    using ManagementBaseObject? outParams = targetInstance.InvokeMethod(methodName, inParams, invokeOpts);
                    if (outParams?["OutData"] is not ManagementBaseObject reply)
                    {
                        string err = $"BIOS WMI {methodName} 0x{command:X}/0x{commandType:X2} returned null OutData.";
                        LastWmiError = err;
                        return new WmiCommandResult(false, -1, [], err);
                    }

                    int returnCode = Convert.ToInt32(reply["rwReturnCode"] ?? 0);
                    if (returnCode != 0)
                    {
                        string err = $"BIOS WMI {methodName} 0x{command:X}/0x{commandType:X2} returned code {returnCode}.";
                        LastWmiError = err;
                        return new WmiCommandResult(false, returnCode, [], err);
                    }

                    byte[] data = string.Equals(methodName, "hpqBIOSInt0", StringComparison.Ordinal)
                        ? []
                        : (reply["Data"] as byte[] ?? []);

                    LastWmiError = null;
                    return new WmiCommandResult(true, returnCode, data, null);
                }
            }
            catch (Exception ex)
            {
                string err = $"BIOS WMI {methodName} 0x{command:X}/0x{commandType:X2} failed: {ex.Message}";
                LastWmiError = err;
                return new WmiCommandResult(false, -1, [], err);
            }
        }
    }

    public int GetNumOfFan()
    {
        WmiCommandResult res = InvokeBios(CommandPerformance, SubGetNumOfFan, new byte[4]);
        if (res.Success && res.Data.Length > 0 && res.Data[0] > 0 && res.Data[0] <= 6)
        {
            return res.Data[0];
        }

        return 2;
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

    public bool? GetMaxFan()
    {
        WmiCommandResult res = InvokeBios(CommandPerformance, SubGetMaxFan, new byte[4]);
        return res.Success && res.Data.Length > 0 ? res.Data[0] != 0 : null;
    }

    public bool SetMaxFan(bool enabled)
    {
        byte[] input = [(byte)(enabled ? 1 : 0), 0x00, 0x00, 0x00];
        return InvokeBiosMethod(CommandPerformance, SubSetMaxFan, input, "hpqBIOSInt4").Success;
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
        byte[] input = new byte[4];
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
        byte level = (byte)((enabled ? 0x80 : 0x00) | clamped);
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
        WmiCommandResult res = InvokeBios(CommandGraphicsGet, SubGraphicsMode, []);
        if (res.Success && res.Data.Length > 0)
        {
            int raw = res.Data[0] & 0x7F;
            if (Enum.IsDefined(typeof(GpuMuxMode), raw))
            {
                return (GpuMuxMode)raw;
            }
        }

        return GpuMuxMode.Unknown;
    }

    public bool SetGraphicsMode(GpuMuxMode mode, bool needsReboot)
    {
        byte modeByte = needsReboot
            ? (byte)((int)mode & 0x7F)
            : (byte)((int)mode | 0x80);
        byte[] input = [modeByte, 0x00, 0x00, 0x00];
        return InvokeBios(CommandGraphicsSet, SubGraphicsMode, input).Success;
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

    public static (string SystemId, string ModelName, string CpuName, List<string> GpuNames) ReadSmbiosHardwareInfo()
    {
        string systemId = string.Empty;
        string modelName = string.Empty;
        string cpuName = string.Empty;
        var gpuNames = new List<string>();

        try
        {
            using var boardSearcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT Product FROM Win32_BaseBoard");
            foreach (ManagementObject obj in boardSearcher.Get())
            {
                systemId = (obj["Product"]?.ToString() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(systemId)) break;
            }
        }
        catch
        {
            // Ignore SMBIOS read errors in constrained environments.
        }

        try
        {
            using var csSearcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT Model FROM Win32_ComputerSystem");
            foreach (ManagementObject obj in csSearcher.Get())
            {
                modelName = (obj["Model"]?.ToString() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(modelName)) break;
            }
        }
        catch
        {
            // Ignore SMBIOS read errors.
        }

        try
        {
            using var cpuSearcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT Name FROM Win32_Processor");
            foreach (ManagementObject obj in cpuSearcher.Get())
            {
                cpuName = (obj["Name"]?.ToString() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(cpuName)) break;
            }
        }
        catch
        {
            // Ignore SMBIOS read errors.
        }

        try
        {
            using var gpuSearcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT Name FROM Win32_VideoController");
            foreach (ManagementObject obj in gpuSearcher.Get())
            {
                string name = (obj["Name"]?.ToString() ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(name) && !gpuNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    gpuNames.Add(name);
                }
            }
        }
        catch
        {
            // Ignore SMBIOS read errors.
        }

        return (systemId, modelName, cpuName, gpuNames);
    }
}
