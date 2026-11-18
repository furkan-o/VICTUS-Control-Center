using System.Runtime.InteropServices;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Automatically turns off 4-zone keyboard backlighting after user inactivity and restores it on input.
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
    private int _savedBrightness = 100;
    private List<uint> _savedColors = [];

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

            ServiceStateDto? state = await AppServiceLocator.PipeClient.GetStateAsync(ct);
            if (state is null || !state.FourZoneEnabled)
            {
                return;
            }

            _savedBrightness = state.FourZoneBrightness;
            _savedColors = [.. state.FourZoneColors];

            var (ok, _) = await AppServiceLocator.PipeClient.SetFourZoneLightingAsync(new SetFourZoneLightingRequest
            {
                Enabled = false,
                Brightness = _savedBrightness,
                ZoneColors = _savedColors
            }, ct);

            if (ok)
            {
                _timedOutOff = true;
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
        await AppServiceLocator.PipeClient.SetFourZoneLightingAsync(new SetFourZoneLightingRequest
        {
            Enabled = true,
            Brightness = _savedBrightness,
            ZoneColors = _savedColors
        }, ct);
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
    }
}
