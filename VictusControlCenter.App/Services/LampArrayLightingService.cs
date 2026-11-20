using Microsoft.Win32;
using VictusControlCenter.Contracts;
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
public sealed class LampArrayLightingService : IDisposable
{
    private const string LightingRegistryRoot = @"Software\Microsoft\Lighting";
    private const string LightingDevicesKey = @"Software\Microsoft\Lighting\Devices";
    private const string OmenLightingParamsKey = @"SYSTEM\CurrentControlSet\Services\OMENLighting\Parameters";

    private readonly object _effectLock = new();
    private CancellationTokenSource? _effectCts;
    private Task? _effectTask;
    private volatile bool _idlePaused;
    private bool _disposed;

    public bool HasActiveEffect
    {
        get
        {
            lock (_effectLock)
            {
                return _effectCts is not null;
            }
        }
    }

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

    public void SetIdlePaused(bool paused)
    {
        _idlePaused = paused;
    }

    public void StartEffect(
        LightingEffectMode mode,
        Color[] baseZoneColors,
        int speedPercent,
        double brightnessScale)
    {
        StopEffect();

        if (_disposed || mode == LightingEffectMode.Static)
        {
            return;
        }

        Color[] copiedBase = baseZoneColors is { Length: >= 4 }
            ? [baseZoneColors[0], baseZoneColors[1], baseZoneColors[2], baseZoneColors[3]]
            : [Color.FromArgb(255, 229, 34, 62), Color.FromArgb(255, 229, 34, 62), Color.FromArgb(255, 229, 34, 62), Color.FromArgb(255, 255, 255, 255)];

        int clampedSpeed = Math.Clamp(speedPercent, 10, 100);
        double clampedScale = Math.Clamp(brightnessScale, 0.0, 1.0);

        lock (_effectLock)
        {
            if (_disposed)
            {
                return;
            }

            _effectCts = new CancellationTokenSource();
            CancellationToken ct = _effectCts.Token;
            _effectTask = Task.Run(() => RunEffectLoopAsync(mode, copiedBase, clampedSpeed, clampedScale, ct), ct);
        }
    }

