using System.ServiceProcess;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

internal static class Program
{
    private static void Main(string[] args)
    {
        if (args.Any(a => a.Equals("--console", StringComparison.OrdinalIgnoreCase)))
        {
            RunConsoleMode();
            return;
        }

        if (args.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) || a.Equals("-h", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine("VictusControlCenter.Service.exe [--console]");
            Console.WriteLine("  (no args) : Run as Windows Service (LocalSystem)");
            Console.WriteLine("  --console : Run interactively in console mode for debugging");
            return;
        }

        ServiceBase.Run(new OmenWindowsService());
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
