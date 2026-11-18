using Microsoft.Win32;
using Windows.Devices.Enumeration;
using Windows.Devices.Lights;
using Windows.System;
using Windows.UI;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Summary of an attached Windows Dynamic Lighting LampArray device.
/// </summary>
public sealed class LampArrayDeviceSummary
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int LampCount { get; set; }
    public bool IsEnabled { get; set; }
    public bool IsVhfOmen { get; set; }
}

/// <summary>
/// Snapshot of Windows Dynamic Lighting registry flags and LampArray devices.
/// </summary>
public sealed class LampArrayStatusSnapshot
{
    public bool GlobalAmbientLightingEnabled { get; set; }
    public bool AnyDeviceEnabled { get; set; }
    public bool OmenLightingServiceInstalled { get; set; }
    public int? ConfiguredLightingDeviceType { get; set; }
    public List<LampArrayDeviceSummary> Devices { get; set; } = [];
}

/// <summary>
/// Enumerates and controls Windows Dynamic Lighting (LampArray) devices natively via WinRT.
/// </summary>
public sealed class LampArrayLightingService
{
    private const string LightingRegistryRoot = @"Software\Microsoft\Lighting";
    private const string LightingDevicesKey = @"Software\Microsoft\Lighting\Devices";
    private const string OmenLightingParamsKey = @"SYSTEM\CurrentControlSet\Services\OMENLighting\Parameters";

    public async Task<LampArrayStatusSnapshot> GetStatusAsync(CancellationToken ct = default)
    {
        var snapshot = new LampArrayStatusSnapshot
        {
            GlobalAmbientLightingEnabled = ReadGlobalAmbientLightingEnabled(),
            OmenLightingServiceInstalled = CheckOmenLightingServiceExists(out int? configuredDevice),
            ConfiguredLightingDeviceType = configuredDevice
        };

        try
        {
            string selector = LampArray.GetDeviceSelector();
            DeviceInformationCollection infos = await DeviceInformation.FindAllAsync(selector).AsTask(ct).ConfigureAwait(false);

            foreach (DeviceInformation info in infos)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                bool devEnabled = ReadDeviceAmbientLightingEnabled(info.Id, snapshot.GlobalAmbientLightingEnabled);
                bool isVhf = info.Id.Contains("HID_DEVICE_SYSTEM_VHF", StringComparison.OrdinalIgnoreCase) ||
                             info.Id.Contains("VID_0461", StringComparison.OrdinalIgnoreCase);

                int lampCount = 0;
                bool lampEnabled = devEnabled;
                try
                {
                    LampArray? lampArray = await LampArray.FromIdAsync(info.Id).AsTask(ct).ConfigureAwait(false);
                    if (lampArray is not null)
                    {
                        lampCount = lampArray.LampCount;
                        lampEnabled = lampArray.IsEnabled && devEnabled;
                    }
                }
                catch
                {
                    // Device may be busy or exclusively owned by Windows Settings.
                }

                if (lampEnabled)
                {
                    snapshot.AnyDeviceEnabled = true;
                }

                snapshot.Devices.Add(new LampArrayDeviceSummary
                {
                    Id = info.Id,
                    Name = string.IsNullOrWhiteSpace(info.Name) ? "LampArray Device" : info.Name,
                    LampCount = lampCount,
                    IsEnabled = lampEnabled,
                    IsVhfOmen = isVhf
                });
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // LampArray API requires Windows 11 22H2+ (22621.2361+).
        }

        return snapshot;
    }

    public async Task<(bool Success, string? Error)> SetZoneColorsAsync(IReadOnlyList<Color> colors, CancellationToken ct = default)
    {
        if (colors.Count == 0)
        {
            return (false, "No colors provided.");
        }

        try
        {
            DeviceInformationCollection infos = await DeviceInformation.FindAllAsync(LampArray.GetDeviceSelector()).AsTask(ct).ConfigureAwait(false);
            if (infos.Count == 0)
            {
                return (false, "No Windows Dynamic Lighting LampArray devices detected.");
            }

            int updated = 0;
            foreach (DeviceInformation info in infos)
            {
                LampArray? lampArray = await LampArray.FromIdAsync(info.Id).AsTask(ct).ConfigureAwait(false);
                if (lampArray is null || !lampArray.IsEnabled)
                {
                    continue;
                }

                int count = lampArray.LampCount;
                if (count <= 0)
                {
                    continue;
                }

                if (colors.Count == 1 || count == 1)
                {
                    lampArray.SetColor(colors[0]);
                }
                else
                {
                    int[] indices = new int[count];
                    Color[] mapped = new Color[count];
                    for (int i = 0; i < count; i++)
                    {
                        indices[i] = i;
                        int colorIdx = (i * colors.Count) / count;
                        mapped[i] = colors[Math.Clamp(colorIdx, 0, colors.Count - 1)];
                    }

                    lampArray.SetColorsForIndices(mapped, indices);
                }

                updated++;
            }

            return updated > 0
                ? (true, null)
                : (false, "LampArray devices exist, but Windows Dynamic Lighting control is disabled or held by OS background.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public Task<bool> OpenWindowsDynamicLightingSettingsAsync()
        => Launcher.LaunchUriAsync(new Uri("ms-settings:personalization-lighting")).AsTask();

    private static bool ReadGlobalAmbientLightingEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(LightingRegistryRoot);
            object? val = key?.GetValue("AmbientLightingEnabled");
            return val is int intVal ? intVal != 0 : false;
        }
        catch
        {
            return false;
        }
    }

    private static bool ReadDeviceAmbientLightingEnabled(string deviceId, bool globalDefault)
    {
        try
        {
            string simpleId = deviceId.StartsWith(@"\\?\", StringComparison.Ordinal)
                ? deviceId[4..]
                : deviceId;

            using RegistryKey? key = Registry.CurrentUser.OpenSubKey($@"{LightingDevicesKey}\{simpleId}");
            object? val = key?.GetValue("AmbientLightingEnabled");
            if (val is int intVal)
            {
                return intVal != 0;
            }
        }
        catch
        {
            // Fall through to global state.
        }

        return globalDefault;
    }

    private static bool CheckOmenLightingServiceExists(out int? lightingDevice)
    {
        lightingDevice = null;
        try
        {
            using RegistryKey? svcKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\OMENLighting");
            if (svcKey is null)
            {
                return false;
            }

            using RegistryKey? paramKey = Registry.LocalMachine.OpenSubKey(OmenLightingParamsKey);
            if (paramKey?.GetValue("LightingDevice") is int ld)
            {
                lightingDevice = ld;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
