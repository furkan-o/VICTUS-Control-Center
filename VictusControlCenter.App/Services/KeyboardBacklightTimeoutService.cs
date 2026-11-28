using System.Runtime.InteropServices;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Pauses 4-zone / Dynamic Lighting keyboard backlighting after user inactivity and restores it on input.
/// </summary>
public sealed class KeyboardBacklightTimeoutService : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    private CancellationTokenSource? _cts;
    private bool _timedOutOff;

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
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CheckIdleAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep idle monitor resilient across transient IPC errors.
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

    private async Task CheckIdleAsync(CancellationToken ct)
    {
        int timeoutSeconds = AppServiceLocator.Preferences.KeyboardBacklightTimeoutSeconds;
        if (timeoutSeconds <= 0)
        {
            if (_timedOutOff)
            {
                await RestoreBacklightAsync(ct);
            }
            return;
        }

        double idleSeconds = GetIdleSeconds();
        if (idleSeconds >= timeoutSeconds)
        {
            if (_timedOutOff)
            {
                return;
            }

            AppServiceLocator.LightingService.SetIdlePaused(true);
            var (ok, _) = await AppServiceLocator.PipeClient.SetLightingIdlePauseAsync(true, ct);
            if (ok || AppServiceLocator.LightingService.HasActiveEffect)
            {
                _timedOutOff = true;
            }
            else
            {
                AppServiceLocator.LightingService.SetIdlePaused(false);
            }
        }
        else if (_timedOutOff)
        {
            await RestoreBacklightAsync(ct);
        }
    }

    private async Task RestoreBacklightAsync(CancellationToken ct)
    {
        _timedOutOff = false;
        AppServiceLocator.LightingService.SetIdlePaused(false);
        await AppServiceLocator.PipeClient.SetLightingIdlePauseAsync(false, ct);
    }

    private static double GetIdleSeconds()
    {
        var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref lii))
        {
            return 0;
        }

        uint tickCount = unchecked((uint)Environment.TickCount);
        uint elapsedMs = unchecked(tickCount - lii.dwTime);
        return elapsedMs / 1000.0;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        if (_timedOutOff)
        {
            _timedOutOff = false;
            AppServiceLocator.LightingService.SetIdlePaused(false);
            _ = Task.Run(async () =>
            {
                try
                {
                    using var restoreCts = new CancellationTokenSource(500);
                    await AppServiceLocator.PipeClient.SetLightingIdlePauseAsync(false, restoreCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort restore on shutdown.
                }
            });
        }
    }
}
