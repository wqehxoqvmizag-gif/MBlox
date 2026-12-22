using MBlox.Desktop.UI;

namespace MBlox.Tests;

public sealed class ToolStorageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("MBlox-tools-").FullName;

    private string Seed(string name, bool recent = false)
    {
        var file = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, [1, 2, 3]);
        if (!recent) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        return file;
    }

    [Fact]
    public void CleanupPreservesAccountDataAndCountsOnlyRemovedFiles()
    {
        var keep = new[] { "Portal/current", "Portal/history.json", "GameFlags/game.json", "Profiles/profile.json",
            "launcher.json", "Backups/original", "AssetBackups/font", "Sessions/account/Cache/data",
            "GameCache/account/1.json", "GameCache/account/unknown.tmp", "session.log" }
            .Select(name => Seed(name)).Append(Seed("Temp/active.tmp", true)).ToList();
        var stale = Seed($"GameCache/account/1.json.{Guid.NewGuid():N}.tmp");
        Seed("Temp/old.tmp");
        Seed("Cache/nested/data");
        Assert.Equal(3, ToolStorage.CacheSize(_root));
        Assert.Equal((9L, 0), ToolStorage.ClearTemporary(_root, DateTime.UtcNow.AddDays(-1)));
        Assert.False(File.Exists(stale));
        Assert.All(keep, file => Assert.True(File.Exists(file)));
        Assert.Equal((0L, 0), ToolStorage.ClearTemporary(_root, DateTime.UtcNow.AddDays(-1)));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
