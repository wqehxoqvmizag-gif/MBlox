using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MBlox.Core.Launch;

namespace MBlox.Core.FastFlags;

/// <summary>Local, version-scoped settings transactions. Only the trusted Player
/// resolver determines the destination. Backups cannot redirect a write.</summary>
public sealed class FastFlagStore(string backupRoot, Func<PlayerInstallation, string> resolveDirectory,
    Func<bool> isPlayerRunning)
{
    private sealed record Backup(string Destination, string? Version, string AppliedHash, string OriginalHash, byte[]? Original);

    private static string Digest(byte[]? bytes) =>
        bytes == null ? "absent" : Convert.ToHexString(SHA256.HashData(bytes));

    private string Folder(string path) => Path.Combine(backupRoot, Digest(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
    private string BackupPath(string path, string? version, byte[] applied) =>
        Path.Combine(Folder(path), Digest(Encoding.UTF8.GetBytes($"{version}|{Digest(applied)}")) + ".json");

    private string Target(PlayerInstallation player)
    {
        if (player.Status != PlayerStatus.Ready)
            throw new FlagException("Сначала установите Roblox Player и повторите проверку.");
        string directory = resolveDirectory(player);
        AtomicFile.RejectLink(directory);
        string settings = Path.Combine(directory, "ClientSettings");
        AtomicFile.RejectLink(settings);
        return Path.Combine(settings, "ClientAppSettings.json");
    }

    public SettingsSnapshot Open(PlayerInstallation player)
    {
        string path = Target(player);
        byte[]? current = AtomicFile.Read(path);
        var backup = LoadBackup(path, player.Version, current);
        var original = backup == null ? current : backup.Original;
        return new SettingsSnapshot(path, player.Version, current, original, backup != null);
    }

    private Backup? LoadBackup(string path, string? version, byte[]? current)
    {
        if (current == null) return null;
        AtomicFile.RejectLink(backupRoot);
        AtomicFile.RejectLink(Folder(path));
        var json = AtomicFile.Read(BackupPath(path, version, current), 2 * 1024 * 1024);
        if (json == null) return null;
        try
        {
            var record = JsonSerializer.Deserialize<Backup>(json);
            if (record != null && record.Destination == path && record.Version == version && record.AppliedHash == Digest(current)
                && record.OriginalHash == Digest(record.Original))
            {
                return record;
            }
        }
        catch (JsonException) { }
        throw new FlagException("Резервная копия повреждена. Исходный файл оставлен без изменений.");
    }

    private FileStream Lock(string path)
    {
        AtomicFile.RejectLink(backupRoot);
        var folder = Folder(path);
        AtomicFile.RejectLink(folder);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, ".lock");
        AtomicFile.RejectLink(file);
        return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private string CheckDestination(PlayerInstallation player, SettingsSnapshot snapshot)
    {
        string path = Target(player);
        if (path != snapshot.Path || player.Version != snapshot.Version)
            throw new FlagException("Версия или путь Player изменились. Проверьте разницу заново.");
        return path;
    }

    private void RequireClosed()
    {
        if (isPlayerRunning()) throw new FlagException("Закройте Roblox Player перед изменением FastFlags.");
    }

    public void Apply(PlayerInstallation player, FlagPlan plan)
    {
        var snapshot = plan.Snapshot;
        string path = CheckDestination(player, snapshot);
        if (plan.Changes.Count == 0)
        {
            if (!AtomicFile.Same(snapshot.Current, AtomicFile.Read(path))) throw new FlagException(AtomicFile.Conflict);
            return;
        }

        RequireClosed();
        using var guard = Lock(path);
        if (!AtomicFile.Same(snapshot.Current, AtomicFile.Read(path))) throw new FlagException(AtomicFile.Conflict);

        // Write ahead of the settings swap. A crash on either side leaves the
        // matching recovery data for the exact bytes that are actually on disk.
        byte[] result = plan.Result!;
        string backupPath = BackupPath(path, player.Version, result);
        var backup = new Backup(path, player.Version, Digest(result), Digest(snapshot.Original), snapshot.Original);
        var encoded = JsonSerializer.SerializeToUtf8Bytes(backup);
        var existing = AtomicFile.Read(backupPath, 2 * 1024 * 1024);
        if (!AtomicFile.Same(encoded, existing))
            AtomicFile.Replace(backupPath, existing, encoded);
        RequireClosed();
        AtomicFile.Replace(path, snapshot.Current, result);
    }

    // Manual restore goes to the pre-MBlox baseline, even after switching profiles.
    public void Restore(PlayerInstallation player, SettingsSnapshot snapshot)
    {
        string path = CheckDestination(player, snapshot);
        RequireClosed();
        using var guard = Lock(path);
        if (!snapshot.CanRestore || !AtomicFile.Same(snapshot.Current, AtomicFile.Read(path)))
            throw new FlagException(AtomicFile.Conflict);
        var backup = LoadBackup(path, player.Version, snapshot.Current);
        if (backup == null || !AtomicFile.Same(backup.Original, snapshot.Original))
            throw new FlagException("Не найдена подходящая резервная копия. Файл не изменён.");
        AtomicFile.Replace(path, snapshot.Current, backup.Original);
    }

    // A failed handoff rolls back only this attempt, preserving any earlier profile.
    public void UndoFailedLaunch(PlayerInstallation player, FlagPlan plan)
    {
        if (plan.Changes.Count == 0) return;
        string path = CheckDestination(player, plan.Snapshot);
        RequireClosed();
        using var guard = Lock(path);
        AtomicFile.Replace(path, plan.Result, plan.Snapshot.Current);
    }
}
