using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;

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

internal sealed class DiscordPresence(string pipePrefix = "discord-ipc-",
    Func<int, CancellationToken, Task<Stream>>? connectPipe = null) : IDisposable
{
    internal enum Connection { Disabled, Connecting, Connected, Offline }
    internal enum Health { NotChecked, Checking, Ready, Unavailable }
    internal event Action? ConnectionChanged;
    // One writer owns activity for a PID. A replacement app waits for the old
    // connection to clear before it can advertise; card edits reuse the connection.
    private sealed class Attempt(string id, object? activity) : CancellationTokenSource
    {
        internal readonly string Id = id;
        internal readonly bool ProbeOnly = activity == null;
        internal volatile object? Latest = activity;
        internal volatile object? Acknowledged;
        internal readonly Channel<bool> Changes = Channel.CreateBounded<bool>(1);
        internal volatile Connection State = Connection.Connecting;
    }
    private readonly object _gate = new();
    private Task _worker = Task.CompletedTask;
    private bool _workerIsProbe;
    private volatile Attempt? _active;
    private (string Id, Health Result)? _lastProbe;
    internal Connection Status => _active is { ProbeOnly:false } attempt ? attempt.State : Connection.Disabled;
    internal Health HealthStatus(string? id)
    {
        lock (_gate) return _lastProbe is { } result && result.Id == id ? result.Result : Health.NotChecked;
    }
    internal bool CurrentActivityAcknowledged
    {
        get
        {
            var attempt = _active;
            return attempt is { ProbeOnly:false, State:Connection.Connected } && ReferenceEquals(attempt.Latest, attempt.Acknowledged);
        }
    }
    internal bool FinishingPublication
    {
        get { lock (_gate) return _active == null && !_workerIsProbe && !_worker.IsCompleted; }
    }

    internal static (string Game, string Transport, string Join) Diagnose(RpcOptions? saved, string? id,
        bool pending, bool joined, bool checking, bool publicJoin, Connection status, bool acknowledged, bool finishing)
    {
        bool enabled = saved?.Enabled == true;
        bool valid = id != null && ValidId(id);
        string game = !enabled ? "RpcLiveOff" : !valid ? "RpcLiveBadId" : joined ? "RpcLivePlaying" :
            pending ? "RpcLiveWaiting" : "RpcLiveIdle";
        bool publish = enabled && valid && joined;
        string transport = !publish ? finishing ? "RpcTransportClearing" : "RpcTransportIdle" : status switch
        {
            Connection.Offline => "RpcTransportOffline",
            Connection.Connected when acknowledged => "RpcTransportAck",
            _ => "RpcTransportWait"
        };
        string join = saved?.Join != true ? "RpcJoinOff" : !enabled || !valid ? "RpcJoinUnavailable" :
            !joined ? "RpcJoinWaiting" :
            publicJoin ? "RpcJoinPublic" : checking ? "RpcJoinChecking" : "RpcJoinUnconfirmed";
        return (game, transport, join);
    }
    internal static bool CanPublish(bool gameObserved, RpcOptions? options, string? id) =>
        gameObserved && options?.Enabled == true && !string.IsNullOrEmpty(id) && ValidId(id);
    internal static bool CanVerifyObservedJob(Guid? observed, Guid? target, bool browser, bool allowBrowserJoin) =>
        observed.HasValue && observed != Guid.Empty && target == observed && (!browser || allowBrowserJoin);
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
        bool playing = game != null;
        bool instance = playing && placeId > 0 && job.HasValue && job.Value != Guid.Empty;
        var state = options.Nick && !string.IsNullOrWhiteSpace(nick) ? "@" + nick : playing ? "M|B" : "Launcher";
        if (options.Server && publicServer && instance) state += $" · Server {job!.Value.ToString("D")[..8]}";
        var join = options.Join && publicServer && instance
            ? $"https://www.roblox.com/games/start?placeId={placeId}&gameInstanceId={job:D}" : null;
        return new RpcCard(playing ? (game!.Length < 2 ? $"Roblox · {game}" : game) : "M|B", state,
            playing && options.Cover ? Image(cover) : null, options.Avatar ? Image(avatar) : null,
            playing && options.Timer ? started.ToUnixTimeSeconds() : null, join);
    }

    public void Set(string clientId, object activity) => Start(clientId, activity, restart:false);

    // Without a confirmed game this is a single READY handshake, not a publication.
    internal void Reconnect(string clientId, object? activity) => Start(clientId, activity, restart:true);

    private void Start(string clientId, object? activity, bool restart)
    {
        if (!ValidId(clientId)) { Clear(); return; }
        lock (_gate)
        {
            if (_active is { ProbeOnly:true } probe && probe.Id == clientId && activity == null) return;
            _lastProbe = activity == null ? (clientId, Health.Checking) : null;
            if (!restart && _active is { ProbeOnly:false } current && current.Id == clientId)
            {
                current.Latest = activity;
                current.Changes.Writer.TryWrite(true); // Coalesce metadata changes during an ACK.
            }
            else
            {
                var previous = StopLocked();
                var attempt = _active = new Attempt(clientId, activity);
                _workerIsProbe = attempt.ProbeOnly;
                _worker = Task.Run(async () =>
                {
                    // A failed previous worker must never poison the serialized restart chain.
                    try { await previous; }
                    catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Discord worker: {0}", ex.GetType().Name); }
                    await RunAsync(attempt);
                });
            }
        }
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        try { ConnectionChanged?.Invoke(); }
        catch (InvalidOperationException) { } // subscriber's dispatcher is shutting down
    }

    private Task StopLocked()
    {
        var old = _active;
        _active = null;
        old?.Cancel();
        return _worker;
    }

    private async Task RunAsync(Attempt source)
    {
        void Report(Connection state)
        {
            if (state != Connection.Connected) source.Acknowledged = null;
            source.State = state;
            if (_active == source) NotifyChanged();
        }
        bool ready = false;
        var token = source.Token;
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
                        // A pipe accepting a connection is not proof of READY or activity
                        // acceptance. Discord Stable/Canary/PTB (or a stale endpoint)
                        // can occupy different indices. Try the remaining pipes if this
                        // one never accepted the requested activity.
                        bool accepted = false;
                        try
                        {
                            using var pipe = connectPipe == null ? await OpenPipeAsync(i, token) : await connectPipe(i, token);
                            if (source.ProbeOnly)
                                accepted = ready = await ProbeAsync(pipe, source.Id, token);
                            else
                                await SessionAsync(pipe, source.Id, () => source.Latest, source.Changes.Reader, token, activity =>
                                {
                                    accepted = true;
                                    source.Acknowledged = activity;
                                    Report(Connection.Connected);
                                });
                        }
                        catch (Exception ex) when ((ex is TimeoutException || TransportError(ex)) && !token.IsCancellationRequested)
                        { }
                        if (accepted) break; // an established session ended; retry normally
                    }
                }
                catch (Exception ex) when (TransportError(ex)) { }
                if (source.ProbeOnly || token.IsCancellationRequested) break;
                Report(Connection.Offline);
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            bool finished = false;
            lock (_gate)
            {
                if (_active == source)
                {
                    _active = null;
                    if (source.ProbeOnly) _lastProbe = (source.Id, ready ? Health.Ready : Health.Unavailable);
                    finished = true;
                }
                source.Dispose();
            }
            if (finished) NotifyChanged();
        }
    }

    private async Task<Stream> OpenPipeAsync(int index, CancellationToken token)
    {
        var pipe = new NamedPipeClientStream(".", pipePrefix + index, PipeDirection.InOut,
            PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
        try { await pipe.ConnectAsync(100, token); return pipe; }
        catch { pipe.Dispose(); throw; }
    }

    private static bool TransportError(Exception ex) => ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException
        or InvalidOperationException or OperationCanceledException or NotSupportedException or System.ComponentModel.Win32Exception;

    internal static Task CommunicateAsync(Stream pipe, string id, object activity, CancellationToken token, Action? connected = null) =>
        SessionAsync(pipe, id, () => activity, null, token, _ => connected?.Invoke());

    internal static async Task<bool> ProbeAsync(Stream pipe, string id, CancellationToken token)
    {
        bool ready = false;
        await SessionAsync(pipe, id, () => null, null, token, null, () => ready = true);
        return ready;
    }

    private static async Task SessionAsync(Stream pipe, string id, Func<object?> latest, ChannelReader<bool>? changes,
        CancellationToken stop, Action<object>? acknowledged, Action? ready = null)
    {
        // Keep a single pending frame read, even when stop interrupts a wait. The
        // clear ACK may follow an old SET ACK or a partly received PING on this pipe.
        using var io = new CancellationTokenSource();
        Task<(int Op, byte[] Body)>? pending = null;
        bool sent = false, remoteClosed = false;
        async Task<(int Op, byte[] Body)> Next(CancellationToken ct)
        {
            pending ??= ReadFrameAsync(pipe, io.Token);
            var frame = await pending.WaitAsync(ct);
            pending = null;
            return frame;
        }
        async Task<bool> Response(string? nonce, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var (op, body) = await Next(ct);
                if (op == 2) { remoteClosed = true; return false; }
                if (op == 3) { await WriteAsync(pipe, 4, body, ct); continue; }
                if (op != 1) continue;
                using var msg = JsonDocument.Parse(body);
                var root = msg.RootElement;
                var evt = root.TryGetProperty("evt", out var e) ? e.GetString() : null;
                if (nonce == null)
                {
                    if (evt == "ERROR") return false;
                    if (evt == "READY") return true;
                }
                else if (root.TryGetProperty("nonce", out var n) && n.GetString() == nonce)
                {
                    if (evt == "ERROR") return false;
                    if (root.TryGetProperty("cmd", out var cmd) && cmd.GetString() == "SET_ACTIVITY") return true;
                }
            }
        }

        try
        {
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(5));
                await WriteAsync(pipe, 0, JsonSerializer.SerializeToUtf8Bytes(new { v = 1, client_id = id }), handshake.Token);
                if (!await Response(null, handshake.Token)) return;
            }
            stop.ThrowIfCancellationRequested();
            ready?.Invoke();
            if (latest() == null) return; // health probe never sends SET_ACTIVITY or CLEAR
            object? previous = null;
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                while (changes?.TryRead(out _) == true) { }
                var activity = latest();
                if (activity != null && !ReferenceEquals(activity, previous))
                {
                    using var ack = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    ack.CancelAfter(TimeSpan.FromSeconds(5));
                    var nonce = Guid.NewGuid().ToString("N");
                    sent = true;
                    await WriteActivity(pipe, nonce, activity, ack.Token);
                    if (!await Response(nonce, ack.Token)) return;
                    acknowledged?.Invoke(activity);
                    previous = activity;
                }

                // Wait for either a new desired card or Discord (including PING/CLOSE).
                var changed = changes?.WaitToReadAsync(stop).AsTask();
                while (true)
                {
                    pending ??= ReadFrameAsync(pipe, io.Token);
                    if (changed != null && await Task.WhenAny(changed, pending).WaitAsync(stop) == changed) break;
                    var (op, body) = await Next(stop);
                    if (op == 2) { remoteClosed = true; return; }
                    if (op == 3) await WriteAsync(pipe, 4, body, stop);
                }
            }
        }
        finally
        {
            if (sent && !remoteClosed)
            {
                // CLEAR must use a fresh deadline; the launch token is already cancelled.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromMilliseconds(850));
                try
                {
                    var nonce = Guid.NewGuid().ToString("N");
                    await WriteActivity(pipe, nonce, null, cleanup.Token);
                    if (!await Response(nonce, cleanup.Token) && !remoteClosed)
                    {
                        // Clients rejecting the archived SDK's omitted field may expect JSON null.
                        nonce = Guid.NewGuid().ToString("N");
                        await WriteActivity(pipe, nonce, null, cleanup.Token, explicitNull: true);
                        await Response(nonce, cleanup.Token);
                    }
                }
                catch (Exception ex) when (TransportError(ex)) { } // disconnected or unresponsive client
            }
            io.Cancel();
            if (pending != null) _ = pending.ContinueWith(t => { _ = t.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }

    private static Task WriteActivity(Stream pipe, string nonce, object? activity, CancellationToken ct, bool explicitNull = false)
    {
        object args = activity == null && !explicitNull ? new { pid = Environment.ProcessId } : new { pid = Environment.ProcessId, activity };
        return WriteAsync(pipe, 1, JsonSerializer.SerializeToUtf8Bytes(new { cmd = "SET_ACTIVITY", args, nonce }), ct);
    }

    private static async Task<(int Op, byte[] Body)> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[8];
        await stream.ReadExactlyAsync(header, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (length is < 0 or > 65536) throw new InvalidDataException();
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, token);
        return (BinaryPrimitives.ReadInt32LittleEndian(header), body);
    }

    private static async Task WriteAsync(Stream stream, int op, byte[] payload, CancellationToken token)
    {
        var frame = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, op);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), payload.Length);
        payload.CopyTo(frame, 8);
        await stream.WriteAsync(frame, token);
    }

    internal void Clear(string? preserveProbeFor = null)
    {
        bool changed;
        lock (_gate)
        {
            changed = _lastProbe is { } result && result.Id != preserveProbeFor;
            if (changed) _lastProbe = null;
            if (_active != null && (!_active.ProbeOnly || _active.Id != preserveProbeFor))
            {
                StopLocked();
                changed = true;
            }
        }
        if (changed) NotifyChanged();
    }

    public void Dispose()
    {
        Task stopped;
        lock (_gate)
        {
            _lastProbe = null;
            stopped = StopLocked();
        }
        // On application exit the thread pool may stop immediately. Give the
        // worker one bounded chance to receive Discord's clear acknowledgement.
        try { stopped.Wait(TimeSpan.FromMilliseconds(1250)); }
        catch (AggregateException ex) { System.Diagnostics.Trace.TraceWarning("Discord shutdown: {0}", ex.InnerException?.GetType().Name); }
    }
}
