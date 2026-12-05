using System.Security;
using VictusControlCenter.Contracts;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Monitors CPU/GPU/Battery temperatures and low battery levels, dispatching Windows toast alerts with cooldown.
/// </summary>
public sealed class AlertMonitorService : IDisposable
{
    private static readonly TimeSpan AlertCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan EvalInterval = TimeSpan.FromSeconds(5);

    private bool _started;
    private DateTime _lastEvalUtc = DateTime.MinValue;
    private DateTime _lastCpuAlertUtc = DateTime.MinValue;
    private DateTime _lastGpuAlertUtc = DateTime.MinValue;
    private DateTime _lastBatteryTempAlertUtc = DateTime.MinValue;
    private DateTime _lastLowBatteryAlertUtc = DateTime.MinValue;
    private BatteryCalibrationPhase? _lastCalibrationPhase;

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        AppServiceLocator.TelemetryHub.TelemetryUpdated += OnTelemetryUpdated;
    }

    private void OnTelemetryUpdated(TelemetryFrame frame)
    {
        DateTime now = DateTime.UtcNow;
        if (now - _lastEvalUtc < EvalInterval)
        {
            return;
        }
        _lastEvalUtc = now;

        var prefs = AppServiceLocator.Preferences;
        ChargeControlStatusDto? charge = frame.ChargeStatus;
        if (charge is not null)
        {
            EvaluateCalibrationNotifications(charge, prefs);
        }

        bool needServiceState = prefs.HighCpuTempAlertEnabled || prefs.HighGpuTempAlertEnabled;
        bool needChargeState = prefs.HighBatteryTempAlertEnabled || prefs.LowBatteryAlertEnabled;
        if (!needServiceState && !needChargeState)
        {
            return;
        }

        ServiceStateDto? state = frame.ServiceState;
        if (needServiceState)
        {
            double? cpuTemp = state?.CpuTempC ?? frame.Vitals.CpuTempC;
            if (prefs.HighCpuTempAlertEnabled &&
                cpuTemp.HasValue &&
                cpuTemp.Value >= prefs.HighCpuTempThresholdC &&
                now - _lastCpuAlertUtc >= AlertCooldown)
            {
                _lastCpuAlertUtc = now;
                ShowToast(
                    prefs.GetString("Alert_HighCpuTitle"),
                    string.Format(prefs.GetString("Alert_HighCpuBody"), prefs.FormatTemp(cpuTemp.Value)));
            }

            double? gpuTemp = state?.GpuTempC ?? frame.Vitals.DiscreteGpuTempC;
            if (prefs.HighGpuTempAlertEnabled &&
                gpuTemp.HasValue &&
                gpuTemp.Value >= prefs.HighGpuTempThresholdC &&
                now - _lastGpuAlertUtc >= AlertCooldown)
            {
                _lastGpuAlertUtc = now;
                ShowToast(
                    prefs.GetString("Alert_HighGpuTitle"),
                    string.Format(prefs.GetString("Alert_HighGpuBody"), prefs.FormatTemp(gpuTemp.Value)));
            }
        }

        if (needChargeState && charge is not null)
        {
            if (prefs.HighBatteryTempAlertEnabled &&
                charge.TemperatureC.HasValue &&
                charge.TemperatureC.Value >= prefs.HighBatteryTempThresholdC &&
                now - _lastBatteryTempAlertUtc >= AlertCooldown)
            {
                _lastBatteryTempAlertUtc = now;
                ShowToast(
                    prefs.GetString("Alert_HighBatteryTempTitle"),
                    string.Format(prefs.GetString("Alert_HighBatteryTempBody"), prefs.FormatTemp(charge.TemperatureC.Value)));
            }

            if (prefs.LowBatteryAlertEnabled &&
                !charge.OnAc &&
                charge.CapacityPercent > 0 &&
                charge.CapacityPercent <= prefs.LowBatteryThresholdPercent &&
                now - _lastLowBatteryAlertUtc >= AlertCooldown)
            {
                _lastLowBatteryAlertUtc = now;
                ShowToast(
                    prefs.GetString("Alert_LowBatteryTitle"),
                    string.Format(prefs.GetString("Alert_LowBatteryBody"), charge.CapacityPercent));
            }
        }
    }

    private void EvaluateCalibrationNotifications(ChargeControlStatusDto charge, AppPreferencesService prefs)
    {
        BatteryCalibrationPhase phase = charge.Calibration.Phase;
        BatteryCalibrationPhase? prev = _lastCalibrationPhase;
        _lastCalibrationPhase = phase;

        if (!prev.HasValue || prev.Value == phase)
        {
            return;
        }

        switch (phase)
        {
            case BatteryCalibrationPhase.ChargingToFull when charge.Calibration.IsScheduledRun:
                ShowToast(
                    prefs.GetString("Alert_CalStartedTitle"),
                    prefs.GetString("Alert_CalStartedBody"));
                break;

            case BatteryCalibrationPhase.WaitingForUnplug:
                ShowToast(
                    prefs.GetString("Alert_CalUnplugTitle"),
                    string.Format(prefs.GetString("Alert_CalUnplugBody"), charge.Calibration.TargetDischargePercent));
                break;

            case BatteryCalibrationPhase.WaitingForPlugIn:
                ShowToast(
                    prefs.GetString("Alert_CalPlugInTitle"),
                    string.Format(prefs.GetString("Alert_CalPlugInBody"), charge.CapacityPercent));
                break;

            case BatteryCalibrationPhase.Completed:
                ShowToast(
                    prefs.GetString("Alert_CalCompletedTitle"),
                    charge.HealthPercent.HasValue
                        ? string.Format(prefs.GetString("Alert_CalCompletedBody"), $"{charge.HealthPercent.Value:0.0}%")
                        : string.Format(prefs.GetString("Alert_CalCompletedBody"), "--"));
                break;
        }
    }

    private static void ShowToast(string title, string body)
    {
        try
        {
            string xml =
                $"<toast><visual><binding template=\"ToastGeneric\">" +
                $"<text>{SecurityElement.Escape(title)}</text>" +
                $"<text>{SecurityElement.Escape(body)}</text>" +
                $"</binding></visual></toast>";

            var doc = new XmlDocument();
            doc.LoadXml(xml);
            var toast = new ToastNotification(doc);
            ToastNotificationManager.CreateToastNotifier().Show(toast);
        }
        catch
        {
            // Ignore toast errors in unpackaged/restricted environments.
        }
    }

    public void Dispose()
    {
        if (!_started)
        {
            return;
        }

        _started = false;
        AppServiceLocator.TelemetryHub.TelemetryUpdated -= OnTelemetryUpdated;
    }
}
