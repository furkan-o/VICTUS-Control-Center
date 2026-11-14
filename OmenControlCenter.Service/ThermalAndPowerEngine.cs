using System.Runtime.InteropServices;
using System.Text;
using OmenControlCenter.Contracts;

namespace OmenControlCenter.Service;

/// <summary>
/// Core 2000ms background thermal, fan curve, power automation, BIOS WMI, and driver coordinator.
/// </summary>
public sealed class ThermalAndPowerEngine : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;

        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    private const uint MonitorDefaultToNearest = 2;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    private static readonly HashSet<string> ShellWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"
    };

    private readonly object _stateLock = new();
    private readonly BiosWmiClient _bios = new();
    private readonly WindowsPowerModeService _winPower = new();
    private readonly CpuTempFallbackReader _cpuTempReader;
    private readonly NvidiaGpuTempReader _nvidiaTempReader = new();
    private readonly DriverManager _driverManager = new();
    private readonly ServiceSettingsStore _settingsStore = new();
    private readonly ChargeControlManager _chargeManager;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    private HardwareCapabilitiesDto _capabilities = new();
    private PersistedServiceSettings _settings = new();
    private PowerControlProfile? _roareeProfile;
    private SwFanControlTable _fanTable = CreateFallbackFanTable();

    private double? _latestCpuTempC;
    private double? _latestGpuTempC;
    private double? _latestIrTempC;
    private double? _latestAmbientTempC;
    private List<int> _latestFanRpms = [];
    private GpuMuxMode _latestMuxMode = GpuMuxMode.Unknown;
    private bool _pendingRebootForMux;

    private double _ewmaKrpm = 22.0;
    private byte _lastAppliedCurveKrpm;
    private DateTime _lastManualFanHeartbeatUtc = DateTime.MinValue;
    private bool _dynamicBoostActive;
    private bool _autoBatteryEcoActive;
    private OmenPowerMode _modeBeforeAutoBattery = OmenPowerMode.Balanced;
    private bool _autoGamePerfActive;
    private OmenPowerMode _modeBeforeAutoGame = OmenPowerMode.Balanced;
    private int _gameDetectCounter;

    private ulong _prevIdleTime;
    private ulong _prevKernelTime;
    private ulong _prevUserTime;
    private bool _hasPrevCpuTimes;

    public ThermalAndPowerEngine()
    {
        _cpuTempReader = new CpuTempFallbackReader(_bios);
        _chargeManager = new ChargeControlManager(_bios, _settingsStore, () => _settings);
    }

    public void Start()
    {
        Initialize();
        _chargeManager.Start();
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => ControlLoopAsync(_cts.Token), _cts.Token);
    }

    public void Stop(bool isSystemShutdown = false)
    {
        try
        {
            _cts?.Cancel();
            _loopTask?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Ignore shutdown cancellation errors.
        }

        _chargeManager.Stop(isSystemShutdown);
    }

    public void HandleSuspend() => _chargeManager.HandleSuspend();

    public void HandleResume() => _chargeManager.HandleResume();

    public ChargeControlStatusDto GetChargeStatus() => _chargeManager.GetStatus();

    public (bool Success, string? Error) SetChargeConfig(ChargeControlConfigDto req) => _chargeManager.UpdateConfig(req);

    public (bool Success, string? Error) SetChargeBypass(ChargeBypassRequestDto req) => _chargeManager.SetBypass(req);

    public (bool Success, string? Error) SetChargeMode(SetChargeModeRequestDto req) => _chargeManager.SetManualFirmwareMode(req.Mode);

    public ChargeDiagnosticsReportDto RunChargeDiagnostics() => _chargeManager.RunDiagnostics();

    public HardwareCapabilitiesDto GetCapabilities()
    {
        lock (_stateLock)
        {
            _capabilities.OmenLightingDriverInstalled = _driverManager.IsOmenLightingDriverInstalled();
            return new HardwareCapabilitiesDto
            {
                SystemId = _capabilities.SystemId,
                ModelName = _capabilities.ModelName,
                CpuName = _capabilities.CpuName,
                GpuNames = [.. _capabilities.GpuNames],
                NumFans = _capabilities.NumFans,
                ThermalPolicyVersion = _capabilities.ThermalPolicyVersion,
                Is3Fan = _capabilities.Is3Fan,
                SupportedPowerModes = [.. _capabilities.SupportedPowerModes],
                SupportedGpuModes = [.. _capabilities.SupportedGpuModes],
                GpuSwitchNeedsReboot = _capabilities.GpuSwitchNeedsReboot,
                KeyboardType = _capabilities.KeyboardType,
                SupportsFourZoneWmi = _capabilities.SupportsFourZoneWmi,
                OmenLightingDriverInstalled = _capabilities.OmenLightingDriverInstalled,
                LampArrayDeviceCount = _capabilities.LampArrayDeviceCount
            };
        }
    }

    public ServiceStateDto GetState()
    {
        lock (_stateLock)
        {
            return new ServiceStateDto
            {
                PowerMode = _settings.PowerMode,
                ThermalMode = _settings.ThermalMode,
                ManualFanPercent = _settings.ManualFanPercent,
                IndependentFanControl = _settings.IndependentFanControl,
                ManualFan2Percent = _settings.ManualFan2Percent,
                DynamicFanCurveEnabled = _settings.DynamicFanCurveEnabled,
                ReferenceTemp = _settings.ReferenceTemp,
                CustomFanCurve = CloneCurve(_settings.CustomFanCurve),
                DynamicPowerEnabled = _settings.DynamicPowerEnabled,
                AutoEcoOnBattery = _settings.AutoEcoOnBattery,
                AutoPerformanceOnGame = _settings.AutoPerformanceOnGame,
                Win11PowerModeSync = _settings.Win11PowerModeSync,
                CurrentFanRpms = [.. _latestFanRpms],
                FanTableLevels = [.. _fanTable.Levels],
                CpuTempC = _latestCpuTempC,
                IrTempC = _latestIrTempC,
                AmbientTempC = _latestAmbientTempC,
                CurrentGpuMuxMode = _latestMuxMode,
                PendingRebootForMux = _pendingRebootForMux,
                FourZoneEnabled = _settings.FourZoneEnabled,
                FourZoneBrightness = _settings.FourZoneBrightness,
                FourZoneColors = [.. _settings.FourZoneColors],
                LastWmiError = _bios.LastWmiError
            };
        }
    }

    public (bool Success, string? Error) SetPowerMode(SetPowerModeRequest req)
    {
        lock (_stateLock)
        {
            _autoBatteryEcoActive = false;
            _autoGamePerfActive = false;
            _dynamicBoostActive = false;
            _settings.PowerMode = req.PowerMode;

            if (req.DynamicPowerEnabled.HasValue) _settings.DynamicPowerEnabled = req.DynamicPowerEnabled.Value;
            if (req.AutoEcoOnBattery.HasValue) _settings.AutoEcoOnBattery = req.AutoEcoOnBattery.Value;
            if (req.AutoPerformanceOnGame.HasValue) _settings.AutoPerformanceOnGame = req.AutoPerformanceOnGame.Value;
            if (req.Win11PowerModeSync.HasValue) _settings.Win11PowerModeSync = req.Win11PowerModeSync.Value;

            bool ok = ApplyPowerModeInternal(_settings.PowerMode, out string? error);
            _settingsStore.Save(_settings);
            return (ok, error);
        }
    }

    public (bool Success, string? Error) SetDynamicPower(bool enabled)
    {
        lock (_stateLock)
        {
            _settings.DynamicPowerEnabled = enabled;
            if (!enabled && _dynamicBoostActive)
            {
                _dynamicBoostActive = false;
                _bios.SetFanMode(_settings.PowerMode, _capabilities.ThermalPolicyVersion);
            }

            _settingsStore.Save(_settings);
            return (true, null);
        }
    }

    public (bool Success, string? Error) SetThermalControl(SetThermalControlRequest req)
    {
        lock (_stateLock)
        {
            _settings.ThermalMode = req.ThermalMode;
            _settings.IndependentFanControl = req.IndependentFanControl;
            _settings.ManualFanPercent = Math.Clamp(req.ManualFanPercent, 0, 100);
            _settings.ManualFan2Percent = req.IndependentFanControl
                ? Math.Clamp(req.ManualFan2Percent, 0, 100)
                : _settings.ManualFanPercent;
            _settings.DynamicFanCurveEnabled = req.DynamicFanCurveEnabled;
            _settings.ReferenceTemp = req.ReferenceTemp;
            if (req.CustomFanCurve is not null)
            {
                _settings.CustomFanCurve = CloneCurve(req.CustomFanCurve);
            }

            bool ok = ApplyThermalControlInternal(out string? error);
            _settingsStore.Save(_settings);
            return (ok, error);
        }
    }

    public (bool Success, string? Error) SetGraphicsMode(SetGraphicsModeRequest req)
    {
        lock (_stateLock)
        {
            bool ok = _bios.SetGraphicsMode(req.Mode, _capabilities.GpuSwitchNeedsReboot);
            if (!ok)
            {
                return (false, _bios.LastWmiError ?? "Failed to set GPU MUX mode via BIOS WMI.");
            }

            if (_capabilities.GpuSwitchNeedsReboot)
            {
                _pendingRebootForMux = true;
                _settings.PendingMuxTarget = req.Mode;
                _settings.PendingMuxChangedBootUtc = GetCurrentBootUtc();
            }
            else
            {
                _latestMuxMode = req.Mode;
                _pendingRebootForMux = false;
                _settings.PendingMuxTarget = null;
                _settings.PendingMuxChangedBootUtc = null;
            }

            _settingsStore.Save(_settings);
            return (true, null);
        }
    }

    public (bool Success, string? Error) SetFourZoneLighting(SetFourZoneLightingRequest req)
    {
        lock (_stateLock)
        {
            _settings.FourZoneEnabled = req.Enabled;
            _settings.FourZoneBrightness = Math.Clamp(req.Brightness, 0, 100);
            if (req.ZoneColors.Count > 0)
            {
                _settings.FourZoneColors = [.. req.ZoneColors.Take(4)];
            }

            bool ok = _bios.SetFourZoneBrightness(_settings.FourZoneEnabled, _settings.FourZoneBrightness);
            if (ok && _settings.FourZoneEnabled && _settings.FourZoneColors.Count > 0)
            {
                ok = _bios.SetZoneColors(_settings.FourZoneColors);
            }

            _settingsStore.Save(_settings);
            return ok ? (true, null) : (false, _bios.LastWmiError ?? "Failed to apply 4-Zone BIOS WMI lighting.");
        }
    }

    public (bool Success, string? Error) ResetToDefault(string scope)
    {
        lock (_stateLock)
        {
            string normalized = scope.Trim().ToLowerInvariant();
            bool resetPerf = normalized is "performance" or "thermal" or "all" or "";
            bool resetGraphics = normalized is "graphics" or "all";

            bool ok = true;
            string? error = null;

            if (resetPerf)
            {
                _autoBatteryEcoActive = false;
                _autoGamePerfActive = false;
                _dynamicBoostActive = false;
                _settings.PowerMode = OmenPowerMode.Balanced;
                _settings.ThermalMode = OmenThermalMode.Auto;
                _settings.ManualFanPercent = 50;
                _settings.IndependentFanControl = false;
                _settings.ManualFan2Percent = 50;
                _settings.DynamicFanCurveEnabled = false;
                _settings.ReferenceTemp = FanReferenceTemp.Cpu;
                _settings.CustomFanCurve = GetDefaultCurve();

                ok &= _bios.SetMaxFan(false);
                ok &= ApplyPowerModeInternal(_settings.PowerMode, out error);
                if (!ok && string.IsNullOrEmpty(error))
                {
                    error = _bios.LastWmiError;
                }
            }

            if (resetGraphics)
            {
                var (gfxOk, gfxErr) = SetGraphicsMode(new SetGraphicsModeRequest { Mode = GpuMuxMode.Hybrid });
                ok &= gfxOk;
                if (!gfxOk) error ??= gfxErr;
            }

            _settingsStore.Save(_settings);
            return (ok, error);
        }
    }

    public (bool Success, string? Error) InstallOmenLightingDriver()
    {
        KeyboardLightingType kbType;
        lock (_stateLock)
        {
            kbType = _capabilities.KeyboardType;
        }

        var result = _driverManager.InstallOmenLightingDriver(kbType);
        if (result.Success)
        {
            lock (_stateLock)
            {
                _capabilities.OmenLightingDriverInstalled = true;
            }
        }

        return result;
    }

    public (bool Success, string? Error) RebootSystem() => _driverManager.RebootSystem();

    private void Initialize()
    {
        lock (_stateLock)
        {
            LoadProfileData();
            _settings = _settingsStore.Load();

            var (systemId, modelName, cpuName, gpuNames) = BiosWmiClient.ReadSmbiosHardwareInfo();
            (DeviceEntry Device, DeviceProductEntry Product)? matchedDevice = !string.IsNullOrWhiteSpace(systemId)
                ? OmenDataLoader.FindDeviceBySsid(systemId)
                : null;

            int numFans = _bios.GetNumOfFan();
            int policyVersion = _bios.GetThermalPolicyVersion(systemId);
            byte[]? rawFanTable = _bios.GetFanTable();
            _fanTable = rawFanTable is { Length: > 2 }
                ? OmenDataLoader.ParseSwFanControlTable(rawFanTable, 22)
                : CreateFallbackFanTable();

            _ewmaKrpm = _fanTable.MinLevelKrpm;
            _latestMuxMode = _bios.GetGraphicsMode();
            KeyboardLightingType kbType = _bios.GetKeyboardType();
            bool supportsFourZone = _bios.GetFourZonePlatformInfo();

            if (_settings.CustomFanCurve is null || _settings.CustomFanCurve.CpuPoints.Count == 0)
            {
                _settings.CustomFanCurve = GetDefaultCurve();
            }

            if (_settings.FourZoneColors.Count == 0)
            {
                _settings.FourZoneColors = _bios.GetZoneColors() ?? [0xFFE5223E, 0xFFE5223E, 0xFFE5223E, 0xFFFFFFFF];
            }

            bool? fourZoneOn = _bios.GetFourZoneStatus();
            if (fourZoneOn.HasValue)
            {
                _settings.FourZoneEnabled = fourZoneOn.Value;
            }

            // Clear pending-reboot flag once the machine has rebooted since the MUX write.
            DateTime currentBootUtc = GetCurrentBootUtc();
            if (_settings.PendingMuxTarget.HasValue && _settings.PendingMuxChangedBootUtc.HasValue)
            {
                if ((currentBootUtc - _settings.PendingMuxChangedBootUtc.Value).TotalSeconds > 5.0)
                {
                    _pendingRebootForMux = false;
                    _settings.PendingMuxTarget = null;
                    _settings.PendingMuxChangedBootUtc = null;
                    _settingsStore.Save(_settings);
                }
                else
                {
                    _pendingRebootForMux = true;
                }
            }

            _capabilities = new HardwareCapabilitiesDto
            {
                SystemId = systemId,
                ModelName = matchedDevice?.Device.DisplayName ?? (string.IsNullOrWhiteSpace(modelName) ? "OMEN / Victus Laptop" : modelName),
                CpuName = cpuName,
                GpuNames = gpuNames,
                NumFans = numFans,
                ThermalPolicyVersion = policyVersion,
                Is3Fan = numFans >= 3,
                SupportedPowerModes =
                [
                    OmenPowerMode.Eco,
                    OmenPowerMode.Balanced,
                    OmenPowerMode.Performance
                ],
                SupportedGpuModes = _bios.GetSupportedGpuModes(),
                GpuSwitchNeedsReboot = true,
                KeyboardType = kbType,
                SupportsFourZoneWmi = supportsFourZone || kbType is KeyboardLightingType.FourZoneWithNumpad or KeyboardLightingType.FourZoneWithoutNumpad,
                OmenLightingDriverInstalled = _driverManager.IsOmenLightingDriverInstalled(),
                LampArrayDeviceCount = 0
            };

            // Restore persisted mode/thermal/lighting state at service startup.
            ApplyPowerModeInternal(_settings.PowerMode, out _);
            ApplyThermalControlInternal(out _);
            if (_capabilities.SupportsFourZoneWmi)
            {
                _bios.SetFourZoneBrightness(_settings.FourZoneEnabled, _settings.FourZoneBrightness);
                if (_settings.FourZoneEnabled && _settings.FourZoneColors.Count > 0)
                {
                    _bios.SetZoneColors(_settings.FourZoneColors);
                }
            }
        }
    }

    private async Task ControlLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                PeriodicTick();
            }
            catch
            {
                // Keep service loop resilient across individual telemetry/WMI failures.
            }

            try
            {
                await Task.Delay(2000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void PeriodicTick()
    {
        double? cpuTemp = _cpuTempReader.ReadCpuTempC();
        double? gpuTemp = _nvidiaTempReader.ReadGpuTempC();
        double? irTemp = _bios.GetSensorValue(0);
        double? ambientTemp = _bios.GetSensorValue(1);
        double cpuUsage = SampleCpuUsagePercent();

        lock (_stateLock)
        {
            _latestCpuTempC = cpuTemp;
            _latestGpuTempC = gpuTemp;
            _latestIrTempC = irTemp;
            _latestAmbientTempC = ambientTemp;
            _latestFanRpms = _bios.GetFanRpms(_capabilities.NumFans);

            EvaluatePowerAutomation(cpuUsage, gpuTemp);
            EvaluateDynamicPowerCoordination(cpuTemp, irTemp);
            EvaluateDynamicFanCurve(cpuTemp, gpuTemp, irTemp);

            if (_settings.ThermalMode == OmenThermalMode.Manual &&
                !_settings.DynamicFanCurveEnabled &&
                (DateTime.UtcNow - _lastManualFanHeartbeatUtc) >= TimeSpan.FromSeconds(30))
            {
                int fan2Pct = _settings.IndependentFanControl ? _settings.ManualFan2Percent : _settings.ManualFanPercent;
                byte level1Krpm = _fanTable.PercentToFanKrpm(_settings.ManualFanPercent, 0);
                byte level2Krpm = _fanTable.PercentToFanKrpm(fan2Pct, 1);
                byte? level3Krpm = _capabilities.Is3Fan ? _fanTable.PercentToFanKrpm(fan2Pct, 2) : null;
                _bios.SetSwFanControlLevel(level1Krpm, level2Krpm, level3Krpm);
                _lastManualFanHeartbeatUtc = DateTime.UtcNow;
            }
        }
    }

    private void EvaluatePowerAutomation(double cpuUsage, double? gpuTemp)
    {
        bool onBattery = GetSystemPowerStatus(out SYSTEM_POWER_STATUS powerStatus) && powerStatus.ACLineStatus == 0;

        if (_settings.AutoEcoOnBattery)
        {
            if (onBattery && !_autoBatteryEcoActive)
            {
                if (_settings.PowerMode != OmenPowerMode.Eco)
                {
                    _modeBeforeAutoBattery = _settings.PowerMode;
                    _settings.PowerMode = OmenPowerMode.Eco;
                    _autoBatteryEcoActive = true;
                    ApplyPowerModeInternal(OmenPowerMode.Eco, out _);
                }
            }
            else if (!onBattery && _autoBatteryEcoActive)
            {
                _autoBatteryEcoActive = false;
                _settings.PowerMode = _modeBeforeAutoBattery;
                ApplyPowerModeInternal(_settings.PowerMode, out _);
            }
        }
        else if (_autoBatteryEcoActive)
        {
            _autoBatteryEcoActive = false;
        }

        if (_settings.AutoPerformanceOnGame && !(onBattery && _settings.AutoEcoOnBattery))
        {
            bool heavyOrFullscreen = IsForegroundFullscreen() || cpuUsage >= 80.0 || (gpuTemp.HasValue && gpuTemp.Value >= 68.0);
            if (heavyOrFullscreen)
            {
                _gameDetectCounter = Math.Min(3, _gameDetectCounter + 1);
                if (_gameDetectCounter >= 2 && !_autoGamePerfActive && _settings.PowerMode != OmenPowerMode.Performance)
                {
                    _modeBeforeAutoGame = _settings.PowerMode;
                    _settings.PowerMode = OmenPowerMode.Performance;
                    _autoGamePerfActive = true;
                    ApplyPowerModeInternal(OmenPowerMode.Performance, out _);
                }
            }
            else
            {
                _gameDetectCounter = Math.Max(0, _gameDetectCounter - 1);
                if (_gameDetectCounter == 0 && _autoGamePerfActive)
                {
                    _autoGamePerfActive = false;
                    _settings.PowerMode = _modeBeforeAutoGame;
                    ApplyPowerModeInternal(_settings.PowerMode, out _);
                }
            }
        }
    }

    private void EvaluateDynamicPowerCoordination(double? cpuTemp, double? irTemp)
    {
        if (!_settings.DynamicPowerEnabled || _settings.ThermalMode != OmenThermalMode.Auto)
        {
            return;
        }

        int irOverheat = _roareeProfile?.IrOverheatThreshold.FirstOrDefault() is > 0 and var o ? o : 57;
        int irRelease = _roareeProfile?.IrReleaseThreshold.FirstOrDefault() is > 0 and var r ? r : 47;
        int cpuThrottlePerf = _roareeProfile?.TemperatureThrottlingPerformance is > 0 and var p ? p : 93;

        bool hot = (irTemp.HasValue && irTemp.Value >= irOverheat) ||
                   (cpuTemp.HasValue && cpuTemp.Value >= cpuThrottlePerf);
        bool cooled = (!irTemp.HasValue || irTemp.Value <= irRelease) &&
                      (!cpuTemp.HasValue || cpuTemp.Value <= cpuThrottlePerf - 8);

        if (hot && !_dynamicBoostActive)
        {
            _dynamicBoostActive = true;
            // Apply Cool/Balanced thermal table bias when approaching skin/IR thermal limits.
            _bios.SetFanMode(OmenPowerMode.Cool, _capabilities.ThermalPolicyVersion);
        }
        else if (cooled && _dynamicBoostActive)
        {
            _dynamicBoostActive = false;
            _bios.SetFanMode(_settings.PowerMode, _capabilities.ThermalPolicyVersion);
        }
    }

    private void EvaluateDynamicFanCurve(double? cpuTemp, double? gpuTemp, double? irTemp)
    {
        if (_settings.ThermalMode != OmenThermalMode.Manual || !_settings.DynamicFanCurveEnabled)
        {
            return;
        }

        double refTemp = _settings.ReferenceTemp switch
        {
            FanReferenceTemp.Gpu => gpuTemp ?? cpuTemp ?? 50.0,
            FanReferenceTemp.Ir => irTemp ?? cpuTemp ?? 40.0,
            _ => cpuTemp ?? gpuTemp ?? 50.0
        };

        FanCurveTableDto curve = _settings.CustomFanCurve ?? GetDefaultCurve();
        List<FanCurvePointDto> points = _settings.ReferenceTemp switch
        {
            FanReferenceTemp.Gpu when curve.GpuPoints.Count > 0 => curve.GpuPoints,
            FanReferenceTemp.Ir when curve.IrPoints.Count > 0 => curve.IrPoints,
            _ => curve.CpuPoints
        };

        if (points.Count == 0)
        {
            return;
        }

        var temps = points.Select(p => p.TemperatureC).ToList();
        var speeds = points.Select(p => p.SpeedKrpm).ToList();
        double rawTarget = OmenDataLoader.InterpolateCurve(temps, speeds, refTemp);

        SwFanControlPreset? preset = _settings.PowerMode == OmenPowerMode.Performance
            ? _roareeProfile?.SwFanControlCustomPerformance
            : _roareeProfile?.SwFanControlCustomFanCurve ?? _roareeProfile?.SwFanControlCustomDefault;

        double lambdaInc = preset is { LambdaIncrease: > 0 } ? preset.LambdaIncrease : 0.1;
        double lambdaDec = preset is { LambdaDecrease: > 0 } ? preset.LambdaDecrease : 0.1;
        bool isIdle = refTemp <= 45.0;

        _ewmaKrpm = OmenDataLoader.UpdateEwma(_ewmaKrpm, rawTarget, lambdaInc, lambdaDec, isIdle);
        int maxLevel = Math.Max(_fanTable.MinLevelKrpm, _fanTable.MaxLevelKrpm);
        byte targetKrpm = (byte)Math.Clamp((int)Math.Round(_ewmaKrpm), _fanTable.MinLevelKrpm, Math.Min(255, maxLevel));

        if (targetKrpm != _lastAppliedCurveKrpm)
        {
            _lastAppliedCurveKrpm = targetKrpm;
            _bios.SetSwFanControlLevel(targetKrpm, targetKrpm, _capabilities.Is3Fan ? targetKrpm : null);
        }
    }

    private bool ApplyPowerModeInternal(OmenPowerMode mode, out string? error)
    {
        bool biosOk = _bios.SetFanMode(mode, _capabilities.ThermalPolicyVersion);
        error = biosOk ? null : _bios.LastWmiError;

        if (_settings.Win11PowerModeSync)
        {
            if (!_winPower.TryApplyPowerMode(mode, out string? winErr))
            {
                error ??= winErr;
            }
        }

        return biosOk;
    }

    private bool ApplyThermalControlInternal(out string? error)
    {
        error = null;
        switch (_settings.ThermalMode)
        {
            case OmenThermalMode.Max:
                _lastAppliedCurveKrpm = 0;
                bool maxOk = _bios.SetMaxFan(true);
                error = maxOk ? null : _bios.LastWmiError;
                return maxOk;

            case OmenThermalMode.Manual:
                if (_bios.GetMaxFan() == true)
                {
                    _bios.SetMaxFan(false);
                    Thread.Sleep(50);
                }
                if (_settings.DynamicFanCurveEnabled)
                {
                    _lastAppliedCurveKrpm = 0;
                    EvaluateDynamicFanCurve(_latestCpuTempC, _latestGpuTempC, _latestIrTempC);
                    error = _bios.LastWmiError;
                    return error is null;
                }
                else
                {
                    int fan2Pct = _settings.IndependentFanControl ? _settings.ManualFan2Percent : _settings.ManualFanPercent;
                    byte level1Krpm = _fanTable.PercentToFanKrpm(_settings.ManualFanPercent, 0);
                    byte level2Krpm = _fanTable.PercentToFanKrpm(fan2Pct, 1);
                    byte? level3Krpm = _capabilities.Is3Fan ? _fanTable.PercentToFanKrpm(fan2Pct, 2) : null;
                    bool manualOk = _bios.SetSwFanControlLevel(level1Krpm, level2Krpm, level3Krpm);
                    _lastManualFanHeartbeatUtc = DateTime.UtcNow;
                    error = manualOk ? null : _bios.LastWmiError;
                    return manualOk;
                }

            default:
                _lastAppliedCurveKrpm = 0;
                bool autoOk = _bios.SetMaxFan(false) && _bios.SetFanMode(_settings.PowerMode, _capabilities.ThermalPolicyVersion);
                error = autoOk ? null : _bios.LastWmiError;
                return autoOk;
        }
    }

    private void LoadProfileData()
    {
        try
        {
            _roareeProfile = OmenDataLoader.LoadRoareeProfile();
        }
        catch
        {
            _roareeProfile = null;
        }
    }

    private FanCurveTableDto GetDefaultCurve()
    {
        if (_roareeProfile is not null)
        {
            return OmenDataLoader.ToFanCurveTableDto(_roareeProfile.SwFanControlCustomFanCurve);
        }

        return new FanCurveTableDto
        {
            CpuPoints =
            [
                new(40, 22), new(50, 24), new(60, 28), new(70, 35),
                new(80, 44), new(90, 54), new(95, 58)
            ],
            GpuPoints =
            [
                new(40, 22), new(50, 24), new(60, 28), new(70, 35),
                new(80, 44), new(90, 54), new(95, 58)
            ],
            IrPoints =
            [
                new(30, 22), new(38, 25), new(44, 32), new(50, 42), new(56, 56)
            ]
        };
    }

    private static FanCurveTableDto CloneCurve(FanCurveTableDto? src)
    {
        if (src is null)
        {
            return new FanCurveTableDto();
        }

        return new FanCurveTableDto
        {
            CpuPoints = [.. src.CpuPoints],
            GpuPoints = [.. src.GpuPoints],
            IrPoints = [.. src.IrPoints]
        };
    }

    private static SwFanControlTable CreateFallbackFanTable()
    {
        var levels = new List<FanTableLevelDto>();
        for (int krpm = 22; krpm <= 58; krpm++)
        {
            int db = 33 + (int)Math.Round((krpm - 22) * (20.0 / 36.0));
            levels.Add(new FanTableLevelDto
            {
                LevelIndex = krpm - 22,
                FanRpms = [krpm * 100, krpm * 100],
                NoiseDb = db
            });
        }

        return new SwFanControlTable(2, 22, levels);
    }

    private double SampleCpuUsagePercent()
    {
        if (!GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt))
        {
            return 0;
        }

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        if (!_hasPrevCpuTimes)
        {
            _prevIdleTime = idle;
            _prevKernelTime = kernel;
            _prevUserTime = user;
            _hasPrevCpuTimes = true;
            return 0;
        }

        ulong dIdle = idle - _prevIdleTime;
        ulong dKernel = kernel - _prevKernelTime;
        ulong dUser = user - _prevUserTime;

        _prevIdleTime = idle;
        _prevKernelTime = kernel;
        _prevUserTime = user;

        ulong total = dKernel + dUser;
        if (total == 0) return 0;

        double usage = (double)(total - dIdle) / total * 100.0;
        return Math.Clamp(usage, 0.0, 100.0);
    }

    private static bool IsForegroundFullscreen()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || IsIconic(hwnd))
            {
                return false;
            }

            var sb = new StringBuilder(128);
            if (GetClassNameW(hwnd, sb, sb.Capacity) > 0 && ShellWindowClasses.Contains(sb.ToString()))
            {
                return false;
            }

            if (!GetWindowRect(hwnd, out RECT winRect))
            {
                return false;
            }

            IntPtr hMon = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfoW(hMon, ref mi))
            {
                return false;
            }

            return winRect.Left <= mi.rcMonitor.Left &&
                   winRect.Top <= mi.rcMonitor.Top &&
                   winRect.Right >= mi.rcMonitor.Right &&
                   winRect.Bottom >= mi.rcMonitor.Bottom;
        }
        catch
        {
            return false;
        }
    }

    private static DateTime GetCurrentBootUtc() =>
        DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    public void Dispose()
    {
        Stop(isSystemShutdown: false);
        _cts?.Dispose();
        _chargeManager.Dispose();
        _cpuTempReader.Dispose();
    }
}
