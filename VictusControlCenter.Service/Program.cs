using System.Security.Principal;
using System.ServiceProcess;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

internal static class Program
{
    private static void Main(string[] args)
    {
        if (args.Any(a => a.Equals("--install-lighting-driver", StringComparison.OrdinalIgnoreCase)))
        {
            RunInstallLightingDriverCli(args);
            return;
        }

        if (args.Any(a => a.Equals("--console", StringComparison.OrdinalIgnoreCase)))
        {
            RunConsoleMode();
            return;
        }

        if (args.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) || a.Equals("-h", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine("VictusControlCenter.Service.exe [--console | --install-lighting-driver [--lighting-device 0|3]]");
            Console.WriteLine("  (no args)                 : Run as Windows Service (LocalSystem)");
            Console.WriteLine("  --console                 : Run interactively in console mode for debugging");
            Console.WriteLine("  --install-lighting-driver : Install and enable OMENLighting VHF driver (requires Administrator)");
            return;
        }

        ServiceBase.Run(new OmenWindowsService());
    }

    private static void RunInstallLightingDriverCli(string[] args)
    {
        bool isAdmin = false;
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            isAdmin = false;
        }

        if (!isAdmin)
        {
            Console.Error.WriteLine("Administrator privileges required to install the OMENLighting driver.");
            Environment.ExitCode = 5;
            return;
        }

        KeyboardLightingType kbType = KeyboardLightingType.Unknown;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--lighting-device", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out int lightingDevice))
            {
                kbType = lightingDevice switch
                {
                    3 => KeyboardLightingType.Rgb,
                    0 => KeyboardLightingType.FourZoneWithNumpad,
                    _ => KeyboardLightingType.Unknown
                };
                break;
            }
        }

        var (success, error) = new DriverManager().InstallOmenLightingDriver(kbType);
        if (success)
        {
            Console.WriteLine("OMENLighting driver installed and enabled.");
            Environment.ExitCode = 0;
        }
        else
        {
            Console.Error.WriteLine(error ?? "Failed to install OMENLighting driver.");
            Environment.ExitCode = 1;
        }
    }

    private static void RunConsoleMode()
    {
        Console.WriteLine($"Starting {OmenWindowsService.DefaultServiceName} in console mode...");
        Console.WriteLine($"Named pipe endpoint: \\\\.\\pipe\\{IpcConstants.PipeName}");

        using var engine = new ThermalAndPowerEngine();
        engine.Start();

        using var pipeServer = new IpcPipeServer(engine);
        pipeServer.Start();

        var caps = engine.GetCapabilities();
        Console.WriteLine($"SystemId={caps.SystemId}, Model={caps.ModelName}, Fans={caps.NumFans}, PolicyVer={caps.ThermalPolicyVersion}");
        Console.WriteLine("Press Ctrl+C to stop.");

        using var exitEvent = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            exitEvent.Set();
        };

        exitEvent.Wait();
        Console.WriteLine("Stopping service...");
    }
}
