using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

/// <summary>
/// Manages HP BIOS battery charge limiting (hpqBIntM 0x2B / 0x07), Smart Bypass, Thermal Guard,
/// Adaptive Battery Optimizer telemetry, and detailed battery metrics inside VictusControlCenterService.
/// </summary>
public sealed class ChargeControlManager : IDisposable
{
    private const uint CmdRead = 1;
    private const uint CmdWrite = 2;
    private const uint SubBatteryInfo = 0x07;
    private const uint SubChargeControl = 0x2B;
    private const int InvalidParametersCode = 5;
    private const string MethodNoReply = "hpqBIOSInt0";
    private const string MethodReply4 = "hpqBIOSInt4";
    private const string MethodReply128 = "hpqBIOSInt128";
    private const string HpInstrumentedBiosNamespace = @"root\hp\InstrumentedBIOS";
    private const string BypassRegSubKey = @"SOFTWARE\VictusControlCenter\ChargeBypass";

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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    private sealed class OffStateRecord
    {
        public bool WasOff { get; set; }
        public string Trigger { get; set; } = "shutdown";
        public DateTime RecordedAtUtc { get; set; }
        public byte CapacityAtExit { get; set; }
        public BatteryChargeMode AppliedMode { get; set; }
        public bool WriteSucceeded { get; set; }
        public byte VerifiedModeCode { get; set; } = 0xFF;
        public string? Error { get; set; }
    }

    private sealed class LegacyRsConfig
    {
        public byte? StopThreshold { get; set; }
        public byte? StartThreshold { get; set; }
        public uint? IntervalSeconds { get; set; }
        public string? RunMode { get; set; }
        public string? OffMode { get; set; }
        public byte? OffMin { get; set; }
        public string? StopMode { get; set; }
        public bool? ThermalGuardEnabled { get; set; }
        public double? ThermalGuardThresholdC { get; set; }
    }

    private readonly object _lock = new();
    private readonly BiosWmiClient _bios;
    private readonly Func<ChargeControlConfigDto?> _getChargeConfig;
    private readonly Action<ChargeControlConfigDto> _saveChargeConfig;
    private readonly string _dataDir;
    private readonly string _offStatePath;
    private readonly string _lastOffReportPath;
    private readonly string _historyPath;

    private ChargeControlConfigDto _config = new();
    private ChargeLimiterState _limiterState = ChargeLimiterState.Charging;
    private bool _wasChargingBeforeThermal;
    private ChargeBypassType _bypassMode = ChargeBypassType.Off;
    private DateTime? _bypassExpiresUtc;
    private byte _lastCapacity;
    private byte _reportedModeCode = 0xFF;
    private bool _wmiSupported;
    private bool _suspended;
    private bool _loggedOff;
    private bool _running;
    private bool _shutdownModeApplied;
    private string? _lastError;

    // Telemetry cache to avoid hammering BIOS WMI and root\wmi every UI tick
    private (bool? Enabled, bool? Activated) _cachedAbo;
    private DateTime _lastAboQueryUtc = DateTime.MinValue;
    private ulong? _cachedEstimatedCycles;
    private DateTime _lastCycleEstimateUtc = DateTime.MinValue;
    private DateTime _lastTelemetryPollUtc = DateTime.MinValue;
    private DateTime _lastSlowTelemetryUtc = DateTime.MinValue;
    private DateTime _lastGbtiPollUtc = DateTime.MinValue;
    private bool? _lastObservedOnAc;
    private uint? _cachedDesignMwh;
    private uint? _cachedFullMwh;
    private ulong? _cachedWmiCycles;
    private string? _cachedPackName;
    private (ushort? Cycles, double? TempC, bool? AboEnabled, bool? AboActivated) _cachedGbti;
    private List<BatteryHealthHistoryEntryDto> _healthHistory = [];
    private DateTime _lastHistoryLogUtc = DateTime.MinValue;
    private BatteryCalibrationStatusDto _calibration = new();
    private ChargeControlStatusDto _latestStatus = new();
    private readonly Func<bool>? _isQuietHoursActive;
    private DateTime? _nextScheduledCalibrationUtc;
    private string? _autoCalibrationDeferReason;
    private DateTime? _stabilizingLowCurrentSinceUtc;

    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public ChargeControlManager(
        BiosWmiClient bios,
        Func<ChargeControlConfigDto?> getChargeConfig,
        Action<ChargeControlConfigDto> saveChargeConfig,
        Func<bool>? isQuietHoursActive = null)
    {
        _bios = bios;
        _getChargeConfig = getChargeConfig;
        _saveChargeConfig = saveChargeConfig;
        _isQuietHoursActive = isQuietHoursActive;

        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        _dataDir = Path.Combine(programData, "VictusControlCenter");
        _offStatePath = Path.Combine(_dataDir, "charge-off-state.json");
        _lastOffReportPath = Path.Combine(_dataDir, "charge-off-last.txt");
        _historyPath = Path.Combine(_dataDir, "battery-health-history.json");
    }

