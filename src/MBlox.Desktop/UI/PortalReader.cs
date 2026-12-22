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

    internal static async Task<Guid?> ConfirmPublicAsync(long placeId, Guid? job, long account,
        Func<CancellationToken, Task<PortalItem?>> currentUser,
        Func<string, CancellationToken, Task<JsonElement>> get, CancellationToken token)
    {
        if (placeId <= 0) return null;
        if (job == null && account > 0)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var user = await currentUser(token);
                if (user?.Id != account || user.Destination?.PlaceId != placeId) continue;
                job = user.Destination.JobId;
                break;
            }
        }
        if (job == null || job == Guid.Empty) return null;
        string? cursor = null;
        for (int page = 0; page < 3; page++)
        {
            var response = await get(ServersUrl(placeId, cursor), token);
            token.ThrowIfCancellationRequested();
            if (PublicServer.Parse(response).Any(row => row.Id == job)) return job;
            var next = response.TryGetProperty("nextPageCursor", out var c) ? c.GetString() : null;
            if (string.IsNullOrEmpty(next) || next == cursor) break;
            cursor = next;
        }
        return null;
    }

    internal static string ServersUrl(long place, string? cursor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(place);
        return $"https://games.roblox.com/v1/games/{place}/servers/Public?sortOrder=Asc&limit=50"
            + (string.IsNullOrEmpty(cursor) ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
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
