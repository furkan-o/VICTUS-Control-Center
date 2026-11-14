using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using OmenControlCenter.App.Services;

namespace OmenControlCenter.App;

public partial class App : Application
{
    public static MainWindow? CurrentMainWindow { get; private set; }

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        bool startInTray = IsStartupOrTrayLaunch();
        if (startInTray && !AppServiceLocator.Preferences.ShowTrayIcon)
        {
            AppServiceLocator.Preferences.ShowTrayIcon = true;
        }

        MainWindow window = new();
        CurrentMainWindow = window;
        if (window.Content is FrameworkElement root)
        {
            AppServiceLocator.Preferences.ApplyTheme(root);
        }

        if (startInTray)
        {
            window.HideToTray();
        }
        else
        {
            window.Activate();
        }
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
