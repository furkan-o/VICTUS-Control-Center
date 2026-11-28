using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Manages optional NTFS hardlinks to OMEN Light Studio (LightStudio-ui.exe).
/// </summary>
public sealed class HardlinkService
{
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    public bool IsHardlinkValid(string? linkPath)
        => !string.IsNullOrWhiteSpace(linkPath) && File.Exists(linkPath);

    public bool CreateHardlink(string targetExePath, string hardlinkPath, out string? error)
    {
        error = null;
        try
        {
            if (string.IsNullOrWhiteSpace(targetExePath) || !File.Exists(targetExePath))
            {
                error = $"Target executable not found: {targetExePath}";
                return false;
            }

            if (string.IsNullOrWhiteSpace(hardlinkPath))
            {
                error = "Hardlink path cannot be empty.";
                return false;
            }

            string? dir = Path.GetDirectoryName(hardlinkPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string? backupPath = null;
            if (File.Exists(hardlinkPath))
            {
                if (string.Equals(Path.GetFullPath(targetExePath), Path.GetFullPath(hardlinkPath), StringComparison.OrdinalIgnoreCase))
                {
                    error = "Target and hardlink paths must differ.";
                    return false;
                }

                backupPath = hardlinkPath + $".bak.{Guid.NewGuid():N}";
                File.Move(hardlinkPath, backupPath);
            }

            if (!CreateHardLinkW(hardlinkPath, targetExePath, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                if (backupPath is not null && File.Exists(backupPath))
                {
                    try { File.Move(backupPath, hardlinkPath); } catch { }
                }
                error = $"CreateHardLinkW failed ({err}): {new Win32Exception(err).Message}";
                return false;
            }

            if (backupPath is not null && File.Exists(backupPath))
            {
                try { File.Delete(backupPath); } catch { }
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool Launch(string exePath, out string? error)
    {
        error = null;
        try
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                error = $"Executable not found: {exePath}";
                return false;
            }

            using var _ = Process.Start(new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty
            });
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