    public void Start()
    {
        lock (_lock)
        {
            _shutdownModeApplied = false;
            _loggedOff = false;
            LoadOrMigrateConfig();
            LoadHealthHistoryLocked();
            RecoverBypassFromVolatileRegistry();
            ApplyStartupCorrection();
            _running = true;
            _suspended = false;
        }

        RefreshStatusInternal(evaluateLimiter: true);

        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => LoopAsync(_cts.Token), _cts.Token);
    }

    public void PrepareForShutdown(string trigger = "preshutdown")
    {
        lock (_lock)
        {
            if (_shutdownModeApplied)
            {
                return;
            }

            ApplyOffOrStopAction(_config.OffMode, markOffState: true, trigger, out bool writeOk);
            if (writeOk)
            {
                _shutdownModeApplied = true;
            }
        }
    }

    public void HandleSessionEnding()
    {
        lock (_lock)
        {
            _loggedOff = true;
            ApplyOffOrStopAction(_config.OffMode, markOffState: true, "session-logoff", out bool writeOk);
            if (writeOk)
            {
                _shutdownModeApplied = true;
            }
        }
    }

    public void HandleSessionLogon()
    {
        lock (_lock)
        {
            _loggedOff = false;
            _shutdownModeApplied = false;
            ClearOffState();
        }

        RefreshStatusInternal(evaluateLimiter: true);
    }

    public void Stop(bool isSystemShutdown = false)
    {
        Task? loopToWait;
        lock (_lock)
        {
            if (!_running)
            {
                return;
            }

            _running = false;
            _cts?.Cancel();
            if (!_shutdownModeApplied || !isSystemShutdown)
            {
                ApplyExitMode(isSystemShutdown);
            }
            loopToWait = _loopTask;
        }

        try
        {
            loopToWait?.Wait(TimeSpan.FromMilliseconds(isSystemShutdown ? 500 : 3000));
        }
        catch
        {
            // Ignore cancellation errors on shutdown.
        }
    }

    public void HandleSuspend()
    {
        lock (_lock)
        {
            _suspended = true;
            ApplyOffOrStopAction(_config.OffMode, markOffState: true, "suspend", out _);
        }
    }

    public void HandleResume()
    {
        lock (_lock)
        {
            _suspended = false;
            _shutdownModeApplied = false;
            ApplyStartupCorrection();
        }
        RefreshStatusInternal(evaluateLimiter: true);
    }

    public ChargeControlStatusDto GetStatus()
    {
        var instant = ReadInstantPower();
        bool needRefresh;
        lock (_lock)
        {
            bool acChanged = _lastObservedOnAc.HasValue && _lastObservedOnAc.Value != instant.OnAc;
            needRefresh = acChanged ||
                          _lastTelemetryPollUtc == DateTime.MinValue ||
                          (DateTime.UtcNow - _lastTelemetryPollUtc).TotalSeconds >= 3.0;
            if (!needRefresh)
            {
                ChargeControlStatusDto cached = CloneStatus(_latestStatus);
                cached.CapacityPercent = instant.CapacityPercent;
                cached.OnAc = instant.OnAc;
                cached.IsCharging = instant.IsCharging;
                UpdateEtaFields(cached);
                return cached;
            }
        }

        RefreshStatusInternal(evaluateLimiter: false);
        lock (_lock)
        {
            return CloneStatus(_latestStatus);
        }
    }

    public List<BatteryHealthHistoryEntryDto> GetBatteryHealthHistory()
    {
        lock (_lock)
        {
            return _healthHistory
                .Select(h => new BatteryHealthHistoryEntryDto
                {
                    DateUtc = h.DateUtc,
                    FullChargeCapacityMwh = h.FullChargeCapacityMwh,
                    DesignCapacityMwh = h.DesignCapacityMwh,
                    HealthPercent = h.HealthPercent,
                    CycleCount = h.CycleCount
                })
                .ToList();
        }
    }

    public (bool Success, string? Error) UpdateConfig(ChargeControlConfigDto incoming)
    {
        ChargeControlConfigDto normalized = NormalizeConfig(incoming);

        lock (_lock)
        {
            AutoCalibrationScheduleDto prev = _config.AutoCalibration ?? new AutoCalibrationScheduleDto();
            AutoCalibrationScheduleDto next = normalized.AutoCalibration;
            next.EnabledAtUtc ??= prev.EnabledAtUtc;
            next.LastCompletedUtc ??= prev.LastCompletedUtc;
            next.SkipUntilUtc ??= prev.SkipUntilUtc;

            if (!prev.Enabled && next.Enabled)
            {
                next.EnabledAtUtc = DateTime.UtcNow;
                next.SkipUntilUtc = null;
            }
            else if (prev.Enabled && !next.Enabled)
            {
                next.EnabledAtUtc = null;
            }

            _config = normalized;
            _nextScheduledCalibrationUtc = ComputeNextScheduledCalibrationUtc(_config.AutoCalibration, DateTime.Now);
            if (!next.Enabled)
            {
                _autoCalibrationDeferReason = null;
            }
        }

        _saveChargeConfig(CloneConfig(normalized));

        RefreshStatusInternal(evaluateLimiter: true);
        lock (_lock)
        {
            return string.IsNullOrEmpty(_lastError) || _wmiSupported
                ? (true, null)
                : (false, _lastError);
        }
    }

    public (bool Success, string? Error) SetBypass(ChargeBypassRequestDto req)
    {
        lock (_lock)
        {
            switch (req.BypassType)
            {
                case ChargeBypassType.Manual:
                    _bypassMode = ChargeBypassType.Manual;
                    _bypassExpiresUtc = null;
                    break;
                case ChargeBypassType.UntilFull:
                    _bypassMode = ChargeBypassType.UntilFull;
                    _bypassExpiresUtc = null;
                    break;
                case ChargeBypassType.Timed:
                    int mins = Math.Clamp(req.Minutes ?? 60, 1, 720);
                    _bypassMode = ChargeBypassType.Timed;
                    _bypassExpiresUtc = DateTime.UtcNow.AddMinutes(mins);
                    break;
                default:
                    _bypassMode = ChargeBypassType.Off;
                    _bypassExpiresUtc = null;
                    break;
            }

            PersistBypassToVolatileRegistry();
        }

        RefreshStatusInternal(evaluateLimiter: true);
        return (true, null);
    }

    public (bool Success, string? Error) SetBatteryCalibration(BatteryCalibrationRequestDto req)
    {
        if (req.SkipNextScheduled)
        {
            ChargeControlConfigDto toSave;
            lock (_lock)
            {
                DateTime? dueUtc = ComputeNextScheduledCalibrationUtc(_config.AutoCalibration, DateTime.Now);
                DateTime anchorUtc = dueUtc.HasValue && dueUtc.Value > DateTime.UtcNow
                    ? dueUtc.Value
                    : DateTime.UtcNow;
                _config.AutoCalibration.SkipUntilUtc = anchorUtc.AddMinutes(1);
                _nextScheduledCalibrationUtc = ComputeNextScheduledCalibrationUtc(_config.AutoCalibration, DateTime.Now);
                _autoCalibrationDeferReason = null;

                if (_calibration.IsScheduledRun && IsCalibrationActivePhase(_calibration.Phase))
                {
                    _calibration.Phase = BatteryCalibrationPhase.Cancelled;
                    _calibration.CompletedUtc = DateTime.UtcNow;
                    _calibration.StatusMessage = "Scheduled calibration skipped. Normal charge limits restored.";
                    _stabilizingLowCurrentSinceUtc = null;
                }

                toSave = CloneConfig(_config);
            }

            _saveChargeConfig(toSave);
            RefreshStatusInternal(evaluateLimiter: true);
            return (true, null);
        }

        if (!req.Start)
        {
            lock (_lock)
            {
                _calibration.Phase = BatteryCalibrationPhase.Cancelled;
                _calibration.CompletedUtc = DateTime.UtcNow;
                _calibration.StatusMessage = "Calibration cancelled. Normal charge limits restored.";
                _stabilizingLowCurrentSinceUtc = null;
            }

            RefreshStatusInternal(evaluateLimiter: true);
            return (true, null);
        }

        RefreshStatusInternal(evaluateLimiter: false);

        lock (_lock)
        {
            StartCalibrationLocked(
                req.Mode ?? BatteryCalibrationMode.FullGuided,
                req.TargetDischargePercent,
                isScheduled: false,
                _latestStatus.CapacityPercent,
                _latestStatus.OnAc,
                _latestStatus.IsCharging,
                _latestStatus.FullChargeCapacityMwh,
                _latestStatus.HealthPercent);
        }

        RefreshStatusInternal(evaluateLimiter: true);
        return (true, null);
    }

    public (bool Success, string? Error) SetManualFirmwareMode(BatteryChargeMode mode)
    {
        bool ok = TrySetFirmwareMode(mode, out string? error);
        if (ok)
        {
            lock (_lock)
            {
                if (mode == BatteryChargeMode.Auto && _bypassMode == ChargeBypassType.Off)
                {
                    _bypassMode = ChargeBypassType.Manual;
                    _bypassExpiresUtc = null;
                    PersistBypassToVolatileRegistry();
                }
                else if (mode != BatteryChargeMode.Auto && _bypassMode != ChargeBypassType.Off)
                {
                    _bypassMode = ChargeBypassType.Off;
                    _bypassExpiresUtc = null;
                    PersistBypassToVolatileRegistry();
                }
            }
        }

        RefreshStatusInternal(evaluateLimiter: false);
        return (ok, error);
    }

    public (bool Success, string? Error) SetAdaptiveBatteryOptimizer(bool enabled)
    {
        try
        {
            var scope = new ManagementScope(HpInstrumentedBiosNamespace);
            scope.Connect();

            string settingName = "Adaptive Battery Optimizer";
            string targetValue = enabled ? "Enable" : "Disable";

            try
            {
                using var searcher = new ManagementObjectSearcher(
                    scope,
                    new SelectQuery("SELECT Name, Value FROM HP_BIOSSetting WHERE Name LIKE '%Adaptive Battery%'"));
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        string? name = obj["Name"]?.ToString()?.Trim();
                        string? val = obj["Value"]?.ToString()?.Trim();
                        if (string.IsNullOrEmpty(name) || name.EndsWith("Status", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        settingName = name;
                        if (!string.IsNullOrEmpty(val))
                        {
                            foreach (string rawOpt in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            {
                                string opt = rawOpt.TrimStart('*').Trim();
                                if (enabled && opt.StartsWith("Enable", StringComparison.OrdinalIgnoreCase))
                                {
                                    targetValue = opt;
                                    break;
                                }
                                if (!enabled && opt.StartsWith("Disable", StringComparison.OrdinalIgnoreCase))
                                {
                                    targetValue = opt;
                                    break;
                                }
                            }
                        }
                        break;
                    }
                }
            }
            catch
            {
                // Keep default settingName and targetValue.
            }

            using var ifaceSearcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT * FROM HP_BIOSSettingInterface"));
            using var ifaceResults = ifaceSearcher.Get();
            uint lastReturnCode = 0xFFFF;
            bool invoked = false;

            foreach (ManagementObject iface in ifaceResults)
            {
                using (iface)
                {
                    foreach (string pwd in new[] { string.Empty, "<utf-16/>" })
                    {
                        using ManagementBaseObject inParams = iface.GetMethodParameters("SetBIOSSetting");
                        inParams["Name"] = settingName;
                        inParams["Value"] = targetValue;
                        inParams["Password"] = pwd;

                        var invokeOpts = new InvokeMethodOptions { Timeout = TimeSpan.FromSeconds(10) };
                        using ManagementBaseObject? outParams = iface.InvokeMethod("SetBIOSSetting", inParams, invokeOpts);
                        invoked = true;
                        lastReturnCode = outParams?["Return"] is not null ? Convert.ToUInt32(outParams["Return"]) : 0xFFFFu;
                        if (lastReturnCode == 0)
                        {
                            break;
                        }
                    }

                    if (lastReturnCode == 0)
                    {
                        break;
                    }
                }
            }

            if (!invoked)
            {
                return (false, "HP_BIOSSettingInterface is not available on this system.");
            }

            if (lastReturnCode != 0)
            {
                string reason = lastReturnCode switch
                {
                    1 => "Not Supported by BIOS",
                    2 => "Unspecified BIOS Error",
                    3 => "Operation Timed Out",
                    4 => "Operation Failed",
                    5 => "Invalid Parameter",
                    6 => "Access Denied (BIOS Setup Password set or locked by firmware)",
                    _ => $"BIOS Return Code {lastReturnCode}"
                };
                return (false, $"Failed to set {settingName} to {targetValue}: {reason}.");
            }

            var queried = QueryAdaptiveBatteryOptimizerWmi();
            lock (_lock)
            {
                _cachedAbo = (queried.Enabled ?? enabled, queried.Activated);
                _lastAboQueryUtc = DateTime.UtcNow;
            }

            RefreshStatusInternal(evaluateLimiter: false);
            lock (_lock)
            {
                _latestStatus.AboEnabled = _cachedAbo.Enabled ?? enabled;
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"WMI SetBIOSSetting error: {ex.Message}");
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            uint intervalSec;
            lock (_lock)
            {
                intervalSec = Math.Clamp(_config.IntervalSeconds, 5u, 300u);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }

            try
            {
                RefreshStatusInternal(evaluateLimiter: true);
            }
            catch
            {
                // Keep service loop resilient across individual poll errors.
            }
        }
    }

    private void RefreshStatusInternal(bool evaluateLimiter)
    {
        var instant = ReadInstantPower();
        DateTime now = DateTime.UtcNow;

        bool needStatic;
        bool needSlow;
        bool needGbti;
        lock (_lock)
        {
            bool acChanged = _lastObservedOnAc.HasValue && _lastObservedOnAc.Value != instant.OnAc;
            needStatic = _cachedDesignMwh is null;
            needSlow = needStatic || acChanged || (now - _lastSlowTelemetryUtc).TotalSeconds >= 60.0;
            needGbti = _lastGbtiPollUtc == DateTime.MinValue || acChanged || (now - _lastGbtiPollUtc).TotalSeconds >= 15.0;
        }

        var (voltMv, rateMw, remMwh, fullMwh, designMwh, wmiCycles, packName, tempC, wmiDischarging) =
            ReadWmiBatteryTelemetry(includeFullAndCycles: needSlow, includeStaticData: needStatic);

        if (needGbti)
        {
            var gbti = TryReadExtendedBatteryInfo();
            lock (_lock)
            {
                _cachedGbti = gbti;
                _lastGbtiPollUtc = now;
            }
        }

        var (gbtiCycles, gbtiTempC, gbtiAboEnabled, gbtiAboActivated) = _cachedGbti;

        tempC ??= gbtiTempC;
        ulong? cycleCount = wmiCycles is > 0 ? wmiCycles : gbtiCycles;

        if ((cycleCount is null || cycleCount == 0) &&
            (now - _lastCycleEstimateUtc).TotalMinutes >= 15)
        {
            _lastCycleEstimateUtc = now;
            _cachedEstimatedCycles = EstimateCyclesFromBatteryReport(fullMwh, designMwh);
        }

        if (cycleCount is null or 0 && _cachedEstimatedCycles is > 0)
        {
            cycleCount = _cachedEstimatedCycles;
        }

        if ((now - _lastAboQueryUtc).TotalMinutes >= 2)
        {
            _lastAboQueryUtc = now;
            _cachedAbo = QueryAdaptiveBatteryOptimizerWmi();
        }
        bool? aboEnabled = _cachedAbo.Enabled ?? gbtiAboEnabled;
        bool? aboActivated = _cachedAbo.Activated ?? gbtiAboActivated;

        byte reportedCode = 0xFF;
        string reportedText = "unknown";
        bool wmiSupported = false;
        string? readErr = null;

        if (TryReadFirmwareMode(out byte code, out string modeName, out string? fwErr))
        {
            reportedCode = code;
            reportedText = modeName;
            wmiSupported = true;
        }
        else
        {
            readErr = fwErr;
        }

        bool quietHoursActive = _isQuietHoursActive?.Invoke() ?? false;
        ChargeControlConfigDto? configToSave = null;

        lock (_lock)
        {
            _lastTelemetryPollUtc = DateTime.UtcNow;
            _lastObservedOnAc = instant.OnAc;
            if (needSlow)
            {
                _lastSlowTelemetryUtc = _lastTelemetryPollUtc;
            }

            if (wmiSupported)
            {
                _reportedModeCode = reportedCode;
                _wmiSupported = true;
                _lastError = null;
            }
            else if (!string.IsNullOrEmpty(readErr))
            {
                _lastError = readErr;
            }

            double? healthPct = (fullMwh is > 0 && designMwh is > 0)
                ? Math.Round(Math.Clamp((double)fullMwh.Value / designMwh.Value * 100.0, 0.0, 110.0), 1)
                : null;

            RecordHealthHistoryLocked(fullMwh, designMwh, healthPct, cycleCount);
            if (UpdateCalibrationState(instant.CapacityPercent, instant.OnAc, instant.IsCharging, rateMw, fullMwh, designMwh, healthPct, cycleCount))
            {
                configToSave = CloneConfig(_config);
            }

            if (evaluateLimiter && !_suspended && !_loggedOff && _running)
            {
                EvaluateAutoCalibrationScheduleLocked(
                    instant.CapacityPercent,
                    instant.OnAc,
                    instant.IsCharging,
                    tempC,
                    fullMwh,
                    healthPct,
                    quietHoursActive);

                EvaluateLimiterTick(instant.CapacityPercent, instant.OnAc, tempC);
                // Re-read reported code if state just changed so snapshot reflects latest firmware state
                if (_wmiSupported && TryReadFirmwareMode(out byte refreshedCode, out string refreshedName, out _))
                {
                    reportedCode = refreshedCode;
                    reportedText = refreshedName;
                    _reportedModeCode = refreshedCode;
                }
            }
            else
            {
                _nextScheduledCalibrationUtc = ComputeNextScheduledCalibrationUtc(_config.AutoCalibration, DateTime.Now);
            }

            _lastCapacity = instant.CapacityPercent;

            int? bypassRemainingMins = null;
            if (_bypassMode == ChargeBypassType.Timed && _bypassExpiresUtc.HasValue)
            {
                double rem = (_bypassExpiresUtc.Value - DateTime.UtcNow).TotalMinutes;
                bypassRemainingMins = rem > 0 ? (int)Math.Ceiling(rem) : 0;
            }

            var updated = new ChargeControlStatusDto
            {
                Config = CloneConfig(_config),
                CapacityPercent = instant.CapacityPercent,
                OnAc = instant.OnAc,
                IsCharging = instant.IsCharging,
                IsDischarging = wmiDischarging,
                VoltageMv = voltMv,
                RateMw = rateMw,
                RemainingCapacityMwh = remMwh,
                FullChargeCapacityMwh = fullMwh,
                DesignCapacityMwh = designMwh,
                HealthPercent = healthPct,
                TemperatureC = tempC,
                CycleCount = cycleCount,
                BatteryPackName = packName,
                ReportedModeCode = _reportedModeCode,
                ReportedModeName = reportedText,
                LimiterState = _limiterState,
                AboEnabled = aboEnabled,
                AboActivated = aboActivated,
                BypassActive = _bypassMode != ChargeBypassType.Off,
                BypassMode = _bypassMode,
                BypassRemainingMinutes = bypassRemainingMins,
                WmiSupported = _wmiSupported,
                LastError = _lastError,
                LastUpdatedUtc = _lastTelemetryPollUtc,
                Calibration = CloneCalibration(_calibration),
                NextScheduledCalibrationUtc = _nextScheduledCalibrationUtc,
                AutoCalibrationDeferReason = _autoCalibrationDeferReason
            };
            UpdateEtaFields(updated);
            _latestStatus = updated;
        }

        if (configToSave is not null)
        {
            _saveChargeConfig(configToSave);
        }
    }

    private static bool IsCalibrationActivePhase(BatteryCalibrationPhase phase) => phase is
        BatteryCalibrationPhase.ChargingToFull or
        BatteryCalibrationPhase.Stabilizing or
        BatteryCalibrationPhase.WaitingForUnplug or
        BatteryCalibrationPhase.Discharging or
        BatteryCalibrationPhase.WaitingForPlugIn or
        BatteryCalibrationPhase.RechargingToFull;

    private void StartCalibrationLocked(
        BatteryCalibrationMode mode,
        byte targetDischargePercent,
        bool isScheduled,
        byte cap,
        bool onAc,
        bool isCharging,
        uint? fullMwh,
        double? healthPct)
    {
        byte target = Math.Clamp(targetDischargePercent, (byte)5, (byte)20);
        _stabilizingLowCurrentSinceUtc = null;
        _calibration = new BatteryCalibrationStatusDto
        {
            Mode = mode,
            IsScheduledRun = isScheduled,
            TargetDischargePercent = target,
            InitialFullChargeMwh = fullMwh,
            InitialHealthPercent = healthPct,
            StartedUtc = DateTime.UtcNow
        };

        if (cap >= 100 || (cap >= 99 && !isCharging))
        {
            if (mode == BatteryCalibrationMode.TopUp100)
            {
                _calibration.Phase = BatteryCalibrationPhase.Stabilizing;
                _calibration.StabilizingSinceUtc = DateTime.UtcNow;
                _calibration.StatusMessage = $"Battery reached {cap}%. Stabilizing at 100% to refresh fuel gauge...";
            }
            else
            {
                _calibration.Phase = onAc ? BatteryCalibrationPhase.WaitingForUnplug : BatteryCalibrationPhase.Discharging;
                _calibration.StatusMessage = onAc
                    ? $"Battery is full ({cap}%). Unplug the AC adapter to discharge to {target}%."
                    : $"Discharging to {target}% (currently {cap}%).";
            }
        }
        else
        {
            _calibration.Phase = BatteryCalibrationPhase.ChargingToFull;
            _calibration.StatusMessage = onAc
                ? $"Charging to 100% ({cap}%). Charge limit temporarily bypassed."
                : $"Plug in the AC adapter to charge to 100% ({cap}%).";
        }
    }

    private void EvaluateAutoCalibrationScheduleLocked(
        byte capacity,
        bool onAc,
        bool isCharging,
        double? tempC,
        uint? fullMwh,
        double? healthPct,
        bool quietHoursActive)
    {
        AutoCalibrationScheduleDto sched = _config.AutoCalibration;
        if (!sched.Enabled)
        {
            _nextScheduledCalibrationUtc = null;
            _autoCalibrationDeferReason = null;
            return;
        }

        _nextScheduledCalibrationUtc = ComputeNextScheduledCalibrationUtc(sched, DateTime.Now);
        if (!_nextScheduledCalibrationUtc.HasValue || DateTime.UtcNow < _nextScheduledCalibrationUtc.Value)
        {
            _autoCalibrationDeferReason = null;
            return;
        }

        if (IsCalibrationActivePhase(_calibration.Phase))
        {
            _autoCalibrationDeferReason = null;
            return;
        }

        if (!onAc)
        {
            _autoCalibrationDeferReason = "OnBattery";
            return;
        }

        bool thermalHot = _limiterState == ChargeLimiterState.ThermalLimiting ||
                          (_config.ThermalGuardEnabled && tempC.HasValue && tempC.Value >= _config.ThermalGuardThresholdC);
        if (thermalHot)
        {
            _autoCalibrationDeferReason = "ThermalGuard";
            return;
        }

        if (quietHoursActive)
        {
            _autoCalibrationDeferReason = "QuietHours";
            return;
        }

        if (_bypassMode != ChargeBypassType.Off)
        {
            _autoCalibrationDeferReason = "BypassActive";
            return;
        }

        _autoCalibrationDeferReason = null;
        StartCalibrationLocked(
            sched.Mode,
            sched.TargetDischargePercent,
            isScheduled: true,
            capacity,
            onAc,
            isCharging,
            fullMwh,
            healthPct);
    }

    private static DateTime? ComputeNextScheduledCalibrationUtc(AutoCalibrationScheduleDto sched, DateTime nowLocal)
    {
        if (!sched.Enabled)
        {
            return null;
        }

        DateTime anchorLocal = nowLocal.Date.AddHours(Math.Clamp(sched.StartHour, 0, 23)).AddMinutes(Math.Clamp(sched.StartMinute, 0, 59));
        DateTime? minEligibleLocal = null;

        if (sched.EnabledAtUtc.HasValue)
        {
            minEligibleLocal = sched.EnabledAtUtc.Value.ToLocalTime();
        }

        if (sched.LastCompletedUtc.HasValue)
        {
            double minDays = sched.Frequency switch
            {
                CalibrationScheduleFrequency.BiWeekly => 14.0,
                CalibrationScheduleFrequency.Monthly => 28.0,
                _ => 7.0
            };
            DateTime nextPeriodLocal = sched.LastCompletedUtc.Value.ToLocalTime().AddDays(minDays - 0.5);
            if (!minEligibleLocal.HasValue || nextPeriodLocal > minEligibleLocal.Value)
            {
                minEligibleLocal = nextPeriodLocal;
            }
        }

        if (sched.SkipUntilUtc.HasValue)
        {
            DateTime skipLocal = sched.SkipUntilUtc.Value.ToLocalTime();
            if (!minEligibleLocal.HasValue || skipLocal > minEligibleLocal.Value)
            {
                minEligibleLocal = skipLocal;
            }
        }

        if (minEligibleLocal.HasValue && minEligibleLocal.Value > anchorLocal)
        {
            anchorLocal = minEligibleLocal.Value;
        }

        DateTime candidateDate = minEligibleLocal.HasValue
            ? minEligibleLocal.Value.Date
            : nowLocal.Date.AddDays(-6);

        for (int i = 0; i < 40; i++)
        {
            DateTime d = candidateDate.AddDays(i);
            if (d.DayOfWeek != sched.DayOfWeek)
            {
                continue;
            }

            DateTime slotLocal = d.AddHours(Math.Clamp(sched.StartHour, 0, 23)).AddMinutes(Math.Clamp(sched.StartMinute, 0, 59));
            if (minEligibleLocal.HasValue && slotLocal < minEligibleLocal.Value)
            {
                continue;
            }

            return slotLocal.ToUniversalTime();
        }

        return nowLocal.AddDays(7).ToUniversalTime();
    }

    private bool UpdateCalibrationState(
        byte capacity,
        bool onAc,
        bool isCharging,
        double? rateMw,
        uint? fullMwh,
        uint? designMwh,
        double? healthPct,
        ulong? cycleCount)
    {
        switch (_calibration.Phase)
        {
            case BatteryCalibrationPhase.ChargingToFull:
                if (!onAc)
                {
                    _calibration.StatusMessage = $"Plug in the AC adapter to charge to 100% ({capacity}%).";
                }
                else if (capacity >= 100 || (capacity >= 99 && !isCharging))
                {
                    if (_calibration.Mode == BatteryCalibrationMode.TopUp100)
                    {
                        _calibration.Phase = BatteryCalibrationPhase.Stabilizing;
                        _calibration.StabilizingSinceUtc = DateTime.UtcNow;
                        _stabilizingLowCurrentSinceUtc = null;
                        _calibration.StatusMessage = $"Battery reached {capacity}%. Stabilizing at 100% to refresh fuel gauge...";
                    }
                    else
                    {
                        _calibration.Phase = BatteryCalibrationPhase.WaitingForUnplug;
                        _calibration.StatusMessage = $"Battery reached {capacity}%. Unplug the AC adapter to discharge to {_calibration.TargetDischargePercent}%.";
                    }
                }
                else
                {
                    _calibration.StatusMessage = $"Charging to 100% ({capacity}%). Charge limit temporarily bypassed.";
                }
                break;

            case BatteryCalibrationPhase.Stabilizing:
                if (!onAc)
                {
                    _stabilizingLowCurrentSinceUtc = null;
                    _calibration.StatusMessage = $"AC unplugged ({capacity}%). Keep AC plugged in briefly to finish 100% calibration.";
                }
                else
                {
                    bool lowTaper = !isCharging || (rateMw is >= 0 and <= 1000.0);
                    DateTime nowUtc = DateTime.UtcNow;
                    if (lowTaper)
                    {
                        _stabilizingLowCurrentSinceUtc ??= nowUtc;
                    }
                    else
                    {
                        _stabilizingLowCurrentSinceUtc = null;
                    }

                    bool taperDone = _stabilizingLowCurrentSinceUtc.HasValue &&
                                     (nowUtc - _stabilizingLowCurrentSinceUtc.Value).TotalMinutes >= 2.0;
                    bool maxSettleDone = _calibration.StabilizingSinceUtc.HasValue &&
                                         (nowUtc - _calibration.StabilizingSinceUtc.Value).TotalMinutes >= 10.0;

                    if (taperDone || maxSettleDone)
                    {
                        return CompleteCalibrationLocked(fullMwh, designMwh, healthPct, cycleCount);
                    }

                    _calibration.StatusMessage = $"Stabilizing at {capacity}% to let EC fuel gauge refresh...";
                }
                break;

            case BatteryCalibrationPhase.WaitingForUnplug:
                if (!onAc)
                {
                    if (capacity <= _calibration.TargetDischargePercent)
                    {
                        _calibration.Phase = BatteryCalibrationPhase.WaitingForPlugIn;
                        _calibration.StatusMessage = $"Target {_calibration.TargetDischargePercent}% reached ({capacity}%). Plug in the AC adapter to recharge to 100%.";
                    }
                    else
                    {
                        _calibration.Phase = BatteryCalibrationPhase.Discharging;
                        _calibration.StatusMessage = $"Discharging to {_calibration.TargetDischargePercent}% (currently {capacity}%).";
                    }
                }
                else
                {
                    _calibration.StatusMessage = $"Battery is full ({capacity}%). Unplug the AC adapter to discharge to {_calibration.TargetDischargePercent}%.";
                }
                break;

            case BatteryCalibrationPhase.Discharging:
                if (capacity <= _calibration.TargetDischargePercent)
                {
                    if (onAc)
                    {
                        _calibration.Phase = BatteryCalibrationPhase.RechargingToFull;
                        _calibration.StatusMessage = $"Recharging to 100% ({capacity}%). Charge limit temporarily bypassed.";
                    }
                    else
                    {
                        _calibration.Phase = BatteryCalibrationPhase.WaitingForPlugIn;
                        _calibration.StatusMessage = $"Target {_calibration.TargetDischargePercent}% reached ({capacity}%). Plug in the AC adapter to recharge to 100%.";
                    }
                }
                else if (onAc)
                {
                    _calibration.StatusMessage = $"AC adapter detected at {capacity}%. Unplug AC to continue discharging to {_calibration.TargetDischargePercent}%.";
                }
                else
                {
                    _calibration.StatusMessage = $"Discharging to {_calibration.TargetDischargePercent}% (currently {capacity}%).";
                }
                break;

            case BatteryCalibrationPhase.WaitingForPlugIn:
                if (onAc)
                {
                    _calibration.Phase = BatteryCalibrationPhase.RechargingToFull;
                    _calibration.StatusMessage = $"Recharging to 100% ({capacity}%). Charge limit temporarily bypassed.";
                }
                else
                {
                    _calibration.StatusMessage = $"Target {_calibration.TargetDischargePercent}% reached ({capacity}%). Plug in the AC adapter to recharge to 100%.";
                }
                break;

            case BatteryCalibrationPhase.RechargingToFull:
                if (!onAc)
                {
                    _calibration.StatusMessage = $"AC unplugged at {capacity}%. Plug in the AC adapter to finish recharging to 100%.";
                }
                else if (capacity >= 100 || (capacity >= 99 && !isCharging))
                {
                    return CompleteCalibrationLocked(fullMwh, designMwh, healthPct, cycleCount);
                }
                else
                {
                    _calibration.StatusMessage = $"Recharging to 100% ({capacity}%). Charge limit temporarily bypassed.";
                }
                break;
        }

        return false;
    }

    private bool CompleteCalibrationLocked(uint? fullMwh, uint? designMwh, double? healthPct, ulong? cycleCount)
    {
        DateTime nowUtc = DateTime.UtcNow;
        _calibration.Phase = BatteryCalibrationPhase.Completed;
        _calibration.FinalFullChargeMwh = fullMwh;
        _calibration.FinalHealthPercent = healthPct;
        _calibration.CompletedUtc = nowUtc;
        _calibration.StatusMessage = "Calibration complete! Normal charge limits restored.";
        _stabilizingLowCurrentSinceUtc = null;

        RecordHealthHistoryLocked(fullMwh, designMwh, healthPct, cycleCount, forceRecord: true);

        _config.AutoCalibration.LastCompletedUtc = nowUtc;
        _config.AutoCalibration.SkipUntilUtc = null;
        _nextScheduledCalibrationUtc = ComputeNextScheduledCalibrationUtc(_config.AutoCalibration, DateTime.Now);
        _autoCalibrationDeferReason = null;
        return true;
    }

    private void EvaluateLimiterTick(byte capacity, bool onAc, double? tempC)
    {
        _shutdownModeApplied = false;

        if (!onAc)
        {
            _limiterState = ChargeLimiterState.OnBattery;
            return;
        }

        if (_calibration.Phase is BatteryCalibrationPhase.ChargingToFull
            or BatteryCalibrationPhase.Stabilizing
            or BatteryCalibrationPhase.RechargingToFull)
        {
            _limiterState = ChargeLimiterState.Bypassing;
            if (_reportedModeCode is 3 or 4 or 5 or 6)
            {
                TrySetFirmwareMode(BatteryChargeMode.Auto, out _);
            }
            return;
        }

        if (_calibration.Phase == BatteryCalibrationPhase.WaitingForUnplug)
        {
            _limiterState = ChargeLimiterState.Limiting;
            if (_reportedModeCode != 3)
            {
                TrySetFirmwareMode(BatteryChargeMode.Hold, out _);
            }
            return;
        }

        if (_calibration.Phase == BatteryCalibrationPhase.Discharging)
        {
            _limiterState = ChargeLimiterState.Limiting;
            if (_reportedModeCode != 4 && _reportedModeCode != 5)
            {
                TrySetFirmwareMode(BatteryChargeMode.Inhibit, out _);
            }
            return;
        }

        // Handle active bypass expiration / completion
        if (_bypassMode == ChargeBypassType.Timed && _bypassExpiresUtc.HasValue && DateTime.UtcNow >= _bypassExpiresUtc.Value)
        {
            _bypassMode = ChargeBypassType.Off;
            _bypassExpiresUtc = null;
            PersistBypassToVolatileRegistry();
        }
        else if (_bypassMode == ChargeBypassType.UntilFull && capacity >= 100)
        {
            _bypassMode = ChargeBypassType.Off;
            _bypassExpiresUtc = null;
            PersistBypassToVolatileRegistry();
        }

        if (_bypassMode != ChargeBypassType.Off)
        {
            _limiterState = ChargeLimiterState.Bypassing;
            if (_reportedModeCode is 3 or 4 or 5 or 6)
            {
                TrySetFirmwareMode(BatteryChargeMode.Auto, out _);
            }
            return;
        }

        // Thermal guard overrides normal charging above configured °C
        if (_config.ThermalGuardEnabled && tempC.HasValue && tempC.Value >= _config.ThermalGuardThresholdC)
        {
            if (_limiterState != ChargeLimiterState.ThermalLimiting)
            {
                _wasChargingBeforeThermal = _limiterState == ChargeLimiterState.Charging;
                _limiterState = ChargeLimiterState.ThermalLimiting;
            }

            if (_reportedModeCode != 4 && _reportedModeCode != 5)
            {
                TrySetFirmwareMode(BatteryChargeMode.Inhibit, out _);
            }
            return;
        }

        // If previously thermally limited, keep ThermalLimiting until temp drops by >= 2°C hysteresis
        if (_limiterState == ChargeLimiterState.ThermalLimiting)
        {
            if (tempC.HasValue && tempC.Value > _config.ThermalGuardThresholdC - 2.0)
            {
                if (_reportedModeCode != 4 && _reportedModeCode != 5)
                {
                    TrySetFirmwareMode(BatteryChargeMode.Inhibit, out _);
                }
                return;
            }

            _limiterState = (capacity <= _config.StartThreshold || (_wasChargingBeforeThermal && capacity < _config.StopThreshold))
                ? ChargeLimiterState.Charging
                : ChargeLimiterState.Limiting;
            _wasChargingBeforeThermal = false;
        }

        if (_limiterState == ChargeLimiterState.Charging)
        {
            if (capacity >= _config.StopThreshold)
            {
                _limiterState = ChargeLimiterState.Limiting;
                TrySetFirmwareMode(_config.RunMode, out _);
            }
            else if (_reportedModeCode is 3 or 4 or 5 or 6)
            {
                TrySetFirmwareMode(BatteryChargeMode.Auto, out _);
            }
        }
        else if (_limiterState == ChargeLimiterState.Limiting)
        {
            if (capacity <= _config.StartThreshold)
            {
                _limiterState = ChargeLimiterState.Charging;
                TrySetFirmwareMode(BatteryChargeMode.Auto, out _);
            }
            else
            {
                bool modeMatches = _config.RunMode == BatteryChargeMode.Hold
                    ? _reportedModeCode == 3
                    : _reportedModeCode is 4 or 5;
                if (!modeMatches)
                {
                    TrySetFirmwareMode(_config.RunMode, out _);
                }
            }
        }
        else // Was OnBattery or Bypassing before plugging into AC
        {
            if (capacity <= _config.StartThreshold)
            {
                _limiterState = ChargeLimiterState.Charging;
                if (_reportedModeCode is 3 or 4 or 5 or 6)
                {
                    TrySetFirmwareMode(BatteryChargeMode.Auto, out _);
                }
            }
            else
            {
                _limiterState = ChargeLimiterState.Limiting;
                TrySetFirmwareMode(_config.RunMode, out _);
            }
        }
    }

    private void ApplyStartupCorrection()
    {
        var offRecord = TryLoadOffState();
        ClearOffState();

        var instant = ReadInstantPower();
        _lastCapacity = instant.CapacityPercent;

        if (offRecord?.WasOff == true)
        {
            string errSuffix = string.IsNullOrWhiteSpace(offRecord.Error) ? string.Empty : $", err={offRecord.Error}";
            string summary =
                $"{offRecord.RecordedAtUtc:yyyy-MM-dd HH:mm:ss} UTC ({offRecord.Trigger}): exit={offRecord.CapacityAtExit}% -> boot={instant.CapacityPercent}%, mode={offRecord.AppliedMode} (writeOk={offRecord.WriteSucceeded}, gbcc={offRecord.VerifiedModeCode}{errSuffix})";
            TrySaveLastOffReport(summary);
        }

        if (!instant.OnAc)
        {
            _limiterState = ChargeLimiterState.OnBattery;
            return;
        }

        if (_bypassMode != ChargeBypassType.Off)
        {
            _limiterState = ChargeLimiterState.Bypassing;
            TrySetFirmwareMode(BatteryChargeMode.Auto, out _);
            return;
        }

        if (instant.CapacityPercent <= _config.StartThreshold)
        {
            _limiterState = ChargeLimiterState.Charging;
            TrySetFirmwareMode(BatteryChargeMode.Auto, out _);
        }
        else
        {
            _limiterState = ChargeLimiterState.Limiting;
            TrySetFirmwareMode(_config.RunMode, out _);
        }
    }

    private void ApplyExitMode(bool isSystemShutdown)
    {
        ChargeStopAction action = isSystemShutdown ? _config.OffMode : _config.StopMode;
        ApplyOffOrStopAction(
            action,
            markOffState: isSystemShutdown,
            trigger: isSystemShutdown ? "shutdown" : "service-stop",
            out _);
    }

    private void ApplyOffOrStopAction(ChargeStopAction action, bool markOffState, string trigger, out bool writeSucceeded)
    {
        if (action == ChargeStopAction.Keep)
        {
            writeSucceeded = true;
            if (markOffState)
            {
                byte capKeep = ReadInstantPower().CapacityPercent;
                TrySaveOffState(new OffStateRecord
                {
                    WasOff = true,
                    Trigger = trigger,
                    RecordedAtUtc = DateTime.UtcNow,
                    CapacityAtExit = capKeep,
                    AppliedMode = _config.RunMode,
                    WriteSucceeded = true,
                    VerifiedModeCode = _reportedModeCode
                });
            }
            return;
        }

        byte capacity = ReadInstantPower().CapacityPercent;
        BatteryChargeMode targetMode = action switch
        {
            ChargeStopAction.Auto => BatteryChargeMode.Auto,
            ChargeStopAction.Inhibit => BatteryChargeMode.Inhibit,
            ChargeStopAction.Hold => capacity <= _config.OffMin ? BatteryChargeMode.Auto : BatteryChargeMode.Hold,
            _ => BatteryChargeMode.Auto
        };

        if (_bypassMode != ChargeBypassType.Off ||
            _calibration.Phase is BatteryCalibrationPhase.ChargingToFull
            or BatteryCalibrationPhase.Stabilizing
            or BatteryCalibrationPhase.RechargingToFull)
        {
            targetMode = BatteryChargeMode.Auto;
        }

        writeSucceeded = TrySetFirmwareMode(targetMode, out string? writeError);

        if (markOffState)
        {
            TrySaveOffState(new OffStateRecord
            {
                WasOff = true,
                Trigger = trigger,
                RecordedAtUtc = DateTime.UtcNow,
                CapacityAtExit = capacity,
                AppliedMode = targetMode,
                WriteSucceeded = writeSucceeded,
                VerifiedModeCode = _reportedModeCode,
                Error = writeError
            });
        }
    }

    private void LoadOrMigrateConfig()
    {
        ChargeControlConfigDto? existing = _getChargeConfig();
        if (existing is not null)
        {
            _config = NormalizeConfig(existing);
            return;
        }

        // One-time import from standalone hp-charge-limit-rs if present on this machine
        string legacyPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "hp-charge-limit-rs",
            "config.json");

        if (File.Exists(legacyPath))
        {
            try
            {
                string json = File.ReadAllText(legacyPath);
                LegacyRsConfig? legacy = JsonSerializer.Deserialize<LegacyRsConfig>(
                    json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (legacy is not null)
                {
                    var imported = new ChargeControlConfigDto
                    {
                        StopThreshold = legacy.StopThreshold ?? 80,
                        StartThreshold = legacy.StartThreshold ?? 70,
                        IntervalSeconds = legacy.IntervalSeconds ?? 30,
                        RunMode = Enum.TryParse<BatteryChargeMode>(legacy.RunMode, true, out var rm) ? rm : BatteryChargeMode.Inhibit,
                        OffMode = Enum.TryParse<ChargeStopAction>(legacy.OffMode, true, out var om) ? om : ChargeStopAction.Hold,
                        OffMin = legacy.OffMin ?? 40,
                        StopMode = Enum.TryParse<ChargeStopAction>(legacy.StopMode, true, out var sm) ? sm : ChargeStopAction.Auto,
                        ThermalGuardEnabled = legacy.ThermalGuardEnabled ?? true,
                        ThermalGuardThresholdC = legacy.ThermalGuardThresholdC ?? 35.0
                    };
                    _config = NormalizeConfig(imported);
                    _saveChargeConfig(CloneConfig(_config));
                    return;
                }
            }
            catch
            {
                // Ignore corrupt legacy file and use clean defaults.
            }
        }

        _config = NormalizeConfig(new ChargeControlConfigDto());
    }

    private static ChargeControlConfigDto NormalizeConfig(ChargeControlConfigDto src)
    {
        byte stop = (byte)Math.Clamp((int)src.StopThreshold, 50, 100);
        byte start = (byte)Math.Clamp((int)src.StartThreshold, 30, 95);
        if (start >= stop)
        {
            start = (byte)Math.Max(30, stop - 5);
        }

        BatteryChargeMode runMode = src.RunMode == BatteryChargeMode.Hold
            ? BatteryChargeMode.Hold
            : BatteryChargeMode.Inhibit;

        return new ChargeControlConfigDto
        {
            StopThreshold = stop,
            StartThreshold = start,
            IntervalSeconds = Math.Clamp(src.IntervalSeconds, 5u, 300u),
            RunMode = runMode,
            OffMode = src.OffMode,
            OffMin = (byte)Math.Clamp((int)src.OffMin, 0, 95),
            StopMode = src.StopMode,
            ThermalGuardEnabled = src.ThermalGuardEnabled,
            ThermalGuardThresholdC = Math.Clamp(src.ThermalGuardThresholdC, 25.0, 55.0),
            AutoCalibration = NormalizeAutoCalibration(src.AutoCalibration)
        };
    }

    private static AutoCalibrationScheduleDto NormalizeAutoCalibration(AutoCalibrationScheduleDto? src)
    {
        if (src is null)
        {
            return new AutoCalibrationScheduleDto();
        }

        return new AutoCalibrationScheduleDto
        {
            Enabled = src.Enabled,
            Mode = Enum.IsDefined(typeof(BatteryCalibrationMode), src.Mode)
                ? src.Mode
                : BatteryCalibrationMode.TopUp100,
            Frequency = Enum.IsDefined(typeof(CalibrationScheduleFrequency), src.Frequency)
                ? src.Frequency
                : CalibrationScheduleFrequency.Weekly,
            DayOfWeek = Enum.IsDefined(typeof(DayOfWeek), src.DayOfWeek)
                ? src.DayOfWeek
                : DayOfWeek.Sunday,
            StartHour = Math.Clamp(src.StartHour, 0, 23),
            StartMinute = Math.Clamp(src.StartMinute, 0, 59),
            TargetDischargePercent = Math.Clamp(src.TargetDischargePercent, (byte)5, (byte)20),
            EnabledAtUtc = src.EnabledAtUtc,
            LastCompletedUtc = src.LastCompletedUtc,
            SkipUntilUtc = src.SkipUntilUtc
        };
    }

    private static AutoCalibrationScheduleDto CloneAutoCalibration(AutoCalibrationScheduleDto? src) =>
        NormalizeAutoCalibration(src);

    private bool TryReadFirmwareMode(out byte code, out string name, out string? error)
    {
        WmiCommandResult res = _bios.InvokeBiosMethod(CmdRead, SubChargeControl, new byte[4], MethodReply4);
        if (!res.Success && res.ReturnCode == InvalidParametersCode)
        {
            res = _bios.InvokeBiosMethod(CmdRead, SubChargeControl, [], MethodReply4);
        }

        if (!res.Success || res.Data.Length == 0)
        {
            code = 0xFF;
            name = "unknown";
            error = res.Error ?? "Failed to read HP BIOS charge mode (0x2B).";
            return false;
        }

        code = res.Data[0];
        name = DescribeReportedCode(code);
        error = null;
        return true;
    }

    private bool TrySetFirmwareMode(BatteryChargeMode mode, out string? error)
    {
        byte[] payload = BitConverter.GetBytes((uint)mode);
        WmiCommandResult res = _bios.InvokeBiosMethod(CmdWrite, SubChargeControl, payload, MethodNoReply);
        if (!res.Success)
        {
            Thread.Sleep(20);
            res = _bios.InvokeBiosMethod(CmdWrite, SubChargeControl, payload, MethodNoReply);
        }

        if (!res.Success)
        {
            error = res.Error ?? $"Failed to write firmware charge mode {mode}.";
            lock (_lock)
            {
                _lastError = error;
            }
            return false;
        }

        // Immediately query GBCC (0x01/0x2B) so ACPI runs EC0.ERCD (0x45/0x46) when SBTC=1 and verifies latch state.
        if (TryReadFirmwareMode(out byte readCode, out _, out _))
        {
            lock (_lock)
            {
                _reportedModeCode = readCode;
            }

            if (mode == BatteryChargeMode.Hold && readCode != 3)
            {
                Thread.Sleep(25);
                WmiCommandResult retryRes = _bios.InvokeBiosMethod(CmdWrite, SubChargeControl, payload, MethodNoReply);
                if (retryRes.Success && TryReadFirmwareMode(out byte retryCode, out _, out _))
                {
                    lock (_lock)
                    {
                        _reportedModeCode = retryCode;
                    }
                }
            }
        }

        error = null;
        return true;
    }

    private (ushort? Cycles, double? TempC, bool? AboEnabled, bool? AboActivated) TryReadExtendedBatteryInfo()
    {
        try
        {
            WmiCommandResult res = _bios.InvokeBiosMethod(CmdRead, SubBatteryInfo, [0x00], MethodReply128);
            if (!res.Success || res.Data.Length < 12)
            {
                res = _bios.InvokeBiosMethod(CmdRead, SubBatteryInfo, [0x01], MethodReply128);
            }

            if (res.Success && res.Data.Length >= 12)
            {
                byte[] d = res.Data;
                ushort rawCycles = BitConverter.ToUInt16(d, 8);
                ushort? cycles = rawCycles is > 0 and < 10000 ? rawCycles : null;

                byte rawTemp = d[10];
                double? tempC = rawTemp is >= 10 and <= 85 ? rawTemp : null;

                bool? aboEnabled = null;
                bool? aboActivated = null;
                if (d.Length >= 108 && d[106] == 1)
                {
                    byte abte = d[107];
                    aboActivated = (abte & 0x04) != 0;
                    aboEnabled = (abte & 0x06) != 0;
                }

                return (cycles, tempC, aboEnabled, aboActivated);
            }
        }
        catch
        {
            // Ignore when GBTI (0x07) is unsupported on this firmware.
        }

        return (null, null, null, null);
    }

    private static (bool? Enabled, bool? Activated) QueryAdaptiveBatteryOptimizerWmi()
    {
        bool? enabled = null;
        bool? activated = null;
        try
        {
            var scope = new ManagementScope(HpInstrumentedBiosNamespace);
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(
                scope,
                new SelectQuery("SELECT Name, Value FROM HP_BIOSSetting WHERE Name LIKE '%Adaptive Battery%'"));
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    string? name = obj["Name"]?.ToString()?.Trim();
                    string? val = obj["Value"]?.ToString()?.Trim();
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(val))
                    {
                        continue;
                    }

                    if (name.Equals("Adaptive Battery Optimizer", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Adaptive Battery Extender", StringComparison.OrdinalIgnoreCase))
                    {
                        if (val.Contains("*Enable", StringComparison.OrdinalIgnoreCase) ||
                            val.Equals("Enable", StringComparison.OrdinalIgnoreCase))
                        {
                            enabled = true;
                        }
                        else if (val.Contains("*Disable", StringComparison.OrdinalIgnoreCase) ||
                                 val.Equals("Disable", StringComparison.OrdinalIgnoreCase))
                        {
                            enabled = false;
                        }
                    }
                    else if (name.Equals("Adaptive Battery Optimizer Status", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("Adaptive Battery Extender Status", StringComparison.OrdinalIgnoreCase))
                    {
                        if (val.Contains("*Activated", StringComparison.OrdinalIgnoreCase) ||
                            val.Equals("Activated", StringComparison.OrdinalIgnoreCase))
                        {
                            activated = true;
                        }
                        else if (val.Contains("*Not Activated", StringComparison.OrdinalIgnoreCase) ||
                                 val.Equals("Not Activated", StringComparison.OrdinalIgnoreCase))
                        {
                            activated = false;
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore when HP InstrumentedBIOS namespace is absent.
        }

        return (enabled, activated);
    }

    private static (byte CapacityPercent, bool OnAc, bool IsCharging) ReadInstantPower()
    {
        if (!GetSystemPowerStatus(out SYSTEM_POWER_STATUS sps))
        {
            return (0, false, false);
        }

        byte cap = sps.BatteryLifePercent <= 100 ? sps.BatteryLifePercent : (byte)0;
        bool onAc = sps.ACLineStatus == 1;
        bool charging = (sps.BatteryFlag & 8) != 0;
        return (cap, onAc, charging);
    }

    private (
        uint? VoltageMv,
        double? RateMw,
        uint? RemainingMwh,
        uint? FullMwh,
        uint? DesignMwh,
        ulong? CycleCount,
        string? PackName,
        double? TempC,
        bool Discharging) ReadWmiBatteryTelemetry(bool includeFullAndCycles, bool includeStaticData)
    {
        uint? voltMv = null;
        double? rateMw = null;
        uint? remMwh = null;
        uint? fullMwh;
        uint? designMwh;
        ulong? cycles;
        string? packName;
        double? tempC = null;
        bool discharging = false;

        lock (_lock)
        {
            fullMwh = _cachedFullMwh;
            designMwh = _cachedDesignMwh;
            cycles = _cachedWmiCycles;
            packName = _cachedPackName;
        }

        try
        {
            var scope = new ManagementScope(@"root\wmi");
            scope.Connect();

            using (var s1 = new ManagementObjectSearcher(scope, new SelectQuery("BatteryStatus")))
            using (var r1 = s1.Get())
            {
                foreach (ManagementObject obj in r1)
                {
                    using (obj)
                    {
                        voltMv = TryToUInt32(obj["Voltage"]);
                        uint? chargeRate = TryToUInt32(obj["ChargeRate"]);
                        uint? dischargeRate = TryToUInt32(obj["DischargeRate"]);
                        remMwh = TryToUInt32(obj["RemainingCapacity"]);
                        discharging = obj["Discharging"] is bool d && d;

                        if (chargeRate is > 0 and < 500_000)
                        {
                            rateMw = chargeRate.Value;
                        }
                        else if (dischargeRate is > 0 and < 500_000)
                        {
                            rateMw = dischargeRate.Value;
                        }
                        else
                        {
                            rateMw = 0;
                        }
                        break;
                    }
                }
            }

            if (includeFullAndCycles || fullMwh is null)
            {
                using var s2 = new ManagementObjectSearcher(scope, new SelectQuery("BatteryFullChargedCapacity"));
                using var r2 = s2.Get();
                foreach (ManagementObject obj in r2)
                {
                    using (obj)
                    {
                        fullMwh = TryToUInt32(obj["FullChargedCapacity"]) ?? fullMwh;
                        break;
                    }
                }
            }

            if (includeStaticData || designMwh is null)
            {
                using var s3 = new ManagementObjectSearcher(scope, new SelectQuery("BatteryStaticData"));
                using var r3 = s3.Get();
                foreach (ManagementObject obj in r3)
                {
                    using (obj)
                    {
                        designMwh = TryToUInt32(obj["DesignedCapacity"]) ?? designMwh;
                        string? dev = obj["DeviceName"]?.ToString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(dev))
                        {
                            packName = dev;
                        }
                        break;
                    }
                }
            }

            if (includeFullAndCycles || cycles is null)
            {
                using var s4 = new ManagementObjectSearcher(scope, new SelectQuery("BatteryCycleCount"));
                using var r4 = s4.Get();
                foreach (ManagementObject obj in r4)
                {
                    using (obj)
                    {
                        uint? cc = TryToUInt32(obj["CycleCount"]);
                        if (cc is > 0)
                        {
                            cycles = cc.Value;
                        }
                        break;
                    }
                }
            }

            try
            {
                using var s5 = new ManagementObjectSearcher(scope, new SelectQuery("BatteryTemperature"));
                using var r5 = s5.Get();
                foreach (ManagementObject obj in r5)
                {
                    using (obj)
                    {
                        uint? t = TryToUInt32(obj["Temperature"]);
                        if (t is > 2000)
                        {
                            double c = (t.Value / 10.0) - 273.15;
                            if (c is > -20 and < 100)
                            {
                                tempC = c;
                            }
                        }
                        break;
                    }
                }
            }
            catch
            {
                // BatteryTemperature is optional on many HP laptops.
            }
        }
        catch
        {
            // Ignore transient WMI unavailability.
        }

        lock (_lock)
        {
            if (fullMwh.HasValue) _cachedFullMwh = fullMwh;
            if (designMwh.HasValue) _cachedDesignMwh = designMwh;
            if (cycles.HasValue) _cachedWmiCycles = cycles;
            if (!string.IsNullOrWhiteSpace(packName)) _cachedPackName = packName;
        }

        return (voltMv, rateMw, remMwh, fullMwh, designMwh, cycles, packName, tempC, discharging);
    }

    private static ulong? EstimateCyclesFromBatteryReport(uint? fullMwh, uint? designMwh)
    {
        string tempXml = Path.Combine(Path.GetTempPath(), $"occ_battery_{Guid.NewGuid():N}.xml");
        try
        {
            var psi = new ProcessStartInfo("powercfg.exe", $"/batteryreport /xml /output \"{tempXml}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            if (proc.ExitCode != 0 || !File.Exists(tempXml))
            {
                return null;
            }

            XDocument doc = XDocument.Load(tempXml);
            XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;

            foreach (XElement bat in doc.Descendants(ns + "Battery"))
            {
                string? rawCycle = bat.Element(ns + "CycleCount")?.Value?.Trim();
                if (ulong.TryParse(rawCycle, out ulong parsed) && parsed > 0)
                {
                    return parsed;
                }
            }

            var capacities = doc.Descendants(ns + "History")
                .Elements(ns + "Entry")
                .Select(e => double.TryParse(e.Element(ns + "FullChargeCapacity")?.Value, out double fc) ? fc : 0)
                .Where(fc => fc > 5000)
                .ToList();

            if (designMwh is > 0 && fullMwh is > 0)
            {
                double latestFull = capacities.Count > 0 ? capacities[^1] : fullMwh.Value;
                double wearRatio = Math.Clamp(1.0 - (latestFull / designMwh.Value), 0.0, 0.8);
                if (wearRatio > 0.01)
                {
                    return (ulong)Math.Max(1, Math.Round(wearRatio * 1250.0));
                }
            }
        }
        catch
        {
            // Ignore non-critical fallback errors.
        }
        finally
        {
            try
            {
                if (File.Exists(tempXml))
                {
                    File.Delete(tempXml);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }

        return null;
    }

    private static uint? TryToUInt32(object? value)
    {
        if (value is null)
        {
            return null;
        }
        try
        {
            return Convert.ToUInt32(value);
        }
        catch
        {
            return null;
        }
    }

    private void PersistBypassToVolatileRegistry()
    {
        try
        {
            if (_bypassMode == ChargeBypassType.Off)
            {
                Registry.LocalMachine.DeleteSubKeyTree(BypassRegSubKey, throwOnMissingSubKey: false);
                return;
            }

            using RegistryKey? hklmVolatile = Registry.LocalMachine.CreateSubKey(
                BypassRegSubKey,
                RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryOptions.Volatile);
            if (hklmVolatile is null)
            {
                return;
            }

            hklmVolatile.SetValue("Mode", _bypassMode.ToString(), RegistryValueKind.String);
            if (_bypassExpiresUtc.HasValue)
            {
                hklmVolatile.SetValue("ExpiresUtc", _bypassExpiresUtc.Value.ToString("O"), RegistryValueKind.String);
            }
            else
            {
                hklmVolatile.DeleteValue("ExpiresUtc", throwOnMissingValue: false);
            }
        }
        catch
        {
            // Non-fatal if volatile registry key cannot be written.
        }
    }

    private void RecoverBypassFromVolatileRegistry()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(BypassRegSubKey);
            if (key is null)
            {
                return;
            }

            string? modeStr = key.GetValue("Mode")?.ToString();
            if (!Enum.TryParse<ChargeBypassType>(modeStr, true, out ChargeBypassType mode) || mode == ChargeBypassType.Off)
            {
                return;
            }

            DateTime? exp = null;
            if (mode == ChargeBypassType.Timed &&
                DateTime.TryParse(key.GetValue("ExpiresUtc")?.ToString(), out DateTime parsedExp))
            {
                exp = parsedExp.ToUniversalTime();
                if (DateTime.UtcNow >= exp.Value)
                {
                    return;
                }
            }

            _bypassMode = mode;
            _bypassExpiresUtc = exp;
        }
        catch
        {
            // Non-fatal registry read failure.
        }
    }

    private OffStateRecord? TryLoadOffState()
    {
        try
        {
            if (!File.Exists(_offStatePath))
            {
                return null;
            }
            return JsonSerializer.Deserialize<OffStateRecord>(File.ReadAllText(_offStatePath));
        }
        catch
        {
            return null;
        }
    }

    private void TrySaveOffState(OffStateRecord record)
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            File.WriteAllText(_offStatePath, JsonSerializer.Serialize(record));
        }
        catch
        {
            // Ignore non-fatal disk error.
        }
    }

    private void ClearOffState()
    {
        try
        {
            if (File.Exists(_offStatePath))
            {
                File.Delete(_offStatePath);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }

    private void TrySaveLastOffReport(string summary)
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            File.WriteAllText(_lastOffReportPath, summary);
        }
        catch
        {
            // Ignore non-fatal disk error.
        }
    }

    private string ReadLastOffReport()
    {
        try
        {
            if (File.Exists(_lastOffReportPath))
            {
                string text = File.ReadAllText(_lastOffReportPath).Trim();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }
        catch
        {
            // Ignore non-fatal read error.
        }

        return "No shutdown recorded yet";
    }

    public ChargeDiagnosticsReportDto RunDiagnostics()
    {
        var report = new ChargeDiagnosticsReportDto { TimestampUtc = DateTime.UtcNow };
        var items = report.Items;

        // 1. Machine Identity (Vendor / Model / Board / BIOS)
        var (sysId, modelName, _, _, _) = BiosWmiClient.ReadSmbiosHardwareInfo();
        string biosVersion = ReadBiosVersionString();
        items.Add(new ChargeDiagnosticItemDto
        {
            Passed = !string.IsNullOrWhiteSpace(modelName),
            Category = "Machine / BIOS",
            Detail = $"{(string.IsNullOrWhiteSpace(modelName) ? "HP Laptop" : modelName)} | Board={sysId} | BIOS={biosVersion}"
        });

        // 2. Service Status & Legacy Conflict Check
        string occState = QueryWindowsServiceState("VictusControlCenterService");
        string legacyState = QueryWindowsServiceState("hp-charge-limit-rs");
        bool legacyConflict = legacyState.Equals("Running", StringComparison.OrdinalIgnoreCase);
        report.ServiceStatus = occState;
        report.LegacyServiceStatus = legacyState;
        report.LegacyServiceConflict = legacyConflict;

        items.Add(new ChargeDiagnosticItemDto
        {
            Passed = occState.Equals("Running", StringComparison.OrdinalIgnoreCase),
            IsWarning = !occState.Equals("Running", StringComparison.OrdinalIgnoreCase),
            Category = "VictusControlCenterService",
            Detail = $"{occState} (Pipe: {IpcConstants.PipeName})"
        });

        items.Add(new ChargeDiagnosticItemDto
        {
            Passed = !legacyConflict,
            IsWarning = legacyConflict,
            Category = "Legacy hp-charge-limit-rs",
            Detail = legacyConflict
                ? "Running (CONFLICT: both services write 0x2B; stop/disable hp-charge-limit-rs)"
                : legacyState
        });

        // 3. Battery & Power Telemetry
        var instant = ReadInstantPower();
        var (voltMv, rateMw, remMwh, fullMwh, designMwh, wmiCycles, packName, wmiTempC, wmiDischarging) =
            ReadWmiBatteryTelemetry(includeFullAndCycles: true, includeStaticData: true);
        items.Add(new ChargeDiagnosticItemDto
        {
            Passed = instant.CapacityPercent > 0 || remMwh.HasValue,
            Category = "Battery / AC",
            Detail = $"{instant.CapacityPercent}% | AC={(instant.OnAc ? "Online" : "Battery")} | Charging={instant.IsCharging} | Discharging={wmiDischarging} | Pack={(packName ?? "?")}"
        });
        items.Add(new ChargeDiagnosticItemDto
        {
            Passed = fullMwh is > 0 && designMwh is > 0,
            IsWarning = fullMwh is null || designMwh is null,
            Category = "WMI Battery Capacity",
            Detail = $"Voltage={(voltMv.HasValue ? $"{voltMv.Value / 1000.0:F2}V" : "--")}, Rate={(rateMw.HasValue ? $"{rateMw.Value / 1000.0:F2}W" : "--")}, Full={(fullMwh?.ToString() ?? "--")}/Design={(designMwh?.ToString() ?? "--")} mWh, Cycles={(wmiCycles?.ToString() ?? "0")}"
        });

        // 4. HP BIOS WMI GBCC (0x2B) Raw Probe
        WmiCommandResult gbccRes = _bios.InvokeBiosMethod(CmdRead, SubChargeControl, new byte[4], MethodReply4);
        if (!gbccRes.Success && gbccRes.ReturnCode == InvalidParametersCode)
        {
            gbccRes = _bios.InvokeBiosMethod(CmdRead, SubChargeControl, [], MethodReply4);
        }
        if (gbccRes.Success && gbccRes.Data.Length > 0)
        {
            report.GbccRawHex = BitConverter.ToString(gbccRes.Data).Replace('-', ' ');
            byte code = gbccRes.Data[0];
            items.Add(new ChargeDiagnosticItemDto
            {
                Passed = true,
                Category = "BIOS GBCC (0x2B)",
                Detail = $"Code={code} ({DescribeReportedCode(code)}) | Raw=[{report.GbccRawHex}]"
            });
        }
        else
        {
            items.Add(new ChargeDiagnosticItemDto
            {
                Passed = false,
                Category = "BIOS GBCC (0x2B)",
                Detail = gbccRes.Error ?? $"ReturnCode={gbccRes.ReturnCode}"
            });
        }

        // 5. HP BIOS WMI GBTI (0x07) Raw Probe
        WmiCommandResult gbtiRes = _bios.InvokeBiosMethod(CmdRead, SubBatteryInfo, [0x00], MethodReply128);
        if (!gbtiRes.Success || gbtiRes.Data.Length < 12)
        {
            gbtiRes = _bios.InvokeBiosMethod(CmdRead, SubBatteryInfo, [0x01], MethodReply128);
        }
        if (gbtiRes.Success && gbtiRes.Data.Length >= 12)
        {
            byte[] d = gbtiRes.Data;
            ushort cyc = BitConverter.ToUInt16(d, 8);
            byte rawTemp = d[10];
            string headHex = BitConverter.ToString(d, 0, Math.Min(16, d.Length)).Replace('-', ' ');
            string tailHex = d.Length >= 108 ? BitConverter.ToString(d, 104, Math.Min(8, d.Length - 104)).Replace('-', ' ') : "N/A";
            report.GbtiRawHex = $"[0..15]: {headHex} | [104..111]: {tailHex}";

            string abteStr = d.Length >= 108 ? $"d[106]=0x{d[106]:X2}, d[107]=0x{d[107]:X2}" : "len<108";
            items.Add(new ChargeDiagnosticItemDto
            {
                Passed = true,
                Category = "BIOS GBTI (0x07)",
                Detail = $"Len={d.Length}B | CYC0={cyc}, BAT0={rawTemp}C | ABTE({abteStr}) | {report.GbtiRawHex}"
            });
        }
        else
        {
            items.Add(new ChargeDiagnosticItemDto
            {
                Passed = false,
                IsWarning = true,
                Category = "BIOS GBTI (0x07)",
                Detail = gbtiRes.Error ?? "Unsupported on firmware"
            });
        }

        // 6. Authoritative HP_BIOSSetting (Adaptive Battery) Raw Probe
        var rawAboLines = QueryAdaptiveBatteryRawEntries();
        report.AboRawEntries = rawAboLines;
        var (aboEn, aboAct) = QueryAdaptiveBatteryOptimizerWmi();
        _lastAboQueryUtc = DateTime.UtcNow;
        _cachedAbo = (aboEn, aboAct);

        items.Add(new ChargeDiagnosticItemDto
        {
            Passed = rawAboLines.Count > 0,
            IsWarning = rawAboLines.Count == 0,
            Category = "BIOS HP_BIOSSetting (ABO)",
            Detail = rawAboLines.Count > 0
                ? $"Enabled={aboEn?.ToString() ?? "?"}, Activated={aboAct?.ToString() ?? "?"} | {string.Join(" ; ", rawAboLines)}"
                : "No Adaptive Battery entries returned"
        });

        // 7. Limiter Config & Runtime State
        lock (_lock)
        {
            items.Add(new ChargeDiagnosticItemDto
            {
                Passed = true,
                Category = "ChargeLimiter Runtime",
                Detail = $"State={_limiterState} | Stop={_config.StopThreshold}%, Start={_config.StartThreshold}%, Run={_config.RunMode}, Off={_config.OffMode} (Min={_config.OffMin}%), StopMode={_config.StopMode}, Poll={_config.IntervalSeconds}s, ThermalGuard={_config.ThermalGuardEnabled}@{_config.ThermalGuardThresholdC:F0}C, Bypass={_bypassMode}, TempWMI={(wmiTempC?.ToString("F1") ?? "--")}C"
            });
        }

        // 8. Last Shutdown / Off-State Report
        string lastOffReport = ReadLastOffReport();
        bool lastOffFailed = lastOffReport.Contains("writeOk=False", StringComparison.OrdinalIgnoreCase);
        items.Add(new ChargeDiagnosticItemDto
        {
            Passed = !lastOffFailed,
            IsWarning = lastOffFailed,
            Category = "Last Off / Shutdown State",
            Detail = lastOffReport
        });

        return report;
    }

    private static string QueryWindowsServiceState(string serviceName)
    {
        try
        {
            using var sc = new ServiceController(serviceName);
            return sc.Status.ToString();
        }
        catch (InvalidOperationException)
        {
            return "NotInstalled";
        }
        catch (Exception ex)
        {
            return $"Unknown ({ex.Message})";
        }
    }

    private static string ReadBiosVersionString()
    {
        try
        {
            using var s = new ManagementObjectSearcher(@"root\cimv2", "SELECT SMBIOSBIOSVersion FROM Win32_BIOS");
            foreach (ManagementObject obj in s.Get())
            {
                using (obj)
                {
                    return obj["SMBIOSBIOSVersion"]?.ToString()?.Trim() ?? "--";
                }
            }
        }
        catch
        {
            // Ignore SMBIOS read errors.
        }
        return "--";
    }

    private static List<string> QueryAdaptiveBatteryRawEntries()
    {
        var list = new List<string>();
        try
        {
            var scope = new ManagementScope(HpInstrumentedBiosNamespace);
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(
                scope,
                new SelectQuery("SELECT Name, Value FROM HP_BIOSSetting WHERE Name LIKE '%Adaptive Battery%' OR Name LIKE '%Battery Remaining%'"));
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    string? name = obj["Name"]?.ToString()?.Trim();
                    string? val = obj["Value"]?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(name))
                    {
                        list.Add($"{name} = {val}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            list.Add($"Error: {ex.Message}");
        }
        return list;
    }

    private static string DescribeReportedCode(byte code) => code switch
    {
        0 => "Auto",
        1 => "Auto (Charging)",
        2 => "Discharging (On Battery)",
        3 => "Hold (SBTC)",
        4 => "Inhibit (SBIS)",
        5 => "Inhibit Variant",
        6 => "Inhibit / Ship-Mode",
        0xFF => "No Battery / Unknown",
        _ => $"Unknown ({code})"
    };

    private static ChargeControlConfigDto CloneConfig(ChargeControlConfigDto c) => new()
    {
        StopThreshold = c.StopThreshold,
        StartThreshold = c.StartThreshold,
        IntervalSeconds = c.IntervalSeconds,
        RunMode = c.RunMode,
        OffMode = c.OffMode,
        OffMin = c.OffMin,
        StopMode = c.StopMode,
        ThermalGuardEnabled = c.ThermalGuardEnabled,
        ThermalGuardThresholdC = c.ThermalGuardThresholdC,
        AutoCalibration = CloneAutoCalibration(c.AutoCalibration)
    };

    private static ChargeControlStatusDto CloneStatus(ChargeControlStatusDto s) => new()
    {
        Config = CloneConfig(s.Config),
        CapacityPercent = s.CapacityPercent,
        OnAc = s.OnAc,
        IsCharging = s.IsCharging,
        IsDischarging = s.IsDischarging,
        VoltageMv = s.VoltageMv,
        RateMw = s.RateMw,
        RemainingCapacityMwh = s.RemainingCapacityMwh,
        FullChargeCapacityMwh = s.FullChargeCapacityMwh,
        DesignCapacityMwh = s.DesignCapacityMwh,
        HealthPercent = s.HealthPercent,
        TemperatureC = s.TemperatureC,
        CycleCount = s.CycleCount,
        BatteryPackName = s.BatteryPackName,
        ReportedModeCode = s.ReportedModeCode,
        ReportedModeName = s.ReportedModeName,
        LimiterState = s.LimiterState,
        AboEnabled = s.AboEnabled,
        AboActivated = s.AboActivated,
        BypassActive = s.BypassActive,
        BypassMode = s.BypassMode,
        BypassRemainingMinutes = s.BypassRemainingMinutes,
        WmiSupported = s.WmiSupported,
        LastError = s.LastError,
        LastUpdatedUtc = s.LastUpdatedUtc,
        Calibration = CloneCalibration(s.Calibration),
        NextScheduledCalibrationUtc = s.NextScheduledCalibrationUtc,
        AutoCalibrationDeferReason = s.AutoCalibrationDeferReason,
        EstimatedMinutesToLimit = s.EstimatedMinutesToLimit,
        EstimatedMinutesRemaining = s.EstimatedMinutesRemaining
    };

    private static void UpdateEtaFields(ChargeControlStatusDto status)
    {
        status.EstimatedMinutesToLimit = null;
        status.EstimatedMinutesRemaining = null;

        if (status.OnAc &&
            status.IsCharging &&
            status.RateMw is > 200 and var chgMw &&
            status.FullChargeCapacityMwh is > 0 and var fullMwh &&
            status.RemainingCapacityMwh.HasValue)
        {
            bool chargeToFull = status.BypassActive ||
                                status.Calibration.Phase is BatteryCalibrationPhase.ChargingToFull
                                or BatteryCalibrationPhase.Stabilizing
                                or BatteryCalibrationPhase.RechargingToFull;
            int targetPct = chargeToFull ? 100 : Math.Clamp((int)status.Config.StopThreshold, 50, 100);
            double targetMwh = fullMwh * (targetPct / 100.0);
            if (status.RemainingCapacityMwh.Value < targetMwh)
            {
                double deltaMwh = targetMwh - status.RemainingCapacityMwh.Value;
                status.EstimatedMinutesToLimit = (int)Math.Clamp(Math.Round((deltaMwh / chgMw) * 60.0), 1, 1440);
            }
        }
        else if (!status.OnAc &&
                 (status.IsDischarging || status.RateMw is > 200) &&
                 status.RateMw is > 200 and var disMw &&
                 status.RemainingCapacityMwh is > 0 and var remMwh)
        {
            status.EstimatedMinutesRemaining = (int)Math.Clamp(Math.Round((remMwh / disMw) * 60.0), 1, 2880);
        }
    }

    private void RecordHealthHistoryLocked(uint? fullMwh, uint? designMwh, double? healthPct, ulong? cycleCount, bool forceRecord = false)
    {
        if (fullMwh is not > 0 || designMwh is not > 0 || !healthPct.HasValue)
        {
            return;
        }

        DateTime todayUtc = DateTime.UtcNow.Date;
        BatteryHealthHistoryEntryDto? last = _healthHistory.Count > 0 ? _healthHistory[^1] : null;
        if (last is not null && last.DateUtc.Date == todayUtc)
        {
            bool changed = last.FullChargeCapacityMwh != fullMwh.Value ||
                           Math.Abs(last.HealthPercent - healthPct.Value) >= 0.2 ||
                           (cycleCount.HasValue && last.CycleCount != cycleCount);
            if (!forceRecord && (!changed || (DateTime.UtcNow - _lastHistoryLogUtc).TotalMinutes < 30))
            {
                return;
            }

            last.FullChargeCapacityMwh = fullMwh.Value;
            last.DesignCapacityMwh = designMwh.Value;
            last.HealthPercent = healthPct.Value;
            if (cycleCount.HasValue)
            {
                last.CycleCount = cycleCount;
            }
        }
        else
        {
            _healthHistory.Add(new BatteryHealthHistoryEntryDto
            {
                DateUtc = todayUtc,
                FullChargeCapacityMwh = fullMwh.Value,
                DesignCapacityMwh = designMwh.Value,
                HealthPercent = healthPct.Value,
                CycleCount = cycleCount
            });

            while (_healthHistory.Count > 365)
            {
                _healthHistory.RemoveAt(0);
            }
        }

        _lastHistoryLogUtc = DateTime.UtcNow;
        SaveHealthHistoryLocked();
    }

    private void LoadHealthHistoryLocked()
    {
        try
        {
            if (!File.Exists(_historyPath))
            {
                _healthHistory = [];
                return;
            }

            string json = File.ReadAllText(_historyPath);
            _healthHistory = JsonSerializer.Deserialize(json, IpcJsonContext.Default.ListBatteryHealthHistoryEntryDto) ?? [];
        }
        catch
        {
            _healthHistory = [];
        }
    }

    private void SaveHealthHistoryLocked()
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            string json = JsonSerializer.Serialize(_healthHistory, IpcJsonContext.Default.ListBatteryHealthHistoryEntryDto);
            string tmp = _historyPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _historyPath, overwrite: true);
        }
        catch
        {
            // Ignore non-fatal history persistence errors.
        }
    }

    private static BatteryCalibrationStatusDto CloneCalibration(BatteryCalibrationStatusDto? c) => c is null ? new() : new()
    {
        Phase = c.Phase,
        Mode = c.Mode,
        IsScheduledRun = c.IsScheduledRun,
        TargetDischargePercent = c.TargetDischargePercent,
        InitialFullChargeMwh = c.InitialFullChargeMwh,
        InitialHealthPercent = c.InitialHealthPercent,
        FinalFullChargeMwh = c.FinalFullChargeMwh,
        FinalHealthPercent = c.FinalHealthPercent,
        StartedUtc = c.StartedUtc,
        StabilizingSinceUtc = c.StabilizingSinceUtc,
        CompletedUtc = c.CompletedUtc,
        StatusMessage = c.StatusMessage
    };

    public void Dispose()
    {
        Stop(isSystemShutdown: false);
        _cts?.Dispose();
    }
}
