using System.Text.Json;
using System.Text.Json.Serialization;
using MBlox.Core.Launch;

namespace MBlox.Desktop.UI;

internal sealed record PortalItem(long Id, string Name, string Detail, bool Online = false)
{
    public string? Username { get; init; }
    public bool InGame { get; init; }
    [JsonIgnore] public LaunchTarget? Destination { get; init; }
    public bool CanJoin => Destination != null;
}

internal sealed record PublicServer(Guid Id, int Playing, int MaxPlayers, int? Ping)
{
    public bool Available => Playing < MaxPlayers;

    public static IEnumerable<PublicServer> Parse(JsonElement response)
    {
        foreach (var row in response.GetProperty("data").EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var key)
                || !Guid.TryParseExact(key.ToString(), "D", out var id) || id == Guid.Empty
                || !row.TryGetProperty("playing", out var players) || !int.TryParse(players.ToString(), out int count)
                || !row.TryGetProperty("maxPlayers", out var capacity) || !int.TryParse(capacity.ToString(), out int max)
                || count < 0 || max <= 0 || count > max) continue;
            int? ping = row.TryGetProperty("ping", out var latency) && int.TryParse(latency.ToString(), out int ms)
                && ms >= 0 ? ms : null;
            yield return new(id, count, max, ping);
        }
    }

    public static PublicServer? BestPing(IEnumerable<PublicServer> rows) =>
        rows.Where(x => x.Available && x.Ping.HasValue).MinBy(x => x.Ping);
    public static PublicServer? LowPop(IEnumerable<PublicServer> rows) =>
        rows.Where(x => x.Available && x.Playing > 0).MinBy(x => x.Playing);
}

internal sealed record SessionData(string State, string? Account, PortalItem[] Items, long Avatar = 0, string? Issue = null, long UserId = 0)
{
    public static IEnumerable<PortalItem> Friends(JsonElement users, JsonElement? presence)
    {
        var statuses = presence?.GetProperty("userPresences").EnumerateArray()
            .ToDictionary(x => x.GetProperty("userId").GetInt64());
        foreach (var user in users.GetProperty("data").EnumerateArray())
        {
            long id = user.GetProperty("id").GetInt64();
            int type = -1;
            string? game = null;
            LaunchTarget? destination = null;
            if (statuses != null && statuses.TryGetValue(id, out var status))
            {
                type = status.GetProperty("userPresenceType").GetInt32();
                if (status.TryGetProperty("lastLocation", out var location)) game = location.GetString();
                if (type == 2 && status.TryGetProperty("placeId", out var place)
                    && place.ValueKind == JsonValueKind.Number && place.TryGetInt64(out long placeId)
                    && status.TryGetProperty("gameId", out var job) && job.ValueKind == JsonValueKind.String)
                    LaunchTarget.TryParse($"{placeId}:{job.GetString()}", out destination, out _);
            }
            yield return new PortalItem(id, user.GetProperty("displayName").GetString()!, type switch
            {
                0 => "Не в сети", 1 => "В сети", 2 => string.IsNullOrWhiteSpace(game) ? "В игре" : game,
                3 => "В Studio", 4 => "Невидимка", _ => "Статус недоступен"
            }, type is 1 or 2 or 3)
            {
                Username = user.TryGetProperty("name", out var nick) ? nick.GetString() : null,
                InGame = type == 2, Destination = destination
            };
        }
    }
}

internal sealed record PortalAction(int Revision, string Action, int Index = -1, string? Query = null)
{
    public static PortalAction? Parse(string json, int revision)
    {
        if (json.Length > 2048) return null;
        try
        {
            var action = JsonSerializer.Deserialize<PortalAction>(json);
            return action?.Revision == revision && action.Query?.Length is not > 80 ? action : null;
        }
        catch (JsonException) { return null; }
    }
}
