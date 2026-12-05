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
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;

        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    private readonly object _stateLock = new();
    private readonly BiosWmiClient _bios = new();
    private readonly WindowsPowerModeService _winPower = new();
    private readonly CpuTempFallbackReader _cpuTempReader;
    private readonly NvidiaGpuTempReader _nvidiaTempReader = new();
    private readonly NvidiaGpuControlService _nvidiaGpuControl = new();
    private readonly HpBiosSettingsManager _biosSettings = new();
    private readonly DriverManager _driverManager = new();
    private readonly ServiceSettingsStore _settingsStore = new();
    private readonly RyzenSmuTuningService _ryzenSmu = new();
    private readonly ChargeControlManager _chargeManager;
    private readonly OmenKeyWatcher _omenKeyWatcher = new();

    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private Task? _lightingTask;
    private readonly SemaphoreSlim _lightingSignal = new(0, 1);

    private HardwareCapabilitiesDto _capabilities = new();
    private PersistedServiceSettings _settings = new();
    private PowerControlProfile? _roareeProfile;
    private SwFanControlTable _fanTable = CreateFallbackFanTable();

    private double? _latestCpuTempC;
    private double? _latestGpuTempC;
    private double? _latestIrTempC;
    private double? _latestAmbientTempC;
    private double _latestCpuUsagePercent;
    private List<int> _latestFanRpms = [];
    private GpuMuxMode _latestMuxMode = GpuMuxMode.Unknown;
    private GpuMuxMode _bootedMuxMode = GpuMuxMode.Unknown;
    private bool _pendingRebootForMux;
    private bool _pendingGpuTuningReapply;

    private double _ewmaKrpm = 18.0;
    private byte _lastAppliedCurveKrpm;
    private bool _curveNeedsSeed = true;
    private bool _wasMaxFanActive;
    private bool _zeroRpmActive;
    private double? _hysteresisRefTempC;
    private DateTime _lastManualFanHeartbeatUtc = DateTime.MinValue;
    private bool _dynamicBoostActive;
    private bool _autoBatteryEcoActive;
    private bool _autoGamePerfActive;
    private OmenPowerMode? _runtimePowerModeOverride;
    private int _gameDetectCounter;
    private int _effectivePl1Watts = 55;
    private int _lastAppliedPl1Watts;
    private int _lastAppliedPl2Watts;
    private bool _lastBiosPowerLimitAccepted;
    private int _closedLoopFreqMhz = 4800;
    private DateTime _pl2BurstStartedUtc = DateTime.MinValue;
    private DateTime _pl2LowPowerSinceUtc = DateTime.MinValue;
    private DateTime _lastPowerLimitHeartbeatUtc = DateTime.MinValue;
    private string? _lastRyzenApplyStatus;
    private DateTime _lastRyzenHeartbeatUtc = DateTime.MinValue;
    private (int Stapm, int Fast, int Slow, int Tctl, int Co) _lastAppliedRyzen;
    private bool _quietHoursActive;
    private bool _quietHoursProfileActive;
    private bool _lastQuietLightOff;

    private bool _userSessionFullscreenActive;
    private bool _userSessionIdle;
    private DateTime _lastUserSessionReportUtc = DateTime.MinValue;

    private DateTime? _fanPurgeEndUtc;

    private bool IsQuietHoursProfileActiveLocked => _quietHoursActive && _settings.QuietHours.ForceQuietFanMode;
    private OmenPowerMode EffectivePowerModeLocked =>
        IsQuietHoursProfileActiveLocked ? OmenPowerMode.Eco : (_runtimePowerModeOverride ?? _settings.PowerMode);
    private OmenThermalMode EffectiveThermalModeLocked =>
        _fanPurgeEndUtc.HasValue
            ? OmenThermalMode.Max
            : (IsQuietHoursProfileActiveLocked ? OmenThermalMode.Quiet : _settings.ThermalMode);
    private bool EffectiveDynamicFanCurveLocked =>
        !_fanPurgeEndUtc.HasValue &&
        !IsQuietHoursProfileActiveLocked &&
        _settings.DynamicFanCurveEnabled;
    private CpuBoostMode EffectiveCpuBoostModeLocked =>
        IsQuietHoursProfileActiveLocked ? CpuBoostMode.Disabled : _settings.CpuBoostMode;
    private bool EffectiveCustomPowerLimitsEnabledLocked =>
        IsQuietHoursProfileActiveLocked || _settings.CustomPowerLimitsEnabled;
    private int EffectiveTccOffsetCLocked =>
        IsQuietHoursProfileActiveLocked ? 15 : Math.Clamp(_settings.TccOffsetC, 0, 35);
    private LightingEffectMode EffectiveLightingEffectLocked =>
        IsQuietHoursProfileActiveLocked ? LightingEffectMode.Static : _settings.LightingEffect;

    private bool _lightingIdlePaused;
    private bool _lightingLowBatteryPaused;
    private bool? _lastLightingOnAc;
    private int _lastAppliedLightingBrightness = -1;
    private readonly uint[] _lastEffectZoneColors = new uint[4];
    private DateTime _lastEffectWriteUtc = DateTime.MinValue;
    private double _effectPhase;

    private List<int> _cachedCpuTemps = [];
    private List<int> _cachedCpuSpeeds = [];
    private List<int> _cachedGpuTemps = [];
    private List<int> _cachedGpuSpeeds = [];
    private List<int> _cachedIrTemps = [];
    private List<int> _cachedIrSpeeds = [];
    private static readonly List<int> QuietCurveTemps = [55, 65, 72, 78, 84, 90, 95];
    private List<int> _cachedQuietSpeeds = [18, 21, 24, 28, 33, 40, 48];

    private ulong _prevIdleTime;
    private ulong _prevKernelTime;
    private ulong _prevUserTime;
    private bool _hasPrevCpuTimes;

    public ThermalAndPowerEngine()
    {
        _cpuTempReader = new CpuTempFallbackReader(_bios);
        _chargeManager = new ChargeControlManager(
            _bios,
            () =>
            {
                lock (_stateLock)
                {
                    return _settings.ChargeConfig;
                }
            },
            cfg =>
            {
                lock (_stateLock)
                {
                    _settings.ChargeConfig = cfg;
                    _settingsStore.Save(_settings);
                }
            },
            () =>
            {
                lock (_stateLock)
                {
                    return _quietHoursActive;
                }
            });
    }

    public void Start()
    {
        Initialize();
        _chargeManager.Start();
        _omenKeyWatcher.Start();
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => ControlLoopAsync(_cts.Token), _cts.Token);
        _lightingTask = Task.Run(() => ControlLightingEffectsAsync(_cts.Token), _cts.Token);
    }

    public void Stop(bool isSystemShutdown = false)
    {
        if (_fanPurgeEndUtc.HasValue)
        {
            lock (_stateLock)
            {
                StopFanPurgeLocked(restorePreviousMode: true);
            }
        }

        if (isSystemShutdown)
        {
            _chargeManager.PrepareForShutdown("shutdown");
            _chargeManager.Stop(isSystemShutdown: true);
            _omenKeyWatcher.Stop();
            try
            {
                _cts?.Cancel();
                SignalLightingLoop();
                _loopTask?.Wait(TimeSpan.FromMilliseconds(500));
                _lightingTask?.Wait(TimeSpan.FromMilliseconds(300));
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
            SignalLightingLoop();
            _loopTask?.Wait(TimeSpan.FromSeconds(5));
            _lightingTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore shutdown cancellation errors.
        }

        _omenKeyWatcher.Stop();
        _chargeManager.Stop(isSystemShutdown: false);

        if (!isSystemShutdown)
        {
            lock (_stateLock)
            {
                _ = _winPower.TryApplyPlAndTccThrottle(
                    55,
                    90,
                    isThrottledOrCustom: false,
                    closedLoopFreqMhz: 0,
                    closedLoopThrottlePct: 100,
                    batteryMaxCpuStatePercent: _settings.MaxCpuStateOnBatteryPercent,
                    force: true);
                if (_lastAppliedPl1Watts > 0 || _lastAppliedPl2Watts > 0)
                {
                    _ = _bios.SetCpuPowerLimits(55, 90);
                    _lastAppliedPl1Watts = 0;
                    _lastAppliedPl2Watts = 0;
                }
            }
        }
    }

    public void PrepareForShutdown(string trigger = "preshutdown") => _chargeManager.PrepareForShutdown(trigger);

    public void HandleSessionEnding() => _chargeManager.HandleSessionEnding();

    public void HandleSessionLogon() => _chargeManager.HandleSessionLogon();

    public void HandleSuspend() => _chargeManager.HandleSuspend();

    public void HandleResume()
    {
        _chargeManager.HandleResume();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500);
                ReapplyHardwareStateAfterResume();
            }
            catch
            {
                // Keep resume handler resilient.
            }
        });
    }

    public ChargeControlStatusDto GetChargeStatus() => _chargeManager.GetStatus();

    public DashboardSnapshotDto GetDashboardSnapshot() => new(GetState(), _chargeManager.GetStatus());

    public List<BatteryHealthHistoryEntryDto> GetBatteryHistory() => _chargeManager.GetBatteryHealthHistory();

    public GpuTuningStatusDto GetGpuTuning(bool forceWake = false)
    {
        string sysId;
        lock (_stateLock)
        {
            sysId = _capabilities.SystemId;
        }
        return _nvidiaGpuControl.GetStatus(forceWake, sysId);
    }

    public (bool Success, string? Error, GpuTuningStatusDto Status) SetGpuTuning(SetGpuTuningRequest req)
    {
        string sysId;
        lock (_stateLock)
        {
            sysId = _capabilities.SystemId;
        }

        var (ok, err, status) = _nvidiaGpuControl.ApplyTuning(req, sysId);
        if (ok)
        {
            lock (_stateLock)
            {
                _settings.GpuCoreOffsetMhz = status.CoreOffsetMhz;
                _settings.GpuMemOffsetMhz = status.MemOffsetMhz;
                _settings.GpuPowerLimitWatts = req.ResetToDefault ? null : status.PowerLimitWatts;
                _settingsStore.Save(_settings);
            }
        }
        return (ok, err, status);
    }

    public List<DgpuProcessDto> GetDgpuProcesses() => _nvidiaGpuControl.GetRunningProcesses(allowCheckWhenSleeping: false);

    public List<BiosToggleItemDto> GetBiosToggles(bool forceRefresh = false) => _biosSettings.GetToggles(forceRefresh);

    public (bool Success, string? Error, List<BiosToggleItemDto> Items) SetBiosToggle(SetBiosToggleRequest req)
        => _biosSettings.SetToggle(req.Key, req.Enabled);

    public (bool Success, string? Error) SetUserSessionState(UserSessionStateRequest req)
    {
        lock (_stateLock)
        {
            _userSessionFullscreenActive = req.IsFullscreenActive;
            _userSessionIdle = req.IsUserIdle;
            _lastUserSessionReportUtc = DateTime.UtcNow;
            return (true, null);
        }
    }

    public (bool Success, string? Error) StartFanPurge(StartFanPurgeRequest req)
    {
        lock (_stateLock)
        {
            int secs = Math.Clamp(req.DurationSeconds > 0 ? req.DurationSeconds : 60, 15, 300);
            _fanPurgeEndUtc = DateTime.UtcNow.AddSeconds(secs);
            bool ok = ApplyThermalControlInternal(out string? err);
            return (ok, err);
        }
    }

    public (bool Success, string? Error) StopFanPurge(bool restorePreviousMode = true)
    {
        lock (_stateLock)
        {
            bool ok = StopFanPurgeLocked(restorePreviousMode, out string? err);
            return (ok, err);
        }
    }

    public (bool Success, string? Error) SetLightingIdlePause(bool paused)
    {
        lock (_stateLock)
        {
            _lightingIdlePaused = paused;
            if (_capabilities.SupportsFourZoneWmi)
            {
                if (paused)
                {
                    _bios.SetFourZoneBrightness(false, _lastAppliedLightingBrightness >= 0 ? _lastAppliedLightingBrightness : _settings.FourZoneBrightness);
                }
                else if (_settings.FourZoneEnabled && !_lightingLowBatteryPaused)
                {
                    int targetBright = ResolveTargetLightingBrightnessLocked();
                    _lastAppliedLightingBrightness = targetBright;
                    _bios.SetFourZoneBrightness(true, targetBright);
                    if (EffectiveLightingEffectLocked == LightingEffectMode.Static && _settings.FourZoneColors.Count > 0)
                    {
                        _bios.SetZoneColors(ScaleZoneColors(_settings.FourZoneColors, targetBright));
                    }
                }
            }
            Array.Clear(_lastEffectZoneColors);
            SignalLightingLoop();
            return (true, null);
        }
    }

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
                LampArrayDeviceCount = _capabilities.LampArrayDeviceCount,
                MatchedProfileName = _capabilities.MatchedProfileName,
                IsPowerAwareSupported = _capabilities.IsPowerAwareSupported,
                IsMaxFanSupported = _capabilities.IsMaxFanSupported,
                CpuVendor = _capabilities.CpuVendor,
                SupportsRyzenSmuTuning = _capabilities.SupportsRyzenSmuTuning,
                SupportsRyzenCurveOptimizer = _capabilities.SupportsRyzenCurveOptimizer,
                RyzenCodeName = _capabilities.RyzenCodeName,
                RyzenSmuStatus = _capabilities.RyzenSmuStatus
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

            int effPl1 = _effectivePl1Watts > 0 ? _effectivePl1Watts : GetTargetPowerLimits().Pl1;
            int purgeRemaining = GetRemainingPurgeSecondsLocked();
            CpuThrottleFlags throttleFlags = ComputeThrottleFlagsLocked(_latestCpuTempC, effPl1);

            return new ServiceStateDto
            {
                PowerMode = EffectivePowerModeLocked,
                ThermalMode = EffectiveThermalModeLocked,
                ManualFanPercent = _settings.ManualFanPercent,
                IndependentFanControl = _settings.IndependentFanControl,
                ManualFan2Percent = _settings.ManualFan2Percent,
                DynamicFanCurveEnabled = EffectiveDynamicFanCurveLocked,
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
                CpuPackagePowerW = _cpuTempReader.LatestCpuPackagePowerW,
                CpuCoreClockMaxMhz = _cpuTempReader.LatestCpuClockMaxMhz,
                CpuCoreClockAvgMhz = _cpuTempReader.LatestCpuClockAvgMhz,
                CpuDistanceToTjMaxC = _cpuTempReader.LatestDistanceToTjMaxC,
                CpuThrottleFlags = throttleFlags,
                FanPurgeRemainingSeconds = purgeRemaining,
                ZeroRpmTempC = _settings.ZeroRpmTempC,
                FanHysteresisC = Math.Clamp(_settings.FanHysteresisC, 0, 8),
                EwmaRampUp = Math.Clamp(_settings.EwmaRampUp, 0.05, 0.90),
                EwmaRampDown = Math.Clamp(_settings.EwmaRampDown, 0.05, 0.90),
                StorageHealth = [.. _cpuTempReader.LatestStorageHealth],
                CurrentGpuMuxMode = _latestMuxMode,
                PendingRebootForMux = _pendingRebootForMux,
                PendingMuxTarget = _pendingRebootForMux ? _settings.PendingMuxTarget : null,
                FourZoneEnabled = _settings.FourZoneEnabled,
                FourZoneBrightness = _settings.FourZoneBrightness,
                FourZoneColors = [.. _settings.FourZoneColors],
                LightingEffect = EffectiveLightingEffectLocked,
                LightingEffectSpeed = Math.Clamp(_settings.LightingEffectSpeed, 10, 100),
                SeparateAcBatteryBrightness = _settings.SeparateAcBatteryBrightness,
                AcBrightness = Math.Clamp(_settings.AcBrightness, 0, 100),
                BatteryBrightness = Math.Clamp(_settings.BatteryBrightness, 0, 100),
                AutoOffLightingOnLowBattery = _settings.AutoOffLightingOnLowBattery,
                LowBatteryLightingThresholdPercent = Math.Clamp(_settings.LowBatteryLightingThresholdPercent, 5, 50),
                GpuCoreOffsetMhz = _settings.GpuCoreOffsetMhz,
                GpuMemOffsetMhz = _settings.GpuMemOffsetMhz,
                GpuPowerLimitWatts = _settings.GpuPowerLimitWatts,
                CpuBoostMode = EffectiveCpuBoostModeLocked,
                MaxCpuStateOnBatteryPercent = Math.Clamp(_settings.MaxCpuStateOnBatteryPercent, 5, 100),
                CustomPowerLimitsEnabled = EffectiveCustomPowerLimitsEnabledLocked,
                Pl1Watts = IsQuietHoursProfileActiveLocked ? 25 : (_settings.Pl1Watts > 0 ? Math.Clamp(_settings.Pl1Watts, 15, 140) : 55),
                Pl2Watts = IsQuietHoursProfileActiveLocked ? 35 : (_settings.Pl2Watts > 0 ? Math.Clamp(_settings.Pl2Watts, 25, 175) : 90),
                TccOffsetC = EffectiveTccOffsetCLocked,
                EffectivePl1Watts = effPl1,
                RyzenTuningEnabled = _settings.RyzenTuningEnabled,
                RyzenStapmWatts = Math.Clamp(_settings.RyzenStapmWatts > 0 ? _settings.RyzenStapmWatts : 45, 15, 100),
                RyzenFastPptWatts = Math.Clamp(_settings.RyzenFastPptWatts > 0 ? _settings.RyzenFastPptWatts : 65, 20, 140),
                RyzenSlowPptWatts = Math.Clamp(_settings.RyzenSlowPptWatts > 0 ? _settings.RyzenSlowPptWatts : 54, 15, 120),
                RyzenTctlTempC = Math.Clamp(_settings.RyzenTctlTempC > 0 ? _settings.RyzenTctlTempC : 95, 65, 100),
                RyzenCurveOptimizerAllCore = Math.Clamp(_settings.RyzenCurveOptimizerAllCore, -30, 0),
                RyzenLastApplyStatus = _lastRyzenApplyStatus,
                QuietHours = NormalizeQuietHours(_settings.QuietHours),
                QuietHoursActive = _quietHoursActive,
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
            _runtimePowerModeOverride = null;
            _settings.PowerMode = req.PowerMode;

            if (req.DynamicPowerEnabled.HasValue) _settings.DynamicPowerEnabled = req.DynamicPowerEnabled.Value;
            if (req.BypassIrSensor.HasValue) ApplyIrSensorBypassInternal(req.BypassIrSensor.Value, applyImmediateThermal: false);
            if (req.AutoEcoOnBattery.HasValue) _settings.AutoEcoOnBattery = req.AutoEcoOnBattery.Value;
            if (req.AutoPerformanceOnGame.HasValue) _settings.AutoPerformanceOnGame = req.AutoPerformanceOnGame.Value;
            if (req.Win11PowerModeSync.HasValue) _settings.Win11PowerModeSync = req.Win11PowerModeSync.Value;

            bool ok = ApplyPowerModeInternal(EffectivePowerModeLocked, out string? error);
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
                _bios.SetFanMode(EffectivePowerModeLocked, _capabilities.ThermalPolicyVersion);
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

        if (_settings.DynamicPowerEnabled && EffectiveThermalModeLocked == OmenThermalMode.Auto && _dynamicBoostActive)
        {
            int cpuThrottlePerf = _roareeProfile?.TemperatureThrottlingPerformance is > 0 and var p ? p : 93;
            if (!_latestCpuTempC.HasValue || _latestCpuTempC.Value <= cpuThrottlePerf - 8)
            {
                _dynamicBoostActive = false;
                _bios.SetFanMode(EffectivePowerModeLocked, _capabilities.ThermalPolicyVersion);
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
            _fanPurgeEndUtc = null;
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
                ApplyIrSensorBypassInternal(req.BypassIrSensor.Value, applyImmediateThermal: false);
            }
            _settings.ReferenceTemp = (_settings.BypassIrSensor && req.ReferenceTemp == FanReferenceTemp.Ir)
                ? FanReferenceTemp.Cpu
                : req.ReferenceTemp;
            if (req.CustomFanCurve is not null)
            {
                _settings.CustomFanCurve = OmenDataLoader.NormalizeFanCurveTable(CloneCurve(req.CustomFanCurve));
                RebuildCurveCachesLocked();
            }
            if (req.ZeroRpmTempC.HasValue)
            {
                int z = req.ZeroRpmTempC.Value;
                _settings.ZeroRpmTempC = z <= 0 ? 0 : Math.Clamp(z, 35, 60);
                _zeroRpmActive = false;
            }
            if (req.FanHysteresisC.HasValue)
            {
                _settings.FanHysteresisC = Math.Clamp(req.FanHysteresisC.Value, 0, 8);
                _hysteresisRefTempC = null;
            }
            if (req.EwmaRampUp.HasValue)
            {
                _settings.EwmaRampUp = Math.Clamp(req.EwmaRampUp.Value, 0.05, 0.90);
            }
            if (req.EwmaRampDown.HasValue)
            {
                _settings.EwmaRampDown = Math.Clamp(req.EwmaRampDown.Value, 0.05, 0.90);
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
        if (!_capabilities.GpuSwitchNeedsReboot)
        {
            bool directOk = _bios.SetGraphicsMode(mode, false);
            if (!directOk)
            {
                error = _bios.LastWmiError ?? "Failed to set GPU MUX mode via BIOS WMI.";
                return false;
            }
            _latestMuxMode = mode;
            _bootedMuxMode = mode;
            _pendingRebootForMux = false;
            _settings.PendingMuxTarget = null;
            _settings.PendingMuxChangedBootUtc = null;
            error = null;
            return true;
        }

        if (mode == _bootedMuxMode && !_pendingRebootForMux)
        {
            error = null;
            return true;
        }

        bool ok = _bios.SetGraphicsMode(mode, _capabilities.GpuSwitchNeedsReboot);
        if (!ok)
        {
            error = _bios.LastWmiError ?? "Failed to set GPU MUX mode via BIOS WMI.";
            return false;
        }

        if (mode == _bootedMuxMode)
        {
            _pendingRebootForMux = false;
            _settings.PendingMuxTarget = null;
            _settings.PendingMuxChangedBootUtc = null;
        }
        else
        {
            _pendingRebootForMux = true;
            _settings.PendingMuxTarget = mode;
            _settings.PendingMuxChangedBootUtc = GetCurrentBootUtc();
        }

        error = null;
        return true;
    }

    public (bool Success, string? Error) SetFourZoneLighting(SetFourZoneLightingRequest req)
    {
        lock (_stateLock)
        {
            _lightingIdlePaused = false;
            _settings.FourZoneEnabled = req.Enabled;
            _settings.FourZoneBrightness = Math.Clamp(req.Brightness, 0, 100);
            if (req.ZoneColors.Count > 0)
            {
                _settings.FourZoneColors = [.. req.ZoneColors.Take(4)];
            }
            if (req.EffectMode.HasValue)
            {
                _settings.LightingEffect = req.EffectMode.Value;
            }
            if (req.EffectSpeed.HasValue)
            {
                _settings.LightingEffectSpeed = Math.Clamp(req.EffectSpeed.Value, 10, 100);
            }
            if (req.SeparateAcBatteryBrightness.HasValue)
            {
                _settings.SeparateAcBatteryBrightness = req.SeparateAcBatteryBrightness.Value;
            }
            if (req.AcBrightness.HasValue)
            {
                _settings.AcBrightness = Math.Clamp(req.AcBrightness.Value, 0, 100);
            }
            if (req.BatteryBrightness.HasValue)
            {
                _settings.BatteryBrightness = Math.Clamp(req.BatteryBrightness.Value, 0, 100);
            }
            if (req.AutoOffOnLowBattery.HasValue)
            {
                _settings.AutoOffLightingOnLowBattery = req.AutoOffOnLowBattery.Value;
            }
            if (req.LowBatteryThresholdPercent.HasValue)
            {
                _settings.LowBatteryLightingThresholdPercent = Math.Clamp(req.LowBatteryThresholdPercent.Value, 5, 50);
            }

            _lightingLowBatteryPaused = ShouldPauseLightingForLowBatteryLocked();
            int effectiveBrightness = ResolveTargetLightingBrightnessLocked();
            bool effectiveEnabled = _settings.FourZoneEnabled && !_lightingLowBatteryPaused;
            _lastAppliedLightingBrightness = effectiveBrightness;

            bool ok = _bios.SetFourZoneBrightness(effectiveEnabled, effectiveBrightness);
            if (ok && effectiveEnabled && EffectiveLightingEffectLocked == LightingEffectMode.Static && _settings.FourZoneColors.Count > 0)
            {
                ok = _bios.SetZoneColors(ScaleZoneColors(_settings.FourZoneColors, effectiveBrightness));
            }

            Array.Clear(_lastEffectZoneColors);
            SignalLightingLoop();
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
            if (req.RyzenTuningEnabled.HasValue)
            {
                _settings.RyzenTuningEnabled = req.RyzenTuningEnabled.Value;
            }
            if (req.RyzenStapmWatts.HasValue)
            {
                _settings.RyzenStapmWatts = Math.Clamp(req.RyzenStapmWatts.Value, 15, 100);
            }
            if (req.RyzenSlowPptWatts.HasValue)
            {
                _settings.RyzenSlowPptWatts = Math.Clamp(Math.Max(req.RyzenSlowPptWatts.Value, _settings.RyzenStapmWatts), 15, 120);
            }
            else if (_settings.RyzenSlowPptWatts < _settings.RyzenStapmWatts)
            {
                _settings.RyzenSlowPptWatts = Math.Clamp(_settings.RyzenStapmWatts, 15, 120);
            }
            if (req.RyzenFastPptWatts.HasValue)
            {
                _settings.RyzenFastPptWatts = Math.Clamp(Math.Max(req.RyzenFastPptWatts.Value, _settings.RyzenSlowPptWatts), 20, 140);
            }
            else if (_settings.RyzenFastPptWatts < _settings.RyzenSlowPptWatts)
            {
                _settings.RyzenFastPptWatts = Math.Clamp(_settings.RyzenSlowPptWatts, 20, 140);
            }
            if (req.RyzenTctlTempC.HasValue)
            {
                _settings.RyzenTctlTempC = Math.Clamp(req.RyzenTctlTempC.Value, 65, 100);
            }
            if (req.RyzenCurveOptimizerAllCore.HasValue)
            {
                _settings.RyzenCurveOptimizerAllCore = Math.Clamp(req.RyzenCurveOptimizerAllCore.Value, -30, 0);
            }

            bool ok = _winPower.TryApplyCpuPowerTuning(
                EffectiveCpuBoostModeLocked,
                _settings.MaxCpuStateOnBatteryPercent,
                out string? error);
            if (_capabilities.CpuVendor == CpuVendor.Amd)
            {
                EvaluateAmdRyzenTuningLocked(forceApply: true);
            }
            else
            {
                EvaluateCpuPowerLimitsAndTcc(_latestCpuTempC, forceApply: true);
            }
            _settingsStore.Save(_settings);
            return (ok, error);
        }
    }

    public (bool Success, string? Error) SetQuietHours(QuietHoursConfigDto req)
    {
        lock (_stateLock)
        {
            _settings.QuietHours = NormalizeQuietHours(req);
            EvaluateQuietHoursLocked(forceApply: true);
            _settingsStore.Save(_settings);
            return (true, null);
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
                _fanPurgeEndUtc = null;
                _zeroRpmActive = false;
                _hysteresisRefTempC = null;
                _autoBatteryEcoActive = false;
                _autoGamePerfActive = false;
                _runtimePowerModeOverride = null;
                _dynamicBoostActive = false;
                _settings.PowerMode = OmenPowerMode.Balanced;
                _settings.ThermalMode = OmenThermalMode.Auto;
                _settings.ManualFanPercent = 50;
                _settings.IndependentFanControl = false;
                _settings.ManualFan2Percent = 50;
                _settings.DynamicFanCurveEnabled = false;
                _settings.ReferenceTemp = FanReferenceTemp.Cpu;
                _settings.CustomFanCurve = GetDefaultCurve();
                RebuildCurveCachesLocked();
                _settings.ZeroRpmTempC = 0;
                _settings.FanHysteresisC = 2;
                _settings.EwmaRampUp = 0.40;
                _settings.EwmaRampDown = 0.30;
                _settings.CustomPowerLimitsEnabled = false;
                _settings.Pl1Watts = 55;
                _settings.Pl2Watts = 90;
                _settings.TccOffsetC = 0;
                _settings.RyzenTuningEnabled = false;
                _settings.RyzenStapmWatts = 45;
                _settings.RyzenFastPptWatts = 65;
                _settings.RyzenSlowPptWatts = 54;
                _settings.RyzenTctlTempC = 95;
                _settings.RyzenCurveOptimizerAllCore = 0;
                _settings.CpuBoostMode = CpuBoostMode.SystemDefault;
                _settings.MaxCpuStateOnBatteryPercent = 100;

                if (_capabilities.CpuVendor == CpuVendor.Amd)
                {
                    EvaluateAmdRyzenTuningLocked(forceApply: true);
                }

                ok &= _bios.SetMaxFan(false);
                _ = _bios.SetSwFanControlLevel(0, 0, _capabilities.Is3Fan ? (byte)0 : null);
                _ = _winPower.TryApplyCpuPowerTuning(EffectiveCpuBoostModeLocked, _settings.MaxCpuStateOnBatteryPercent, out string? boostErr);
                ok &= ApplyPowerModeInternal(EffectivePowerModeLocked, out error);
                error ??= boostErr;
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
            _settings = _settingsStore.Load(out bool isFirstRun);

            var (systemId, modelName, systemSku, cpuName, gpuNames) = BiosWmiClient.ReadSmbiosHardwareInfo();
            (DeviceEntry Device, DeviceProductEntry Product)? matchedDevice = !string.IsNullOrWhiteSpace(systemId)
                ? OmenDataLoader.FindDeviceBySsid(systemId)
                : null;
            PerformancePlatformEntry? perfPlatform = OmenDataLoader.LoadPerformancePlatformBySsid(systemId);
            string matchedProfileName = LoadProfileData(systemId, cpuName, gpuNames);

            int numFans = _bios.GetNumOfFan();
            int policyVersion = _bios.GetThermalPolicyVersion(systemId);
            byte[]? rawFanTable = _bios.GetFanTable();
            _fanTable = rawFanTable is { Length: > 2 }
                ? OmenDataLoader.ParseSwFanControlTable(rawFanTable, 18)
                : CreateFallbackFanTable();

            int minQuietKrpm = Math.Clamp((int)_fanTable.MinLevelKrpm, 18, 22);
            _cachedQuietSpeeds = [minQuietKrpm, Math.Max(minQuietKrpm, 21), 24, 28, 33, 40, 48];
            _ewmaKrpm = _fanTable.MinLevelKrpm;
            _latestMuxMode = _bios.GetGraphicsMode();
            _bootedMuxMode = _latestMuxMode;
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
            RebuildCurveCachesLocked();

            if (_settings.BypassIrSensor && _settings.ReferenceTemp == FanReferenceTemp.Ir)
            {
                _settings.ReferenceTemp = FanReferenceTemp.Cpu;
            }

            if (_settings.FourZoneColors.Count == 0)
            {
                _settings.FourZoneColors = _bios.GetZoneColors() ?? [0xFFE5223E, 0xFFE5223E, 0xFFE5223E, 0xFFFFFFFF];
            }

            if (isFirstRun)
            {
                bool? fourZoneOn = _bios.GetFourZoneStatus();
                if (fourZoneOn.HasValue)
                {
                    _settings.FourZoneEnabled = fourZoneOn.Value;
                }
            }

            // Clear pending-reboot flag once the machine has rebooted since the MUX write.
            DateTime currentBootUtc = GetCurrentBootUtc();
            if (_settings.PendingMuxTarget.HasValue && _settings.PendingMuxChangedBootUtc.HasValue)
            {
                if (_latestMuxMode == _settings.PendingMuxTarget.Value ||
                    Math.Abs((currentBootUtc - _settings.PendingMuxChangedBootUtc.Value).TotalSeconds) > 30.0)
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

            CpuVendor cpuVendor = BiosWmiClient.DetectCpuVendor(cpuName);
            _ryzenSmu.Probe(cpuVendor);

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
                LampArrayDeviceCount = 0,
                MatchedProfileName = matchedProfileName,
                IsPowerAwareSupported = perfPlatform?.IsPowerAwareSupported ?? false,
                IsMaxFanSupported = perfPlatform?.IsMaxFanSupported ?? true,
                CpuVendor = cpuVendor,
                SupportsRyzenSmuTuning = _ryzenSmu.IsSupported,
                SupportsRyzenCurveOptimizer = _ryzenSmu.SupportsCurveOptimizer,
                RyzenCodeName = _ryzenSmu.CodeName,
                RyzenSmuStatus = _ryzenSmu.StatusSummary
            };

            // Restore persisted mode/thermal/lighting state at service startup.
            _winPower.CaptureBaselineBoostMode(_settings.CpuBoostMode);
            _settings.QuietHours = NormalizeQuietHours(_settings.QuietHours);
            _quietHoursActive = IsWithinQuietHours(DateTime.Now, _settings.QuietHours);
            _quietHoursProfileActive = IsQuietHoursProfileActiveLocked;
            ApplyPowerModeInternal(EffectivePowerModeLocked, out _);
            ApplyThermalControlInternal(out _);
            EnsureDiscreteGraphicsForIrBypass();
            if (EffectiveCpuBoostModeLocked != CpuBoostMode.SystemDefault || _settings.MaxCpuStateOnBatteryPercent < 100)
            {
                _winPower.TryApplyCpuPowerTuning(EffectiveCpuBoostModeLocked, _settings.MaxCpuStateOnBatteryPercent, out _);
            }
            if (cpuVendor == CpuVendor.Amd)
            {
                if (_settings.RyzenTuningEnabled || IsQuietHoursProfileActiveLocked)
                {
                    EvaluateAmdRyzenTuningLocked(forceApply: true);
                }
            }
            else if (EffectiveCustomPowerLimitsEnabledLocked || EffectiveTccOffsetCLocked > 0)
            {
                EvaluateCpuPowerLimitsAndTcc(_latestCpuTempC, forceApply: true);
            }
            if (_settings.GpuCoreOffsetMhz != 0 || _settings.GpuMemOffsetMhz != 0 || _settings.GpuPowerLimitWatts.HasValue)
            {
                if (IsQuietHoursProfileActiveLocked)
                {
                    if (GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake())
                    {
                        _ = _nvidiaGpuControl.ApplyTuning(new SetGpuTuningRequest { ResetToDefault = true }, systemId);
                    }
                    _pendingGpuTuningReapply = false;
                }
                else if (GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake())
                {
                    _ = _nvidiaGpuControl.ApplyTuning(new SetGpuTuningRequest
                    {
                        CoreOffsetMhz = _settings.GpuCoreOffsetMhz,
                        MemOffsetMhz = _settings.GpuMemOffsetMhz,
                        PowerLimitWatts = _settings.GpuPowerLimitWatts
                    }, systemId);
                    _pendingGpuTuningReapply = false;
                }
                else
                {
                    _pendingGpuTuningReapply = true;
                }
            }
            ApplyInitialLightingLocked();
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
        int numFans;
        lock (_stateLock)
        {
            bypassIr = _settings.BypassIrSensor;
            numFans = _capabilities.NumFans;
        }

        // Read hardware sensors and fan RPMs outside _stateLock so IPC GetState() never stalls behind WMI.
        double? cpuTemp = _cpuTempReader.ReadCpuTempC(bypassIr);
        double? gpuTemp = _nvidiaTempReader.ReadGpuTempC();
        double? irTemp = bypassIr ? null : _bios.GetSensorValue(0);
        double? ambientTemp = _bios.GetSensorValue(1);
        List<int> fanRpms = _bios.GetFanRpms(numFans);
        double cpuUsage = SampleCpuUsagePercent();

        lock (_stateLock)
        {
            double? effectiveIrTemp = _settings.BypassIrSensor ? null : irTemp;
            _latestCpuTempC = cpuTemp;
            _latestGpuTempC = gpuTemp;
            _latestIrTempC = effectiveIrTemp;
            _latestAmbientTempC = ambientTemp;
            _latestCpuUsagePercent = cpuUsage;
            _latestFanRpms = fanRpms;

            if (_fanPurgeEndUtc.HasValue && DateTime.UtcNow >= _fanPurgeEndUtc.Value)
            {
                StopFanPurgeLocked(restorePreviousMode: true);
            }

            EvaluatePowerAutomation(cpuUsage, gpuTemp);
            EvaluateQuietHoursLocked();
            if (_capabilities.CpuVendor == CpuVendor.Amd)
            {
                EvaluateAmdRyzenTuningLocked(forceApply: false);
            }
            else
            {
                EvaluateCpuPowerLimitsAndTcc(cpuTemp, forceApply: false);
            }
            EvaluateDynamicPowerCoordination(cpuTemp, effectiveIrTemp);
            EvaluateDynamicFanCurve(cpuTemp, gpuTemp, effectiveIrTemp);
            EvaluateQuietFanControl(cpuTemp, gpuTemp, forceApply: false);
            EvaluateLightingPowerPolicyLocked();

            if (_pendingGpuTuningReapply && GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake())
            {
                _pendingGpuTuningReapply = false;
                _ = _nvidiaGpuControl.ApplyTuning(new SetGpuTuningRequest
                {
                    CoreOffsetMhz = _settings.GpuCoreOffsetMhz,
                    MemOffsetMhz = _settings.GpuMemOffsetMhz,
                    PowerLimitWatts = _settings.GpuPowerLimitWatts
                }, _capabilities.SystemId);
            }

            if ((DateTime.UtcNow - _lastManualFanHeartbeatUtc) >= TimeSpan.FromSeconds(20))
            {
                OmenThermalMode activeThermal = EffectiveThermalModeLocked;
                if (activeThermal == OmenThermalMode.Manual && !EffectiveDynamicFanCurveLocked)
                {
                    (byte level1Krpm, byte level2Krpm, byte? level3Krpm) = GetManualFanTargetKrpms();
                    _bios.SetSwFanControlLevel(level1Krpm, level2Krpm, level3Krpm);
                    _lastManualFanHeartbeatUtc = DateTime.UtcNow;
                }
                else if (activeThermal == OmenThermalMode.Max)
                {
                    _bios.EnsureFanWatchdog(force: true);
                    _lastManualFanHeartbeatUtc = DateTime.UtcNow;
                }
            }
        }
    }

    private void EvaluatePowerAutomation(double cpuUsage, double? gpuTemp)
    {
        if (IsQuietHoursProfileActiveLocked)
        {
            return;
        }

        bool onBattery = GetSystemPowerStatus(out SYSTEM_POWER_STATUS powerStatus) && powerStatus.ACLineStatus == 0;
        OmenPowerMode activePower = EffectivePowerModeLocked;

        if (_settings.AutoEcoOnBattery)
        {
            if (onBattery && !_autoBatteryEcoActive)
            {
                _autoGamePerfActive = false;
                _autoBatteryEcoActive = true;
                if (activePower != OmenPowerMode.Eco)
                {
                    _runtimePowerModeOverride = OmenPowerMode.Eco;
                    ApplyPowerModeInternal(OmenPowerMode.Eco, out _);
                }
                return;
            }
            else if (!onBattery && _autoBatteryEcoActive)
            {
                _autoBatteryEcoActive = false;
                _runtimePowerModeOverride = null;
                ApplyPowerModeInternal(_settings.PowerMode, out _);
                activePower = EffectivePowerModeLocked;
            }
        }
        else if (_autoBatteryEcoActive)
        {
            _autoBatteryEcoActive = false;
            if (_runtimePowerModeOverride == OmenPowerMode.Eco)
            {
                _runtimePowerModeOverride = null;
                ApplyPowerModeInternal(_settings.PowerMode, out _);
                activePower = EffectivePowerModeLocked;
            }
        }

        if (_settings.AutoPerformanceOnGame && !(onBattery && _settings.AutoEcoOnBattery))
        {
            bool userSessionFresh = (DateTime.UtcNow - _lastUserSessionReportUtc).TotalSeconds < 15.0;
            bool fullscreen = userSessionFresh && _userSessionFullscreenActive;
            bool heavyOrFullscreen = fullscreen || cpuUsage >= 80.0 || (gpuTemp.HasValue && gpuTemp.Value >= 68.0);
            if (heavyOrFullscreen)
            {
                _gameDetectCounter = Math.Min(3, _gameDetectCounter + 1);
                if (_gameDetectCounter >= 2 && !_autoGamePerfActive && activePower != OmenPowerMode.Performance)
                {
                    _autoGamePerfActive = true;
                    _runtimePowerModeOverride = OmenPowerMode.Performance;
                    ApplyPowerModeInternal(OmenPowerMode.Performance, out _);
                }
            }
            else
            {
                _gameDetectCounter = Math.Max(0, _gameDetectCounter - 1);
                if (_gameDetectCounter == 0 && _autoGamePerfActive)
                {
                    _autoGamePerfActive = false;
                    _runtimePowerModeOverride = null;
                    ApplyPowerModeInternal(_settings.PowerMode, out _);
                }
            }
        }
        else if (_autoGamePerfActive)
        {
            _autoGamePerfActive = false;
            _gameDetectCounter = 0;
            if (_runtimePowerModeOverride == OmenPowerMode.Performance)
            {
                _runtimePowerModeOverride = null;
                ApplyPowerModeInternal(_settings.PowerMode, out _);
            }
        }
    }

    private void EvaluateDynamicPowerCoordination(double? cpuTemp, double? irTemp)
    {
        if (!_settings.DynamicPowerEnabled || EffectiveThermalModeLocked != OmenThermalMode.Auto)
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
            _bios.SetFanMode(EffectivePowerModeLocked, _capabilities.ThermalPolicyVersion);
        }
    }

    private void EvaluateDynamicFanCurve(double? cpuTemp, double? gpuTemp, double? irTemp)
    {
        if (EffectiveThermalModeLocked != OmenThermalMode.Manual || !EffectiveDynamicFanCurveLocked)
        {
            return;
        }

        FanReferenceTemp effectiveRef = (_settings.BypassIrSensor && _settings.ReferenceTemp == FanReferenceTemp.Ir)
            ? FanReferenceTemp.Cpu
            : _settings.ReferenceTemp;
        double? effectiveIrTemp = _settings.BypassIrSensor ? null : irTemp;

        double actualTemp = effectiveRef switch
        {
            FanReferenceTemp.Gpu => gpuTemp ?? _latestGpuTempC ?? 42.0,
            FanReferenceTemp.Ir => effectiveIrTemp ?? _latestIrTempC ?? 38.0,
            _ => cpuTemp ?? _latestCpuTempC ?? 50.0
        };

        int hystC = Math.Clamp(_settings.FanHysteresisC, 0, 8);
        double refTemp = ApplyHysteresis(actualTemp, hystC);

        (List<int> temps, List<int> speeds) = effectiveRef switch
        {
            FanReferenceTemp.Gpu when _cachedGpuTemps.Count > 0 => (_cachedGpuTemps, _cachedGpuSpeeds),
            FanReferenceTemp.Ir when _cachedIrTemps.Count > 0 => (_cachedIrTemps, _cachedIrSpeeds),
            _ => (_cachedCpuTemps, _cachedCpuSpeeds)
        };

        if (temps.Count == 0)
        {
            return;
        }

        int zeroRpmThreshold = _settings.ZeroRpmTempC;
        bool zeroRpm = false;
        if (zeroRpmThreshold >= 35)
        {
            if (_zeroRpmActive)
            {
                if (actualTemp >= zeroRpmThreshold + Math.Max(2, hystC))
                {
                    _zeroRpmActive = false;
                }
                else
                {
                    zeroRpm = true;
                }
            }
            else if (actualTemp <= zeroRpmThreshold)
            {
                _zeroRpmActive = true;
                zeroRpm = true;
            }
        }
        else
        {
            _zeroRpmActive = false;
        }

        double rawTarget = zeroRpm ? 0.0 : OmenDataLoader.InterpolateCurve(temps, speeds, refTemp);
        double lambdaInc = Math.Clamp(_settings.EwmaRampUp, 0.05, 0.90);
        double lambdaDec = Math.Clamp(_settings.EwmaRampDown, 0.05, 0.90);

        if (_curveNeedsSeed)
        {
            _ewmaKrpm = rawTarget;
        }
        else
        {
            _ewmaKrpm = OmenDataLoader.UpdateEwma(_ewmaKrpm, rawTarget, lambdaInc, lambdaDec, isIdle: false);
        }

        int maxLevel = Math.Max(_fanTable.MinLevelKrpm, _fanTable.MaxLevelKrpm);
        byte targetKrpm = zeroRpm || (rawTarget <= 0.5 && _ewmaKrpm < (_fanTable.MinLevelKrpm * 0.5))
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
        if (IsQuietHoursProfileActiveLocked)
        {
            return (25, 35);
        }

        if (_settings.CustomPowerLimitsEnabled)
        {
            int pl1 = Math.Clamp(_settings.Pl1Watts > 0 ? _settings.Pl1Watts : 55, 15, 140);
            int pl2 = Math.Max(pl1, Math.Clamp(_settings.Pl2Watts > 0 ? _settings.Pl2Watts : 90, 25, 175));
            return (pl1, pl2);
        }

        return EffectivePowerModeLocked switch
        {
            OmenPowerMode.Eco or OmenPowerMode.Quiet => (35, 55),
            OmenPowerMode.Performance or OmenPowerMode.Extreme => (90, 115),
            _ => (55, 90)
        };
    }

    private void EvaluateCpuPowerLimitsAndTcc(double? cpuTemp, bool forceApply = false)
    {
        (int basePl1, int basePl2) = GetTargetPowerLimits();
        int tccOffset = EffectiveTccOffsetCLocked;

        if (!EffectiveCustomPowerLimitsEnabledLocked && tccOffset <= 0)
        {
            _effectivePl1Watts = basePl1;
            _closedLoopFreqMhz = 4800;
            _pl2BurstStartedUtc = DateTime.MinValue;
            if (forceApply || _lastAppliedPl1Watts > 0 || _lastAppliedPl2Watts > 0)
            {
                if (_lastAppliedPl1Watts > 0 || _lastAppliedPl2Watts > 0)
                {
                    _ = _bios.SetCpuPowerLimits(basePl1, basePl2);
                }
                _ = _winPower.TryApplyPlAndTccThrottle(
                    basePl1,
                    basePl2,
                    isThrottledOrCustom: false,
                    closedLoopFreqMhz: 0,
                    closedLoopThrottlePct: 100,
                    batteryMaxCpuStatePercent: _settings.MaxCpuStateOnBatteryPercent,
                    force: forceApply);
                _lastAppliedPl1Watts = 0;
                _lastAppliedPl2Watts = 0;
                _lastBiosPowerLimitAccepted = false;
            }
            return;
        }

        if (forceApply || _effectivePl1Watts <= 0 || _effectivePl1Watts > basePl1)
        {
            _effectivePl1Watts = basePl1;
            if (forceApply)
            {
                _closedLoopFreqMhz = 4800;
            }
        }

        DateTime now = DateTime.UtcNow;
        double? pkgPowerW = _cpuTempReader.LatestCpuPackagePowerW;

        // Track Intel Tau (28s) PL2 burst allowance when monitoring real package power
        bool inPl2Burst = false;
        if (pkgPowerW.HasValue && basePl2 > basePl1)
        {
            if (pkgPowerW.Value > basePl1 * 1.05)
            {
                _pl2LowPowerSinceUtc = DateTime.MinValue;
                if (_pl2BurstStartedUtc == DateTime.MinValue)
                {
                    _pl2BurstStartedUtc = now;
                }
                inPl2Burst = (now - _pl2BurstStartedUtc).TotalSeconds < 28.0;
            }
            else if (pkgPowerW.Value < basePl1 * 0.75)
            {
                if (_pl2LowPowerSinceUtc == DateTime.MinValue)
                {
                    _pl2LowPowerSinceUtc = now;
                }
                else if ((now - _pl2LowPowerSinceUtc).TotalSeconds >= 4.0)
                {
                    _pl2BurstStartedUtc = DateTime.MinValue;
                }
            }
        }

        int effectivePl2 = basePl2;
        double targetTempC = tccOffset > 0 ? (100.0 - tccOffset) : 100.0;
        bool tccActiveHot = false;
        if (tccOffset > 0 && cpuTemp.HasValue && cpuTemp.Value > 0)
        {
            if (cpuTemp.Value > targetTempC)
            {
                tccActiveHot = true;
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

        bool heartbeatDue = (now - _lastPowerLimitHeartbeatUtc) >= TimeSpan.FromSeconds(25);
        if (forceApply || _effectivePl1Watts != _lastAppliedPl1Watts || effectivePl2 != _lastAppliedPl2Watts || heartbeatDue)
        {
            _lastBiosPowerLimitAccepted = _bios.SetCpuPowerLimits(_effectivePl1Watts, effectivePl2);
            _lastAppliedPl1Watts = _effectivePl1Watts;
            _lastAppliedPl2Watts = effectivePl2;
            _lastPowerLimitHeartbeatUtc = now;
        }
        bool biosAccepted = _lastBiosPowerLimitAccepted;

        int? closedLoopFreqMhz = null;
        int? closedLoopThrottlePct = null;
        bool needPpmAssist = !biosAccepted || tccActiveHot;

        if (!needPpmAssist && tccOffset == 0 && !pkgPowerW.HasValue)
        {
            // BIOS WMI accepted PL1/PL2 natively and no TCC offset is needed.
            _ = _winPower.TryApplyPlAndTccThrottle(
                _effectivePl1Watts,
                effectivePl2,
                isThrottledOrCustom: false,
                closedLoopFreqMhz: 0,
                closedLoopThrottlePct: 100,
                batteryMaxCpuStatePercent: _settings.MaxCpuStateOnBatteryPercent,
                force: forceApply);
            return;
        }

        if (pkgPowerW.HasValue)
        {
            double targetWatts = inPl2Burst ? effectivePl2 : _effectivePl1Watts;
            bool thermalOver = tccOffset > 0 && cpuTemp.HasValue && cpuTemp.Value > targetTempC;
            bool powerOver = EffectiveCustomPowerLimitsEnabledLocked && pkgPowerW.Value > targetWatts + 2.0;

            if (thermalOver)
            {
                int drop = cpuTemp!.Value >= targetTempC + 5.0 ? 300 : 150;
                _closedLoopFreqMhz = Math.Max(1600, _closedLoopFreqMhz - drop);
            }
            else if (powerOver)
            {
                int drop = pkgPowerW.Value > targetWatts + 8.0 ? 250 : 120;
                _closedLoopFreqMhz = Math.Max(1600, _closedLoopFreqMhz - drop);
            }
            else
            {
                bool thermalSafe = tccOffset == 0 || !cpuTemp.HasValue || cpuTemp.Value <= targetTempC - 3.0;
                bool powerSafe = !EffectiveCustomPowerLimitsEnabledLocked || pkgPowerW.Value <= targetWatts - 3.0;
                if (thermalSafe && powerSafe && _closedLoopFreqMhz < 5200)
                {
                    _closedLoopFreqMhz = Math.Min(5200, _closedLoopFreqMhz + 150);
                }
            }

            closedLoopFreqMhz = _closedLoopFreqMhz >= 4900 && !thermalOver && !powerOver ? 0 : _closedLoopFreqMhz;
            closedLoopThrottlePct = _closedLoopFreqMhz <= 1700 && (thermalOver || powerOver) ? 75 : 100;
        }

        _ = _winPower.TryApplyPlAndTccThrottle(
            _effectivePl1Watts,
            effectivePl2,
            isThrottledOrCustom: true,
            closedLoopFreqMhz: closedLoopFreqMhz,
            closedLoopThrottlePct: closedLoopThrottlePct,
            batteryMaxCpuStatePercent: _settings.MaxCpuStateOnBatteryPercent,
            force: forceApply);
    }

    private void EvaluateQuietFanControl(double? cpuTemp, double? gpuTemp, bool forceApply = false)
    {
        if (EffectiveThermalModeLocked != OmenThermalMode.Quiet)
        {
            return;
        }

        double actualTemp = Math.Max(cpuTemp ?? _latestCpuTempC ?? 45.0, gpuTemp ?? _latestGpuTempC ?? 40.0);
        int hystC = Math.Clamp(_settings.FanHysteresisC, 0, 8);
        double refTemp = ApplyHysteresis(actualTemp, hystC);

        int minKrpm = Math.Clamp((int)_fanTable.MinLevelKrpm, 18, 22);
        bool zeroRpm = _settings.ZeroRpmTempC >= 35 && actualTemp <= _settings.ZeroRpmTempC;
        double rawTarget = zeroRpm ? 0.0 : OmenDataLoader.InterpolateCurve(QuietCurveTemps, _cachedQuietSpeeds, refTemp);

        double lambdaInc = Math.Clamp(_settings.EwmaRampUp * 0.65, 0.05, 0.60);
        double lambdaDec = Math.Clamp(_settings.EwmaRampDown * 0.65, 0.05, 0.60);

        if (_curveNeedsSeed || forceApply)
        {
            _ewmaKrpm = rawTarget;
        }
        else
        {
            _ewmaKrpm = OmenDataLoader.UpdateEwma(_ewmaKrpm, rawTarget, lambdaInc, lambdaDec, isIdle: false);
        }

        int maxLevel = Math.Max(minKrpm, _fanTable.MaxLevelKrpm);
        byte targetKrpm = zeroRpm || (rawTarget <= 0.5 && _ewmaKrpm < (minKrpm * 0.5))
            ? (byte)0
            : (byte)Math.Clamp((int)Math.Round(_ewmaKrpm), minKrpm, Math.Min(48, maxLevel));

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

        if (biosOk && EffectiveThermalModeLocked != OmenThermalMode.Auto)
        {
            ApplyThermalControlInternal(out _, enteredManual: EffectiveThermalModeLocked == OmenThermalMode.Manual);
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
        OmenThermalMode activeThermal = EffectiveThermalModeLocked;
        bool activeDynamicCurve = EffectiveDynamicFanCurveLocked;
        switch (activeThermal)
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
                    _ = _bios.SetFanMode(EffectivePowerModeLocked, _capabilities.ThermalPolicyVersion);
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

                if (activeDynamicCurve)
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
                bool autoOk = _bios.SetFanMode(EffectivePowerModeLocked, _capabilities.ThermalPolicyVersion);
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

    private string LoadProfileData(string systemId, string cpuName, IReadOnlyList<string> gpuNames)
    {
        try
        {
            _roareeProfile = OmenDataLoader.LoadPowerControlProfileForDevice(
                systemId,
                cpuName,
                gpuNames,
                out string matchedFileName);
            return matchedFileName;
        }
        catch
        {
            _roareeProfile = null;
            return OmenDataLoader.RoareeProfileFileName;
        }
    }

    private void RebuildCurveCachesLocked()
    {
        FanCurveTableDto norm = OmenDataLoader.NormalizeFanCurveTable(_settings.CustomFanCurve ?? GetDefaultCurve());
        _cachedCpuTemps = norm.CpuPoints.Select(p => p.TemperatureC).ToList();
        _cachedCpuSpeeds = norm.CpuPoints.Select(p => p.SpeedKrpm).ToList();
        _cachedGpuTemps = norm.GpuPoints.Select(p => p.TemperatureC).ToList();
        _cachedGpuSpeeds = norm.GpuPoints.Select(p => p.SpeedKrpm).ToList();
        _cachedIrTemps = norm.IrPoints.Select(p => p.TemperatureC).ToList();
        _cachedIrSpeeds = norm.IrPoints.Select(p => p.SpeedKrpm).ToList();
    }

    private double ApplyHysteresis(double actualTemp, int hysteresisC)
    {
        if (hysteresisC <= 0 || !_hysteresisRefTempC.HasValue)
        {
            _hysteresisRefTempC = actualTemp;
            return actualTemp;
        }

        if (actualTemp >= _hysteresisRefTempC.Value)
        {
            _hysteresisRefTempC = actualTemp;
        }
        else if (actualTemp <= _hysteresisRefTempC.Value - hysteresisC)
        {
            _hysteresisRefTempC = actualTemp;
        }

        return _hysteresisRefTempC.Value;
    }

    private int GetRemainingPurgeSecondsLocked()
    {
        if (!_fanPurgeEndUtc.HasValue)
        {
            return 0;
        }

        double rem = (_fanPurgeEndUtc.Value - DateTime.UtcNow).TotalSeconds;
        return rem > 0 ? (int)Math.Ceiling(rem) : 0;
    }

    private bool StopFanPurgeLocked(bool restorePreviousMode) =>
        StopFanPurgeLocked(restorePreviousMode, out _);

    private bool StopFanPurgeLocked(bool restorePreviousMode, out string? error)
    {
        error = null;
        _fanPurgeEndUtc = null;

        if (restorePreviousMode)
        {
            return ApplyThermalControlInternal(out error, enteredManual: _settings.ThermalMode == OmenThermalMode.Manual);
        }

        return true;
    }

    private CpuThrottleFlags ComputeThrottleFlagsLocked(double? cpuTemp, int effectivePl1)
    {
        CpuThrottleFlags flags = CpuThrottleFlags.None;
        double? dist = _cpuTempReader.LatestDistanceToTjMaxC;
        int tccOffset = Math.Clamp(_settings.TccOffsetC, 0, 35);

        if ((dist.HasValue && dist.Value <= 2.5) || (tccOffset == 0 && cpuTemp.HasValue && cpuTemp.Value >= 96.5))
        {
            flags |= CpuThrottleFlags.Thermal;
        }

        if (tccOffset > 0 && cpuTemp.HasValue && cpuTemp.Value >= (100.0 - tccOffset) - 0.5)
        {
            flags |= CpuThrottleFlags.TccCeiling;
        }

        double? pkgW = _cpuTempReader.LatestCpuPackagePowerW;
        if (pkgW.HasValue && effectivePl1 > 0 && pkgW.Value >= effectivePl1 * 0.94 && _latestCpuUsagePercent >= 45.0)
        {
            flags |= CpuThrottleFlags.PowerLimit;
        }

        return flags;
    }

    private void ReapplyHardwareStateAfterResume()
    {
        lock (_stateLock)
        {
            _bios.WarmUpConnection();
            _lastAppliedPl1Watts = 0;
            _lastAppliedPl2Watts = 0;
            _lastAppliedRyzen = default;
            _lastBiosPowerLimitAccepted = false;
            _lastAppliedCurveKrpm = 0;
            _curveNeedsSeed = true;
            _hysteresisRefTempC = null;

            _quietHoursActive = IsWithinQuietHours(DateTime.Now, _settings.QuietHours);
            _quietHoursProfileActive = IsQuietHoursProfileActiveLocked;
            ApplyPowerModeInternal(EffectivePowerModeLocked, out _);
            ApplyThermalControlInternal(out _, enteredManual: EffectiveThermalModeLocked == OmenThermalMode.Manual);
            if (EffectiveCpuBoostModeLocked != CpuBoostMode.SystemDefault || _settings.MaxCpuStateOnBatteryPercent < 100)
            {
                _winPower.TryApplyCpuPowerTuning(EffectiveCpuBoostModeLocked, _settings.MaxCpuStateOnBatteryPercent, out _);
            }
            if (_capabilities.CpuVendor == CpuVendor.Amd)
            {
                if (_settings.RyzenTuningEnabled || IsQuietHoursProfileActiveLocked)
                {
                    EvaluateAmdRyzenTuningLocked(forceApply: true);
                }
            }
            else if (EffectiveCustomPowerLimitsEnabledLocked || EffectiveTccOffsetCLocked > 0)
            {
                EvaluateCpuPowerLimitsAndTcc(_latestCpuTempC, forceApply: true);
            }
            if (_settings.GpuCoreOffsetMhz != 0 || _settings.GpuMemOffsetMhz != 0 || _settings.GpuPowerLimitWatts.HasValue)
            {
                if (IsQuietHoursProfileActiveLocked)
                {
                    if (GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake())
                    {
                        _ = _nvidiaGpuControl.ApplyTuning(new SetGpuTuningRequest { ResetToDefault = true }, _capabilities.SystemId);
                    }
                    _pendingGpuTuningReapply = false;
                }
                else if (GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake())
                {
                    _ = _nvidiaGpuControl.ApplyTuning(new SetGpuTuningRequest
                    {
                        CoreOffsetMhz = _settings.GpuCoreOffsetMhz,
                        MemOffsetMhz = _settings.GpuMemOffsetMhz,
                        PowerLimitWatts = _settings.GpuPowerLimitWatts
                    }, _capabilities.SystemId);
                    _pendingGpuTuningReapply = false;
                }
                else
                {
                    _pendingGpuTuningReapply = true;
                }
            }
            ApplyInitialLightingLocked();
            SignalLightingLoop();
        }
    }

    private static List<uint> ScaleZoneColors(IReadOnlyList<uint> colors, int brightnessPercent)
    {
        double factor = Math.Clamp(brightnessPercent, 0, 100) / 100.0;
        var scaled = new List<uint>(colors.Count);
        foreach (uint c in colors)
        {
            byte r = (byte)Math.Clamp((int)Math.Round(((c >> 16) & 0xFF) * factor), 0, 255);
            byte g = (byte)Math.Clamp((int)Math.Round(((c >> 8) & 0xFF) * factor), 0, 255);
            byte b = (byte)Math.Clamp((int)Math.Round((c & 0xFF) * factor), 0, 255);
            scaled.Add(0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b);
        }
        return scaled;
    }

    private void ApplyInitialLightingLocked()
    {
        if (!_capabilities.SupportsFourZoneWmi)
        {
            return;
        }

        _lightingLowBatteryPaused = ShouldPauseLightingForLowBatteryLocked();
        bool quietLightOff = IsQuietHoursLightingOffLocked();
        int brightness = ResolveTargetLightingBrightnessLocked();
        bool effectiveOn = _settings.FourZoneEnabled && !_lightingIdlePaused && !_lightingLowBatteryPaused && !quietLightOff;
        _lastQuietLightOff = quietLightOff;
        _lastAppliedLightingBrightness = brightness;
        _bios.SetFourZoneBrightness(effectiveOn, brightness);
        if (effectiveOn && EffectiveLightingEffectLocked == LightingEffectMode.Static && _settings.FourZoneColors.Count > 0)
        {
            _bios.SetZoneColors(ScaleZoneColors(_settings.FourZoneColors, brightness));
        }
        Array.Clear(_lastEffectZoneColors);
        SignalLightingLoop();
    }

    private bool ShouldPauseLightingForLowBatteryLocked()
    {
        if (!_settings.AutoOffLightingOnLowBattery)
        {
            return false;
        }

        if (!GetSystemPowerStatus(out SYSTEM_POWER_STATUS sps))
        {
            return false;
        }

        bool onBattery = sps.ACLineStatus == 0;
        int pct = sps.BatteryLifePercent <= 100 ? sps.BatteryLifePercent : 100;
        int threshold = Math.Clamp(_settings.LowBatteryLightingThresholdPercent, 5, 50);
        return onBattery && pct > 0 && pct <= threshold;
    }

    private bool IsQuietHoursLightingOffLocked() =>
        _quietHoursActive &&
        _settings.QuietHours.DimKeyboardLighting &&
        _settings.QuietHours.QuietKeyboardBrightness <= 0;

    private int ResolveTargetLightingBrightnessLocked()
    {
        int baseBrightness;
        if (!_settings.SeparateAcBatteryBrightness)
        {
            baseBrightness = Math.Clamp(_settings.FourZoneBrightness, 0, 100);
        }
        else
        {
            bool onAc = !GetSystemPowerStatus(out SYSTEM_POWER_STATUS sps) || sps.ACLineStatus != 0;
            baseBrightness = onAc
                ? Math.Clamp(_settings.AcBrightness, 0, 100)
                : Math.Clamp(_settings.BatteryBrightness, 0, 100);
        }

        if (_quietHoursActive && _settings.QuietHours.DimKeyboardLighting)
        {
            int cap = Math.Clamp(_settings.QuietHours.QuietKeyboardBrightness, 0, 50);
            return Math.Min(baseBrightness, cap);
        }

        return baseBrightness;
    }

    private void EvaluateLightingPowerPolicyLocked()
    {
        if (!_capabilities.SupportsFourZoneWmi || !_settings.FourZoneEnabled || _lightingIdlePaused)
        {
            return;
        }

        bool onAc = !GetSystemPowerStatus(out SYSTEM_POWER_STATUS sps) || sps.ACLineStatus != 0;
        bool lowBatPause = ShouldPauseLightingForLowBatteryLocked();
        bool quietLightOff = IsQuietHoursLightingOffLocked();
        int desiredBrightness = ResolveTargetLightingBrightnessLocked();

        bool changed = lowBatPause != _lightingLowBatteryPaused ||
                       quietLightOff != _lastQuietLightOff ||
                       (_lastLightingOnAc.HasValue && _lastLightingOnAc.Value != onAc && _settings.SeparateAcBatteryBrightness) ||
                       desiredBrightness != _lastAppliedLightingBrightness;

        _lastLightingOnAc = onAc;
        _lightingLowBatteryPaused = lowBatPause;
        _lastQuietLightOff = quietLightOff;

        if (changed)
        {
            _lastAppliedLightingBrightness = desiredBrightness;
            bool enableBacklight = !lowBatPause && !quietLightOff;
            _bios.SetFourZoneBrightness(enableBacklight, desiredBrightness);
            if (enableBacklight && EffectiveLightingEffectLocked == LightingEffectMode.Static && _settings.FourZoneColors.Count > 0)
            {
                _bios.SetZoneColors(ScaleZoneColors(_settings.FourZoneColors, desiredBrightness));
            }
            Array.Clear(_lastEffectZoneColors);
            SignalLightingLoop();
        }
    }

    private void EvaluateQuietHoursLocked(bool forceApply = false)
    {
        bool shouldBeActive = IsWithinQuietHours(DateTime.Now, _settings.QuietHours);
        bool stateChanged = shouldBeActive != _quietHoursActive;
        bool prevProfileActive = _quietHoursProfileActive;
        _quietHoursActive = shouldBeActive;
        bool profileActive = IsQuietHoursProfileActiveLocked;
        bool profileChanged = profileActive != prevProfileActive;
        _quietHoursProfileActive = profileActive;

        if (stateChanged || profileChanged || forceApply)
        {
            if (profileChanged || forceApply)
            {
                _autoBatteryEcoActive = false;
                _autoGamePerfActive = false;
                _dynamicBoostActive = false;
                _runtimePowerModeOverride = null;

                ApplyPowerModeInternal(EffectivePowerModeLocked, out _);
                _ = _winPower.TryApplyCpuPowerTuning(
                    EffectiveCpuBoostModeLocked,
                    _settings.MaxCpuStateOnBatteryPercent,
                    out _);

                if (_capabilities.CpuVendor == CpuVendor.Amd)
                {
                    EvaluateAmdRyzenTuningLocked(forceApply: true);
                }
                else
                {
                    EvaluateCpuPowerLimitsAndTcc(_latestCpuTempC, forceApply: true);
                }

                if (_settings.GpuCoreOffsetMhz != 0 || _settings.GpuMemOffsetMhz != 0 || _settings.GpuPowerLimitWatts.HasValue)
                {
                    if (profileActive)
                    {
                        if (GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake())
                        {
                            _ = _nvidiaGpuControl.ApplyTuning(new SetGpuTuningRequest { ResetToDefault = true }, _capabilities.SystemId);
                        }
                        _pendingGpuTuningReapply = false;
                    }
                    else if (GpuPowerStateHelper.IsNvidiaDiscreteGpuAwake())
                    {
                        _ = _nvidiaGpuControl.ApplyTuning(new SetGpuTuningRequest
                        {
                            CoreOffsetMhz = _settings.GpuCoreOffsetMhz,
                            MemOffsetMhz = _settings.GpuMemOffsetMhz,
                            PowerLimitWatts = _settings.GpuPowerLimitWatts
                        }, _capabilities.SystemId);
                        _pendingGpuTuningReapply = false;
                    }
                    else
                    {
                        _pendingGpuTuningReapply = true;
                    }
                }
            }

            ApplyThermalControlInternal(out _, enteredManual: EffectiveThermalModeLocked == OmenThermalMode.Manual);
            EvaluateLightingPowerPolicyLocked();
            SignalLightingLoop();
        }
    }

    private static QuietHoursConfigDto NormalizeQuietHours(QuietHoursConfigDto? cfg)
    {
        if (cfg is null)
        {
            return new QuietHoursConfigDto();
        }

        return new QuietHoursConfigDto
        {
            Enabled = cfg.Enabled,
            StartHour = Math.Clamp(cfg.StartHour, 0, 23),
            StartMinute = Math.Clamp(cfg.StartMinute, 0, 59),
            EndHour = Math.Clamp(cfg.EndHour, 0, 23),
            EndMinute = Math.Clamp(cfg.EndMinute, 0, 59),
            ForceQuietFanMode = cfg.ForceQuietFanMode,
            DimKeyboardLighting = cfg.DimKeyboardLighting,
            QuietKeyboardBrightness = Math.Clamp(cfg.QuietKeyboardBrightness, 0, 50)
        };
    }

    private static bool IsWithinQuietHours(DateTime localNow, QuietHoursConfigDto cfg)
    {
        if (!cfg.Enabled)
        {
            return false;
        }

        int nowMin = localNow.Hour * 60 + localNow.Minute;
        int startMin = Math.Clamp(cfg.StartHour, 0, 23) * 60 + Math.Clamp(cfg.StartMinute, 0, 59);
        int endMin = Math.Clamp(cfg.EndHour, 0, 23) * 60 + Math.Clamp(cfg.EndMinute, 0, 59);

        if (startMin == endMin)
        {
            return true;
        }

        return startMin < endMin
            ? nowMin >= startMin && nowMin < endMin
            : nowMin >= startMin || nowMin < endMin;
    }

    private void EvaluateAmdRyzenTuningLocked(bool forceApply = false)
    {
        if (_capabilities.CpuVendor != CpuVendor.Amd)
        {
            return;
        }

        bool quietProfile = IsQuietHoursProfileActiveLocked;
        int stapm = quietProfile ? 25 : Math.Clamp(_settings.RyzenStapmWatts > 0 ? _settings.RyzenStapmWatts : 45, 15, 100);
        int slow = quietProfile ? 30 : Math.Clamp(Math.Max(_settings.RyzenSlowPptWatts > 0 ? _settings.RyzenSlowPptWatts : 54, stapm), 15, 120);
        int fast = quietProfile ? 35 : Math.Clamp(Math.Max(_settings.RyzenFastPptWatts > 0 ? _settings.RyzenFastPptWatts : 65, slow), 20, 140);
        int tctl = quietProfile ? 85 : Math.Clamp(_settings.RyzenTctlTempC > 0 ? _settings.RyzenTctlTempC : 95, 65, 100);
        int coAll = _settings.RyzenTuningEnabled ? Math.Clamp(_settings.RyzenCurveOptimizerAllCore, -30, 0) : 0;

        if (!_settings.RyzenTuningEnabled && !quietProfile)
        {
            if (forceApply && _lastAppliedRyzen != default)
            {
                if (_lastAppliedRyzen.Co != 0)
                {
                    _ryzenSmu.ResetCurveOptimizer();
                }

                (int basePl1, int basePl2) = GetTargetPowerLimits();
                _ = _bios.SetCpuPowerLimits(basePl1, basePl2);
                _lastAppliedRyzen = default;
                _lastRyzenApplyStatus = "Default policy";
            }

            _effectivePl1Watts = stapm;
            return;
        }

        _effectivePl1Watts = stapm;
        DateTime now = DateTime.UtcNow;
        var currentTuple = (stapm, fast, slow, tctl, coAll);
        bool heartbeatDue = (now - _lastRyzenHeartbeatUtc) >= TimeSpan.FromSeconds(25);

        if (!forceApply && currentTuple == _lastAppliedRyzen && !heartbeatDue)
        {
            return;
        }

        _lastAppliedRyzen = currentTuple;
        _lastRyzenHeartbeatUtc = now;

        if (_ryzenSmu.IsSupported)
        {
            var (_, status) = _ryzenSmu.ApplyLimits(stapm, fast, slow, tctl, coAll);
            _lastRyzenApplyStatus = status;
        }
        else
        {
            bool wmiOk = _bios.SetCpuPowerLimits(stapm, fast);
            _lastRyzenApplyStatus = wmiOk
                ? $"BIOS WMI power limits ({stapm}W / {fast}W); PawnIO SMU unavailable"
                : _ryzenSmu.StatusSummary;
        }
    }

    private void SignalLightingLoop()
    {
        try
        {
            if (_lightingSignal.CurrentCount == 0)
            {
                _lightingSignal.Release();
            }
        }
        catch
        {
            // Ignore semaphore disposal races during shutdown.
        }
    }

    private async Task ControlLightingEffectsAsync(CancellationToken ct)
    {
        uint[] nextColors = new uint[4];
        while (!ct.IsCancellationRequested)
        {
            LightingEffectMode mode;
            int speed;
            int brightness;
            bool active;
            double tempC;
            int batPct = 100;
            bool onAc = true;
            uint[] baseColors = [0xFFE5223E, 0xFFE5223E, 0xFFE5223E, 0xFFFFFFFF];

            lock (_stateLock)
            {
                mode = EffectiveLightingEffectLocked;
                speed = Math.Clamp(_settings.LightingEffectSpeed, 10, 100);
                brightness = ResolveTargetLightingBrightnessLocked();
                active = _capabilities.SupportsFourZoneWmi &&
                         _settings.FourZoneEnabled &&
                         !_lightingIdlePaused &&
                         !_lightingLowBatteryPaused &&
                         !IsQuietHoursLightingOffLocked() &&
                         brightness > 0 &&
                         mode != LightingEffectMode.Static;
                tempC = Math.Max(_latestCpuTempC ?? 45.0, _latestGpuTempC ?? 40.0);
                for (int i = 0; i < 4 && i < _settings.FourZoneColors.Count; i++)
                {
                    baseColors[i] = _settings.FourZoneColors[i];
                }
            }

            if (!active)
            {
                try
                {
                    await _lightingSignal.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }

            if (mode == LightingEffectMode.BatteryLevel && GetSystemPowerStatus(out SYSTEM_POWER_STATUS sps))
            {
                onAc = sps.ACLineStatus != 0;
                batPct = sps.BatteryLifePercent <= 100 ? sps.BatteryLifePercent : 100;
            }

            int intervalMs = mode is LightingEffectMode.TemperatureReactive or LightingEffectMode.BatteryLevel ? 1200 : 320;
            double speedFactor = 0.4 + (speed / 100.0) * 1.6;
            _effectPhase = (_effectPhase + (intervalMs / 1000.0) * speedFactor) % (Math.PI * 200.0);

            ComputeEffectZoneColors(mode, baseColors, tempC, batPct, onAc, _effectPhase, nextColors);
            if (brightness < 100)
            {
                double bFactor = brightness / 100.0;
                for (int i = 0; i < 4; i++)
                {
                    uint c = nextColors[i];
                    byte r = (byte)Math.Clamp((int)Math.Round(((c >> 16) & 0xFF) * bFactor), 0, 255);
                    byte g = (byte)Math.Clamp((int)Math.Round(((c >> 8) & 0xFF) * bFactor), 0, 255);
                    byte b = (byte)Math.Clamp((int)Math.Round((c & 0xFF) * bFactor), 0, 255);
                    nextColors[i] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
                }
            }

            bool shouldWrite = (DateTime.UtcNow - _lastEffectWriteUtc).TotalSeconds >= 30 ||
                               HasSignificantColorChange(_lastEffectZoneColors, nextColors, threshold: 4);

            if (shouldWrite)
            {
                Buffer.BlockCopy(nextColors, 0, _lastEffectZoneColors, 0, 16);
                _lastEffectWriteUtc = DateTime.UtcNow;
                _bios.SetZoneColors(nextColors);
            }

            try
            {
                await Task.WhenAny(_lightingSignal.WaitAsync(intervalMs, ct), Task.Delay(intervalMs, ct));
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static bool HasSignificantColorChange(uint[] prev, uint[] next, int threshold)
    {
        for (int i = 0; i < 4; i++)
        {
            if (prev[i] == 0)
            {
                return true;
            }

            int dr = Math.Abs((int)((prev[i] >> 16) & 0xFF) - (int)((next[i] >> 16) & 0xFF));
            int dg = Math.Abs((int)((prev[i] >> 8) & 0xFF) - (int)((next[i] >> 8) & 0xFF));
            int db = Math.Abs((int)(prev[i] & 0xFF) - (int)(next[i] & 0xFF));
            if (dr >= threshold || dg >= threshold || db >= threshold)
            {
                return true;
            }
        }
        return false;
    }

    private static void ComputeEffectZoneColors(
        LightingEffectMode mode,
        uint[] baseColors,
        double maxTempC,
        int batteryPct,
        bool onAc,
        double phase,
        uint[] dest)
    {
        switch (mode)
        {
            case LightingEffectMode.TemperatureReactive:
            {
                uint c = MapTempToColor(maxTempC);
                dest[0] = dest[1] = dest[2] = dest[3] = c;
                break;
            }

            case LightingEffectMode.BatteryLevel:
            {
                uint fillColor = batteryPct <= 20
                    ? 0xFFFF2828u
                    : batteryPct <= 50
                        ? 0xFFF5A623u
                        : onAc
                            ? 0xFF00D4FFu
                            : 0xFF22C55Eu;
                uint dimColor = 0xFF141820u;
                for (int z = 0; z < 4; z++)
                {
                    int zoneMin = z * 25;
                    dest[z] = batteryPct >= zoneMin + 12
                        ? fillColor
                        : batteryPct > zoneMin
                            ? ScaleColor(fillColor, 0.35)
                            : dimColor;
                }
                break;
            }

            case LightingEffectMode.Breathing:
            {
                double factor = 0.12 + 0.88 * (0.5 + 0.5 * Math.Sin(phase * 1.4));
                for (int z = 0; z < 4; z++)
                {
                    dest[z] = ScaleColor(baseColors[z], factor);
                }
                break;
            }

            case LightingEffectMode.ColorCycle:
            {
                double baseHue = (phase * 48.0) % 360.0;
                for (int z = 0; z < 4; z++)
                {
                    dest[z] = HsvToArgb((baseHue + z * 35.0) % 360.0, 1.0, 1.0);
                }
                break;
            }

            default:
                Buffer.BlockCopy(baseColors, 0, dest, 0, 16);
                break;
        }
    }

    private static uint MapTempToColor(double tempC)
    {
        if (tempC <= 45.0) return 0xFF22C55Eu;
        if (tempC <= 65.0) return LerpColor(0xFF22C55Eu, 0xFFF59E0Bu, (tempC - 45.0) / 20.0);
        if (tempC <= 85.0) return LerpColor(0xFFF59E0Bu, 0xFFEF4444u, (tempC - 65.0) / 20.0);
        return 0xFFFF1744u;
    }

    private static uint LerpColor(uint c1, uint c2, double t)
    {
        double f = Math.Clamp(t, 0.0, 1.0);
        byte r = (byte)Math.Round(((c1 >> 16) & 0xFF) + (((int)((c2 >> 16) & 0xFF) - (int)((c1 >> 16) & 0xFF)) * f));
        byte g = (byte)Math.Round(((c1 >> 8) & 0xFF) + (((int)((c2 >> 8) & 0xFF) - (int)((c1 >> 8) & 0xFF)) * f));
        byte b = (byte)Math.Round((c1 & 0xFF) + (((int)(c2 & 0xFF) - (int)(c1 & 0xFF)) * f));
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
    }

    private static uint ScaleColor(uint argb, double factor)
    {
        double f = Math.Clamp(factor, 0.0, 1.0);
        byte r = (byte)Math.Round(((argb >> 16) & 0xFF) * f);
        byte g = (byte)Math.Round(((argb >> 8) & 0xFF) * f);
        byte b = (byte)Math.Round((argb & 0xFF) * f);
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
    }

    private static uint HsvToArgb(double h, double s, double v)
    {
        double c = v * s;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = v - c;
        (double r1, double g1, double b1) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };
        byte r = (byte)Math.Round((r1 + m) * 255.0);
        byte g = (byte)Math.Round((g1 + m) * 255.0);
        byte b = (byte)Math.Round((b1 + m) * 255.0);
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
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

    private static DateTime GetCurrentBootUtc() =>
        DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    public void Dispose()
    {
        Stop(isSystemShutdown: false);
        _cts?.Dispose();
        _lightingSignal.Dispose();
        _omenKeyWatcher.Dispose();
        _chargeManager.Dispose();
        _ryzenSmu.Dispose();
        _cpuTempReader.Dispose();
        _nvidiaTempReader.Dispose();
        _nvidiaGpuControl.Dispose();
        _bios.Dispose();
    }
}
