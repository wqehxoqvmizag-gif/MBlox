using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using MBlox.Desktop.Windows;
using System.Text.Json;
using System.Threading.Channels;
using MBlox.Desktop.UI;

namespace MBlox.Tests;

public sealed class DiscordPresenceTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData("123", false)]
    [InlineData("12345678901234567a", false)]
    [InlineData("123456789012345678", true)]
    public void OnlyApplicationIdsEnableRpc(string id, bool enabled) =>
        Assert.Equal(enabled, DiscordPresence.ValidId(id));

    [Fact]
    public async Task IpcHandshakePingActivityAndClose()
    {
        const string app = "123456789012345678";
        var job = Guid.NewGuid();
        var name = $"mblox-test-{Guid.NewGuid():N}";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = limit.Token;
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync(token);
        await client.ConnectAsync(token);
        await accept;
        var activity = DiscordPresence.Card(new(Server: true), "Игра", 123, job, DateTimeOffset.FromUnixTimeSeconds(1780000000), true, null, null, null).Payload();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = DiscordPresence.CommunicateAsync(client, app, activity, token, () => connected.SetResult());

        async Task<JsonElement> Read(int opcode)
        {
            var header = new byte[8];
            await server.ReadExactlyAsync(header, token);
            Assert.Equal(opcode, BinaryPrimitives.ReadInt32LittleEndian(header));
            var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            Assert.InRange(length, 1, 16384);
            var body = new byte[length];
            await server.ReadExactlyAsync(body, token);
            return JsonSerializer.Deserialize<JsonElement>(body);
        }
        async Task Send(int opcode, object data)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(data);
            await server.WriteAsync(BitConverter.GetBytes(opcode), token);
            await server.WriteAsync(BitConverter.GetBytes(body.Length), token);
            await server.WriteAsync(body, token);
        }
        var hello = await Read(0);
        Assert.Equal(app, hello.GetProperty("client_id").GetString());
        Assert.Equal(1, hello.GetProperty("v").GetInt32());
        Assert.False(connected.Task.IsCompleted);
        await Send(1, new { evt = "READY" });
        var cmd = await Read(1);
        Assert.False(connected.Task.IsCompleted);
        await Send(1, new { cmd = "SET_ACTIVITY", nonce = cmd.GetProperty("nonce").GetString() });
        await connected.Task.WaitAsync(token);
        Assert.Equal("SET_ACTIVITY", cmd.GetProperty("cmd").GetString());
        var args = cmd.GetProperty("args");
        Assert.Equal(Environment.ProcessId, args.GetProperty("pid").GetInt32());
        var status = args.GetProperty("activity");
        Assert.Equal("Игра", status.GetProperty("details").GetString());
        Assert.Contains(job.ToString()[..8], status.GetProperty("state").GetString());
        Assert.DoesNotContain(job.ToString(), status.GetRawText());
        Assert.Equal(1780000000, status.GetProperty("timestamps").GetProperty("start").GetInt64());
        Assert.False(status.TryGetProperty("buttons", out _));
        await Send(3, new { ping = 72 });
        Assert.Equal(72, (await Read(4)).GetProperty("ping").GetInt32());
        await Send(2, new { });
        await rpc;
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public void JoinNeedsPublicListAndExplicitOptIn(bool visible, bool fromList, bool hasJob, bool expected)
    {
        Guid? job = hasJob ? Guid.NewGuid() : null;
        var card = DiscordPresence.Card(new(Enabled: true, Join: visible), "Game", 123, job, default, fromList, null, null, null);
        var json = JsonSerializer.SerializeToElement(card.Payload());
        Assert.Equal(expected, json.TryGetProperty("buttons", out var buttons));
        if (expected) Assert.Equal($"https://www.roblox.com/games/start?placeId=123&gameInstanceId={job:D}", buttons[0].GetProperty("url").GetString());
        else if (hasJob) Assert.DoesNotContain(job.ToString()!, json.GetRawText());
    }

    [Fact]
    public void HiddenFieldsAreNotSerialized()
    {
        var card = DiscordPresence.Card(new(Cover: false, Timer: false), "Game", 123, Guid.NewGuid(), default, true,
            "privateName", "https://tr.rbxcdn.com/avatar", "https://tr.rbxcdn.com/cover");
        var data = JsonSerializer.SerializeToElement(card.Payload());
        Assert.Equal("M|B", data.GetProperty("state").GetString());
        Assert.False(data.TryGetProperty("assets", out _));
        Assert.False(data.TryGetProperty("timestamps", out _));
        Assert.Equal("1584981512573423708", DiscordPresence.DefaultId);
    }

    [Fact]
    public void ImagesAreLimitedToRobloxCdn()
    {
        var card = DiscordPresence.Card(new(Nick: true, Avatar: true), "Game", 123, null, default, false,
            "nickname", "https://tr.rbxcdn.com/avatar", "https://tr.rbxcdn.com/cover");
        var assets = JsonSerializer.SerializeToElement(card.Payload()).GetProperty("assets");
        Assert.Equal("@nickname", card.State);
        Assert.Equal("https://tr.rbxcdn.com/avatar", assets.GetProperty("small_image").GetString());
        Assert.Equal("https://tr.rbxcdn.com/cover", assets.GetProperty("large_image").GetString());
        Assert.Null(DiscordPresence.Card(new(), "Game", 123, null, default, false, null, null, "https://rbxcdn.com.example.com/x").Cover);
    }

    [Fact]
    public void GameIconUsesSquareEndpointAndMatchingUniverse()
    {
        Assert.Equal("https://thumbnails.roblox.com/v1/games/icons?universeIds=42&size=512x512&format=Png&isCircular=false",
            DiscordPresence.IconUrl(42, 512));
        var page = JsonSerializer.SerializeToElement(new { data = new[] {
            new { targetId = 42, state = "Completed", imageUrl = "https://tr.rbxcdn.com/icon" }
        } });
        Assert.Null(DiscordPresence.ReadIcon(page, 11));
        Assert.Equal("https://tr.rbxcdn.com/icon", DiscordPresence.ReadIcon(page, 42));
    }

    [Theory]
    [InlineData(false, true, "123456789012345678", false)]
    [InlineData(true, false, "123456789012345678", false)]
    [InlineData(true, true, "", false)]
    [InlineData(true, true, "123456789012345678", true)]
    public void LivePublishingRequiresObservedGameAndEnabledValidApp(bool playing, bool enabled, string app, bool expected) =>
        Assert.Equal(expected, DiscordPresence.CanPublish(playing, new(Enabled: enabled), app));

    [Fact]
    public void UnknownBrowserGameCanHaveTimerButNeverJoinOrPrivateFields()
    {
        var card = DiscordPresence.Card(new(Join:true, Server:true, Nick:true, Avatar:true), "Roblox", null, Guid.NewGuid(),
            DateTimeOffset.FromUnixTimeSeconds(12345), false, null, null, null);
        Assert.Equal("Roblox", card.Details);
        Assert.Equal("M|B", card.State);
        Assert.Equal(12345, card.Start);
        Assert.Null(card.Join);
        Assert.Null(card.Avatar);
    }

    [Fact]
    public void PrivateServerIdentifierIsNotLeakedByTheServerLabel()
    {
        var job = Guid.NewGuid();
        var c = DiscordPresence.Card(new(Join:true, Server:true), "Game", 42, job, default, false, null, null, null);
        Assert.DoesNotContain(job.ToString()[..8], JsonSerializer.Serialize(c.Payload()));
        Assert.Null(c.Join);
    }

    [Fact]
    public void OnlyCurrentSystemLogEventsCanProveAJoinOrLeave()
    {
        var start = DateTimeOffset.Parse("2025-01-02T03:04:05Z");
        var watch = new PlayerGameWatch(new(1, start.ToFileTime()), start, 42);
        var job = Guid.NewGuid();
        string prefix = "2025-01-02T03:04:06Z,1.0,12,6 ";
        watch.ObserveLine(prefix + "[FLog::CreatorOutput] [FLog::SingleSurfaceApp] leaveUGCGameInternal");
        watch.ObserveLine("2024-01-02T03:04:06Z,1,1,6 [FLog::Network] Time to disconnect replication data: 1");
        Assert.False(watch.Ended);
        watch.ObserveLine(prefix + $"[FLog::Output] ! Joining game '{job:D}' place 42 at unused");
        Assert.Null(watch.Instance); // attempted, not yet joined
        watch.ObserveLine(prefix + "[FLog::Network] Replicator created: unused");
        Assert.True(watch.Joined);
        Assert.Equal(job, watch.Instance);
        watch.ObserveLine(prefix + "[FLog::SingleSurfaceApp] leaveUGCGameInternal");
        Assert.True(watch.Ended);
        Assert.Null(watch.Instance); // even if the exact same process is still open on Home
        watch.ObserveLine(prefix + $"[FLog::Output] ! Joining game '{job:D}' place 100 at unused");
        watch.ObserveLine(prefix + "[FLog::Network] Replicator created: unused");
        Assert.False(watch.Joined);
    }

    [Fact]
    public void ExactPublicListingLookupDoesNotRequireAVerboseProfileOrAnAccount()
    {
        var game = Guid.NewGuid();
        Assert.True(DiscordPresence.CanVerifyObservedJob(game, game, browser:false, allowBrowserJoin:false));
        Assert.True(DiscordPresence.CanVerifyObservedJob(game, game, browser:true, allowBrowserJoin:true));
        Assert.False(DiscordPresence.CanVerifyObservedJob(game, game, browser:true, allowBrowserJoin:false));
        Assert.False(DiscordPresence.CanVerifyObservedJob(null, game, browser:false, allowBrowserJoin:false));
        Assert.False(DiscordPresence.CanVerifyObservedJob(game, Guid.NewGuid(), browser:false, allowBrowserJoin:false));
    }

    [Fact]
    public void FreshPidOrDestinationWithoutConfirmationIsNotAGame()
    {
        var start = DateTimeOffset.Parse("2025-01-02T03:04:05Z");
        var unknown = new PlayerGameWatch(new(1, start.ToFileTime()), start, null);
        var job = Guid.NewGuid();
        const string prefix = "2025-01-02T03:04:06Z,1,1,6 ";
        Assert.False(unknown.Joined);
        unknown.ObserveLine(prefix + "[FLog::Network] Replicator created: orphan");
        Assert.False(unknown.Joined);
        unknown.ObserveLine(prefix + $"[FLog::Output] ! Joining game '{job:D}' place 42 at unused");
        Assert.False(unknown.Joined);
        unknown.ObserveLine(prefix + "[FLog::Network] Replicator created: active");
        Assert.True(unknown.Joined);
        Assert.Equal(42, unknown.ObservedPlace);
        unknown.ObserveLine(prefix + "[FLog::Network] Time to disconnect replication data: 1");
        Assert.True(unknown.Ended);
        Assert.False(unknown.Joined);
    }

    [Fact]
    public void StartupDisconnectAndWrongPlaceDoNotEndAnUnconfirmedLaunch()
    {
        var start = DateTimeOffset.Parse("2025-01-02T03:04:05Z");
        var watch = new PlayerGameWatch(new(1, start.ToFileTime()), start, 42);
        var job = Guid.NewGuid();
        const string prefix = "2025-01-02T03:04:06Z,1,1,6 ";
        watch.ObserveLine(prefix + "[FLog::Network] Time to disconnect replication data: startup");
        Assert.False(watch.Ended);
        watch.ObserveLine(prefix + $"[FLog::Output] ! Joining game '{job:D}' place 999 at unused");
        watch.ObserveLine(prefix + "[FLog::Network] Replicator created: unrelated");
        Assert.False(watch.Ended);
        Assert.False(watch.Joined);
        watch.ObserveLine(prefix + $"[FLog::Output] ! Joining game '{job:D}' place 42");
        watch.ObserveLine(prefix + "[FLog::Network] Replicator created: valid");
        Assert.True(watch.Joined);
        watch.ObserveLine(prefix + "[FLog::Network] Time to disconnect replication data: rejoin");
        Assert.True(watch.Ended);
        watch.ObserveLine(prefix + $"[FLog::Output] ! Joining game '{job:D}' place 42 at unused");
        Assert.False(watch.Ended);
        Assert.False(watch.Joined);
        watch.ObserveLine(prefix + "[FLog::Network] Replicator created: valid again");
        Assert.True(watch.Joined);
        Assert.Equal(2, watch.Confirmation);
    }

    [Fact]
    public void RecentUnownedLogsDoNotHideTheUniqueVerifiedPlayerLog()
    {
        var folder = Directory.CreateTempSubdirectory("mblox-rpc-owner-");
        try
        {
            string path1 = Path.Combine(folder.FullName, "old-Player.log");
            string path2 = Path.Combine(folder.FullName, "active-Player.log");
            string path3 = Path.Combine(folder.FullName, "another-Player.log");
            foreach (var path in new[] { path1, path2, path3 }) File.WriteAllText(path, "fixture");
            var process = new PlayerIdentity(42, DateTime.UtcNow.ToFileTimeUtc());
            var files = folder.EnumerateFiles().ToArray();
            using (var selected = PlayerGameWatch.FindOwnedLog(files, process, (path, owner) =>
            {
                Assert.Equal(process, owner);
                return path == path2;
            })) Assert.Equal(path2, selected?.Name);
            Assert.Null(PlayerGameWatch.FindOwnedLog(files, process, (_, _) => false));
            Assert.Null(PlayerGameWatch.FindOwnedLog(files, process, (_, _) => true));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void FreshLogWithLargeBacklogKeepsEarlyJoinAndLateReplication()
    {
        var start = DateTimeOffset.Parse("2025-01-02T03:04:05Z");
        var watch = new PlayerGameWatch(new(1, start.ToFileTime()), start, 42);
        var job = Guid.NewGuid();
        const string prefix = "2025-01-02T03:04:06Z,1,1,6 ";
        var joined = $"\uFEFF{prefix}[FLog::Output] ! Joining game '{job:D}' place 42 at unused\n";
        string filler = string.Concat(Enumerable.Repeat("ignored log line\n", 6000));
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(joined + filler +
            prefix + "[FLog::Network] Replicator created: complete\n"));
        Assert.False(watch.ReadAvailable(stream)); // not caught up; no game yet
        Assert.False(watch.Joined);
        Assert.True(watch.ReadAvailable(stream));
        Assert.True(watch.Joined);
        Assert.Equal(job, watch.Instance);
        Assert.True(watch.ReadAvailable(stream)); // readable unchanged
    }

    [Fact]
    public void LargeLogLineCannotTurnItsSuffixIntoAnAuthenticatedEvent()
    {
        var start = DateTimeOffset.Parse("2025-01-02T03:04:05Z");
        var watch = new PlayerGameWatch(new(1, start.ToFileTime()), start, 42);
        const string prefix = "2025-01-02T03:04:06Z,1,1,6 ";
        var fake = new string('x', 64 * 1024) + prefix +
            $"[FLog::Output] ! Joining game '{Guid.NewGuid():D}' place 42 ignored\n" +
            prefix + "[FLog::Network] Replicator created: fixture\n";
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(fake));
        Assert.False(watch.ReadAvailable(stream));
        Assert.True(watch.ReadAvailable(stream));
        Assert.False(watch.Joined);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EarlierUnusableEndpointDoesNotBlockLaterDiscordPipe(bool probe)
    {
        // Exercise the real worker, indexed connection scan and protocol, without
        // requiring a Unix socket or any installed Discord client.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        using var first = new ScriptedPipe(rejectReady: probe, rejectActivity: !probe);
        using var second = new ScriptedPipe();
        using var presence = new DiscordPresence(connectPipe: (index, _) => index switch
        {
            0 => Task.FromResult<Stream>(first),
            1 => Task.FromResult<Stream>(second),
            _ => Task.FromException<Stream>(new TimeoutException())
        });
        const string app = DiscordPresence.DefaultId;
        if (probe) presence.Reconnect(app, null);
        else presence.Set(app, new { details = "Fixture" });
        if (probe)
        {
            while (presence.HealthStatus(app) == DiscordPresence.Health.Checking) await Task.Delay(10, ct);
            Assert.Equal(DiscordPresence.Health.Ready, presence.HealthStatus(app));
            Assert.Equal(1, first.Handshakes);
            Assert.Equal(1, second.Handshakes);
            Assert.Equal(0, first.Sets + first.Clears + second.Sets + second.Clears);
        }
        else
        {
            while (!presence.CurrentActivityAcknowledged) await Task.Delay(10, ct);
            Assert.Equal(1, first.Sets);
            Assert.Equal(1, first.Clears);
            Assert.Equal(1, second.Sets);
            presence.Clear();
            while (presence.FinishingPublication) await Task.Delay(10, ct);
            Assert.Equal(1, second.Clears);
        }
    }

    // One asynchronous byte stream per simulated pipe; acknowledgements mirror
    // real outgoing nonces and can reject just READY or just SET_ACTIVITY.
    private sealed class ScriptedPipe(bool rejectReady = false, bool rejectActivity = false) : Stream
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private byte[]? _frame;
        private int _offset;
        internal int Handshakes, Sets, Clears;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _incoming.Writer.TryComplete();
            base.Dispose(disposing);
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_frame == null || _offset == _frame.Length)
            {
                if (!await _incoming.Reader.WaitToReadAsync(cancellationToken)) return 0;
                _frame = await _incoming.Reader.ReadAsync(cancellationToken);
                _offset = 0;
            }
            int count = Math.Min(buffer.Length, _frame.Length - _offset);
            _frame.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object response;
            int op = BinaryPrimitives.ReadInt32LittleEndian(buffer.Span);
            using var json = JsonDocument.Parse(buffer[8..]);
            if (op == 0)
            {
                ++Handshakes;
                response = new { evt = rejectReady ? "ERROR" : "READY" };
            }
            else
            {
                Assert.Equal(1, op);
                var root = json.RootElement;
                Assert.Equal("SET_ACTIVITY", root.GetProperty("cmd").GetString());
                bool setting = root.GetProperty("args").TryGetProperty("activity", out var value) && value.ValueKind != JsonValueKind.Null;
                if (setting) ++Sets;
                else ++Clears;
                response = new { cmd = "SET_ACTIVITY", evt = setting && rejectActivity ? "ERROR" : null,
                    nonce = root.GetProperty("nonce").GetString() };
            }
            var body = JsonSerializer.SerializeToUtf8Bytes(response);
            var frame = new byte[8 + body.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, 1);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), body.Length);
            body.CopyTo(frame, 8);
            Assert.True(_incoming.Writer.TryWrite(frame));
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(0)] // unresponsive Discord
    [InlineData(1)] // official omitted-activity clear accepted
    [InlineData(2)] // alternate client rejects omission, then accepts explicit null
    public async Task GameExitClearsEvenBeforeSetAckAndDoesNotWaitForever(int reply)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = new CancellationTokenSource();
        var ct = limit.Token;
        var name = $"mblox-clear-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accept = server.WaitForConnectionAsync(ct);
        await client.ConnectAsync(ct);
        await accept;
        var rpc = DiscordPresence.CommunicateAsync(client, DiscordPresence.DefaultId, new { details = "Game" }, stop.Token);
        Assert.Equal(0, (await ReadPacket(server, ct)).Op);
        await SendPacket(server, 1, new { evt = "READY" }, ct);
        var set = (await ReadPacket(server, ct)).Body;
        stop.Cancel();
        var (op, clear) = await ReadPacket(server, ct);
        Assert.Equal(1, op);
        Assert.Equal("SET_ACTIVITY", clear.GetProperty("cmd").GetString());
        Assert.False(clear.GetProperty("args").TryGetProperty("activity", out _));
        Assert.Equal(Environment.ProcessId, clear.GetProperty("args").GetProperty("pid").GetInt32());
        string nonce = clear.GetProperty("nonce").GetString()!;
        Assert.NotEqual(nonce, set.GetProperty("nonce").GetString());
        await SendPacket(server, 1, new { cmd = "SET_ACTIVITY", nonce = set.GetProperty("nonce").GetString() }, ct);
        await SendPacket(server, 3, new { ping = 33 }, ct);
        Assert.Equal(4, (await ReadPacket(server, ct)).Op); // stale SET ack was not mistaken for clear
        if (reply == 2)
        {
            await SendPacket(server, 1, new { cmd = "SET_ACTIVITY", evt = "ERROR", nonce }, ct);
            var fallback = (await ReadPacket(server, ct)).Body;
            Assert.Equal(JsonValueKind.Null, fallback.GetProperty("args").GetProperty("activity").ValueKind);
            nonce = fallback.GetProperty("nonce").GetString()!;
        }
        if (reply != 0) await SendPacket(server, 1, new { cmd = "SET_ACTIVITY", nonce }, ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rpc.WaitAsync(TimeSpan.FromSeconds(3), ct));
    }

    private static async Task<(int Op, JsonElement Body)> ReadPacket(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[8];
        await stream.ReadExactlyAsync(header, ct);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        Assert.InRange(size, 1, 16384);
        var body = new byte[size];
        await stream.ReadExactlyAsync(body, ct);
        return (BinaryPrimitives.ReadInt32LittleEndian(header), JsonSerializer.Deserialize<JsonElement>(body));
    }

    private static async Task SendPacket(Stream stream, int op, object value, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value);
        var packet = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, op);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), body.Length);
        body.CopyTo(packet, 8);
        await stream.WriteAsync(packet, ct);
    }

    [Fact]
    public async Task CardEditsReusePipeAndNewGameWaitsForPriorClear()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        var prefix = $"mblox-lifecycle-{Guid.NewGuid():N}-";
        using var first = new NamedPipeServerStream(prefix + "0", PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var second = new NamedPipeServerStream(prefix + "0", PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var presence = new DiscordPresence(prefix);
        var one = first.WaitForConnectionAsync(ct);
        presence.Clear(); // idle must not connect
        Assert.False(one.IsCompleted);
        presence.Set(DiscordPresence.DefaultId, new { details = "A" });
        await one;
        Assert.Equal(0, (await ReadPacket(first, ct)).Op);
        await SendPacket(first, 1, new { evt = "READY" }, ct);
        var initial = (await ReadPacket(first, ct)).Body;
        presence.Set(DiscordPresence.DefaultId, new { details = "obsolete" });
        presence.Set(DiscordPresence.DefaultId, new { details = "B" });
        await SendPacket(first, 1, new { cmd = "SET_ACTIVITY", nonce = initial.GetProperty("nonce").GetString() }, ct);
        var edit = (await ReadPacket(first, ct)).Body;
        Assert.Equal("B", edit.GetProperty("args").GetProperty("activity").GetProperty("details").GetString());
        presence.Clear(); // exit, even with an edit still in flight
        var clear = (await ReadPacket(first, ct)).Body;
        Assert.False(clear.GetProperty("args").TryGetProperty("activity", out _));
        var two = second.WaitForConnectionAsync(ct);
        presence.Set(DiscordPresence.DefaultId, new { details = "C" });
        await SendPacket(first, 3, new { ping = 1 }, ct);
        Assert.Equal(4, (await ReadPacket(first, ct)).Op);
        Assert.False(two.IsCompleted);
        await SendPacket(first, 1, new { cmd = "SET_ACTIVITY", nonce = clear.GetProperty("nonce").GetString() }, ct);
        await two;
        Assert.Equal(0, (await ReadPacket(second, ct)).Op);
        await SendPacket(second, 1, new { evt = "READY" }, ct);
        var latest = (await ReadPacket(second, ct)).Body;
        Assert.Equal("C", latest.GetProperty("args").GetProperty("activity").GetProperty("details").GetString());
        presence.Clear();
        var last = (await ReadPacket(second, ct)).Body;
        await SendPacket(second, 1, new { cmd = "SET_ACTIVITY", nonce = last.GetProperty("nonce").GetString() }, ct);
    }

    [Fact]
    public void DiagnosticsSeparateObservedGameJoinAndActualPublication()
    {
        var enabled = new RpcOptions(Enabled:true, Join:true);
        const string app = DiscordPresence.DefaultId;
        var connected = DiscordPresence.Connection.Connected;
        Assert.Equal(("RpcLiveIdle", "RpcTransportIdle", "RpcJoinWaiting"),
            DiscordPresence.Diagnose(enabled, app, false, false, false, false, connected, true, false));
        Assert.Equal(("RpcLiveWaiting", "RpcTransportClearing", "RpcJoinWaiting"),
            DiscordPresence.Diagnose(enabled, app, true, false, false, false, connected, true, true));
        Assert.Equal(("RpcLivePlaying", "RpcTransportWait", "RpcJoinChecking"),
            DiscordPresence.Diagnose(enabled, app, true, true, true, false, connected, false, false));
        Assert.Equal(("RpcLivePlaying", "RpcTransportAck", "RpcJoinPublic"),
            DiscordPresence.Diagnose(enabled, app, true, true, false, true, connected, true, false));
        Assert.Equal(("RpcLivePlaying", "RpcTransportOffline", "RpcJoinUnconfirmed"),
            DiscordPresence.Diagnose(enabled, app, true, true, false, false, DiscordPresence.Connection.Offline, false, false));
        Assert.Equal(("RpcLivePlaying", "RpcTransportAck", "RpcJoinOff"),
            DiscordPresence.Diagnose(enabled with { Join = false }, app, true, true, false, true, connected, true, false));
        Assert.Equal(("RpcLiveOff", "RpcTransportIdle", "RpcJoinUnavailable"),
            DiscordPresence.Diagnose(enabled with { Enabled = false }, app, true, true, false, false, connected, true, false));
        Assert.Equal(("RpcLiveBadId", "RpcTransportIdle", "RpcJoinUnavailable"),
            DiscordPresence.Diagnose(enabled, "", true, true, false, false, connected, true, false));
    }

    [Fact]
    public async Task CurrentCardAcknowledgementChangesForUpdatesAndClears()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        var prefix = $"mblox-ack-{Guid.NewGuid():N}-";
        using var server = new NamedPipeServerStream(prefix + "0", PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var presence = new DiscordPresence(prefix);
        var accept = server.WaitForConnectionAsync(ct);
        presence.Set(DiscordPresence.DefaultId, new { details = "A" });
        await accept;
        await ReadPacket(server, ct);
        await SendPacket(server, 1, new { evt = "READY" }, ct);
        var initial = (await ReadPacket(server, ct)).Body;
        Assert.False(presence.CurrentActivityAcknowledged);
        string? nonce = initial.GetProperty("nonce").GetString();
        await SendPacket(server, 1, new { cmd = "SET_ACTIVITY", nonce }, ct);
        while (!presence.CurrentActivityAcknowledged) await Task.Delay(10, ct);
        Assert.Equal(DiscordPresence.Connection.Connected, presence.Status);
        presence.Set(DiscordPresence.DefaultId, new { details = "B" });
        Assert.False(presence.CurrentActivityAcknowledged);
        var update = (await ReadPacket(server, ct)).Body;
        await SendPacket(server, 1, new { cmd = "SET_ACTIVITY", nonce }, ct); // stale ACK
        await SendPacket(server, 3, new { ping = 72 }, ct);
        Assert.Equal(4, (await ReadPacket(server, ct)).Op);
        Assert.False(presence.CurrentActivityAcknowledged);
        await SendPacket(server, 1, new { cmd = "SET_ACTIVITY", nonce = update.GetProperty("nonce").GetString() }, ct);
        while (!presence.CurrentActivityAcknowledged) await Task.Delay(10, ct);
        presence.Clear();
        Assert.False(presence.CurrentActivityAcknowledged);
        var clear = (await ReadPacket(server, ct)).Body;
        Assert.True(presence.FinishingPublication);
        await SendPacket(server, 1, new { cmd = "SET_ACTIVITY", nonce = clear.GetProperty("nonce").GetString() }, ct);
        while (presence.FinishingPublication) await Task.Delay(10, ct);
        Assert.False(presence.CurrentActivityAcknowledged);
        Assert.Equal(DiscordPresence.Connection.Disabled, presence.Status);
    }

    [Theory]
    [InlineData("READY", true)]
    [InlineData("ERROR", false)]
    public async Task IdleProbeFramesNeverPublishOrClearActivity(string response, bool ready)
    {
        // Only memory streams: exercise the exact production probe protocol without local sockets.
        using var incoming = new MemoryStream();
        using var outgoing = new MemoryStream();
        var ct = CancellationToken.None;
        await SendPacket(incoming, 3, new { ping = 54 }, ct);
        await SendPacket(incoming, 1, new { evt = response }, ct);
        incoming.Position = 0;
        using var pipe = new MemoryPipe(incoming, outgoing);
        Assert.Equal(ready, await DiscordPresence.ProbeAsync(pipe, DiscordPresence.DefaultId, ct));
        outgoing.Position = 0;
        var hello = await ReadPacket(outgoing, ct);
        Assert.Equal(0, hello.Op);
        Assert.Equal(DiscordPresence.DefaultId, hello.Body.GetProperty("client_id").GetString());
        var pong = await ReadPacket(outgoing, ct);
        Assert.Equal(4, pong.Op);
        Assert.Equal(54, pong.Body.GetProperty("ping").GetInt32());
        Assert.Equal(outgoing.Length, outgoing.Position); // no extra SET_ACTIVITY or CLEAR frames
    }

    private sealed class MemoryPipe(Stream input, Stream output) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
        public override void Flush() => output.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdleReconnectProbesReadyWithoutAnyActivity(bool respondsReady)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        var prefix = $"mblox-health-{Guid.NewGuid():N}-";
        using var server = new NamedPipeServerStream(prefix + "0", PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var presence = new DiscordPresence(prefix);
        string app = DiscordPresence.DefaultId;
        var finished = new TaskCompletionSource<DiscordPresence.Health>(TaskCreationOptions.RunContinuationsAsynchronously);
        presence.ConnectionChanged += () =>
        {
            var state = presence.HealthStatus(app);
            if (state is DiscordPresence.Health.Ready or DiscordPresence.Health.Unavailable) finished.TrySetResult(state);
        };
        var accept = server.WaitForConnectionAsync(ct);
        presence.Reconnect(app, null);
        await accept;
        Assert.Equal(0, (await ReadPacket(server, ct)).Op);
        presence.Clear(app); // idle refresh does not cancel the user's explicit check
        Assert.Equal(DiscordPresence.Health.Checking, presence.HealthStatus(app));
        Assert.Equal(DiscordPresence.Connection.Disabled, presence.Status);
        await SendPacket(server, 1, new { evt = respondsReady ? "READY" : "ERROR" }, ct);
        Assert.Equal(0, await server.ReadAsync(new byte[8], ct)); // EOF: no SET_ACTIVITY or CLEAR sent
        var result = await finished.Task.WaitAsync(ct);
        Assert.Equal(respondsReady ? DiscordPresence.Health.Ready : DiscordPresence.Health.Unavailable, result);
        Assert.Equal(result, presence.HealthStatus(app));
        Assert.False(presence.CurrentActivityAcknowledged);
        Assert.Equal(DiscordPresence.Connection.Disabled, presence.Status);
        Assert.Equal(DiscordPresence.Health.NotChecked, presence.HealthStatus("123456789012345678"));
        presence.Clear(); // disabling RPC clears even the historical health result
        Assert.Equal(DiscordPresence.Health.NotChecked, presence.HealthStatus(app));
    }

    [Fact]
    public async Task DisablingRpcCancelsInFlightHealthProbe()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        var prefix = $"mblox-healthcancel-{Guid.NewGuid():N}-";
        using var server = new NamedPipeServerStream(prefix + "0", PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var presence = new DiscordPresence(prefix);
        var accept = server.WaitForConnectionAsync(ct);
        presence.Reconnect(DiscordPresence.DefaultId, null);
        await accept;
        Assert.Equal(0, (await ReadPacket(server, ct)).Op);
        presence.Clear();
        Assert.Equal(0, await server.ReadAsync(new byte[8], ct));
        Assert.Equal(DiscordPresence.Health.NotChecked, presence.HealthStatus(DiscordPresence.DefaultId));
        Assert.False(presence.CurrentActivityAcknowledged);
    }

    [Fact]
    public async Task ManualReconnectClearsOldConnectionBeforeRepublishing()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        var prefix = $"mblox-reconnect-{Guid.NewGuid():N}-";
        using var first = new NamedPipeServerStream(prefix + "0", PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var presence = new DiscordPresence(prefix);
        var one = first.WaitForConnectionAsync(ct);
        presence.Set(DiscordPresence.DefaultId, new { details = "A" });
        await one;
        Assert.Equal(0, (await ReadPacket(first, ct)).Op);
        await SendPacket(first, 1, new { evt = "READY" }, ct);
        var initial = (await ReadPacket(first, ct)).Body;
        await SendPacket(first, 1, new { cmd = "SET_ACTIVITY", nonce = initial.GetProperty("nonce").GetString() }, ct);
        while (!presence.CurrentActivityAcknowledged) await Task.Delay(10, ct);
        using var second = new NamedPipeServerStream(prefix + "0", PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var two = second.WaitForConnectionAsync(ct);
        presence.Reconnect(DiscordPresence.DefaultId, new { details = "B" });
        Assert.False(presence.CurrentActivityAcknowledged);
        var clear = (await ReadPacket(first, ct)).Body;
        Assert.False(clear.GetProperty("args").TryGetProperty("activity", out _));
        Assert.False(two.IsCompleted);
        await SendPacket(first, 1, new { cmd = "SET_ACTIVITY", nonce = clear.GetProperty("nonce").GetString() }, ct);
        await two;
        Assert.Equal(0, (await ReadPacket(second, ct)).Op);
        await SendPacket(second, 1, new { evt = "READY" }, ct);
        var replacement = (await ReadPacket(second, ct)).Body;
        Assert.Equal("B", replacement.GetProperty("args").GetProperty("activity").GetProperty("details").GetString());
        Assert.False(presence.CurrentActivityAcknowledged);
        await SendPacket(second, 1, new { cmd = "SET_ACTIVITY", nonce = replacement.GetProperty("nonce").GetString() }, ct);
        while (!presence.CurrentActivityAcknowledged) await Task.Delay(10, ct);
        presence.Clear();
        var last = (await ReadPacket(second, ct)).Body;
        await SendPacket(second, 1, new { cmd = "SET_ACTIVITY", nonce = last.GetProperty("nonce").GetString() }, ct);
    }

    [Fact]
    public void LauncherHasNoGameLinkOrTimer()
    {
        var idle = JsonSerializer.SerializeToElement(DiscordPresence.Card(new(), null, null, null, default, false, null, null, null).Payload());
        Assert.False(idle.TryGetProperty("buttons", out _));
        Assert.False(idle.TryGetProperty("timestamps", out _));
    }
}
