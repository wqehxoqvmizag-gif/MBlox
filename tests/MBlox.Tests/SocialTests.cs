using System.Text.Json;
using MBlox.Desktop.UI;

namespace MBlox.Tests;

public sealed class SocialTests
{
    internal sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private const string Job = "84684d57-3d9b-4281-8515-bc99fe9c2764";
    private static JsonElement Json(object data) => JsonSerializer.SerializeToElement(data);
    private static JsonElement Users => Json(new { data = new[] { new { id = 7, name = "user7", displayName = "Seven" } } });
    private static JsonElement Presence(int type, long? place, string? job) => Json(new
    {
        userPresences = new[] { new { userId = 7, userPresenceType = type, lastLocation = "Example", placeId = place, gameId = job } }
    });

    [Theory]
    [InlineData(2, 123, Job, true)]
    [InlineData(1, 123, Job, false)]
    [InlineData(2, null, Job, false)]
    [InlineData(2, 0, Job, false)]
    [InlineData(2, 123, null, false)]
    [InlineData(2, 123, "invalid", false)]
    [InlineData(2, 123, "00000000-0000-0000-0000-000000000000", false)]
    public void JoinRequiresExplicitPresence(int type, int? place, string? job, bool allowed)
    {
        var user = Assert.Single(SessionData.Friends(Users, Presence(type, place, job)));
        Assert.Equal("user7", user.Username);
        Assert.Equal(allowed, user.CanJoin);
        Assert.DoesNotContain(Job, JsonSerializer.Serialize(user));
        if (allowed)
        {
            Assert.Equal("Example", user.Detail);
            Assert.Equal($"roblox://placeId=123&gameInstanceId={Job}", user.Destination!.ToRobloxUri());
        }
    }

    [Theory]
    [InlineData(true, 123, true, true)]
    [InlineData(true, 123, false, false)]
    [InlineData(false, 123, true, true)]
    [InlineData(false, 124, true, false)]
    [InlineData(false, 123, false, false)]
    public async Task JoinUsesOnlyTheExactPublicInstance(bool explicitJob, int actualPlace, bool listed, bool allowed)
    {
        var user = SessionData.Friends(Users, Presence(2, actualPlace, Job)).Single();
        int calls = 0;
        var id = await PortalReader.ConfirmPublicAsync(123, explicitJob ? Guid.Parse(Job) : null, 7,
            _ => Task.FromResult<PortalItem?>(user), (url, _) =>
            {
                Assert.Contains("/123/servers/Public?", url);
                ++calls;
                return Task.FromResult(Json(new { data = new[] { new {
                    id = listed && calls == 2 ? Job : Guid.NewGuid().ToString(), playing = 3, maxPlayers = 10
                } }, nextPageCursor = "next" }));
            }, default, wait: (_, _) => Task.CompletedTask);
        Assert.Equal(allowed ? Guid.Parse(Job) : (Guid?)null, id);
        if (!explicitJob && actualPlace != 123) Assert.Equal(0, calls);
    }

    [Fact]
    public async Task LookupCachesPresenceByAccountAndSupportsRefresh()
    {
        var clock = new Clock();
        int calls = 0;
        var reader = new PortalReader((url, body, _) =>
        {
            if (url == "https://users.roblox.com/v1/users")
            {
                Assert.Equal(7, Json(body!).GetProperty("userIds")[0].GetInt32());
                return Task.FromResult(Users);
            }
            if (url == "https://users.roblox.com/v1/usernames/users")
            {
                Assert.Equal("user7", Json(body!).GetProperty("usernames")[0].GetString());
                return Task.FromResult(Users);
            }
            Assert.Equal("https://presence.roblox.com/v1/presence/users", url);
            calls++;
            return Task.FromResult(Presence(2, 123, Job));
        }, clock: clock);
        Assert.Null(await reader.FindUserAsync(1, "bad/path", false, default));
        Assert.True((await reader.FindUserAsync(1, "@user7", false, default))!.CanJoin);
        await reader.FindUserAsync(1, "7", false, default);
        Assert.Equal(1, calls);
        clock.Now = clock.Now.AddSeconds(45);
        await reader.FindUserAsync(1, "7", false, default);
        await reader.FindUserAsync(1, "7", true, default);
        await reader.FindUserAsync(2, "7", false, default);
        reader.ResetNames();
        await reader.FindUserAsync(2, "7", false, default);
        Assert.Equal(5, calls);
    }

