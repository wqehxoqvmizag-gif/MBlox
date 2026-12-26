namespace MBlox.Desktop.Windows;

// One dispatch's observer, held until a confirmed join or a bounded wait. A
// Roblox bootstrap may exit before the real Player appears. Do not bind a
// pre-existing game merely because it is running.
internal sealed class PlayerLaunchProbe(DateTimeOffset since, long? expectedPlace,
    IEnumerable<PlayerIdentity> baseline, int? preferredPid = null) : IDisposable
{
    private readonly HashSet<PlayerIdentity> _baseline = baseline.ToHashSet();
    private readonly Dictionary<PlayerIdentity, PlayerGameWatch> _probes = [];
    private readonly object _gate = new();
    private bool _disposed;

    internal DateTimeOffset Since { get; } = since;

    internal static PlayerIdentity? SelectFresh(IEnumerable<PlayerIdentity> running,
        IReadOnlySet<PlayerIdentity> baseline, int? preferredPid)
    {
        var fresh = running.Where(p => !baseline.Contains(p)).Distinct().ToArray();
        if (preferredPid.HasValue)
        {
            var exact = fresh.Where(p => p.Pid == preferredPid.Value).ToArray();
            if (exact.Length == 1) return exact[0];
        }
        return fresh.Length == 1 ? fresh[0] : null;
    }

    internal PlayerGameWatch? Find()
    {
        var running = PlayerIdentity.Running();
        if (!Prune(running)) return null;
        if (SelectFresh(running, _baseline, preferredPid) is { } fresh)
            return Take(fresh);

        var newer = running.Where(p => !_baseline.Contains(p)).ToArray();
        // Multiple fresh processes may overlap during an update. Only a
        // unique matching post-dispatch join can disambiguate those. When
        // no fresh process exists, only a sole existing process can be reused.
        PlayerIdentity[] candidates = newer.Length is > 1 and <= 4 && expectedPlace.HasValue ? newer
            : newer.Length == 0 && running.Length == 1 &&
              (expectedPlace.HasValue || preferredPid == running[0].Pid) ? running : [];
        if (candidates.Length == 0) return null;

        return FindConfirmed(candidates);
    }

    internal static PlayerIdentity[] AlternativeCandidates(IEnumerable<PlayerIdentity> running,
        IReadOnlySet<PlayerIdentity> baseline, PlayerIdentity current, long? expectedPlace)
    {
        if (expectedPlace is not > 0) return [];
        var candidates = running.Where(p => p != current && !baseline.Contains(p)).Distinct().Take(5).ToArray();
        return candidates.Length <= 4 ? candidates : [];
    }

    internal PlayerGameWatch? FindConfirmedAlternative(PlayerIdentity current)
    {
        var running = PlayerIdentity.Running();
        return Prune(running) ? FindConfirmed(AlternativeCandidates(running, _baseline, current, expectedPlace)) : null;
    }

    private bool Prune(PlayerIdentity[] running)
    {
        PlayerGameWatch[] retired;
        lock (_gate)
        {
            if (_disposed) return false;
            var stale = _probes.Keys.Where(p => !running.Contains(p)).ToArray();
            retired = stale.Select(p => _probes[p]).ToArray();
            foreach (var identity in stale) _probes.Remove(identity);
        }
        foreach (var observer in retired) observer.Close();
        return true;
    }

    private PlayerGameWatch? FindConfirmed(IEnumerable<PlayerIdentity> candidates)
    {
        var confirmed = new List<PlayerIdentity>();
        foreach (var candidate in candidates)
        {
            PlayerGameWatch observer;
            lock (_gate)
            {
                if (_disposed) return null;
                if (!_probes.TryGetValue(candidate, out observer!))
                    _probes[candidate] = observer = new(candidate, Since, expectedPlace);
            }
            bool available = observer.Poll();
            if (available && observer.Joined && !observer.Ended && observer.Process.Alive()) confirmed.Add(candidate);
        }
        return confirmed.Count == 1 ? Take(confirmed[0]) : null;
    }

    private PlayerGameWatch? Take(PlayerIdentity player)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            return _probes.Remove(player, out var watch) ? watch : new(player, Since, expectedPlace);
        }
    }

    public void Dispose()
    {
        PlayerGameWatch[] remaining;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            remaining = _probes.Values.ToArray();
            _probes.Clear();
        }
        foreach (var watch in remaining) watch.Close();
    }
}

// Pure lifecycle decisions shared by the WPF window and tests: a failed or
// transient startup isn't a completed game, and a short log-only disconnect
// may be the beginning of a reconnect in the same live process.
internal sealed class PlayerLaunchFlow(DateTimeOffset started)
{
    internal static readonly TimeSpan StartupWindow = TimeSpan.FromSeconds(90);
    internal static readonly TimeSpan DisconnectGrace = TimeSpan.FromSeconds(5);
    internal enum Decision { Wait, Confirmed, StillJoined, Reconnecting, End }

    internal bool EverConfirmed { get; private set; }
    internal bool Joined { get; private set; }
    private long _confirmation;
    private DateTimeOffset? _endedAt;

    internal Decision Observe(bool alive, bool joined, bool ended, long confirmation, DateTimeOffset now)
    {
        if (!alive)
        {
            Joined = false;
            return EverConfirmed || now - started >= StartupWindow ? Decision.End : Decision.Wait;
        }
        if (joined)
        {
            bool changed = !Joined || _confirmation != confirmation;
            Joined = EverConfirmed = true;
            _confirmation = confirmation;
            _endedAt = null;
            return changed ? Decision.Confirmed : Decision.StillJoined;
        }

        bool wasJoined = Joined;
        Joined = false;
        // An early disconnect marker or missing log is not grounds to hide
        // or restore a launcher whose requested game never joined.
        if (!EverConfirmed) return Decision.Wait;
        if (ended) _endedAt ??= now;
        else _endedAt = null;
        if (_endedAt is { } time && now - time >= DisconnectGrace) return Decision.End;
        return wasJoined ? Decision.Reconnecting : Decision.Wait;
    }
}
