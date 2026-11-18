using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using VictusControlCenter.App.Services;

namespace VictusControlCenter.App;

public partial class App : Application
{
    public const string OmenKeyActivateEventName = @"Global\VictusControlCenter_OmenKeyActivate";
    private const string SingleInstanceKey = "VictusControlCenter_MainInstance";

    private CancellationTokenSource? _activationListenerCts;

    public static MainWindow? CurrentMainWindow { get; private set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (TryRedirectToExistingInstance())
        {
            Exit();
            return;
        }

        bool startInTray = IsStartupOrTrayLaunch();
        if (startInTray && !AppServiceLocator.Preferences.ShowTrayIcon)
        {
            AppServiceLocator.Preferences.ShowTrayIcon = true;
        }

        MainWindow window = new();
        CurrentMainWindow = window;
        window.Closed += OnMainWindowClosed;
        if (window.Content is FrameworkElement root)
        {
            AppServiceLocator.Preferences.ApplyTheme(root);
        }

        StartOmenKeyActivationListener(window);
        AppServiceLocator.DisplayRefreshRate.Start();
        AppServiceLocator.KeyboardBacklightTimeout.Start();
        AppServiceLocator.AlertMonitor.Start();
        AppServiceLocator.WinKeyLock.Start(window.DispatcherQueue);

        if (startInTray)
        {
            window.HideToTray();
        }
        else
        {
            window.Activate();
        }
    }

    private static bool TryRedirectToExistingInstance()
    {
        try
        {
            AppActivationArguments activatedArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
            AppInstance mainInstance = AppInstance.FindOrRegisterForKey(SingleInstanceKey);
            if (!mainInstance.IsCurrent)
            {
                mainInstance.RedirectActivationToAsync(activatedArgs).AsTask().GetAwaiter().GetResult();
                return true;
            }

            mainInstance.Activated += OnMainInstanceActivated;
        }
        catch
        {
            // Continue normal launch if AppInstance registration is unavailable.
        }

        return false;
    }

    private static void OnMainInstanceActivated(object? sender, AppActivationArguments e)
    {
        MainWindow? window = CurrentMainWindow;
        window?.DispatcherQueue.TryEnqueue(window.RestoreFromTray);
    }

    private void StartOmenKeyActivationListener(MainWindow window)
    {
        _activationListenerCts?.Cancel();
        _activationListenerCts?.Dispose();
        _activationListenerCts = new CancellationTokenSource();
        CancellationToken ct = _activationListenerCts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                EventWaitHandle? activateEvent = null;
                try
                {
                    if (!EventWaitHandle.TryOpenExisting(OmenKeyActivateEventName, out activateEvent))
                    {
                        await Task.Delay(3000, ct);
                        continue;
                    }

                    WaitHandle[] handles = [activateEvent, ct.WaitHandle];
                    while (!ct.IsCancellationRequested)
                    {
                        int signaled = WaitHandle.WaitAny(handles);
                        if (signaled == 1)
                        {
                            break;
                        }

                        if (signaled == 0)
                        {
                            window.DispatcherQueue.TryEnqueue(window.RestoreFromTray);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try
                    {
                        await Task.Delay(3000, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
                finally
                {
                    activateEvent?.Dispose();
                }
            }
        }, ct);
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        _activationListenerCts?.Cancel();
        _activationListenerCts?.Dispose();
        _activationListenerCts = null;

        AppServiceLocator.DisplayRefreshRate.Dispose();
        AppServiceLocator.KeyboardBacklightTimeout.Dispose();
        AppServiceLocator.AlertMonitor.Dispose();
        AppServiceLocator.WinKeyLock.Dispose();
    }

    private static bool IsStartupOrTrayLaunch()
    {
        try
        {
            AppActivationArguments activatedArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activatedArgs.Kind == ExtendedActivationKind.StartupTask)
            {
                return true;
            }
        }
        catch
        {
            // Fallback to CLI argument check below.
        }

        return Environment.GetCommandLineArgs().Any(a =>
            a.Equals("--tray", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--startup", StringComparison.OrdinalIgnoreCase));
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        e.Handled = true;
    }
}
