using System.Net.Http;
using System.Text.Json;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow
{
    // Public images only. The session browser handles all authenticated requests.
    private static readonly HttpClient Images = new(new HttpClientHandler
    {
        UseProxy = true, UseCookies = false, AllowAutoRedirect = false
    })
    {
        BaseAddress = new Uri("https://thumbnails.roblox.com/v1/"),
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 1024 * 1024
    };

    private readonly Dictionary<string, string> _pictures = [];

    private void PublishPictures(Dictionary<string, string> batch)
    {
        if (batch.Count == 0) return;
        foreach (var pair in batch) _pictures[pair.Key] = pair.Value;
        if (_ready) _view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(
            new { Revision = _revision, PictureUpdate = batch }));
    }

    private async Task LoadThumbnailsAsync(SessionData data, CancellationToken token, long? profileId = null)
    {
        async Task Load(string kind, string path, string parameter, IEnumerable<long> ids, int size = 150)
        {
            var pending = ids.Where(id => id > 0).Distinct();
            foreach (var group in pending.Chunk(25))
            {
                token.ThrowIfCancellationRequested();
                var route = $"GET {Images.BaseAddress}{path}";
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var query = $"{parameter}={string.Join(",", group)}&size={size}x{size}&format=Png";
                    using var response = await Images.GetAsync($"{path}?{query}", token);
                    RobloxSession.Trace($"{route} HTTP {(int)response.StatusCode} {watch.ElapsedMilliseconds}ms");
                    token.ThrowIfCancellationRequested();
                    if (!response.IsSuccessStatusCode) return;
                    var bytes = await response.Content.ReadAsByteArrayAsync(token);
                    var entries = JsonSerializer.Deserialize<JsonElement>(bytes).GetProperty("data");
                    if (token.IsCancellationRequested || _closed || _sessionData != data) return;
                    var batch = new Dictionary<string, string>();
                    foreach (var entry in entries.EnumerateArray())
                    {
                        var id = entry.GetProperty("targetId").GetInt64();
                        if (!group.Contains(id) || !entry.TryGetProperty("imageUrl", out var image) ||
                            !Uri.TryCreate(image.GetString(), UriKind.Absolute, out var url) ||
                            url.Scheme != "https" || !url.Host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase)) continue;
                        batch[$"{kind}:{id}"] = url.AbsoluteUri;
                    }
                    PublishPictures(batch);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    var reason = ex switch
                    {
                        TaskCanceledException => "Timeout (10 с)",
                        HttpRequestException http => http.HttpRequestError.ToString(),
                        _ => $"0x{ex.HResult:X8}"
                    };
                    RobloxSession.Trace($"{route} {ex.GetType().Name} {reason} {watch.ElapsedMilliseconds}ms");
                    return;
                }
            }
        }

        if (profileId is long uid)
            await Load("face", "users/avatar-headshot", "userIds", [uid]);
        else if (_page == 0)
            await Load("face", "users/avatar-headshot", "userIds", data.Items.Select(x => x.Id));
        else if (_page == 2)
        {
            if (data.Avatar > 0)
            {
                await Load("portrait", "users/avatar", "userIds", [data.Avatar], 420);
                if (_ready && !_closed && !token.IsCancellationRequested && _sessionData == data &&
                    !_pictures.ContainsKey($"portrait:{data.Avatar}"))
                    _view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(
                        new { Revision = _revision, PortraitUnavailable = true }));
            }
            await Load("asset", "assets", "assetIds", data.Items.Select(x => x.Id));
        }
    }
}
