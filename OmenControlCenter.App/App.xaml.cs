using Microsoft.UI.Xaml;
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
        MainWindow window = new();
        CurrentMainWindow = window;
        if (window.Content is FrameworkElement root)
        {
            AppServiceLocator.Preferences.ApplyTheme(root);
        }
        window.Activate();
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        e.Handled = true;
    }
}
