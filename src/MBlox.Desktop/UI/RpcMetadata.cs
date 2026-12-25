using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using MBlox.Core.Launch;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow
{
    private readonly Dictionary<string, string?> _rpcIcons = [];
    private CancellationTokenSource? _joinCheck;
    private DateTimeOffset _iconRetry;

    // Metadata uses only positive public place/universe IDs and the cookie-free client.
    // In particular, never persist or pass the protocol URI, tickets, private codes or job to HTTP.
    private readonly Dictionary<string, (DateTimeOffset Until, Task<long> Value)> _rpcUniverses = [];
    private readonly Dictionary<string, (DateTimeOffset Until, string? Name)> _rpcNames = [];

    private Task<long> UniverseAsync(string place)
    {
        var known = _games.Games.GetValueOrDefault(place)?.Universe ?? 0;
        if (known > 0) return Task.FromResult(known);
        if (!long.TryParse(place, out long id) || id <= 0) return Task.FromResult(0L);
        var now = DateTimeOffset.UtcNow;
        if (_rpcUniverses.TryGetValue(place, out var saved) && now < saved.Until) return saved.Value;
        if (_rpcUniverses.Count >= 12) _rpcUniverses.Clear();
        var value = ReadUniverseAsync(id);
        _rpcUniverses[place] = (now.AddMinutes(2), value); // coalesce name and cover requests
        return value;
    }

    private static async Task<long> ReadUniverseAsync(long place)
    {
        var json = await Images.GetStringAsync($"https://apis.roblox.com/universes/v1/places/{place}/universe");
        return JsonSerializer.Deserialize<JsonElement>(json).GetProperty("universeId").GetInt64();
    }

    private string RpcGameName(Place visit)
    {
        var place = visit.Id;
        var fallback = _games.Games.GetValueOrDefault(place)?.Name ?? visit.Name;
        if ((fallback != "Roblox" && fallback != place) || !long.TryParse(place, out var id) || id <= 0 ||
            _closed || _playing?.Id != place || _options.Rpc is not { Enabled: true } ||
            !DiscordPresence.ValidId(_options.DiscordId ?? "")) return fallback;
        var now = DateTimeOffset.UtcNow;
        if (_rpcNames.TryGetValue(place, out var saved) && now < saved.Until) return saved.Name ?? fallback;
        if (_rpcNames.Count >= 12) _rpcNames.Clear();
        _rpcNames[place] = (now.AddMinutes(2), null);
        _ = FetchRpcNameAsync(place, _started);
        return fallback;
    }

    private async Task FetchRpcNameAsync(string place, DateTimeOffset started)
    {
        try
        {
            long universe = await UniverseAsync(place);
            if (universe <= 0 || _closed || _started != started || _playing?.Id != place) return;
            using var response = await Images.GetAsync($"https://games.roblox.com/v1/games?universeIds={universe}");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var now = DateTimeOffset.UtcNow;
                _rpcNames[place] = (now.AddSeconds(PortalHttpException.RetrySeconds(response.Headers.RetryAfter?.ToString(), now)), null);
                return;
            }
            response.EnsureSuccessStatusCode();
            var data = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync());
            if (PortalReader.GameNameForUniverse(data, universe) is not string name) return;
            _rpcNames[place] = (DateTimeOffset.UtcNow.AddHours(1), name);
            if (!_closed && _started == started && _playing?.Id == place && _options.Rpc is { Enabled:true })
                PublishPresence();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException)
        { /* Public metadata is optional; the original fallback remains visible. */ }
    }

    private string? RpcIcon(string place)
    {
        if (_rpcIcons.TryGetValue(place, out var cached)) return cached;
        if (_iconRetry > DateTimeOffset.UtcNow || _closed) return null;
        if (_rpcIcons.Count >= 12) _rpcIcons.Clear();
        _rpcIcons[place] = null;
        _ = FetchIconAsync(place);
        return null;
    }

    private async Task FetchIconAsync(string place)
    {
        try
        {
            long universe = await UniverseAsync(place);
            if (universe <= 0) return;
            foreach (var size in new[] { 512, 500 })
            {
                using var result = await Images.GetAsync(DiscordPresence.IconUrl(universe, size));
                if (result.StatusCode == HttpStatusCode.BadRequest && size == 512) continue;
                if (result.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var now = DateTimeOffset.UtcNow;
                    _iconRetry = now.AddSeconds(PortalHttpException.RetrySeconds(result.Headers.RetryAfter?.ToString(), now));
                }
                result.EnsureSuccessStatusCode();
                var data = JsonSerializer.Deserialize<JsonElement>(await result.Content.ReadAsByteArrayAsync());
                var icon = DiscordPresence.ReadIcon(data, universe);
                if (icon == null || _closed || !_rpcIcons.ContainsKey(place)) return;
                _rpcIcons[place] = icon;
                PublishPresence();
                return;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
            or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            _iconRetry = _iconRetry > DateTimeOffset.UtcNow ? _iconRetry : DateTimeOffset.UtcNow.AddMinutes(1);
        }
        finally
        {
            if (_rpcIcons.GetValueOrDefault(place) == null)
            {
                _rpcIcons.Remove(place);
                if (_iconRetry <= DateTimeOffset.UtcNow) _iconRetry = DateTimeOffset.UtcNow.AddSeconds(30);
            }
        }
    }

    private DateTimeOffset _serversRetry;

    // A job positively observed for this browser-launched player can be checked without
    // opening a WebView, logging in, or guessing which account the external browser uses.
    private async Task VerifyBrowserJoinAsync(Place visit, Guid job, CancellationToken token)
    {
        if (job == Guid.Empty || !LaunchTarget.TryParse(visit.Target, out var target, out _) ||
            target.JobId != job || _playing != visit || _options.Rpc is not { Enabled: true, Join: true }) return;
        var started = _started;
        try
        {
            var verified = await PortalReader.ConfirmPublicAsync(target.PlaceId, job, 0,
                _ => Task.FromResult<PortalItem?>(null), GetPublicServersAsync, token, trace: RobloxSession.Trace);
            if (verified != job || token.IsCancellationRequested || _closed || _started != started ||
                _playing != visit || _options.Rpc is not { Enabled: true, Join: true }) return;
            _publicServer = true;
            PublishPresence();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task<JsonElement> GetPublicServersAsync(string url, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        if (_serversRetry > now) throw new PortalHttpException(429, (int)Math.Ceiling((_serversRetry - now).TotalSeconds));
        try
        {
            using var response = await Images.GetAsync(url, token); // URL generated by PortalReader.ServersUrl only
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                now = DateTimeOffset.UtcNow;
                int seconds = PortalHttpException.RetrySeconds(response.Headers.RetryAfter?.ToString(), now);
                _serversRetry = now.AddSeconds(seconds);
                throw new PortalHttpException(429, seconds);
            }
            if (!response.IsSuccessStatusCode) throw new PortalHttpException((int)response.StatusCode);
            return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(token));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException(); }
        catch (HttpRequestException) { throw new IOException("Public server list unavailable"); }
    }

    // Only the active account's explicit presence can supply a missing instance.
    private async Task VerifyJoinAsync(Place visit, RobloxSession session, CancellationToken token)
    {
        if (!LaunchTarget.TryParse(visit.Target, out var target, out _) ||
            _options.Rpc is not { Enabled: true, Join: true }) return;
        var started = _started;
        var initialAccount = _rpcUser;
        try
        {
            long account = initialAccount;
            if (target.JobId == null)
            {
                var me = await session.ReadAsync(1, token); // signed-in identity, including a cold start
                if (me.State != "Ready" || me.UserId <= 0 || (initialAccount > 0 && me.UserId != initialAccount)) return;
                account = me.UserId;
            }
            var job = await session.ConfirmPublicJoinAsync(target.PlaceId, target.JobId, account, token);
            if (!job.HasValue || token.IsCancellationRequested || _closed || _session != session ||
                _started != started || _playing != visit || _options.Rpc is not { Enabled: true, Join: true } ||
                (_rpcUser != initialAccount && _rpcUser != account)) return;
            _playing = visit with { Target = $"{target.PlaceId}:{job:D}" };
            _publicServer = true;
            PublishPresence();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or JsonException
            or KeyNotFoundException or InvalidOperationException or ArgumentException or FormatException
            or System.Runtime.InteropServices.COMException or InvalidDataException)
        {
            // Unconfirmed destinations remain private.
        }
    }
}
