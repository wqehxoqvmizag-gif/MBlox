using System.IO;
using System.Text.RegularExpressions;

namespace MBlox.Desktop.UI;

internal static class ToolStorage
{
    // Do not follow junctions out of the selected cache, even through an ancestor.
    private static IEnumerable<FileInfo> Files(string folder)
    {
        var directory = new DirectoryInfo(folder);
        if (!directory.Exists) yield break;
        for (var parent = directory; parent != null; parent = parent.Parent)
            if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint)) yield break;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        };
        foreach (var file in directory.EnumerateFiles("*", options)) yield return file;
    }

    internal static void ClearOldInstallers(string staging, DateTime cutoff)
    {
        try
        {
            foreach (var file in Files(staging))
            {
                var folder = file.Directory!;
                if (file.Name != MBlox.Core.Updates.ReleasePackage.FileName ||
                    !Guid.TryParseExact(folder.Name, "N", out _) ||
                    folder.Parent?.FullName != staging || file.LastWriteTimeUtc >= cutoff) continue;
                try
                {
                    file.Delete();
                    folder.Delete(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static long CacheSize(string? profile)
    {
        if (profile == null) return 0;
        long total = 0;
        foreach (var file in Files(Path.Combine(profile, "Cache")))
        {
            try { total += file.Length; }
            catch (IOException) { } // Chromium may have evicted the file.
        }
        return total;
    }

    internal static (long Bytes, int Skipped) ClearTemporary(string root, DateTime cutoff)
    {
        long bytes = 0;
        int skipped = 0;
        foreach (var area in new[] { "Temp", "Cache", "GameCache" })
        {
            foreach (var file in Files(Path.Combine(root, area)))
            {
                // GameCache also holds favorites and recent games. Only remove abandoned atomic writes.
                if (area == "GameCache" && !Regex.IsMatch(file.Name, @"^[0-9]+\.json\.[a-fA-F0-9]{32}\.tmp$")) continue;
                try
                {
                    if (file.LastWriteTimeUtc >= cutoff) continue;
                    long size = file.Length;
                    file.Delete();
                    bytes += size;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
            }
        }
        return (bytes, skipped);
    }
}
