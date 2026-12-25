using System.IO;
using System.Security;
using MBlox.Core.Sessions;

namespace MBlox.Desktop.Windows;

// The local activity log records positive observations of one PlayerGameWatch,
// independent of Discord and of the requested launch destination. Checkpoints
// are complete elapsed intervals: a crash can lose a small tail, never invent play.
internal sealed class GameSessionTracker(GameSessionStore store)
{
    internal static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxObservationGap = TimeSpan.FromSeconds(10);
    private GameSession? _active;
    private PlayerGameWatch? _source;
    private long _confirmation;
    private DateTimeOffset _nextCheckpoint;
    private PlayerGameWatch? _pausedSource;
    private long _pausedConfirmation;

    internal void Observe(PlayerGameWatch watch, string? name, DateTimeOffset observed, bool available = true)
    {
        if (!available)
        {
            Finish();
            if (watch.Joined) { _pausedSource = watch; _pausedConfirmation = watch.Confirmation; }
            return;
        }

        if (!watch.Joined || watch.Ended || watch.ObservedPlace is not > 0 ||
            watch.ConfirmedSince is not DateTimeOffset joined)
        {
            Finish();
            return;
        }

        long place = watch.ObservedPlace.Value;
        var now = observed.ToUniversalTime();
        string label = string.IsNullOrWhiteSpace(name) ? GameSession.FallbackName(place) : name;

        // The normal UI timer polls every second. A long wall-clock jump or
        // suspended launcher cannot prove that the intervening time was played.
        if (_active != null && _source == watch && _confirmation == watch.Confirmation &&
            now - _active.EndedUtc > MaxObservationGap)
        {
            Finish();
            _pausedSource = watch;
            _pausedConfirmation = watch.Confirmation;
        }

        if (_active == null || _source != watch || _confirmation != watch.Confirmation)
        {
            // A rejoin may be fully observed during one poll. Each confirmation
            // has its own identity, even when the destination did not change.
            var priorEnd = _active?.EndedUtc;
            bool resumed = _pausedSource == watch && _pausedConfirmation == watch.Confirmation;
            Finish();
            // The interval while the log was unavailable cannot be recovered
            // from an earlier confirmation, even when the process is unchanged.
            var start = !resumed && joined < now && now - joined <= MaxObservationGap ? joined : now;
            if (priorEnd.HasValue && priorEnd.Value > start) start = priorEnd.Value < now ? priorEnd.Value : now;
            _active = new(place, label, start, start);
            _source = watch;
            _confirmation = watch.Confirmation;
            _nextCheckpoint = DateTimeOffset.MinValue;
        }

        // Clock adjustment must not shrink a confirmed interval or make it negative.
        if (now > _active.EndedUtc)
        {
            var next = GameSession.Create(place, string.IsNullOrWhiteSpace(name) ? _active.Name : label, _active.StartedUtc, now);
            if (next != null)
            {
                if (next.Name == GameSession.FallbackName(place) && _active.EndedUtc > _active.StartedUtc)
                    next = next with { Name = _active.Name };
                _active = next;
            }
        }
        if (now >= _nextCheckpoint && _active.EndedUtc > _active.StartedUtc)
        {
            bool saved = Save(_active);
            _nextCheckpoint = now.Add(saved ? CheckpointInterval : TimeSpan.FromSeconds(5));
        }
    }

    // Called on disconnect, process exit, replacement and app close. Do not
    // estimate the duration between the last confirmed poll and this callback.
    internal void Finish()
    {
        if (_active is { } elapsed && elapsed.EndedUtc > elapsed.StartedUtc) Save(elapsed);
        _active = null;
        _source = null;
        _pausedSource = null;
    }

    internal IReadOnlyList<GameSession> Read()
    {
        var saved = store.Read();
        if (_active is not { } observed ||
            GameSession.Create(observed.PlaceId, observed.Name, observed.StartedUtc, observed.EndedUtc) is not { } active)
            return saved;
        var checkpoint = saved.FirstOrDefault(x => x.PlaceId == active.PlaceId && x.StartedUtc == active.StartedUtc);
        if (checkpoint != null)
        {
            if (checkpoint.EndedUtc >= active.EndedUtc) return saved;
            if (active.Name == GameSession.FallbackName(active.PlaceId)) active = active with { Name = checkpoint.Name };
        }

        // Show the last observed active interval without double-counting its
        // earlier persisted checkpoint or pretending the timer continued unseen.
        return saved.Where(x => x.PlaceId != active.PlaceId || x.StartedUtc != active.StartedUtc)
            .Append(active).OrderByDescending(x => x.EndedUtc).ToArray();
    }

    private bool Save(GameSession elapsed)
    {
        try
        {
            store.Record(elapsed.PlaceId, elapsed.Name, elapsed.StartedUtc, elapsed.EndedUtc);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
            or InvalidDataException or System.Text.Json.JsonException)
        {
            // Disk errors in optional history must never interrupt the launcher,
            // session monitor, or Discord clear. Earlier atomic checkpoints survive.
            return false;
        }
    }
}
