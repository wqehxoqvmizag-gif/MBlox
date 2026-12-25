using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MBlox.Core.FastFlags;

namespace MBlox.Core.Sessions;

/// <summary>A locally observed game interval. No server, account, launch URI or authentication data is stored.</summary>
public sealed record GameSession(long PlaceId, string Name, DateTimeOffset StartedUtc, DateTimeOffset EndedUtc)
{
    [JsonIgnore]
    public TimeSpan Duration => EndedUtc - StartedUtc;

    private static readonly Regex InstanceId = new(
        @"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string FallbackName(long placeId) => "Roblox " + placeId.ToString(CultureInfo.InvariantCulture);

    private static string SafeName(long placeId, string? name)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 80 ||
            name.Contains("://", StringComparison.Ordinal) ||
            name.Contains("roblox-player:", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("gameInstanceId", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("jobId=", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("privateServer", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("accessCode", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("gameinfo:", StringComparison.OrdinalIgnoreCase) ||
            InstanceId.IsMatch(name))
            return FallbackName(placeId);
        return new string(name.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
    }

    public static GameSession? Create(long placeId, string? name, DateTimeOffset started, DateTimeOffset ended)
    {
        if (placeId <= 0 || started < DateTimeOffset.UnixEpoch || ended <= started ||
            ended - started > TimeSpan.FromDays(365))
            return null;

        var title = SafeName(placeId, name);
        return new(placeId, title.Length > 0 ? title : FallbackName(placeId), started.ToUniversalTime(), ended.ToUniversalTime());
    }

    internal static IEnumerable<GameSession> Normalize(IEnumerable<GameSession?> rows) => rows
        .Select(row => row == null ? null : Create(row.PlaceId, row.Name, row.StartedUtc, row.EndedUtc))
        .OfType<GameSession>()
        .OrderByDescending(row => row.EndedUtc)
        .ThenByDescending(row => row.StartedUtc)
        .ThenBy(row => row.PlaceId)
        .DistinctBy(row => (row.PlaceId, row.StartedUtc));
}

/// <summary>Separate bounded history file; updates contain observed time only, including checkpoints.</summary>
public sealed class GameSessionStore(string path)
{
    public const int RetainedSessions = 2000;
    private const int MaxFileBytes = 2 * 1024 * 1024;
    private static readonly object Gate = new();
    private readonly string _path = Path.GetFullPath(path);

    public IReadOnlyList<GameSession> Read()
    {
        lock (Gate) return Decode(ReadBytes());
    }

    /// <summary>
    /// Upsert a confirmed interval by place and UTC start. Same/older checkpoints are ignored;
    /// a later observed end extends exactly one row. The caller must not pass an unconfirmed launch.
    /// </summary>
    public bool Record(long placeId, string? name, DateTimeOffset started, DateTimeOffset ended)
    {
        var next = GameSession.Create(placeId, name, started, ended);
        if (next == null) return false;

        lock (Gate)
        {
            var bytes = ReadBytes();
            var rows = Decode(bytes);
            var prior = rows.FirstOrDefault(row => row.PlaceId == next.PlaceId && row.StartedUtc == next.StartedUtc);
            if (prior != null)
            {
                if (prior.EndedUtc >= next.EndedUtc) return false;
                if (next.Name == GameSession.FallbackName(placeId)) next = next with { Name = prior.Name };
            }

            var data = GameSession.Normalize(new[] { next }.Concat(rows)).Take(RetainedSessions).ToArray();
            if (!data.Contains(next)) return false;
            var serialized = JsonSerializer.SerializeToUtf8Bytes(data);
            if (serialized.Length > MaxFileBytes)
                throw new IOException("Session history exceeds its safe size limit.");
            try { AtomicFile.Replace(_path, bytes, serialized); }
            catch (FlagException ex) { throw new IOException("Session history changed or cannot be saved safely.", ex); }
            return true;
        }
    }

    private byte[]? ReadBytes()
    {
        try
        {
            AtomicFile.RejectLink(Path.GetDirectoryName(_path)!);
            return AtomicFile.Read(_path, MaxFileBytes);
        }
        catch (FlagException ex) { throw new IOException("Session history cannot be read safely.", ex); }
    }

    private static GameSession[] Decode(byte[]? bytes)
    {
        if (bytes == null) return [];
        try
        {
            var rows = JsonSerializer.Deserialize<GameSession?[]>(bytes) ??
                throw new InvalidDataException("Session history must contain an array.");
            return GameSession.Normalize(rows).Take(RetainedSessions).ToArray();
        }
        catch (JsonException ex)
        {
            // Do not replace malformed local history with an empty file.
            throw new InvalidDataException("Session history is not valid JSON.", ex);
        }
    }
}