    [Fact]
    public async Task PrivatePresenceStillShowsUserWithoutJoin()
    {
        var reader = new PortalReader((url, _, _) => url.Contains("presence.")
            ? throw new PortalHttpException(429, 17) : Task.FromResult(Users));
        var user = await reader.FindUserAsync(1, "7", false, default);
        Assert.Equal("Seven", user!.Name);
        Assert.False(user.CanJoin);
    }

    [Fact]
    public void ServerPageAndQuickJoinSkipInvalidOrFullInstances()
    {
        var url = PortalReader.ServersUrl(123, "next+/=");
        Assert.Equal("https://games.roblox.com/v1/games/123/servers/Public?sortOrder=Asc&limit=50&cursor=next%2B%2F%3D", url);
        var page = Json(new { data = new object[] {
            new { id = Job, playing = 4, maxPlayers = 4, ping = 1 },
            new { id = "bad", playing = 1, maxPlayers = 4, ping = 2 },
            new { id = Guid.NewGuid(), playing = 0, maxPlayers = 4, ping = 22 },
            new { id = Guid.NewGuid(), playing = 1, maxPlayers = 4 },
            new { id = Guid.NewGuid(), playing = 2, maxPlayers = 4, ping = 30 }
        } });
        var rows = PublicServer.Parse(page).ToList();
        Assert.Equal(4, rows.Count);
        Assert.Equal(rows[1], PublicServer.BestPing(rows));
        Assert.Equal(rows[2], PublicServer.LowPop(rows));
        Assert.Null(PublicServer.BestPing([rows[2]]));
        Assert.Null(PublicServer.LowPop([rows[0], rows[1]]));
    }

    [Fact]
    public void LimitsAreIndependentAndExpire()
    {
        var limits = new ApiLimits();
        var now = DateTimeOffset.UnixEpoch;
        limits.Record("presence.roblox.com", 9, now);
        limits.Record("games.roblox.com", 0, now);
        Assert.Equal(0, limits.Remaining("avatar.roblox.com", now));
        Assert.Equal(0, limits.Remaining("presence.roblox.com", now.AddSeconds(9)));
        Assert.Contains("games 51s", limits.Summary(now.AddSeconds(9)));
        Assert.Equal(60, limits.Remaining("games.roblox.com", now));
        Assert.Empty(limits.Summary(now.AddSeconds(60)));
    }

    [Fact]
    public void BindingsFollowPlaceAcrossJobsAndRetainLegacyPresets()
    {
        var profile = PortalProfile.Empty("A") with { GlobalFlags = "global" };
        var game = new Place("Example", "123:" + Job);
        Assert.Equal("global", profile.FlagsFor(game));
        Assert.Equal("once", profile.FlagsFor(game, "once"));
        Assert.Equal("card", profile.FlagsFor(game with { Flags = "card" }));
        profile.GameFlags["123"] = "bound";
        var restored = JsonSerializer.Deserialize<PortalProfile>(JsonSerializer.Serialize(profile))!;
        Assert.Equal("bound", restored.FlagsFor(game, "once"));
        Assert.Equal("bound", restored.FlagsFor(game with { Target = "123", Flags = "old" }));
        Assert.Equal("global", restored.FlagsFor(game with { Target = "124" }));
        Assert.Null(PortalProfile.Empty("B").FlagsFor(game));
    }
}
