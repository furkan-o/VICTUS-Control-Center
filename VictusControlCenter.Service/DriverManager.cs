using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

/// <summary>
/// Manages OMENLighting VHF driver installation, registry LightingDevice type, and system reboot.
/// </summary>
public sealed partial class DriverManager
{
    private const string OmenLightingServiceName = "OMENLighting";
    private const string OmenLightingRegistrySubKey = @"SYSTEM\CurrentControlSet\Services\OMENLighting";
    private const string OmenLightingParamsSubKey = @"SYSTEM\CurrentControlSet\Services\OMENLighting\Parameters";

    [GeneratedRegex(@"(?:^|\r?\n)[^\r\n:]+:\s*(oem\d+\.inf)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PublishedNameRegex();

    public bool IsOmenLightingDriverInstalled()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(OmenLightingRegistrySubKey);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    public (bool Success, string? Error) InstallOmenLightingDriver(KeyboardLightingType keyboardType)
    {
        try
        {
            string? infPath = FindOmenLightingInf();
            if (infPath is null)
            {
                return (false, "OMENLighting.inf was not found under Drivers\\OMENLighting.");
            }

            string driverDir = Path.GetDirectoryName(infPath)!;
            int lightingDeviceValue = DetermineLightingDeviceValue(driverDir, keyboardType);

            // Persist LightingDevice.txt alongside INF for compatibility with OMENLightingInstall.exe.
            try
            {
                File.WriteAllText(Path.Combine(driverDir, "LightingDevice.txt"), lightingDeviceValue.ToString());
            }
            catch
            {
                // Non-fatal if install directory is read-only.
            }

            RemoveExistingPublishedInfs();

            // Pre-populate LightingDevice parameter before /install starts ROOT\OMENLighting\0.
            using (RegistryKey preParamsKey = Registry.LocalMachine.CreateSubKey(OmenLightingParamsSubKey, writable: true))
            {
                preParamsKey.SetValue("LightingDevice", lightingDeviceValue, RegistryValueKind.DWord);
            }

            var (addExit, addOut, addErr) = RunProcess("pnputil.exe", $"/add-driver \"{infPath}\" /install");
            // pnputil returns 0 on success or 3010 (ERROR_SUCCESS_REBOOT_REQUIRED).
            if (addExit != 0 && addExit != 3010)
            {
                string detail = string.IsNullOrWhiteSpace(addErr) ? addOut : addErr;
                return (false, $"pnputil /add-driver failed (exit {addExit}): {detail.Trim()}");
            }

            using (RegistryKey paramsKey = Registry.LocalMachine.CreateSubKey(OmenLightingParamsSubKey, writable: true))
            {
                paramsKey.SetValue("LightingDevice", lightingDeviceValue, RegistryValueKind.DWord);
            }

            // Rebind/restart device node so driver picks up the configured LightingDevice parameter.
            RunProcess("pnputil.exe", "/restart-device \"ROOT\\OMENLighting\\0\"");
            RunProcess("sc.exe", $"start {OmenLightingServiceName}");

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"Failed to install OMENLighting driver: {ex.Message}");
        }
    }

    public (bool Success, string? Error) RebootSystem()
    {
        try
        {
            var (exitCode, stdout, stderr) = RunProcess(
                "shutdown.exe",
                "/r /t 3 /c \"OMEN Control Center GPU MUX mode change requires a restart.\"");
            if (exitCode != 0)
            {
                string msg = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                return (false, $"shutdown.exe failed (exit {exitCode}): {msg.Trim()}");
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"Failed to initiate reboot: {ex.Message}");
        }
    }

    private static int DetermineLightingDeviceValue(string driverDir, KeyboardLightingType keyboardType)
    {
        // 0 = FourZone (standard Victus/OMEN 4-zone), 3 = FourZoneAni / RGB variant.
        if (keyboardType != KeyboardLightingType.Unknown)
        {
            return keyboardType == KeyboardLightingType.Rgb ? 3 : 0;
        }

        string txtPath = Path.Combine(driverDir, "LightingDevice.txt");
        if (File.Exists(txtPath))
        {
            string raw = File.ReadAllText(txtPath).Trim();
            if (int.TryParse(raw, out int parsed) && parsed >= 0 && parsed <= 3)
            {
                return parsed;
            }
        }

        return 0;
    }

    private static void RemoveExistingPublishedInfs()
    {
        var (exitCode, stdout, _) = RunProcess("pnputil.exe", "/enum-drivers /class HIDClass");
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return;
        }

        string[] blocks = stdout.Split(["\r\n\r\n", "\n\n"], StringSplitOptions.RemoveEmptyEntries);
        foreach (string block in blocks)
        {
            if (!block.Contains("omenlighting.inf", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Match m = PublishedNameRegex().Match(block);
            if (m.Success)
            {
                string oemInf = m.Groups[1].Value;
                RunProcess("pnputil.exe", $"/delete-driver {oemInf} /uninstall /force");
            }
        }
    }

    private static string? FindOmenLightingInf()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "Drivers", "OMENLighting", "OMENLighting.inf"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Drivers", "OMENLighting", "OMENLighting.inf"))
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(string fileName, string arguments)
    {
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        proc.Start();
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(30000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, string.Empty, $"{fileName} timed out after 30 seconds.");
        }

        Task.WaitAll(new Task[] { outTask, errTask }, 5000);
        return (proc.ExitCode, outTask.IsCompletedSuccessfully ? outTask.Result : string.Empty, errTask.IsCompletedSuccessfully ? errTask.Result : string.Empty);
    }
}
