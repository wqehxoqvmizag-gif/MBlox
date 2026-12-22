using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace MBlox.Desktop.UI;

internal sealed record RpcOptions(bool Enabled = false, bool Join = false, bool Nick = false,
    bool Avatar = false, bool Cover = true, bool Timer = true, bool Server = false);

internal sealed record RpcCard(string Details, string State, string? Cover, string? Avatar, long? Start, string? Join)
{
    internal object Payload()
    {
        var data = new Dictionary<string, object> { ["details"] = Details, ["state"] = State };
        if (Start.HasValue) data["timestamps"] = new { start = Start.Value };
        if (Join != null) data["buttons"] = new[] { new { label = "Join", url = Join } };
        var assets = new Dictionary<string, string>();
        if (Cover != null) assets["large_image"] = Cover;
        if (Avatar != null) assets["small_image"] = Avatar;
        if (assets.Count > 0) data["assets"] = assets;
        return data;
    }
}

internal sealed class DiscordPresence : IDisposable
{
    internal enum Connection { Disabled, Connecting, Connected, Offline }
    internal event Action? ConnectionChanged;
    private sealed class Attempt : CancellationTokenSource
    {
        public volatile Connection State = Connection.Connecting;
    }
    private volatile Attempt? _active;
    internal Connection Status => _active?.State ?? Connection.Disabled;
    internal static bool ValidId(string id) => id.Length is >= 17 and <= 20 &&
        id[0] != '0' && id.All(char.IsAsciiDigit) && ulong.TryParse(id, out _);

    internal const string DefaultId = "1584981512573423708";

    private static string? Image(string? url) => url is { Length: <= 256 } &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.Host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase) && uri.UserInfo.Length == 0 ? url : null;

    internal static string IconUrl(long universe, int size) =>
        $"https://thumbnails.roblox.com/v1/games/icons?universeIds={universe}&size={size}x{size}&format=Png&isCircular=false";

    internal static string? ReadIcon(JsonElement response, long universe)
    {
        foreach (var item in response.GetProperty("data").EnumerateArray())
            if (item.GetProperty("targetId").GetInt64() == universe &&
                item.GetProperty("state").GetString() == "Completed" && item.TryGetProperty("imageUrl", out var url))
                return Image(url.GetString());
        return null;
    }

    internal static RpcCard Card(RpcOptions options, string? game, long? placeId, Guid? job, DateTimeOffset started,
        bool publicServer, string? nick, string? avatar, string? cover)
    {
        bool playing = game != null && placeId > 0;
        bool instance = playing && job.HasValue && job.Value != Guid.Empty;
        var state = options.Nick && !string.IsNullOrWhiteSpace(nick) ? "@" + nick : playing ? "M|B" : "Launcher";
        if (options.Server && instance) state += $" · Server {job!.Value.ToString("D")[..8]}";
        var join = options.Join && publicServer && instance
            ? $"https://www.roblox.com/games/start?placeId={placeId}&gameInstanceId={job:D}" : null;
        return new RpcCard(playing ? (game!.Length < 2 ? $"Roblox · {game}" : game) : "M|B", state,
            playing && options.Cover ? Image(cover) : null, options.Avatar ? Image(avatar) : null,
            playing && options.Timer ? started.ToUnixTimeSeconds() : null, join);
    }

    public void Set(string clientId, object activity)
    {
        Dispose();
        if (!ValidId(clientId)) return;
        var source = _active = new Attempt();
        void Report(Connection state)
        {
            source.State = state;
            if (_active == source) ConnectionChanged?.Invoke();
        }
        var token = source.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        Report(Connection.Connecting);
                        for (int i = 0; i < 10; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            using var pipe = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut,
                                PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
                            try { await pipe.ConnectAsync(100, token); }
                            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { continue; }
                            await CommunicateAsync(pipe, clientId, activity, token, () => Report(Connection.Connected));
                            break;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException
                        or InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception) { }
                    Report(Connection.Offline);
                    await Task.Delay(TimeSpan.FromSeconds(30), token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally { source.Dispose(); }
        });
    }

    internal static async Task CommunicateAsync(Stream pipe, string id, object activity, CancellationToken token, Action? connected = null)
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(5));
        await WriteAsync(pipe, 0, JsonSerializer.SerializeToUtf8Bytes(new { v = 1, client_id = id }), handshake.Token);
        bool ready = false;
        var header = new byte[8];
        while (true)
        {
            var ct = ready ? token : handshake.Token;
            await pipe.ReadExactlyAsync(header, ct);
            int op = BinaryPrimitives.ReadInt32LittleEndian(header);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            if (length is < 0 or > 65536) throw new InvalidDataException();
            var payload = new byte[length];
            await pipe.ReadExactlyAsync(payload, ct);
            if (op == 2) return;
            if (op == 3) { await WriteAsync(pipe, 4, payload, ct); continue; }
            if (op != 1) continue;
            using var message = JsonDocument.Parse(payload);
            if (!message.RootElement.TryGetProperty("evt", out var evt)) continue;
            if (evt.GetString() == "ERROR") return;
            if (ready || evt.GetString() != "READY") continue;
            var command = new { cmd = "SET_ACTIVITY", args = new { pid = Environment.ProcessId, activity },
                nonce = Guid.NewGuid().ToString("N") };
            await WriteAsync(pipe, 1, JsonSerializer.SerializeToUtf8Bytes(command), ct);
            ready = true;
            connected?.Invoke();
        }
    }

    private static async Task WriteAsync(Stream stream, int op, byte[] payload, CancellationToken token)
    {
        var frame = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, op);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), payload.Length);
        payload.CopyTo(frame, 8);
        await stream.WriteAsync(frame, token);
    }

    public void Dispose()
    {
        var previous = _active;
        if (previous == null) return;
        _active = null;
        previous.Cancel();
        ConnectionChanged?.Invoke();
    }
}
