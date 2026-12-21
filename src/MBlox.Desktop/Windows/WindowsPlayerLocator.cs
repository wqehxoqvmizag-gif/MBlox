using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using MBlox.Core.Launch;

namespace MBlox.Desktop.Windows;

internal sealed class WindowsPlayerLocator : IPlayerLocator
{
    // Query the effective per-user protocol association, including Windows UserChoice.
    // The presence of a Versions folder alone doesn't mean ShellExecute can open a link.
    private const uint AssocfIsProtocol = 0x1000;
    private const uint AssocfIgnoreUnknown = 0x400;
    private const uint AssocstrExecutable = 2;

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint str, string association,
        string? extra, [Out] StringBuilder output, ref uint length);

    public PlayerInstallation Find()
    {
        try
        {
            var buffer = new StringBuilder(32768);
            uint length = (uint)buffer.Capacity;
            int hr = AssocQueryStringW(AssocfIsProtocol | AssocfIgnoreUnknown,
                AssocstrExecutable, "roblox", "open", buffer, ref length);
            if (hr == unchecked((int)0x80070005)) // E_ACCESSDENIED
                return new(PlayerStatus.CheckFailed);

            return Inspect(hr == 0 ? buffer.ToString() : null, InstallRoots());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
            or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return new(PlayerStatus.CheckFailed);
        }
    }

    internal static PlayerInstallation Inspect(string? executable, IEnumerable<string> roots)
    {
        var handler = executable?.Trim().Trim('"');
        if (!string.IsNullOrEmpty(handler))
        {
            string name = Path.GetFileName(handler);
            if (!name.Equals("RobloxPlayerBeta.exe", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("RobloxPlayerLauncher.exe", StringComparison.OrdinalIgnoreCase))
                return new(PlayerStatus.DifferentHandler);

            if (!Path.IsPathFullyQualified(handler) || !File.Exists(handler))
                return new(PlayerStatus.RegistrationMissing);

            return new(PlayerStatus.Ready, ReadVersion(handler), handler);
        }

        return new(HasLocalPlayer(roots) ? PlayerStatus.RegistrationMissing : PlayerStatus.NotInstalled);
    }

    internal static IEnumerable<string> InstallRoots()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    }

    private static bool HasLocalPlayer(IEnumerable<string> roots)
    {
        foreach (var root in roots)
        {
            if (root.Length == 0) continue;
            var versions = Path.Combine(root, "Roblox", "Versions");
            if (!Directory.Exists(versions)) continue;

            foreach (var dir in Directory.EnumerateDirectories(versions, "version-*"))
            {
                if (File.Exists(Path.Combine(dir, "RobloxPlayerBeta.exe")) ||
                    File.Exists(Path.Combine(dir, "RobloxPlayerLauncher.exe")))
                    return true;
            }
        }
        return false;
    }

    private static string? ReadVersion(string path)
    {
        try
        {
            return FileVersionInfo.GetVersionInfo(path).FileVersion;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // File version metadata is optional.
            return null;
        }
    }
}
