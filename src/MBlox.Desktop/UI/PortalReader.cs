using System.IO;
using System.Text.Json;

namespace MBlox.Desktop.UI;

internal sealed class PortalHttpException(int statusCode, int retryAfterSeconds = 0) : IOException
{
    internal int RetryAfterSeconds { get; } = retryAfterSeconds;
    internal int StatusCode { get; } = statusCode;

    internal static int RetrySeconds(string? header, DateTimeOffset now)
    {
        if (!System.Net.Http.Headers.RetryConditionHeaderValue.TryParse(header, out var value)) return 60;
        var delay = value.Delta ?? (value.Date!.Value - now);
        return (int)Math.Clamp(Math.Ceiling(delay.TotalSeconds), 1, int.MaxValue);
    }
}

internal sealed class PortalNetworkException(string status) : IOException
{
    // Only WebView2 enum names are accepted. Never copy a URL or an exception message to the UI.
    internal string Reason { get; } = status switch
    {
        "HostNameNotResolved" => "DNS error · не удалось определить адрес сервера (HostNameNotResolved)",
        "Timeout" => "Timeout · WebView2 не дождался ответа",
        "ValidProxyAuthenticationRequired" => "Прокси требует входа (ValidProxyAuthenticationRequired)",
        "CannotConnect" => "Не удалось подключиться (CannotConnect)",
        "Disconnected" => "Соединение прервано (Disconnected)",
        "ServerUnreachable" => "Сервер недоступен (ServerUnreachable)",
        "ConnectionReset" => "Сервер сбросил соединение (ConnectionReset)",
        "ConnectionAborted" => "Подключение прервано (ConnectionAborted)",
        "RedirectFailed" => "Перенаправление отклонено (RedirectFailed)",
        _ => "Ошибка сети WebView2"
    };
}

internal sealed class ApiLimits
{
    private readonly Dictionary<string, DateTimeOffset> _until = [];
    public void Record(string host, int seconds, DateTimeOffset now)
    {
        if (host is not ("presence.roblox.com" or "games.roblox.com" or "apis.roblox.com")) return;
        _until[host] = now.AddSeconds(seconds > 0 ? seconds : 60);
    }

    public int Remaining(string host, DateTimeOffset now) =>
        (int)Math.Max(0, Math.Ceiling((_until.GetValueOrDefault(host) - now).TotalSeconds));

    public string Summary(DateTimeOffset now) => string.Join(" · ", _until.Keys
        .Where(host => Remaining(host, now) > 0)
        .Select(host => $"{(host == "apis.roblox.com" ? "games" : host.Split('.')[0])} {Remaining(host, now)}s"));
}

