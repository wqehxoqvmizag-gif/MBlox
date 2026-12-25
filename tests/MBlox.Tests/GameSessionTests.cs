using System.Text.Json;
using MBlox.Core.Sessions;

namespace MBlox.Tests;

public sealed class GameSessionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mblox-sessions-test-");
    private string PathName => Path.Combine(_root.FullName, "sessions.json");
    private GameSessionStore Store => new(PathName);

    [Fact]
    public void ConfirmedCheckpointIsUpsertedOnceAndNormalizedToUtc()
    {
        var started = new DateTimeOffset(2026, 12, 24, 23, 55, 0, TimeSpan.FromHours(3));
        Assert.Empty(Store.Read());
        Assert.False(File.Exists(PathName));
        Assert.False(Store.Record(0, "Invalid", started, started.AddMinutes(1)));
        Assert.False(Store.Record(1, "Unobserved", started, started));
        Assert.False(Store.Record(1, "Unobserved", started, started.AddSeconds(-1)));
        Assert.False(Store.Record(1, "Invalid start", default, started));
        Assert.False(File.Exists(PathName));

        Assert.True(Store.Record(7, "Title", started, started.AddMinutes(1)));
        Assert.True(Store.Record(7, null, started.ToUniversalTime(), started.AddMinutes(5)));
        Assert.False(Store.Record(7, "Duplicate", started, started.AddMinutes(5)));
        Assert.False(Store.Record(7, "Old checkpoint", started, started.AddMinutes(2)));
        var row = Assert.Single(Store.Read());
        Assert.Equal("Title", row.Name);
        Assert.Equal(TimeSpan.Zero, row.StartedUtc.Offset);
        Assert.Equal(TimeSpan.Zero, row.EndedUtc.Offset);
        Assert.Equal(TimeSpan.FromMinutes(5), row.Duration);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(PathName));
        var fields = doc.RootElement[0].EnumerateObject().Select(field => field.Name).Order().ToArray();
        Assert.Equal(new[] { "EndedUtc", "Name", "PlaceId", "StartedUtc" }, fields);
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.tmp"));
    }

    [Fact]
    public void BrowserUrisAndInstanceIdsAreNotStoredAsTitles()
    {
        var start = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
        const string sensitive = "roblox-player:1+gameinfo:example-ticket";
        var job = Guid.NewGuid().ToString("D");
        Assert.True(Store.Record(8, sensitive, start, start.AddMinutes(1)));
        Assert.True(Store.Record(9, $"123:{job}", start, start.AddMinutes(2)));
        Assert.DoesNotContain("example-ticket", File.ReadAllText(PathName));
        Assert.DoesNotContain(job, File.ReadAllText(PathName));
        Assert.Equal(new[] { "Roblox 9", "Roblox 8" }, Store.Read().Select(row => row.Name));
    }

    [Fact]
    public void RetentionKeepsNewestRowsAndCorruptHistoryIsNotOverwritten()
    {
        var start = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
        var rows = Enumerable.Range(1, GameSessionStore.RetainedSessions)
            .Select(i => new GameSession(i, "Game", start.AddMinutes(i), start.AddMinutes(i + 1))).ToArray();
        File.WriteAllBytes(PathName, JsonSerializer.SerializeToUtf8Bytes(rows));
        int latest = GameSessionStore.RetainedSessions + 1;
        Assert.True(Store.Record(latest, "New", start.AddMinutes(latest), start.AddMinutes(latest + 1)));
        var retained = Store.Read();
        Assert.Equal(GameSessionStore.RetainedSessions, retained.Count);
        Assert.Equal(latest, retained[0].PlaceId);
        Assert.DoesNotContain(retained, row => row.PlaceId == 1);

        File.WriteAllText(PathName, "{broken");
        Assert.Throws<InvalidDataException>(() => Store.Read());
        Assert.Throws<InvalidDataException>(() => Store.Record(latest + 1, "New", start.AddDays(5), start.AddDays(5).AddMinutes(1)));
        Assert.Equal("{broken", File.ReadAllText(PathName));
    }

    private static TimeZoneInfo Eastern()
    {
        var transition = new DateTime(1, 1, 1, 2, 0, 0);
        return TimeZoneInfo.CreateCustomTimeZone("Session-test-eastern", TimeSpan.FromHours(-5), "Eastern test",
            "Standard", "Daylight", [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                new DateTime(2000, 1, 1), new DateTime(2099, 12, 31), TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(transition, 3, 2, DayOfWeek.Sunday),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(transition, 11, 1, DayOfWeek.Sunday))]);
    }

    [Theory]
    [InlineData(2026, 3, 8, 23)]
    [InlineData(2026, 11, 1, 25)]
    public void SplitsAtMidnightAndUsesRealElapsedTimeOnDstDays(int year, int month, int day, int hours)
    {
        var zone = Eastern();
        var local = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified);
        var midnight = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone));
        var following = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local.AddDays(1), zone));
        Assert.Equal(TimeSpan.FromHours(hours), following - midnight);
        var row = new GameSession(123, "Game", midnight.AddMinutes(-30), following.AddMinutes(30));
        var result = GameSessionStatistics.Calculate([row], following.AddHours(1), zone, 3);
        Assert.Equal(new[] { TimeSpan.FromMinutes(30), TimeSpan.FromHours(hours), TimeSpan.FromMinutes(30) },
            result.Days.Select(bucket => bucket.Duration));
        Assert.Equal(DateOnly.FromDateTime(local), result.Days[1].Day);
        Assert.Equal(TimeSpan.FromMinutes(30), result.Today);
        Assert.Equal(TimeSpan.FromHours(hours + 1), result.Total);
    }

    [Fact]
    public void TotalAndGamesCoverOlderHistoryEvenWhenOnlyTodayIsRequested()
    {
        var today = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
        var old = today.AddDays(-30);
        var summary = GameSessionStatistics.Calculate([
            new(3, "Recent title", today.AddHours(-2), today),
            new(3, "Old title", old, old.AddHours(1)),
            new(4, "Other", old, old.AddHours(4)),
            new(3, "Earlier checkpoint", today.AddHours(-2), today.AddMinutes(-20)),
            new(0, "Invalid", old, old.AddHours(1))
        ], today, TimeZoneInfo.Utc, 1, 2);
        Assert.Equal(TimeSpan.FromHours(2), summary.Today);
        Assert.Equal(TimeSpan.FromHours(7), summary.Total);
        Assert.Equal(new long[] { 4, 3 }, summary.Games.Select(game => game.PlaceId));
        Assert.Equal(new GameSessionTotal(3, "Recent title", TimeSpan.FromHours(3), 2), summary.Games[1]);
        Assert.Equal(2, summary.Recent.Count);
        Assert.Equal("Recent title", summary.Recent[0].Name);
        var year = GameSessionStatistics.Calculate([], today, TimeZoneInfo.Utc, 366, 50);
        Assert.Equal(366, year.Days.Count);
        Assert.All(year.Days, day => Assert.Equal(TimeSpan.Zero, day.Duration));
    }

    public void Dispose() => _root.Delete(true);
}
