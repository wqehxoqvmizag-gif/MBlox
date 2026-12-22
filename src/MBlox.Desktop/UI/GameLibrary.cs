using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace MBlox.Desktop.UI;

internal sealed record GameInfo(string Name, long Universe, DateTimeOffset Updated);
internal sealed record GameArt(string? Url, DateTimeOffset Updated);

internal sealed class GameLibrary
{
    public List<string> Favorites { get; set; } = [];
    public List<string> Recent { get; set; } = [];
    public DateTimeOffset FavoritesAt { get; set; }
    public DateTimeOffset RecentAt { get; set; }
    public Dictionary<string, GameInfo> Games { get; set; } = [];
    public Dictionary<string, DateTimeOffset> Missing { get; set; } = [];
    public Dictionary<long, GameArt> Icons { get; set; } = [];
    public Dictionary<long, GameArt> Covers { get; set; } = [];

    private static bool ValidId(string id) => long.TryParse(id, out var value) && value > 0 && value.ToString() == id;
    private static bool ValidImage(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && uri.Host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase)
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0;

    public static GameLibrary Load(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024) return new();
            var data = JsonSerializer.Deserialize<GameLibrary>(File.ReadAllBytes(path));
            if (data is not { Games: not null, Missing: not null, Icons: not null, Covers: not null, Favorites: not null, Recent: not null }
                || data.Games.Any(x => !ValidId(x.Key) || x.Value is not { Name.Length: > 0, Universe: > 0 })
                || data.Favorites.Concat(data.Recent).Any(id => id == null || !data.Games.ContainsKey(id))
                || data.Icons.Values.Concat(data.Covers.Values).Any(x => x == null || x.Url != null && !ValidImage(x.Url)))
                return new();
            return data;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    internal void Save(string path, bool reportFailure = false)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this));
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (!reportFailure && ex is (IOException or UnauthorizedAccessException))
        { RobloxSession.Trace($"GameCache {ex.GetType().Name}"); }
    }

    public string? Image(string id, bool cover)
    {
        if (!Games.TryGetValue(id, out var game)) return null;
        return (cover ? Covers.GetValueOrDefault(game.Universe)?.Url : null) ?? Icons.GetValueOrDefault(game.Universe)?.Url;
    }

    public Place Card(string id, PortalProfile profile) =>
        new(Games[id].Name, id, profile.GameFlags.GetValueOrDefault(id), Favorite: true) { FromRoblox = true };

    public Visit[] Timeline(PortalProfile profile)
    {
        var local = profile.Recent().Select(v =>
        {
            var id = v.Place.Id;
            var name = Games.GetValueOrDefault(id)?.Name ?? (long.TryParse(v.Place.Name, out _) ? "Игра " + id : v.Place.Name);
            var flags = v.Place.FromRoblox ? profile.GameFlags.GetValueOrDefault(id) : v.Place.Flags;
            return v with { Place = v.Place with { Name = name, Flags = flags } };
        });
        return local.Concat(Recent.Select(id => new Visit(default, Card(id, profile))))
            .DistinctBy(x => x.Place.Id).ToArray();
    }

    private static long Number(JsonElement item, string field)
    {
        return item.TryGetProperty(field, out var value) && long.TryParse(value.ToString(), out var number) ? number : 0;
    }

    private static void Collect(Dictionary<string, GameInfo> games, JsonElement items, string kind)
    {
        foreach (var item in items.EnumerateArray())
        {
            var place = kind == "favorite" ? Number(item.GetProperty("rootPlace"), "id")
                : Number(item, kind == "recent" ? "rootPlaceId" : "placeId");
            var universe = Number(item, kind == "favorite" ? "id" : "universeId");
            if (place <= 0 || universe <= 0 || !item.TryGetProperty("name", out var label)
                || label.GetString() is not { Length: > 0 } name) continue;
            games[place.ToString()] = new(name, universe, DateTimeOffset.UtcNow);
        }
    }

    public async Task<(string? Favorites, string? Recent)> UpdateAsync(RobloxSession session, long user,
        PortalProfile profile, string path, HttpClient images, bool force, Action publish, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        bool dirty = false;
        string? favoriteError = null, recentError = null;
        async Task<JsonElement> Get(string url)
        {
            var json = await session.GetGamesAsync(url, token);
            token.ThrowIfCancellationRequested();
            return json;
        }
        string Error(string label, Exception ex)
        {
            token.ThrowIfCancellationRequested();
            var issue = PortalReader.Describe(label, ex);
            RobloxSession.Trace(issue);
            return issue;
        }
        void Merge(Dictionary<string, GameInfo> batch)
        {
            foreach (var pair in batch) Games[pair.Key] = pair.Value;
            dirty = true;
        }

        if (force || now - FavoritesAt >= TimeSpan.FromMinutes(5))
        {
            try
            {
                var batch = new Dictionary<string, GameInfo>();
                var cursors = new HashSet<string>();
                string? cursor = null;
                do
                {
                    var url = $"https://games.roblox.com/v2/users/{user}/favorite/games?accessFilter=All&limit=50&sortOrder=Desc";
                    if (cursor != null) url += "&cursor=" + Uri.EscapeDataString(cursor);
                    var page = await Get(url);
                    Collect(batch, page.GetProperty("data"), "favorite");
                    cursor = page.TryGetProperty("nextPageCursor", out var next) ? next.GetString() : null;
                    if (!string.IsNullOrEmpty(cursor) && (!cursors.Add(cursor) || cursors.Count >= 100))
                        throw new InvalidDataException();
                } while (!string.IsNullOrEmpty(cursor));
                Merge(batch);
                Favorites = batch.Keys.ToList();
                FavoritesAt = now;
            }
            catch (Exception ex) { favoriteError = Error("Избранное", ex); }
        }

        if (force || now - RecentAt >= TimeSpan.FromMinutes(5))
        {
            try
            {
                var result = await Get("https://apis.roblox.com/search-landing-page-api/v1?sessionId=MBlox");
                var batch = new Dictionary<string, GameInfo>();
                foreach (var sort in result.GetProperty("sorts").EnumerateArray())
                    if (sort.TryGetProperty("sortId", out var sortId) && sortId.GetString() == "RecentlyVisited")
                        Collect(batch, sort.GetProperty("games"), "recent");
                Merge(batch);
                Recent = batch.Keys.ToList();
                RecentAt = now;
            }
            catch (Exception ex) { recentError = Error("Недавние", ex); }
        }

        var local = profile.Recent().Select(x => x.Place.Id)
            .Concat(profile.Cards.Where(x => x.Favorite).Select(x => x.Id)).Distinct().ToArray();
        foreach (var ids in local.Where(id => (force || now - Missing.GetValueOrDefault(id) > TimeSpan.FromMinutes(5))
            && (!Games.TryGetValue(id, out var game) || now - game.Updated > TimeSpan.FromDays(1))).Chunk(30))
        {
            try
            {
                var result = await Get("https://games.roblox.com/v1/games/multiget-place-details?placeIds=" + string.Join("&placeIds=", ids));
                var batch = new Dictionary<string, GameInfo>();
                Collect(batch, result, "details");
                foreach (var id in ids)
                    if (!batch.ContainsKey(id)) Missing[id] = now;
                    else Missing.Remove(id);
                Merge(batch);
            }
            catch (Exception ex) { recentError = Error("Названия игр", ex); break; }
        }
        if (dirty) publish();

        async Task Art(bool cover, IEnumerable<string> ids)
        {
            var cache = cover ? Covers : Icons;
            var route = cover ? "games/multiget/thumbnails" : "games/icons";
            var query = cover ? "countPerUniverse=1&defaults=true&size=480x270" : "size=150x150";
            var universes = ids.Where(Games.ContainsKey).Select(id => Games[id].Universe).Distinct()
                .Where(id => !cache.TryGetValue(id, out var old) ||
                    now - old.Updated > (old.Url == null ? TimeSpan.FromMinutes(5) : TimeSpan.FromDays(1)));
            foreach (var group in universes.ToArray().Chunk(25))
            {
                try
                {
                    using var response = await images.GetAsync($"{route}?universeIds={string.Join(",", group)}&{query}&format=Png", token);
                    RobloxSession.Trace($"GET {images.BaseAddress}{route} HTTP {(int)response.StatusCode}");
                    if (!response.IsSuccessStatusCode) break;
                    var json = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(token));
                    token.ThrowIfCancellationRequested();
                    foreach (var item in json.GetProperty("data").EnumerateArray())
                    {
                        var id = Number(item, cover ? "universeId" : "targetId");
                        if (!group.Contains(id)) continue;
                        var image = cover ? item.GetProperty("thumbnails").EnumerateArray().FirstOrDefault() : item;
                        if (image.ValueKind == JsonValueKind.Object && image.TryGetProperty("imageUrl", out var url)
                            && ValidImage(url.GetString())) cache[id] = new(url.GetString(), now);
                    }
                    foreach (var id in group)
                        if (!cache.TryGetValue(id, out var art) || art.Url == null) cache[id] = new(null, now);
                    dirty = true;
                }
                catch (Exception ex) { Error("Обложки", ex); break; }
            }
        }

        await Art(false, Recent.Concat(local).Concat(Favorites));
        if (profile.Covers) await Art(true, Favorites.Concat(profile.Cards.Where(x => x.Favorite).Select(x => x.Id)));
        token.ThrowIfCancellationRequested();
        if (dirty)
        {
            var valid = local.Concat(Favorites).Concat(Recent).ToHashSet();
            Games = Games.Where(x => valid.Contains(x.Key)).ToDictionary();
            Missing = Missing.Where(x => valid.Contains(x.Key)).ToDictionary();
            var universes = Games.Values.Select(g => g.Universe).ToHashSet();
            Icons = Icons.Where(x => universes.Contains(x.Key)).ToDictionary();
            Covers = Covers.Where(x => universes.Contains(x.Key)).ToDictionary();
            Save(path);
        }
        return (favoriteError, recentError);
    }
}