internal sealed class PortalReader(Func<string, object?, CancellationToken, Task<JsonElement>> request, Action<string>? trace = null, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string,(DateTimeOffset Until, JsonElement Data)> _friendNames = [];
    private readonly Dictionary<string, (DateTimeOffset Until, JsonElement Data)> _presence = [];
    internal void ResetNames()
    {
        _friendNames.Clear();
        _presence.Clear();
    }

    private async Task<JsonElement> PresenceAsync(long account, long[] ids, CancellationToken token, bool force = false)
    {
        var key = account + "/" + string.Join(",", ids);
        if (force) _presence.Remove(key);
        if (_presence.TryGetValue(key, out var saved) && saved.Until > _clock.GetUtcNow())
            return saved.Data;
        var result = await request("https://presence.roblox.com/v1/presence/users", new { userIds = ids }, token);
        token.ThrowIfCancellationRequested();
        if (result.GetProperty("userPresences").ValueKind != JsonValueKind.Array) throw new InvalidDataException();
        if (_presence.Count >= 48) _presence.Clear();
        _presence[key] = (_clock.GetUtcNow().AddSeconds(45), result);
        return result;
    }

    internal async Task<PortalItem?> FindUserAsync(long account, string query, bool force, CancellationToken token)
    {
        query = query.Trim().TrimStart('@');
        if (query.Length is 0 or > 20 || query.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) return null;
        JsonElement users;
        if (query.All(char.IsAsciiDigit))
        {
            if (!long.TryParse(query, out long userId) || userId <= 0) return null;
            users = await request("https://users.roblox.com/v1/users", new { userIds = new[] { userId }, excludeBannedUsers = true }, token);
        }
        else
            users = await request("https://users.roblox.com/v1/usernames/users", new { usernames = new[] { query }, excludeBannedUsers = true }, token);
        var user = SessionData.Friends(users, null).FirstOrDefault();
        if (user == null || user.Id <= 0) return null;
        try
        {
            var presence = await PresenceAsync(account, [user.Id], token, force);
            return SessionData.Friends(users, presence).First();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            return user;
        }
    }

    // This is the account's own explicitly shared in-game destination. No lookup by name,
    // other player, thumbnails or server tokens, and no cached session after the game changes.
    internal async Task<PortalItem?> SelfPresenceAsync(long account, CancellationToken token)
    {
        if (account <= 0) return null;
        var presence = await PresenceAsync(account, [account], token, force: true);
        foreach (var row in presence.GetProperty("userPresences").EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("userId", out var user) || user.ValueKind != JsonValueKind.Number ||
                !user.TryGetInt64(out var id) || id != account ||
                !row.TryGetProperty("userPresenceType", out var type) || type.ValueKind != JsonValueKind.Number ||
                !type.TryGetInt32(out var status) || status != 2 ||
                !row.TryGetProperty("placeId", out var place) || place.ValueKind != JsonValueKind.Number ||
                !place.TryGetInt64(out var placeId) || placeId <= 0 ||
                !row.TryGetProperty("gameId", out var job) || job.ValueKind != JsonValueKind.String ||
                !MBlox.Core.Launch.LaunchTarget.TryParse($"{placeId}:{job.GetString()}", out var target, out _))
                continue;
            return new PortalItem(id, "", "", true) { InGame = true, Destination = target };
        }
        return null;
    }

    // One opt-in search, bounded by both the caller's lifetime and a request budget. A miss,
    // hidden presence, throttling or a changed session never becomes evidence of a public job.
    internal static async Task<Guid?> ConfirmPublicAsync(long placeId, Guid? job, long account,
        Func<CancellationToken, Task<PortalItem?>> currentUser,
        Func<string, CancellationToken, Task<JsonElement>> get, CancellationToken token,
        Func<TimeSpan, CancellationToken, Task>? wait = null, Action<string>? trace = null)
    {
        token.ThrowIfCancellationRequested();
        bool fromSelf = job == null;
        if (placeId <= 0 || job == Guid.Empty || (fromSelf && account <= 0)) return null;
        wait ??= Task.Delay;
        int retries = 2;  // shared across presence and all pages, never per page
        Guid? Miss(string reason) { trace?.Invoke("Discord Join: " + reason); return null; }

        async Task<T> Read<T>(Func<CancellationToken, Task<T>> read)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var value = await read(token);
                    token.ThrowIfCancellationRequested();
                    return value;
                }
                catch (Exception ex) when (retries > 0 && (ex switch {
                    PortalHttpException http => http.StatusCode is 429 or 408 or >= 500 and <= 599,
                    IOException or TimeoutException => true, _ => false }))
                {
                    int seconds = ex is PortalHttpException { StatusCode: 429 } limit
                        ? (limit.RetryAfterSeconds > 0 ? limit.RetryAfterSeconds : 60) : 3 * (3 - retries);
                    if (seconds > 90) throw; // stay within the verification window, never retry early
                    --retries;
                    await wait(TimeSpan.FromSeconds(seconds), token);
                }
            }
        }

        async Task<Guid?> SharedJob()
        {
            var user = await Read(currentUser);
            return user is { InGame: true, Destination: { JobId: { } id } target } &&
                user.Id == account && target.PlaceId == placeId && id != Guid.Empty ? id : null;
        }

        try
        {
            if (fromSelf)
            {
                // Presence commonly lags process startup. An early place with no job isn't final.
                foreach (int seconds in new[] { 0, 2, 4, 8, 15, 20 })
                {
                    if (seconds != 0) await wait(TimeSpan.FromSeconds(seconds), token);
                    job = await SharedJob();
                    if (job.HasValue) break;
                }
                if (!job.HasValue) return Miss("no matching shared in-game destination");
            }

            // Cover both busy and quiet ends rather than just the least-populated first 150.
            // Each sort order owns its own opaque cursor. Never probe a private join endpoint.
            string?[] cursors = [null, null];
            HashSet<string>[] seen = [new(StringComparer.Ordinal), new(StringComparer.Ordinal)];
            bool refreshed = false;
            for (int page = 0; page < 24; page++)
            {
                int side = page % 2;
                if (page > 0) await wait(TimeSpan.FromSeconds(2), token);
                string url = ServersUrl(placeId, cursors[side], joinScan: true, descending: side == 0);
                var response = await Read(ct => get(url, ct));
                if (response.GetProperty("data").EnumerateArray().Any(row =>
                    row.ValueKind == JsonValueKind.Object && row.TryGetProperty("id", out var key) &&
                    key.ValueKind == JsonValueKind.String && Guid.TryParseExact(key.GetString(), "D", out var listed) &&
                    listed == job))
                {
                    // A long listing may outlive the account's actual visit.
                    if (fromSelf && await SharedJob() != job) return Miss("shared destination changed");
                    trace?.Invoke("Discord Join: public server confirmed");
                    return job;
                }
                var next = response.TryGetProperty("nextPageCursor", out var c) && c.ValueKind == JsonValueKind.String
                    ? c.GetString() : null;
                if (string.IsNullOrEmpty(next))
                {
                    if (refreshed || page > 3) return Miss("not in the public list");
                    // On a small place, a newly launched server may not yet be listed.
                    refreshed = true;
                    Array.Clear(cursors);
                    foreach (var lane in seen) lane.Clear();
                    await wait(TimeSpan.FromSeconds(8), token);
                    continue;
                }
                if (next.Length > 2048 || !seen[side].Add(next)) return Miss("invalid or repeated public cursor");
                cursors[side] = next;
            }
            return Miss("public lookup budget reached");
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or JsonException or KeyNotFoundException
            or InvalidOperationException or FormatException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            token.ThrowIfCancellationRequested();
            return Miss(ex is PortalHttpException http ? $"HTTP {http.StatusCode}" : "verification unavailable");
        }
    }

    internal static string ServersUrl(long place, string? cursor, bool joinScan = false, bool descending = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(place);
        return $"https://games.roblox.com/v1/games/{place}/servers/Public?sortOrder={(descending ? "Desc" : "Asc")}&limit={(joinScan ? 100 : 50)}"
            + (string.IsNullOrEmpty(cursor) ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
    }

    internal static string? GameNameForUniverse(JsonElement response, long universe)
    {
        if (universe <= 0 || !response.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var row in data.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out long key) || key != universe ||
                !row.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) continue;
            var text = name.GetString()?.Trim();
            if (text is { Length: > 0 and <= 128 } && !text.Any(char.IsControl)) return text;
        }
        return null;
    }

    private SessionData? _avatar;
    private DateTimeOffset _avatarExpires;

    internal void ResetAvatar()
    {
        _avatar = null;
        _avatarExpires = default;
    }

    internal void RefreshAvatar()
    {
        if (_avatar?.Issue == null) _avatarExpires = default;
    }

    // WebView2 COM streams can reject asynchronous reads or position queries with E_NOTIMPL.
    internal static JsonElement ReadJson(Stream stream, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var block = new byte[16384];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = stream.Read(block, 0, block.Length);
            if (count == 0) break;
            if (buffer.Length + count > 4 * 1024 * 1024) throw new InvalidDataException();
            buffer.Write(block, 0, count);
        }
        return JsonSerializer.Deserialize<JsonElement>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    internal static string Describe(string stage, Exception ex) => stage + " · " + (ex switch
    {
        PortalHttpException http => $"HTTP {http.StatusCode}",
        PortalNetworkException network => network.Reason,
        TimeoutException => "Timeout · превышено время ожидания ответа (10 с)",
        JsonException => "Неверный формат ответа",
        _ => $"{ex.GetType().Name} (0x{ex.HResult:X8})"
    });

    internal static string Stage(string url) => new Uri(url).Host switch
    {
        "users.roblox.com" when url.EndsWith("/authenticated", StringComparison.Ordinal) => "Аккаунт",
        "users.roblox.com" => "Имена друзей",
        "games.roblox.com" when url.Contains("/favorite/games") => "Избранное",
        "games.roblox.com" => "Игры",
        "apis.roblox.com" => "Недавние",
        "friends.roblox.com" => "Друзья",
        "presence.roblox.com" => "Статусы",
        "avatar.roblox.com" => "Аватар",
        _ => "Roblox"
    };

    public async Task<SessionData> ReadAsync(int page, CancellationToken token = default)
    {
        string stage = "Аккаунт";
        async Task<JsonElement> Request(string url, object? body = null)
        {
            token.ThrowIfCancellationRequested();
            stage = Stage(url);
            var value = await request(url, body, token);
            token.ThrowIfCancellationRequested();
            return value;
        }

        long id = 0;
        string? account = null;
        try
        {
            var me = await Request("https://users.roblox.com/v1/users/authenticated");
            id = me.GetProperty("id").GetInt64();
            account = me.GetProperty("name").GetString();
            if (id <= 0 || string.IsNullOrWhiteSpace(account)) throw new InvalidDataException();
            if (page is 1 or 5 or 6) return new("Ready", account, [], UserId: id);
            if (page == 2)
            {
                if (_avatar?.Avatar != id) ResetAvatar();
                if (_avatar != null && DateTimeOffset.UtcNow < _avatarExpires) return _avatar;
                try
                {
                    var avatar = await Request("https://avatar.roblox.com/v4/avatar");
                    var model = avatar.TryGetProperty("avatarModel", out var current) ? current : avatar;
                    var items = model.GetProperty("assets").EnumerateArray().Select(x =>
                    {
                        var assetId = x.GetProperty("id").GetInt64();
                        var name = x.GetProperty("name").GetString();
                        var type = x.TryGetProperty("assetType", out var info) && info.TryGetProperty("name", out var kind)
                            ? kind.GetString() : null;
                        return new PortalItem(assetId, string.IsNullOrWhiteSpace(name) ? "Предмет" : name, type switch
                        {
                            "MoodAnimation" => "Мимика", "Shirt" => "Рубашка", "Pants" => "Брюки",
                            "HairAccessory" => "Волосы", "Hat" => "Головной убор", "DynamicHead" => "Динамическая голова",
                            "ShoulderAccessory" => "На плечах", "BackAccessory" => "На спине", "FaceAccessory" => "На лице",
                            "NeckAccessory" => "На шее", "WaistAccessory" => "На поясе", "Face" => "Лицо",
                            _ => "На аватаре"
                        });
                    }).ToArray();
                    _avatarExpires = DateTimeOffset.UtcNow.AddMinutes(2);
                    return _avatar = new(items.Length == 0 ? "Empty" : "Ready", account, items, id, UserId: id);
                }
                catch (PortalHttpException ex) when (ex.StatusCode == 429)
                {
                    _avatarExpires = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, ex.RetryAfterSeconds));
                    var saved = _avatar?.Items ?? [];
                    var issue = $"Roblox ограничил запросы (HTTP 429). Повторите после {_avatarExpires.LocalDateTime:HH:mm:ss}.";
                    if (saved.Length != 0) issue += " Показаны сохранённые предметы.";
                    return _avatar = new(saved.Length == 0 ? "Offline" : "Ready", account, saved, id, issue, id);
                }
            }
            var friends = await Request($"https://friends.roblox.com/v1/users/{id}/friends");
            var ids = friends.GetProperty("data").EnumerateArray().Select(x => x.GetProperty("id").GetInt64()).ToArray();
            if (ids.Length == 0) return new("Empty", account, [], UserId: id);
            var list = new List<PortalItem>();
            string? warning = null;
            foreach (var group in ids.Chunk(50))
            {
                string batchKey = id + "/" + string.Join(",",group);
                if (!_friendNames.TryGetValue(batchKey,out var cached) || cached.Until <= DateTimeOffset.UtcNow)
                {
                    var names = await Request("https://users.roblox.com/v1/users", new { userIds = group, excludeBannedUsers = false });
                    if (_friendNames.Count >= 48) _friendNames.Clear();
                    _friendNames[batchKey] = cached = (DateTimeOffset.UtcNow.AddMinutes(5),names);
                }
                var users = cached.Data;
                PortalItem[] batch;
                try
                {
                    stage = "Статусы";
                    var status = await PresenceAsync(id, group, token);
                    batch = SessionData.Friends(users, status).ToArray();
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException
                    or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException
                    or FormatException or System.Runtime.InteropServices.COMException)
                {
                    warning = Describe(stage, ex);
                    trace?.Invoke(warning);
                    // Presence is optional. Keep the known names even if the status service fails.
                    batch = SessionData.Friends(users, null).ToArray();
                }
                list.AddRange(batch);
            }
            return new(list.Count == 0 ? "Empty" : "Ready", account, list.OrderByDescending(x => x.Online).ToArray(), Issue: warning, UserId: id);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (PortalHttpException ex) when (ex.StatusCode == 401 && account == null)
        {
            ResetAvatar();
            ResetNames();
            return new("AuthRequired", null, [], Issue: Describe(stage, ex));
        }
        catch (Exception ex)
        {
            var issue = Describe(stage, ex);
            trace?.Invoke(issue);
            return new("Offline", account, [], page == 2 && account != null ? id : 0, issue, id);
        }
    }
}
