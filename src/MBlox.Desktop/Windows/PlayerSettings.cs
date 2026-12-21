using System.Diagnostics;
using System.IO;
using MBlox.Core.FastFlags;
using MBlox.Core.Launch;

namespace MBlox.Desktop.Windows;

internal static class PlayerSettings
{
    public static string Resolve(PlayerInstallation player) =>
        Resolve(player, WindowsPlayerLocator.InstallRoots());

    internal static string Resolve(PlayerInstallation player, IEnumerable<string> roots)
    {
        // Only patch a real Player version. Never accept a destination from profile JSON.
        if (player.Path != null && File.Exists(player.Path))
        {
            var version = new FileInfo(player.Path).Directory;
            if (version != null && version.Name.StartsWith("version-", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(version.FullName, "RobloxPlayerBeta.exe")))
            {
                foreach (string root in roots.Where(r => !string.IsNullOrEmpty(r)))
                {
                    var roblox = Path.Combine(root, "Roblox");
                    var versions = Path.Combine(roblox, "Versions");
                    if (string.Equals(version.Parent?.FullName, versions, StringComparison.OrdinalIgnoreCase)
                        && !IsLink(roblox) && !IsLink(versions) && !IsLink(version.FullName))
                        return version.FullName;
                }
            }
        }
        throw new FlagException("Папка текущей версии Player не подтверждена. Доступен запуск без изменений.");
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    public static bool IsRunning()
    {
        try
        {
            var players = Process.GetProcessesByName("RobloxPlayerBeta");
            foreach (var process in players) process.Dispose();
            return players.Length > 0;
        }
        catch (InvalidOperationException)
        {
            throw new FlagException("Не удалось проверить, закрыт ли Player. Настройки не изменены.");
        }
    }
}
