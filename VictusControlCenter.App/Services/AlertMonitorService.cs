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

    private CancellationTokenSource? _cts;
    private DateTime _lastCpuAlertUtc = DateTime.MinValue;
    private DateTime _lastGpuAlertUtc = DateTime.MinValue;
    private DateTime _lastBatteryTempAlertUtc = DateTime.MinValue;
    private DateTime _lastLowBatteryAlertUtc = DateTime.MinValue;

    public void Start()
    {
        if (_cts is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;
        _ = Task.Run(() => MonitorLoopAsync(ct), ct);
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        // Initial delay so startup telemetry settles first.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await EvaluateAlertsAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore transient telemetry or toast failures.
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task EvaluateAlertsAsync(CancellationToken ct)
    {
        var prefs = AppServiceLocator.Preferences;
        bool needServiceState = prefs.HighCpuTempAlertEnabled || prefs.HighGpuTempAlertEnabled;
        bool needChargeState = prefs.HighBatteryTempAlertEnabled || prefs.LowBatteryAlertEnabled;
        if (!needServiceState && !needChargeState)
        {
            return;
        }

        DateTime now = DateTime.UtcNow;

        if (needServiceState)
        {
            ServiceStateDto? state = await AppServiceLocator.PipeClient.GetStateAsync(ct);
            if (state is not null)
            {
                if (prefs.HighCpuTempAlertEnabled &&
                    state.CpuTempC.HasValue &&
                    state.CpuTempC.Value >= prefs.HighCpuTempThresholdC &&
                    now - _lastCpuAlertUtc >= AlertCooldown)
                {
                    _lastCpuAlertUtc = now;
                    ShowToast(
                        prefs.GetString("Alert_HighCpuTitle"),
                        string.Format(prefs.GetString("Alert_HighCpuBody"), prefs.FormatTemp(state.CpuTempC.Value)));
                }

                if (prefs.HighGpuTempAlertEnabled &&
                    state.GpuTempC.HasValue &&
                    state.GpuTempC.Value >= prefs.HighGpuTempThresholdC &&
                    now - _lastGpuAlertUtc >= AlertCooldown)
                {
                    _lastGpuAlertUtc = now;
                    ShowToast(
                        prefs.GetString("Alert_HighGpuTitle"),
                        string.Format(prefs.GetString("Alert_HighGpuBody"), prefs.FormatTemp(state.GpuTempC.Value)));
                }
            }
        }

        if (needChargeState)
        {
            ChargeControlStatusDto? charge = await AppServiceLocator.PipeClient.GetChargeStatusAsync(ct);
            if (charge is not null)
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
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }
}