    public void StopEffect()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_effectLock)
        {
            cts = _effectCts;
            task = _effectTask;
            _effectCts = null;
            _effectTask = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
                task?.Wait(TimeSpan.FromMilliseconds(500));
            }
            catch
            {
                // Ignore cancellation errors when stopping effect loop.
            }
            cts.Dispose();
        }
    }

    private async Task RunEffectLoopAsync(
        LightingEffectMode mode,
        Color[] baseZones,
        int speedPercent,
        double brightnessScale,
        CancellationToken ct)
    {
        List<LampArray>? cachedDevices = null;
        double phase = 0;
        bool wasIdleBlanked = false;
        Color[] frameZones = new Color[4];

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (cachedDevices is null || cachedDevices.Count == 0)
                {
                    cachedDevices = await AcquireEnabledLampArraysAsync(ct).ConfigureAwait(false);
                }

                if (cachedDevices.Count > 0)
                {
                    if (_idlePaused)
                    {
                        if (!wasIdleBlanked)
                        {
                            Color black = Color.FromArgb(255, 0, 0, 0);
                            Array.Fill(frameZones, black);
                            ApplyZonesToCachedDevices(cachedDevices, frameZones);
                            wasIdleBlanked = true;
                        }
                    }
                    else
                    {
                        wasIdleBlanked = false;
                        ComputeEffectColors(mode, baseZones, speedPercent, brightnessScale, ref phase, frameZones);
                        ApplyZonesToCachedDevices(cachedDevices, frameZones);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                cachedDevices = null;
            }

            try
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static async Task<List<LampArray>> AcquireEnabledLampArraysAsync(CancellationToken ct)
    {
        var result = new List<LampArray>();
        DeviceInformationCollection infos = await DeviceInformation.FindAllAsync(LampArray.GetDeviceSelector()).AsTask(ct).ConfigureAwait(false);
        foreach (DeviceInformation info in infos)
        {
            LampArray? lampArray = await LampArray.FromIdAsync(info.Id).AsTask(ct).ConfigureAwait(false);
            if (lampArray is not null && lampArray.IsEnabled && lampArray.LampCount > 0)
            {
                result.Add(lampArray);
            }
        }
        return result;
    }

    private static void ApplyZonesToCachedDevices(List<LampArray> devices, Color[] zones)
    {
        foreach (LampArray lampArray in devices)
        {
            if (!lampArray.IsEnabled)
            {
                continue;
            }

            int count = lampArray.LampCount;
            if (count <= 0)
            {
                continue;
            }

            if (count == 1)
            {
                lampArray.SetColor(zones[0]);
                continue;
            }

            int[] indices = new int[count];
            Color[] mapped = new Color[count];
            for (int i = 0; i < count; i++)
            {
                indices[i] = i;
                int colorIdx = (i * zones.Length) / count;
                mapped[i] = zones[Math.Clamp(colorIdx, 0, zones.Length - 1)];
            }
            lampArray.SetColorsForIndices(mapped, indices);
        }
    }

    private static void ComputeEffectColors(
        LightingEffectMode mode,
        Color[] baseZones,
        int speedPercent,
        double scale,
        ref double phase,
        Color[] output)
    {
        double step = 0.03 + (speedPercent / 100.0) * 0.14;
        phase = (phase + step) % 360.0;

        switch (mode)
        {
            case LightingEffectMode.Breathing:
            {
                double factor = (0.15 + 0.85 * (0.5 + 0.5 * Math.Sin(phase))) * scale;
                for (int i = 0; i < 4; i++)
                {
                    output[i] = ScaleColor(baseZones[i], factor);
                }
                break;
            }
            case LightingEffectMode.ColorCycle:
            {
                double baseDeg = (phase * 45.0) % 360.0;
                for (int i = 0; i < 4; i++)
                {
                    output[i] = ScaleColor(HsvToRgb((baseDeg + i * 30.0) % 360.0, 1.0, 1.0), scale);
                }
                break;
            }
            case LightingEffectMode.TemperatureReactive:
            {
                TelemetryFrame? frame = AppServiceLocator.TelemetryHub.LatestFrame;
                double cpuT = frame?.ServiceState?.CpuTempC ?? frame?.Vitals.CpuTempC ?? 50.0;
                double gpuT = frame?.Vitals.DiscreteGpuTempC ?? frame?.ServiceState?.GpuTempC ?? 0.0;
                double maxT = Math.Max(cpuT, gpuT);
                Color tempColor = maxT <= 50.0
                    ? Color.FromArgb(255, 0, 230, 118)
                    : maxT <= 75.0
                        ? LerpColor(Color.FromArgb(255, 0, 230, 118), Color.FromArgb(255, 255, 179, 0), (maxT - 50.0) / 25.0)
                        : LerpColor(Color.FromArgb(255, 255, 179, 0), Color.FromArgb(255, 229, 34, 62), Math.Clamp((maxT - 75.0) / 20.0, 0.0, 1.0));
                Array.Fill(output, ScaleColor(tempColor, scale));
                break;
            }
            case LightingEffectMode.BatteryLevel:
            {
                byte pct = AppServiceLocator.TelemetryHub.LatestFrame?.ChargeStatus?.CapacityPercent ?? 100;
                Color battColor = pct <= 20
                    ? Color.FromArgb(255, 229, 34, 62)
                    : pct <= 60
                        ? LerpColor(Color.FromArgb(255, 229, 34, 62), Color.FromArgb(255, 255, 179, 0), (pct - 20.0) / 40.0)
                        : LerpColor(Color.FromArgb(255, 255, 179, 0), Color.FromArgb(255, 0, 230, 118), Math.Clamp((pct - 60.0) / 30.0, 0.0, 1.0));
                Array.Fill(output, ScaleColor(battColor, scale));
                break;
            }
            default:
            {
                for (int i = 0; i < 4; i++)
                {
                    output[i] = ScaleColor(baseZones[i], scale);
                }
                break;
            }
        }
    }

    private static Color ScaleColor(Color c, double factor)
        => Color.FromArgb(
            255,
            (byte)Math.Clamp((int)Math.Round(c.R * factor), 0, 255),
            (byte)Math.Clamp((int)Math.Round(c.G * factor), 0, 255),
            (byte)Math.Clamp((int)Math.Round(c.B * factor), 0, 255));

    private static Color LerpColor(Color a, Color b, double t)
    {
        double k = Math.Clamp(t, 0.0, 1.0);
        return Color.FromArgb(
            255,
            (byte)Math.Clamp((int)Math.Round(a.R + (b.R - a.R) * k), 0, 255),
            (byte)Math.Clamp((int)Math.Round(a.G + (b.G - a.G) * k), 0, 255),
            (byte)Math.Clamp((int)Math.Round(a.B + (b.B - a.B) * k), 0, 255));
    }

    private static Color HsvToRgb(double hDeg, double s, double v)
    {
        double h = (hDeg % 360.0) / 60.0;
        int sector = (int)Math.Floor(h);
        double f = h - sector;
        double p = v * (1.0 - s);
        double q = v * (1.0 - s * f);
        double t = v * (1.0 - s * (1.0 - f));
        (double r, double g, double b) = sector switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q)
        };
        return Color.FromArgb(
            255,
            (byte)Math.Clamp((int)Math.Round(r * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round(g * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round(b * 255.0), 0, 255));
    }

    public void Dispose()
    {
        _disposed = true;
        StopEffect();
    }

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
