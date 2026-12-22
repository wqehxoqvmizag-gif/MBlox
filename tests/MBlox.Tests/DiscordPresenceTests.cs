using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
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

    [Fact]
    public void LauncherHasNoGameLinkOrTimer()
    {
        var idle = JsonSerializer.SerializeToElement(DiscordPresence.Card(new(), null, null, null, default, false, null, null, null).Payload());
        Assert.False(idle.TryGetProperty("buttons", out _));
        Assert.False(idle.TryGetProperty("timestamps", out _));
    }
}
