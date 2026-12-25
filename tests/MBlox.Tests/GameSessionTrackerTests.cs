using MBlox.Core.Sessions;
using MBlox.Desktop.Windows;

namespace MBlox.Tests;

public sealed class GameSessionTrackerTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mblox-observed-sessions-");
    private readonly DateTimeOffset _start = DateTimeOffset.Parse("2025-01-02T03:04:05Z");

    private string HistoryFile => Path.Combine(_root.FullName, "sessions.json");
    private GameSessionStore Store => new(HistoryFile);
    private PlayerGameWatch Watch(long? expectedPlace = 42) =>
        new(new PlayerIdentity(1, _start.ToFileTime()), _start, expectedPlace);

    private void Line(PlayerGameWatch watch, int seconds, string marker) =>
        watch.ObserveLine($"{_start.AddSeconds(seconds):O},1,2,6 {marker}");

    private void Join(PlayerGameWatch watch, int seconds, long place, Guid job) =>
        Line(watch, seconds, $"[FLog::Output] ! Joining game '{job:D}' place {place} at fixture");

    private void Confirm(PlayerGameWatch watch, int seconds) =>
        Line(watch, seconds, "[FLog::Network] Replicator created: fixture");

    [Fact]
    public void ProcessAndJoinAttemptWithoutConfirmationNeverBecomeHistory()
    {
        var tracker = new GameSessionTracker(Store);
        var watch = Watch();
        tracker.Observe(watch, "Fixture", _start.AddSeconds(1));
        Join(watch, 2, 42, Guid.NewGuid());
        tracker.Observe(watch, "Fixture", _start.AddSeconds(8));
        tracker.Finish();
        Assert.Empty(Store.Read());
        Assert.Empty(tracker.Read());
    }

    [Fact]
    public void UnknownBrowserPlaceUsesOnlyIndependentlyObservedPlace()
    {
        var tracker = new GameSessionTracker(Store);
        var watch = Watch(null);
        Guid job = Guid.NewGuid();
        Join(watch, 1, 987, job);
        Confirm(watch, 3);
        tracker.Observe(watch, name: null, _start.AddSeconds(5));
        GameSession elapsed = Assert.Single(Store.Read());
        Assert.Equal(987L, elapsed.PlaceId);
        Assert.Equal(_start.AddSeconds(3), elapsed.StartedUtc);
        Assert.Equal(TimeSpan.FromSeconds(2), elapsed.Duration);
        Assert.DoesNotContain(job.ToString(), File.ReadAllText(HistoryFile));
    }

    [Fact]
    public void CurrentObservationExtendsSnapshotWithoutDuplicatingCheckpoint()
    {
        var tracker = new GameSessionTracker(Store);
        var watch = Watch();
        Join(watch, 1, 42, Guid.NewGuid());
        Confirm(watch, 2);
        tracker.Observe(watch, "Original name", _start.AddSeconds(4));
        tracker.Observe(watch, null, _start.AddSeconds(9));
        Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(Store.Read()).Duration);
        var active = Assert.Single(tracker.Read());
        Assert.Equal("Original name", active.Name);
        Assert.Equal(TimeSpan.FromSeconds(7), active.Duration);

        tracker.Finish(); // no fresh clock or future estimate on app exit/crash handler
        tracker.Finish();
        Assert.Equal(active, Assert.Single(Store.Read()));
    }

    [Fact]
    public void PeriodicCheckpointsPreserveSessionAcrossUnexpectedLauncherLoss()
    {
        var tracker = new GameSessionTracker(Store);
        var watch = Watch();
        Join(watch, 1, 42, Guid.NewGuid());
        Confirm(watch, 2);
        tracker.Observe(watch, "Fixture", _start.AddSeconds(3));
        foreach (int i in new[] { 10, 17, 24, 31, 34 })
            tracker.Observe(watch, "Fixture", _start.AddSeconds(i));
        // Fresh process / new store would see the saved elapsed prefix, not a pending session.
        var checkpoint = Assert.Single(Store.Read());
        Assert.Equal(TimeSpan.FromSeconds(32), checkpoint.Duration);

        tracker.Observe(watch, "Fixture", _start.AddSeconds(38));
        Assert.Equal(TimeSpan.FromSeconds(32), Assert.Single(Store.Read()).Duration);
        tracker.Finish();
        Assert.Equal(TimeSpan.FromSeconds(36), Assert.Single(Store.Read()).Duration);
    }

    [Fact]
    public void SamePlaceRejoinCreatesSeparateObservedIntervals()
    {
        var tracker = new GameSessionTracker(Store);
        var watch = Watch();
        Guid job = Guid.NewGuid();
        Join(watch, 1, 42, job);
        Confirm(watch, 2);
        tracker.Observe(watch, "Fixture", _start.AddSeconds(4));
        Confirm(watch, 5); // a duplicate replicator marker is not a new game
        tracker.Observe(watch, "Fixture", _start.AddSeconds(8));

        Join(watch, 10, 42, job);
        Confirm(watch, 11); // rejoin can arrive in the same polling pass
        tracker.Observe(watch, "Fixture", _start.AddSeconds(15));
        tracker.Finish();

        var rows = Store.Read().OrderBy(x => x.StartedUtc).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(_start.AddSeconds(8), rows[0].EndedUtc);
        Assert.Equal(_start.AddSeconds(11), rows[1].StartedUtc);
        Assert.Equal(TimeSpan.FromSeconds(4), rows[1].Duration);
    }

    [Fact]
    public void LeavingForHomeStopsHistoryEvenWhenThePlayerRemainsOpen()
    {
        var tracker = new GameSessionTracker(Store);
        var watch = Watch();
        Join(watch, 1, 42, Guid.NewGuid());
        Confirm(watch, 2);
        tracker.Observe(watch, "Fixture", _start.AddSeconds(6));
        Line(watch, 7, "[FLog::SingleSurfaceApp] leaveUGCGameInternal");
        tracker.Observe(watch, "Fixture", _start.AddHours(1));
        Assert.Equal(TimeSpan.FromSeconds(4), Assert.Single(Store.Read()).Duration);
        tracker.Observe(watch, "Fixture", _start.AddHours(2));
        Assert.Single(tracker.Read());
    }

    [Fact]
    public void UnexpectedDestinationDoesNotRecordRequestedPlaceOrUnrelatedGame()
    {
        var tracker = new GameSessionTracker(Store);
        var watch = Watch();
        Join(watch, 1, 987, Guid.NewGuid());
        Confirm(watch, 2);
        tracker.Observe(watch, "Wrong destination", _start.AddSeconds(5));
        tracker.Finish();
        Assert.Empty(Store.Read());
    }

    [Fact]
    public void MissingLogNeverCountsUnobservedGapWhenSamePlayerResumes()
    {
        var tracker = new GameSessionTracker(Store);
        var watch = Watch();
        Join(watch, 1, 42, Guid.NewGuid());
        Confirm(watch, 2);
        tracker.Observe(watch, "Fixture", _start.AddSeconds(6));
        tracker.Observe(watch, "Fixture", _start.AddSeconds(7), available: false);
        tracker.Observe(watch, "Fixture", _start.AddMinutes(5), available: false);
        tracker.Observe(watch, "Fixture", _start.AddMinutes(6));
        tracker.Observe(watch, "Fixture", _start.AddMinutes(6).AddSeconds(3));
        tracker.Finish();
        var rows = Store.Read().OrderBy(x => x.StartedUtc).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(TimeSpan.FromSeconds(4), rows[0].Duration);
        Assert.Equal(_start.AddMinutes(6), rows[1].StartedUtc);
        Assert.Equal(TimeSpan.FromSeconds(3), rows[1].Duration);
    }

    [Fact]
    public void ActiveSnapshotUsesSameSafeNameAsStore()
    {
        var tracker = new GameSessionTracker(Store);
        var watch = Watch();
        Join(watch, 1, 42, Guid.NewGuid());
        Confirm(watch, 2);
        const string unsafeName = "roblox-player:private-fixture";
        tracker.Observe(watch, unsafeName, _start.AddSeconds(6));
        tracker.Observe(watch, unsafeName, _start.AddSeconds(8));
        Assert.Equal(GameSession.FallbackName(42), Assert.Single(tracker.Read()).Name);
        Assert.DoesNotContain(unsafeName, File.ReadAllText(HistoryFile));
    }

    [Fact]
    public void CorruptHistoryCannotInterruptPlayerLifecycleOrOverwriteEvidence()
    {
        const string broken = "{ malformed fixture";
        File.WriteAllText(HistoryFile, broken);
        var tracker = new GameSessionTracker(Store);
        var watch = Watch();
        Join(watch, 1, 42, Guid.NewGuid());
        Confirm(watch, 2);
        tracker.Observe(watch, "Fixture", _start.AddSeconds(6));
        tracker.Finish();
        Assert.Equal(broken, File.ReadAllText(HistoryFile));
    }

    [Fact]
    public void LongSilentGapAfterSleepIsNotCreditedToPlaytime()
    {
        var tracker = new GameSessionTracker(Store);
        var watch = Watch();
        Join(watch, 1, 42, Guid.NewGuid());
        Confirm(watch, 2);
        tracker.Observe(watch, "Fixture", _start.AddSeconds(6));
        tracker.Observe(watch, "Fixture", _start.AddHours(1));
        tracker.Observe(watch, "Fixture", _start.AddHours(1).AddSeconds(3));
        tracker.Finish();
        var rows = Store.Read().OrderBy(x => x.StartedUtc).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(TimeSpan.FromSeconds(4), rows[0].Duration);
        Assert.Equal(_start.AddHours(1), rows[1].StartedUtc);
        Assert.Equal(TimeSpan.FromSeconds(3), rows[1].Duration);
    }

    [Fact]
    public void OldConfirmationFromBeforeUnexpectedDelayDoesNotBackdatePlaytime()
    {
        var tracker = new GameSessionTracker(Store);
        var watch = Watch();
        Join(watch, 1, 42, Guid.NewGuid());
        Confirm(watch, 2);
        tracker.Observe(watch, "Fixture", _start.AddHours(1));
        Assert.Empty(Store.Read());
        tracker.Observe(watch, "Fixture", _start.AddHours(1).AddSeconds(1));
        tracker.Finish();
        var row = Assert.Single(Store.Read());
        Assert.Equal(_start.AddHours(1), row.StartedUtc);
        Assert.Equal(TimeSpan.FromSeconds(1), row.Duration);
    }

    [Fact]
    public void EarlierWallClockDoesNotEraseObservedDuration()
    {
        var tracker = new GameSessionTracker(Store);
        var watch = Watch();
        Join(watch, 1, 42, Guid.NewGuid());
        Confirm(watch, 2);
        tracker.Observe(watch, "Fixture", _start.AddSeconds(6));
        tracker.Observe(watch, "Fixture", _start.AddSeconds(12));
        tracker.Observe(watch, "Fixture", _start.AddSeconds(5));
        tracker.Finish();
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(Store.Read()).Duration);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
