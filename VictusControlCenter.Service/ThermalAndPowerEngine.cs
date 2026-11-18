using System.Runtime.InteropServices;
using System.Text;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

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
    private readonly OmenKeyWatcher _omenKeyWatcher = new();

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

    private double _ewmaKrpm = 18.0;
    private byte _lastAppliedCurveKrpm;
    private bool _curveNeedsSeed = true;
    private bool _wasMaxFanActive;
    private DateTime _lastManualFanHeartbeatUtc = DateTime.MinValue;
    private bool _dynamicBoostActive;
    private bool _autoBatteryEcoActive;
    private OmenPowerMode _modeBeforeAutoBattery = OmenPowerMode.Balanced;
    private bool _autoGamePerfActive;
    private OmenPowerMode _modeBeforeAutoGame = OmenPowerMode.Balanced;
    private int _gameDetectCounter;
    private int _effectivePl1Watts = 55;
    private int _lastAppliedPl1Watts;
    private int _lastAppliedPl2Watts;
    private DateTime _lastPowerLimitHeartbeatUtc = DateTime.MinValue;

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
        _omenKeyWatcher.Start();
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => ControlLoopAsync(_cts.Token), _cts.Token);
    }

    public void Stop(bool isSystemShutdown = false)
    {
        if (isSystemShutdown)
        {
            _chargeManager.PrepareForShutdown("shutdown");
            _chargeManager.Stop(isSystemShutdown: true);
            _omenKeyWatcher.Stop();
            try
            {
                _cts?.Cancel();
                _loopTask?.Wait(TimeSpan.FromMilliseconds(500));
            }
            catch
            {
                // Ignore shutdown cancellation errors.
            }
            return;
        }

        try
        {
            _cts?.Cancel();
            _loopTask?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Ignore shutdown cancellation errors.
        }

        _omenKeyWatcher.Stop();
        _chargeManager.Stop(isSystemShutdown: false);
    }

    public void PrepareForShutdown(string trigger = "preshutdown") => _chargeManager.PrepareForShutdown(trigger);

    public void HandleSessionEnding() => _chargeManager.HandleSessionEnding();

    public void HandleSessionLogon() => _chargeManager.HandleSessionLogon();

    public void HandleSuspend() => _chargeManager.HandleSuspend();

    public void HandleResume() => _chargeManager.HandleResume();

    public ChargeControlStatusDto GetChargeStatus() => _chargeManager.GetStatus();

    public (bool Success, string? Error) SetChargeConfig(ChargeControlConfigDto req) => _chargeManager.UpdateConfig(req);

    public (bool Success, string? Error) SetChargeBypass(ChargeBypassRequestDto req) => _chargeManager.SetBypass(req);

    public (bool Success, string? Error) SetChargeMode(SetChargeModeRequestDto req) => _chargeManager.SetManualFirmwareMode(req.Mode);

    public (bool Success, string? Error) SetBatteryCalibration(BatteryCalibrationRequestDto req) => _chargeManager.SetBatteryCalibration(req);

    public (bool Success, string? Error) SetAdaptiveBatteryOptimizer(SetAdaptiveBatteryOptimizerRequestDto req)
        => _chargeManager.SetAdaptiveBatteryOptimizer(req.Enabled);

    public ChargeDiagnosticsReportDto RunChargeDiagnostics() => _chargeManager.RunDiagnostics();

    public HardwareCapabilitiesDto GetCapabilities()
    {
        lock (_stateLock)
        {
            _capabilities.OmenLightingDriverInstalled = _driverManager.IsOmenLightingDriverInstalled();
            return new HardwareCapabilitiesDto
            {
                SystemId = _capabilities.SystemId,
                SystemSku = _capabilities.SystemSku,
                SystemModel = _capabilities.SystemModel,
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
            _latestCpuTempC ??= _cpuTempReader.ReadCpuTempC(_settings.BypassIrSensor);
            _latestGpuTempC ??= _nvidiaTempReader.ReadGpuTempC();
            if (!_settings.BypassIrSensor && !_latestIrTempC.HasValue)
            {
                _latestIrTempC = _bios.GetSensorValue(0);
            }

            return new ServiceStateDto
            {
                PowerMode = _settings.PowerMode,
                ThermalMode = _settings.ThermalMode,
                ManualFanPercent = _settings.ManualFanPercent,
                IndependentFanControl = _settings.IndependentFanControl,
                ManualFan2Percent = _settings.ManualFan2Percent,
                DynamicFanCurveEnabled = _settings.DynamicFanCurveEnabled,
                ReferenceTemp = (_settings.BypassIrSensor && _settings.ReferenceTemp == FanReferenceTemp.Ir)
                    ? FanReferenceTemp.Cpu
                    : _settings.ReferenceTemp,
                CustomFanCurve = OmenDataLoader.NormalizeFanCurveTable(CloneCurve(_settings.CustomFanCurve)),
                DynamicPowerEnabled = _settings.DynamicPowerEnabled,
                BypassIrSensor = _settings.BypassIrSensor,
                AutoEcoOnBattery = _settings.AutoEcoOnBattery,
                AutoPerformanceOnGame = _settings.AutoPerformanceOnGame,
                Win11PowerModeSync = _settings.Win11PowerModeSync,
                CurrentFanRpms = [.. _latestFanRpms],
                FanTableLevels = [.. _fanTable.Levels],
                CpuTempC = _latestCpuTempC,
                GpuTempC = _latestGpuTempC,
                IgpuTempC = _cpuTempReader.LatestIgpuTempC,
                IgpuLoadPercent = _cpuTempReader.LatestIgpuLoadPercent,
                DgpuLoadPercent = _cpuTempReader.LatestDgpuLoadPercent,
                IrTempC = _settings.BypassIrSensor ? null : _latestIrTempC,
                AmbientTempC = _latestAmbientTempC,
                CpuTempSource = _cpuTempReader.ActiveSource,
                CpuCoreTemps = [.. _cpuTempReader.LatestCpuCoreTemps],
                CurrentGpuMuxMode = _latestMuxMode,
                PendingRebootForMux = _pendingRebootForMux,
                FourZoneEnabled = _settings.FourZoneEnabled,
                FourZoneBrightness = _settings.FourZoneBrightness,
                FourZoneColors = [.. _settings.FourZoneColors],
                CpuBoostMode = _settings.CpuBoostMode,
                MaxCpuStateOnBatteryPercent = Math.Clamp(_settings.MaxCpuStateOnBatteryPercent, 5, 100),
                CustomPowerLimitsEnabled = _settings.CustomPowerLimitsEnabled,
                Pl1Watts = _settings.Pl1Watts > 0 ? Math.Clamp(_settings.Pl1Watts, 15, 140) : 55,
                Pl2Watts = _settings.Pl2Watts > 0 ? Math.Clamp(_settings.Pl2Watts, 25, 175) : 90,
                TccOffsetC = Math.Clamp(_settings.TccOffsetC, 0, 35),
                EffectivePl1Watts = _effectivePl1Watts > 0 ? _effectivePl1Watts : GetTargetPowerLimits().Pl1,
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
            if (req.BypassIrSensor.HasValue) ApplyIrSensorBypassInternal(req.BypassIrSensor.Value, applyImmediateThermal: false);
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

    public (bool Success, string? Error) SetIrSensorBypass(bool enabled)
    {
        lock (_stateLock)
        {
            ApplyIrSensorBypassInternal(enabled, applyImmediateThermal: true);
            _settingsStore.Save(_settings);
            return (true, null);
        }
    }

    private void ApplyIrSensorBypassInternal(bool enabled, bool applyImmediateThermal)
    {
        _settings.BypassIrSensor = enabled;
        if (!enabled)
        {
            return;
        }

        _latestIrTempC = null;
        if (_settings.ReferenceTemp == FanReferenceTemp.Ir)
        {
            _settings.ReferenceTemp = FanReferenceTemp.Cpu;
        }

        if (applyImmediateThermal && _settings.ThermalMode == OmenThermalMode.Manual && _settings.DynamicFanCurveEnabled)
        {
            _lastAppliedCurveKrpm = 0;
            EvaluateDynamicFanCurve(_latestCpuTempC, _latestGpuTempC, null);
        }

        if (_settings.DynamicPowerEnabled && _settings.ThermalMode == OmenThermalMode.Auto && _dynamicBoostActive)
        {
            int cpuThrottlePerf = _roareeProfile?.TemperatureThrottlingPerformance is > 0 and var p ? p : 93;
            if (!_latestCpuTempC.HasValue || _latestCpuTempC.Value <= cpuThrottlePerf - 8)
            {
                _dynamicBoostActive = false;
                _bios.SetFanMode(_settings.PowerMode, _capabilities.ThermalPolicyVersion);
            }
        }

        EnsureDiscreteGraphicsForIrBypass();
    }

    private void EnsureDiscreteGraphicsForIrBypass()
    {
        if (!_settings.BypassIrSensor)
        {
            return;
        }

        if (_latestMuxMode == GpuMuxMode.Discrete || _settings.PendingMuxTarget == GpuMuxMode.Discrete)
        {
            return;
        }

        SetGraphicsModeInternal(GpuMuxMode.Discrete, out _);
    }

    public (bool Success, string? Error) SetThermalControl(SetThermalControlRequest req)
    {
        lock (_stateLock)
        {
            OmenThermalMode previousMode = _settings.ThermalMode;
            _settings.ThermalMode = req.ThermalMode;
            _settings.IndependentFanControl = req.IndependentFanControl;
            _settings.ManualFanPercent = Math.Clamp(req.ManualFanPercent, 0, 100);
            _settings.ManualFan2Percent = req.IndependentFanControl
                ? Math.Clamp(req.ManualFan2Percent, 0, 100)
                : _settings.ManualFanPercent;
            _settings.DynamicFanCurveEnabled = req.DynamicFanCurveEnabled;
            if (req.BypassIrSensor.HasValue)
            {
                _settings.BypassIrSensor = req.BypassIrSensor.Value;
                if (req.BypassIrSensor.Value)
                {
                    _latestIrTempC = null;
                }
            }
            _settings.ReferenceTemp = (_settings.BypassIrSensor && req.ReferenceTemp == FanReferenceTemp.Ir)
                ? FanReferenceTemp.Cpu
                : req.ReferenceTemp;
            if (req.CustomFanCurve is not null)
            {
                _settings.CustomFanCurve = OmenDataLoader.NormalizeFanCurveTable(CloneCurve(req.CustomFanCurve));
            }

            bool enteredManual = previousMode != OmenThermalMode.Manual && _settings.ThermalMode == OmenThermalMode.Manual;
            bool ok = ApplyThermalControlInternal(out string? error, enteredManual);
            _settingsStore.Save(_settings);
            return (ok, error);
        }
    }

    public (bool Success, string? Error) SetGraphicsMode(SetGraphicsModeRequest req)
    {
        lock (_stateLock)
        {
            if (_settings.BypassIrSensor && req.Mode != GpuMuxMode.Discrete)
            {
                return (false, "IR Sensor Bypass is active: graphics mode is forced to Discrete.");
            }

            if (!SetGraphicsModeInternal(req.Mode, out string? error))
            {
                return (false, error);
            }

            _settingsStore.Save(_settings);
            return (true, null);
        }
    }

    private bool SetGraphicsModeInternal(GpuMuxMode mode, out string? error)
    {
        bool ok = _bios.SetGraphicsMode(mode, _capabilities.GpuSwitchNeedsReboot);
        if (!ok)
        {
            error = _bios.LastWmiError ?? "Failed to set GPU MUX mode via BIOS WMI.";
            return false;
        }

        if (_capabilities.GpuSwitchNeedsReboot)
        {
            _pendingRebootForMux = true;
            _settings.PendingMuxTarget = mode;
            _settings.PendingMuxChangedBootUtc = GetCurrentBootUtc();
        }
        else
        {
            _latestMuxMode = mode;
            _pendingRebootForMux = false;
            _settings.PendingMuxTarget = null;
            _settings.PendingMuxChangedBootUtc = null;
        }

        error = null;
        return true;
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

    public (bool Success, string? Error) SetCpuPowerTuning(SetCpuPowerTuningRequest req)
    {
        lock (_stateLock)
        {
            _settings.CpuBoostMode = req.CpuBoostMode;
            _settings.MaxCpuStateOnBatteryPercent = Math.Clamp(req.MaxCpuStateOnBatteryPercent, 5, 100);
            if (req.CustomPowerLimitsEnabled.HasValue)
            {
                _settings.CustomPowerLimitsEnabled = req.CustomPowerLimitsEnabled.Value;
            }
            if (req.Pl1Watts.HasValue)
            {
                _settings.Pl1Watts = Math.Clamp(req.Pl1Watts.Value, 15, 140);
            }
            if (req.Pl2Watts.HasValue)
            {
                int minPl2 = Math.Max(25, _settings.Pl1Watts > 0 ? _settings.Pl1Watts : 15);
                _settings.Pl2Watts = Math.Clamp(Math.Max(req.Pl2Watts.Value, minPl2), 25, 175);
            }
            else if (_settings.Pl2Watts < _settings.Pl1Watts)
            {
                _settings.Pl2Watts = Math.Clamp(_settings.Pl1Watts, 25, 175);
            }
            if (req.TccOffsetC.HasValue)
            {
                _settings.TccOffsetC = Math.Clamp(req.TccOffsetC.Value, 0, 35);
            }

            bool ok = _winPower.TryApplyCpuPowerTuning(
                _settings.CpuBoostMode,
                _settings.MaxCpuStateOnBatteryPercent,
                out string? error);
            EvaluateCpuPowerLimitsAndTcc(_latestCpuTempC, forceApply: true);
            _settingsStore.Save(_settings);
            return (ok, error);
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
                _settings.CustomPowerLimitsEnabled = false;
                _settings.Pl1Watts = 55;
                _settings.Pl2Watts = 90;
                _settings.TccOffsetC = 0;

                ok &= _bios.SetMaxFan(false);
                _ = _bios.SetSwFanControlLevel(0, 0, _capabilities.Is3Fan ? (byte)0 : null);
                ok &= ApplyPowerModeInternal(_settings.PowerMode, out error);
                if (!ok && string.IsNullOrEmpty(error))
                {
                    error = _bios.LastWmiError;
                }
            }

            if (resetGraphics)
            {
                GpuMuxMode targetMux = _settings.BypassIrSensor ? GpuMuxMode.Discrete : GpuMuxMode.Hybrid;
                var (gfxOk, gfxErr) = SetGraphicsMode(new SetGraphicsModeRequest { Mode = targetMux });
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
            _bios.WarmUpConnection();
            LoadProfileData();
            _settings = _settingsStore.Load();

            var (systemId, modelName, systemSku, cpuName, gpuNames) = BiosWmiClient.ReadSmbiosHardwareInfo();
            (DeviceEntry Device, DeviceProductEntry Product)? matchedDevice = !string.IsNullOrWhiteSpace(systemId)
                ? OmenDataLoader.FindDeviceBySsid(systemId)
                : null;

            int numFans = _bios.GetNumOfFan();
            int policyVersion = _bios.GetThermalPolicyVersion(systemId);
            byte[]? rawFanTable = _bios.GetFanTable();
            _fanTable = rawFanTable is { Length: > 2 }
                ? OmenDataLoader.ParseSwFanControlTable(rawFanTable, 18)
                : CreateFallbackFanTable();

            _ewmaKrpm = _fanTable.MinLevelKrpm;
            _latestMuxMode = _bios.GetGraphicsMode();
            KeyboardLightingType kbType = _bios.GetKeyboardType();
            bool supportsFourZone = _bios.GetFourZonePlatformInfo();

            if (_settings.CustomFanCurve is null || _settings.CustomFanCurve.CpuPoints.Count == 0)
            {
                _settings.CustomFanCurve = GetDefaultCurve();
            }
            else
            {
                _settings.CustomFanCurve = OmenDataLoader.NormalizeFanCurveTable(_settings.CustomFanCurve);
            }

            if (_settings.BypassIrSensor && _settings.ReferenceTemp == FanReferenceTemp.Ir)
            {
                _settings.ReferenceTemp = FanReferenceTemp.Cpu;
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
                SystemSku = systemSku,
                SystemModel = modelName,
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
            EnsureDiscreteGraphicsForIrBypass();
            if (_settings.CpuBoostMode != CpuBoostMode.SystemDefault || _settings.MaxCpuStateOnBatteryPercent < 100)
            {
                _winPower.TryApplyCpuPowerTuning(_settings.CpuBoostMode, _settings.MaxCpuStateOnBatteryPercent, out _);
            }
            if (_settings.CustomPowerLimitsEnabled || _settings.TccOffsetC > 0)
            {
                EvaluateCpuPowerLimitsAndTcc(_latestCpuTempC, forceApply: true);
            }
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
        bool bypassIr;
        lock (_stateLock)
        {
            bypassIr = _settings.BypassIrSensor;
        }

        double? cpuTemp = _cpuTempReader.ReadCpuTempC(bypassIr);
        double? gpuTemp = _nvidiaTempReader.ReadGpuTempC();
        double? irTemp = bypassIr ? null : _bios.GetSensorValue(0);
        double? ambientTemp = _bios.GetSensorValue(1);
        double cpuUsage = SampleCpuUsagePercent();

        lock (_stateLock)
        {
            double? effectiveIrTemp = _settings.BypassIrSensor ? null : irTemp;
            _latestCpuTempC = cpuTemp;
            _latestGpuTempC = gpuTemp;
            _latestIrTempC = effectiveIrTemp;
            _latestAmbientTempC = ambientTemp;
            _latestFanRpms = _bios.GetFanRpms(_capabilities.NumFans);

            EvaluatePowerAutomation(cpuUsage, gpuTemp);
            EvaluateCpuPowerLimitsAndTcc(cpuTemp, forceApply: false);
            EvaluateDynamicPowerCoordination(cpuTemp, effectiveIrTemp);
            EvaluateDynamicFanCurve(cpuTemp, gpuTemp, effectiveIrTemp);
            EvaluateQuietFanControl(cpuTemp, gpuTemp, forceApply: false);

            if ((DateTime.UtcNow - _lastManualFanHeartbeatUtc) >= TimeSpan.FromSeconds(20))
            {
                if (_settings.ThermalMode == OmenThermalMode.Manual && !_settings.DynamicFanCurveEnabled)
                {
                    (byte level1Krpm, byte level2Krpm, byte? level3Krpm) = GetManualFanTargetKrpms();
                    _bios.SetSwFanControlLevel(level1Krpm, level2Krpm, level3Krpm);
                    _lastManualFanHeartbeatUtc = DateTime.UtcNow;
                }
                else if (_settings.ThermalMode == OmenThermalMode.Max)
                {
                    _bios.EnsureFanWatchdog(force: true);
                    _lastManualFanHeartbeatUtc = DateTime.UtcNow;
                }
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

        double? effectiveIrTemp = _settings.BypassIrSensor ? null : irTemp;
        int irOverheat = _roareeProfile?.IrOverheatThreshold.FirstOrDefault() is > 0 and var o ? o : 57;
        int irRelease = _roareeProfile?.IrReleaseThreshold.FirstOrDefault() is > 0 and var r ? r : 47;
        int cpuThrottlePerf = _roareeProfile?.TemperatureThrottlingPerformance is > 0 and var p ? p : 93;
        if (_settings.TccOffsetC > 0)
        {
            cpuThrottlePerf = Math.Min(cpuThrottlePerf, 100 - Math.Clamp(_settings.TccOffsetC, 0, 35));
        }

        bool hot = (effectiveIrTemp.HasValue && effectiveIrTemp.Value >= irOverheat) ||
                   (cpuTemp.HasValue && cpuTemp.Value >= cpuThrottlePerf);
        bool cooled = (!effectiveIrTemp.HasValue || effectiveIrTemp.Value <= irRelease) &&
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

        FanReferenceTemp effectiveRef = (_settings.BypassIrSensor && _settings.ReferenceTemp == FanReferenceTemp.Ir)
            ? FanReferenceTemp.Cpu
            : _settings.ReferenceTemp;
        double? effectiveIrTemp = _settings.BypassIrSensor ? null : irTemp;

        // Strictly isolate each reference sensor so GPU never falls back to CPU/IR and CPU never falls back to IR.
        double refTemp = effectiveRef switch
        {
            FanReferenceTemp.Gpu => gpuTemp ?? _latestGpuTempC ?? 42.0,
            FanReferenceTemp.Ir => effectiveIrTemp ?? _latestIrTempC ?? 38.0,
            _ => cpuTemp ?? _latestCpuTempC ?? 50.0
        };

        FanCurveTableDto curve = OmenDataLoader.NormalizeFanCurveTable(_settings.CustomFanCurve ?? GetDefaultCurve());
        List<FanCurvePointDto> points = effectiveRef switch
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

        // Use responsive EWMA weights for manual custom curves so sensor changes take effect within seconds.
        const double lambdaInc = 0.40;
        const double lambdaDec = 0.30;

        if (_curveNeedsSeed)
        {
            _ewmaKrpm = rawTarget;
        }
        else
        {
            _ewmaKrpm = OmenDataLoader.UpdateEwma(_ewmaKrpm, rawTarget, lambdaInc, lambdaDec, isIdle: false);
        }

        int maxLevel = Math.Max(_fanTable.MinLevelKrpm, _fanTable.MaxLevelKrpm);
        byte targetKrpm = rawTarget <= 0.5 && _ewmaKrpm < (_fanTable.MinLevelKrpm * 0.5)
            ? (byte)0
            : (byte)Math.Clamp((int)Math.Round(_ewmaKrpm), _fanTable.MinLevelKrpm, Math.Min(255, maxLevel));

        bool heartbeatDue = (DateTime.UtcNow - _lastManualFanHeartbeatUtc) >= TimeSpan.FromSeconds(20);
        if (_curveNeedsSeed || targetKrpm != _lastAppliedCurveKrpm || heartbeatDue)
        {
            _curveNeedsSeed = false;
            _lastAppliedCurveKrpm = targetKrpm;
            (byte fan0Krpm, byte fan1Krpm, byte fan2Krpm) = _fanTable.GetSameLevelFans(targetKrpm);
            _bios.SetSwFanControlLevel(fan0Krpm, fan1Krpm, _capabilities.Is3Fan ? fan2Krpm : null);
            _lastManualFanHeartbeatUtc = DateTime.UtcNow;
        }
    }

    private (int Pl1, int Pl2) GetTargetPowerLimits()
    {
        if (_settings.CustomPowerLimitsEnabled)
        {
            int pl1 = Math.Clamp(_settings.Pl1Watts > 0 ? _settings.Pl1Watts : 55, 15, 140);
            int pl2 = Math.Max(pl1, Math.Clamp(_settings.Pl2Watts > 0 ? _settings.Pl2Watts : 90, 25, 175));
            return (pl1, pl2);
        }

        return _settings.PowerMode switch
        {
            OmenPowerMode.Eco or OmenPowerMode.Quiet => (35, 55),
            OmenPowerMode.Performance or OmenPowerMode.Extreme => (90, 115),
            _ => (55, 90)
        };
    }

    private void EvaluateCpuPowerLimitsAndTcc(double? cpuTemp, bool forceApply = false)
    {
        (int basePl1, int basePl2) = GetTargetPowerLimits();
        int tccOffset = Math.Clamp(_settings.TccOffsetC, 0, 35);

        if (!_settings.CustomPowerLimitsEnabled && tccOffset <= 0)
        {
            _effectivePl1Watts = basePl1;
            if (forceApply && (_lastAppliedPl1Watts > 0 || _lastAppliedPl2Watts > 0))
            {
                _ = _bios.SetCpuPowerLimits(basePl1, basePl2);
                _ = _winPower.TryApplyPlAndTccThrottle(basePl1, basePl2, isThrottledOrCustom: false);
                _lastAppliedPl1Watts = 0;
                _lastAppliedPl2Watts = 0;
            }
            return;
        }

        if (forceApply || tccOffset == 0 || _effectivePl1Watts <= 0 || _effectivePl1Watts > basePl1)
        {
            _effectivePl1Watts = basePl1;
        }

        int effectivePl2 = basePl2;
        if (tccOffset > 0 && cpuTemp.HasValue && cpuTemp.Value > 0)
        {
            double targetTempC = 100.0 - tccOffset;
            if (cpuTemp.Value > targetTempC)
            {
                int stepDown = cpuTemp.Value >= targetTempC + 5.0 ? 5 : 3;
                _effectivePl1Watts = Math.Max(15, _effectivePl1Watts - stepDown);
                if (cpuTemp.Value >= targetTempC + 3.0)
                {
                    effectivePl2 = Math.Max(_effectivePl1Watts, Math.Min(basePl2, _effectivePl1Watts + 10));
                }
            }
            else if (cpuTemp.Value <= targetTempC - 2.0 && _effectivePl1Watts < basePl1)
            {
                _effectivePl1Watts = Math.Min(basePl1, _effectivePl1Watts + 3);
            }
        }

        bool heartbeatDue = (DateTime.UtcNow - _lastPowerLimitHeartbeatUtc) >= TimeSpan.FromSeconds(25);
        if (forceApply || _effectivePl1Watts != _lastAppliedPl1Watts || effectivePl2 != _lastAppliedPl2Watts || heartbeatDue)
        {
            _ = _bios.SetCpuPowerLimits(_effectivePl1Watts, effectivePl2);
            _ = _winPower.TryApplyPlAndTccThrottle(_effectivePl1Watts, effectivePl2, isThrottledOrCustom: true);
            _lastAppliedPl1Watts = _effectivePl1Watts;
            _lastAppliedPl2Watts = effectivePl2;
            _lastPowerLimitHeartbeatUtc = DateTime.UtcNow;
        }
    }

    private void EvaluateQuietFanControl(double? cpuTemp, double? gpuTemp, bool forceApply = false)
    {
        if (_settings.ThermalMode != OmenThermalMode.Quiet)
        {
            return;
        }

        double maxTemp = Math.Max(cpuTemp ?? _latestCpuTempC ?? 45.0, gpuTemp ?? _latestGpuTempC ?? 40.0);
        int minKrpm = Math.Clamp((int)_fanTable.MinLevelKrpm, 18, 22);
        List<int> temps = [55, 65, 72, 78, 84, 90, 95];
        List<int> speeds = [minKrpm, Math.Max(minKrpm, 21), 24, 28, 33, 40, 48];
        double rawTarget = OmenDataLoader.InterpolateCurve(temps, speeds, maxTemp);

        const double lambdaInc = 0.25;
        const double lambdaDec = 0.20;

        if (_curveNeedsSeed || forceApply)
        {
            _ewmaKrpm = rawTarget;
        }
        else
        {
            _ewmaKrpm = OmenDataLoader.UpdateEwma(_ewmaKrpm, rawTarget, lambdaInc, lambdaDec, isIdle: false);
        }

        int maxLevel = Math.Max(minKrpm, _fanTable.MaxLevelKrpm);
        byte targetKrpm = (byte)Math.Clamp((int)Math.Round(_ewmaKrpm), minKrpm, Math.Min(48, maxLevel));

        bool heartbeatDue = (DateTime.UtcNow - _lastManualFanHeartbeatUtc) >= TimeSpan.FromSeconds(20);
        if (_curveNeedsSeed || forceApply || targetKrpm != _lastAppliedCurveKrpm || heartbeatDue)
        {
            _curveNeedsSeed = false;
            _lastAppliedCurveKrpm = targetKrpm;
            (byte fan0Krpm, byte fan1Krpm, byte fan2Krpm) = _fanTable.GetSameLevelFans(targetKrpm);
            _bios.SetSwFanControlLevel(fan0Krpm, fan1Krpm, _capabilities.Is3Fan ? fan2Krpm : null);
            _lastManualFanHeartbeatUtc = DateTime.UtcNow;
        }
    }

    private bool ApplyPowerModeInternal(OmenPowerMode mode, out string? error)
    {
        bool biosOk = _bios.SetFanMode(mode, _capabilities.ThermalPolicyVersion);
        error = biosOk ? null : _bios.LastWmiError;

        if (biosOk && _settings.ThermalMode != OmenThermalMode.Auto)
        {
            ApplyThermalControlInternal(out _, enteredManual: _settings.ThermalMode == OmenThermalMode.Manual);
        }

        EvaluateCpuPowerLimitsAndTcc(_latestCpuTempC, forceApply: true);

        if (_settings.Win11PowerModeSync)
        {
            if (!_winPower.TryApplyPowerMode(mode, out string? winErr))
            {
                error ??= winErr;
            }
        }

        return biosOk;
    }

    private (byte Fan0Krpm, byte Fan1Krpm, byte? Fan2Krpm) GetManualFanTargetKrpms()
    {
        byte level1Krpm = _fanTable.PercentToFanKrpm(_settings.ManualFanPercent, 0);
        if (!_settings.IndependentFanControl)
        {
            (byte f0, byte f1, byte f2) = _fanTable.GetSameLevelFans(level1Krpm);
            return (f0, f1, _capabilities.Is3Fan ? f2 : null);
        }

        byte level2Krpm = _fanTable.PercentToFanKrpm(_settings.ManualFan2Percent, 1);
        byte? level3Krpm = _capabilities.Is3Fan ? _fanTable.PercentToFanKrpm(_settings.ManualFan2Percent, 2) : null;
        return (level1Krpm, level2Krpm, level3Krpm);
    }

    private bool ApplyThermalControlInternal(out string? error, bool enteredManual = false)
    {
        error = null;
        switch (_settings.ThermalMode)
        {
            case OmenThermalMode.Max:
                _lastAppliedCurveKrpm = 0;
                _curveNeedsSeed = true;
                bool maxOk = _bios.SetMaxFan(true);
                if (maxOk)
                {
                    _wasMaxFanActive = true;
                    _lastManualFanHeartbeatUtc = DateTime.UtcNow;
                }

                error = maxOk ? null : _bios.LastWmiError;
                return maxOk;

            case OmenThermalMode.Quiet:
                _lastAppliedCurveKrpm = 0;
                _curveNeedsSeed = true;
                _wasMaxFanActive = false;
                _ = _bios.SetMaxFan(false);
                string? prevErr = _bios.LastWmiError;
                bool biosQuietOk = _bios.SetFanMode(OmenPowerMode.Quiet, _capabilities.ThermalPolicyVersion);
                if (!biosQuietOk)
                {
                    biosQuietOk = _bios.SetFanMode(OmenPowerMode.Cool, _capabilities.ThermalPolicyVersion);
                }
                if (!biosQuietOk)
                {
                    _ = _bios.SetFanMode(_settings.PowerMode, _capabilities.ThermalPolicyVersion);
                    _bios.LastWmiError = prevErr;
                }
                _latestCpuTempC = _cpuTempReader.ReadCpuTempC(_settings.BypassIrSensor) ?? _latestCpuTempC;
                _latestGpuTempC = _nvidiaTempReader.ReadGpuTempC() ?? _latestGpuTempC;
                EvaluateQuietFanControl(_latestCpuTempC, _latestGpuTempC, forceApply: true);
                error = _bios.LastWmiError;
                return error is null;

            case OmenThermalMode.Manual:
                if (_wasMaxFanActive || enteredManual)
                {
                    _bios.SetMaxFan(false);
                    _wasMaxFanActive = false;
                }

                if (_settings.DynamicFanCurveEnabled)
                {
                    _latestCpuTempC = _cpuTempReader.ReadCpuTempC(_settings.BypassIrSensor) ?? _latestCpuTempC;
                    _latestGpuTempC = _nvidiaTempReader.ReadGpuTempC() ?? _latestGpuTempC;
                    if (!_settings.BypassIrSensor)
                    {
                        _latestIrTempC = _bios.GetSensorValue(0) ?? _latestIrTempC;
                    }
                    _lastAppliedCurveKrpm = 0;
                    _curveNeedsSeed = true;
                    EvaluateDynamicFanCurve(_latestCpuTempC, _latestGpuTempC, _settings.BypassIrSensor ? null : _latestIrTempC);
                    error = _bios.LastWmiError;
                    return error is null;
                }
                else
                {
                    _curveNeedsSeed = true;
                    (byte level1Krpm, byte level2Krpm, byte? level3Krpm) = GetManualFanTargetKrpms();
                    bool manualOk = _bios.SetSwFanControlLevel(level1Krpm, level2Krpm, level3Krpm);
                    _lastManualFanHeartbeatUtc = DateTime.UtcNow;
                    error = manualOk ? null : _bios.LastWmiError;
                    return manualOk;
                }

            default:
                _lastAppliedCurveKrpm = 0;
                _curveNeedsSeed = true;
                _wasMaxFanActive = false;
                _ = _bios.SetMaxFan(false);
                _ = _bios.SetSwFanControlLevel(0, 0, _capabilities.Is3Fan ? (byte)0 : null);
                bool autoOk = _bios.SetFanMode(_settings.PowerMode, _capabilities.ThermalPolicyVersion);
                error = autoOk ? null : _bios.LastWmiError;
                return autoOk;
        }
    }

    public DebugCommandResponse RunDebugCommand(string commandLine)
    {
        string trimmed = (commandLine ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return new DebugCommandResponse(true, FormatDebugHelp());
        }

        string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string cmd = parts[0].ToLowerInvariant();

        switch (cmd)
        {
            case "help":
            case "?":
                return new DebugCommandResponse(true, FormatDebugHelp());

            case "state":
            {
                ServiceStateDto s = GetState();
                double? gpuTemp;
                lock (_stateLock)
                {
                    gpuTemp = _latestGpuTempC;
                }

                var sb = new StringBuilder();
                sb.AppendLine($"PowerMode={s.PowerMode} ThermalMode={s.ThermalMode} ManualFan={s.ManualFanPercent}% (Indep={s.IndependentFanControl}, Fan2={s.ManualFan2Percent}%)");
                sb.AppendLine($"DynCurve={s.DynamicFanCurveEnabled} RefTemp={s.ReferenceTemp} DynPower={s.DynamicPowerEnabled} BypassIr={s.BypassIrSensor}");
                sb.AppendLine($"CpuTemp={s.CpuTempC?.ToString("0.0") ?? "null"}C GpuTemp={gpuTemp?.ToString("0.0") ?? "null"}C IrTemp={s.IrTempC?.ToString("0.0") ?? "null"}C Ambient={s.AmbientTempC?.ToString("0.0") ?? "null"}C");
                sb.AppendLine($"FanRpms=[{string.Join(", ", s.CurrentFanRpms)}] Mux={s.CurrentGpuMuxMode} PendingReboot={s.PendingRebootForMux}");
                sb.AppendLine($"LastWmiError={s.LastWmiError ?? "(none)"}");
                return new DebugCommandResponse(true, sb.ToString().TrimEnd());
            }

            case "caps":
            {
                HardwareCapabilitiesDto c = GetCapabilities();
                var sb = new StringBuilder();
                sb.AppendLine($"SystemId={c.SystemId} Model={c.ModelName} Cpu={c.CpuName}");
                sb.AppendLine($"Gpus=[{string.Join(", ", c.GpuNames)}]");
                sb.AppendLine($"NumFans={c.NumFans} ThermalVer={c.ThermalPolicyVersion} Is3Fan={c.Is3Fan} SupportedPower=[{string.Join(", ", c.SupportedPowerModes)}]");
                sb.AppendLine($"FanTableLevels ({_fanTable.Levels.Count}): min={_fanTable.MinLevelKrpm}k max={_fanTable.MaxLevelKrpm}k");
                if (_fanTable.Levels.Count > 0)
                {
                    FanTableLevelDto first = _fanTable.Levels[0];
                    FanTableLevelDto last = _fanTable.Levels[^1];
                    sb.AppendLine($"  First L{first.LevelIndex}: [{string.Join(", ", first.FanRpms)}] ({first.NoiseDb} dB)");
                    sb.AppendLine($"  Last  L{last.LevelIndex}: [{string.Join(", ", last.FanRpms)}] ({last.NoiseDb} dB)");
                }
                return new DebugCommandResponse(true, sb.ToString().TrimEnd());
            }

            case "temps":
            case "sensors":
            {
                bool bypassIr;
                lock (_stateLock)
                {
                    bypassIr = _settings.BypassIrSensor;
                }

                var sb = new StringBuilder();
                sb.AppendLine($"BypassIrSensor={bypassIr}");
                sb.AppendLine(_cpuTempReader.ProbeAllSources(bypassIr));
                double? gpuTemp = _nvidiaTempReader.ReadGpuTempC();
                sb.AppendLine($"[NVIDIA GPU] TempC={(gpuTemp.HasValue ? gpuTemp.Value.ToString("0.0") : "null")}");
                return new DebugCommandResponse(true, sb.ToString().TrimEnd());
            }

            case "fan-status":
            {
                var sb = new StringBuilder();
                AppendProbe(sb, "0x26 GetMaxFan", _bios.InvokeBios(BiosWmiClient.CommandPerformance, BiosWmiClient.SubGetMaxFan, new byte[4]));
                AppendProbe(sb, "0x2D GetFanLevel", _bios.InvokeBios(BiosWmiClient.CommandPerformance, BiosWmiClient.SubGetFanLevel, new byte[4]));
                AppendProbe(sb, "0x20 GetFanSpeed", _bios.InvokeBios(BiosWmiClient.CommandPerformance, 0x20, new byte[4]));
                AppendProbe(sb, "0x2C GetFanType", _bios.InvokeBios(BiosWmiClient.CommandPerformance, 0x2C, new byte[4]));
                AppendProbe(sb, "0x28 SysDesignData", _bios.InvokeBios(BiosWmiClient.CommandPerformance, BiosWmiClient.SubSystemDesignData, new byte[4]));
                AppendProbe(sb, "0x2F GetFanTable", _bios.InvokeBios(BiosWmiClient.CommandPerformance, BiosWmiClient.SubGetFanTable, new byte[4]), maxBytes: 32);
                sb.AppendLine($"Parsed Rpms=[{string.Join(", ", _bios.GetFanRpms(_capabilities.NumFans))}] MaxFan={_bios.GetMaxFan()?.ToString() ?? "null"}");
                return new DebugCommandResponse(true, sb.ToString().TrimEnd());
            }

            case "wmi-log":
            {
                if (parts.Length > 1 && parts[1].Equals("clear", StringComparison.OrdinalIgnoreCase))
                {
                    _bios.ClearWmiLogs();
                    return new DebugCommandResponse(true, "WMI trace logs cleared.");
                }

                return new DebugCommandResponse(true, string.Join(Environment.NewLine, _bios.GetRecentWmiLogs()));
            }

            case "test-max":
            {
                byte flag = parts.Length > 1 && parts[1] == "0" ? (byte)0 : (byte)1;
                string method = parts.Length > 2 ? NormalizeBiosMethodName(parts[2]) : "hpqBIOSInt4";
                var sb = new StringBuilder();
                _bios.EnsureFanWatchdog(force: true);
                WmiCommandResult res = _bios.InvokeBiosMethod((uint)BiosWmiClient.CommandPerformance, (uint)BiosWmiClient.SubSetMaxFan, [flag], method);
                sb.AppendLine($"Invoke {method} 0x20008/0x27 [{flag}] => ok={res.Success} rc={res.ReturnCode} err={res.Error ?? "none"}");
                sb.AppendLine($"Immediate: GetMaxFan={_bios.GetMaxFan()?.ToString() ?? "null"} Rpms=[{string.Join(", ", _bios.GetFanRpms(_capabilities.NumFans))}]");
                Thread.Sleep(500);
                sb.AppendLine($"After 0.5s: GetMaxFan={_bios.GetMaxFan()?.ToString() ?? "null"} Rpms=[{string.Join(", ", _bios.GetFanRpms(_capabilities.NumFans))}]");
                Thread.Sleep(1000);
                sb.AppendLine($"After 1.5s: GetMaxFan={_bios.GetMaxFan()?.ToString() ?? "null"} Rpms=[{string.Join(", ", _bios.GetFanRpms(_capabilities.NumFans))}]");
                return new DebugCommandResponse(res.Success, sb.ToString().TrimEnd(), res.Error);
            }

            case "test-sw":
            {
                if (parts.Length < 3 ||
                    !byte.TryParse(parts[1], out byte k0) ||
                    !byte.TryParse(parts[2], out byte k1))
                {
                    return new DebugCommandResponse(false, string.Empty, "Usage: test-sw <krpm0> <krpm1> [with-mode]");
                }

                bool withMode = parts.Length > 3 && parts[3].Equals("with-mode", StringComparison.OrdinalIgnoreCase);
                var sb = new StringBuilder();
                _bios.EnsureFanWatchdog(force: true);
                if (withMode)
                {
                    bool modeOk = _bios.SetFanMode(_settings.PowerMode, _capabilities.ThermalPolicyVersion);
                    sb.AppendLine($"SetFanMode({_settings.PowerMode}) => ok={modeOk}");
                    Thread.Sleep(30);
                }

                byte[] input = new byte[128];
                input[0] = k0;
                input[1] = k1;
                WmiCommandResult res = _bios.InvokeBiosMethod((uint)BiosWmiClient.CommandPerformance, (uint)BiosWmiClient.SubSetSwFanControlLevel, input, "hpqBIOSInt4");
                sb.AppendLine($"Invoke hpqBIOSInt4 0x20008/0x2E [{k0}, {k1}, ...] (128B) => ok={res.Success} rc={res.ReturnCode} err={res.Error ?? "none"}");
                sb.AppendLine($"Immediate: Rpms=[{string.Join(", ", _bios.GetFanRpms(_capabilities.NumFans))}]");
                Thread.Sleep(500);
                sb.AppendLine($"After 0.5s: Rpms=[{string.Join(", ", _bios.GetFanRpms(_capabilities.NumFans))}]");
                Thread.Sleep(1000);
                sb.AppendLine($"After 1.5s: Rpms=[{string.Join(", ", _bios.GetFanRpms(_capabilities.NumFans))}]");
                return new DebugCommandResponse(res.Success, sb.ToString().TrimEnd(), res.Error);
            }

            case "wmi":
            {
                if (parts.Length < 4 ||
                    !TryParseHexOrDec(parts[1], out uint biosCmd) ||
                    !TryParseHexOrDec(parts[2], out uint biosSub))
                {
                    return new DebugCommandResponse(false, string.Empty, "Usage: wmi <cmdHex> <subHex> <hpqBIOSInt0|hpqBIOSInt4|hpqBIOSInt128> [hexBytes...]");
                }

                string method = NormalizeBiosMethodName(parts[3]);
                byte[] payload = ParseHexBytes(parts.Skip(4));
                WmiCommandResult res = _bios.InvokeBiosMethod(biosCmd, biosSub, payload, method);
                string outHex = res.Data.Length > 0 ? BitConverter.ToString(res.Data).Replace("-", " ") : "(empty)";
                string output = $"{method} 0x{biosCmd:X}/0x{biosSub:X2} in({payload.Length})=[{BitConverter.ToString(payload).Replace("-", " ")}]\nok={res.Success} rc={res.ReturnCode} out({res.Data.Length})=[{outHex}]"
                    + (string.IsNullOrEmpty(res.Error) ? string.Empty : $"\nerr={res.Error}");
                return new DebugCommandResponse(res.Success, output, res.Error);
            }

            case "omen-key":
            {
                if (parts.Length > 1 && parts[1].Equals("test", StringComparison.OrdinalIgnoreCase))
                {
                    string outcome = _omenKeyWatcher.TriggerTestActivation();
                    return new DebugCommandResponse(true, $"{outcome}\n\n{_omenKeyWatcher.GetDiagnosticsSummary()}");
                }

                return new DebugCommandResponse(true, _omenKeyWatcher.GetDiagnosticsSummary());
            }

            default:
                return new DebugCommandResponse(false, string.Empty, $"Unknown service debug command '{cmd}'. Type 'help'.");
        }
    }

    private static string FormatDebugHelp() =>
        """
        Service Debug Commands (runs in LocalSystem Service):
          state                         Current settings, modes, live temps & fan RPMs
          caps                          Hardware capabilities & fan curve table summary
          temps | sensors               Probe HPWMI (0x20009/1), ACPI zones, PDH zones, BIOS sensors 0..15 & NVIDIA GPU
          fan-status                    Raw BIOS WMI fan registers (0x26, 0x2D, 0x20, 0x2C, 0x28, 0x2F)
          wmi-log [clear]               Show or clear recent BIOS WMI call traces
          omen-key [test]               Show OMEN key WMI event watcher status/history or test app activation
          test-max [1|0] [method]       Probe 0x20008/0x27 MaxFan + poll RPMs at 0s / 0.5s / 1.5s
          test-sw <k0> <k1> [with-mode] Probe 0x20008/0x2E 128B [k0,k1,...] + poll RPMs at 0s / 0.5s / 1.5s
          wmi <cmd> <sub> <int0|int4|int128> [hex...]  Execute raw hpqBIntM BIOS WMI call
        """;

    private static void AppendProbe(StringBuilder sb, string label, WmiCommandResult res, int maxBytes = 64)
    {
        int count = Math.Min(maxBytes, res.Data.Length);
        string hex = count > 0 ? BitConverter.ToString(res.Data, 0, count).Replace("-", " ") : "(empty)";
        if (res.Data.Length > count) hex += " ...";
        sb.AppendLine($"{label}: ok={res.Success} rc={res.ReturnCode} len={res.Data.Length} [{hex}]"
            + (string.IsNullOrEmpty(res.Error) ? string.Empty : $" err={res.Error}"));
    }

    private static bool TryParseHexOrDec(string token, out uint value)
    {
        if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return uint.TryParse(token[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        return uint.TryParse(token, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static string NormalizeBiosMethodName(string raw) => raw.ToLowerInvariant() switch
    {
        "int0" or "0" or "hpqbiosint0" => "hpqBIOSInt0",
        "int4" or "4" or "hpqbiosint4" => "hpqBIOSInt4",
        "int128" or "128" or "hpqbiosint128" => "hpqBIOSInt128",
        _ => raw
    };

    private static byte[] ParseHexBytes(IEnumerable<string> tokens)
    {
        var list = new List<byte>();
        foreach (string t in tokens)
        {
            string clean = t.Replace(",", "").Replace("-", "").Trim();
            if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                clean = clean[2..];
            }

            if (clean.Length == 0) continue;
            if (byte.TryParse(clean, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out byte b))
            {
                list.Add(b);
            }
        }
        return [.. list];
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
        _omenKeyWatcher.Dispose();
        _chargeManager.Dispose();
        _cpuTempReader.Dispose();
    }
}
