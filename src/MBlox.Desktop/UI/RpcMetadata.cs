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
            long universe = _games.Games.GetValueOrDefault(place)?.Universe ?? 0;
            if (universe <= 0)
            {
                if (!long.TryParse(place, out var id) || id <= 0) return;
                var json = await Images.GetStringAsync($"https://apis.roblox.com/universes/v1/places/{id}/universe");
                universe = JsonSerializer.Deserialize<JsonElement>(json).GetProperty("universeId").GetInt64();
                if (universe <= 0) return;
            }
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

    // Only the active account's explicit presence can supply a missing instance.
    private async Task VerifyJoinAsync(Place visit, RobloxSession session, CancellationToken token)
    {
        if (!LaunchTarget.TryParse(visit.Target, out var target, out _)) return;
        try
        {
            var account = _rpcUser;
            var job = await PortalReader.ConfirmPublicAsync(target.PlaceId, target.JobId, account, async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
                return await session.FindUserAsync(account, account.ToString(), true, ct);
            }, session.GetGamesAsync, token);
            if (!job.HasValue || token.IsCancellationRequested || _closed || _session != session || _playing != visit) return;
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
