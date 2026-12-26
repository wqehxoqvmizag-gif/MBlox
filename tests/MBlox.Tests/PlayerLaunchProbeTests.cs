using MBlox.Desktop.Windows;
using Decision = MBlox.Desktop.Windows.PlayerLaunchFlow.Decision;

namespace MBlox.Tests;

public sealed class PlayerLaunchProbeTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-26T12:00:00Z");
    private readonly PlayerIdentity _existing = new(100, 1);
    private readonly PlayerIdentity _bootstrap = new(200, 2);
    private readonly PlayerIdentity _replacement = new(300, 3);

    [Fact]
    public void FreshSelectionIgnoresUnrelatedExistingPlayerAndRecognizesReplacement()
    {
        var before = new HashSet<PlayerIdentity> { _existing };
        Assert.Null(PlayerLaunchProbe.SelectFresh([_existing], before, null));
        Assert.Equal(_bootstrap, PlayerLaunchProbe.SelectFresh([_existing, _bootstrap], before, null));
        Assert.Equal(_replacement, PlayerLaunchProbe.SelectFresh([_existing, _replacement], before, null));
        // PID reuse alone cannot be mistaken for the prior process identity.
        var reused = new PlayerIdentity(_existing.Pid, 4);
        Assert.Equal(reused, PlayerLaunchProbe.SelectFresh([reused], before, null));
    }

    [Fact]
    public void ExactBrowserProcessWinsButAmbiguityWithoutProofDoesNot()
    {
        var before = new HashSet<PlayerIdentity> { _existing };
        Assert.Null(PlayerLaunchProbe.SelectFresh([_existing, _bootstrap, _replacement], before, null));
        Assert.Equal(_replacement, PlayerLaunchProbe.SelectFresh([_existing, _bootstrap, _replacement], before, _replacement.Pid));
        Assert.Null(PlayerLaunchProbe.SelectFresh([_existing, _bootstrap, _replacement], before, _existing.Pid));
    }

    [Fact]
    public void AStillRunningBootstrapDoesNotPreventProbingAnExactAlternative()
    {
        var before = new HashSet<PlayerIdentity> { _existing };
        Assert.Equal(new[] { _replacement }, PlayerLaunchProbe.AlternativeCandidates(
            [_existing, _bootstrap, _replacement], before, _bootstrap, 42));
        Assert.Empty(PlayerLaunchProbe.AlternativeCandidates(
            [_existing, _bootstrap, _replacement], before, _bootstrap, null));
    }

    [Fact]
    public void SlowStartupAndTransientBootstrapNeverCountAsGameEnd()
    {
        var flow = new PlayerLaunchFlow(Start);
        Assert.Equal(Decision.Wait, flow.Observe(false, false, false, 0, Start.AddSeconds(6)));
        Assert.Equal(Decision.Wait, flow.Observe(true, false, true, 0, Start.AddSeconds(8)));
        Assert.Equal(Decision.Wait, flow.Observe(false, false, true, 0, Start.AddSeconds(12)));
        Assert.False(flow.EverConfirmed);
        Assert.Equal(Decision.Confirmed, flow.Observe(true, true, false, 1, Start.AddSeconds(25)));
        Assert.True(flow.EverConfirmed);
    }

    [Fact]
    public void UnavailableLogWhileSamePlayerLivesDoesNotCauseTimeoutRestore()
    {
        var flow = new PlayerLaunchFlow(Start);
        Assert.Equal(Decision.Wait, flow.Observe(true, false, false, 0, Start.AddMinutes(2)));
        Assert.False(flow.EverConfirmed);
        Assert.Equal(Decision.End, flow.Observe(false, false, false, 0, Start.AddMinutes(2)));
    }

    [Fact]
    public void ConfirmedGameLogDisconnectGetsGraceAndRejoinIsAChange()
    {
        var flow = new PlayerLaunchFlow(Start);
        Assert.Equal(Decision.Confirmed, flow.Observe(true, true, false, 1, Start.AddSeconds(1)));
        Assert.Equal(Decision.StillJoined, flow.Observe(true, true, false, 1, Start.AddSeconds(2)));
        Assert.Equal(Decision.Reconnecting, flow.Observe(true, false, true, 1, Start.AddSeconds(3)));
        Assert.False(flow.Joined);
        Assert.Equal(Decision.Wait, flow.Observe(true, false, true, 1, Start.AddSeconds(6)));
        Assert.Equal(Decision.Confirmed, flow.Observe(true, true, false, 2, Start.AddSeconds(7)));
        Assert.Equal(Decision.Confirmed, flow.Observe(true, true, false, 3, Start.AddSeconds(8)));
        Assert.Equal(Decision.Reconnecting, flow.Observe(true, false, true, 3, Start.AddSeconds(9)));
        Assert.Equal(Decision.End, flow.Observe(true, false, true, 3, Start.AddSeconds(14)));
    }

    [Fact]
    public void ConfirmedProcessExitStopsActivityImmediately()
    {
        var flow = new PlayerLaunchFlow(Start);
        Assert.Equal(Decision.Confirmed, flow.Observe(true, true, false, 1, Start.AddSeconds(3)));
        Assert.Equal(Decision.End, flow.Observe(false, true, false, 1, Start.AddSeconds(4)));
        Assert.False(flow.Joined);
    }
}
