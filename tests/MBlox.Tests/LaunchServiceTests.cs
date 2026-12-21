using MBlox.Core.Launch;

namespace MBlox.Tests;

public sealed class LaunchServiceTests
{
    private readonly FakePlayer _player = new();
    private readonly FakeClock _clock = new();

    private LaunchService CreateService() => new(_player, _player, _clock);

    [Fact]
    public async Task InvalidInputStopsBeforeDetection()
    {
        List<LaunchStep> steps = [];
        var result = await CreateService().LaunchAsync("0", steps.Add);
        Assert.Equal(LaunchOutcome.InvalidTarget, result.Outcome);
        Assert.Equal(TargetError.InvalidPlaceId, result.Error);
        Assert.Equal([LaunchStep.Validate], steps);
        Assert.Equal(0, _player.FindCount);
        Assert.Empty(_player.Requests);
    }

    [Fact]
    public async Task ValidRequestChecksBeforeDispatchAndPreservesJob()
    {
        List<LaunchStep> steps = [];
        var result = await CreateService().LaunchAsync("123:84684d57-3d9b-4281-8515-bc99fe9c2764", steps.Add);

        Assert.Equal([LaunchStep.Validate, LaunchStep.CheckPlayer, LaunchStep.Dispatch], steps);
        Assert.Equal(LaunchOutcome.Sent, result.Outcome);
        Assert.Equal("0.1", result.Player?.Version);
        Assert.Equal("roblox://placeId=123&gameInstanceId=84684d57-3d9b-4281-8515-bc99fe9c2764",
            Assert.Single(_player.Requests));
    }

    [Theory]
    [InlineData(PlayerStatus.NotInstalled)]
    [InlineData(PlayerStatus.RegistrationMissing)]
    [InlineData(PlayerStatus.DifferentHandler)]
    [InlineData(PlayerStatus.CheckFailed)]
    public async Task RechecksPlayerEvenAfterSuccessfulStartupProbe(PlayerStatus status)
    {
        var service = CreateService();
        Assert.Equal(PlayerStatus.Ready, (await service.CheckPlayerAsync()).Status);
        _player.Installation = new(status);
        List<LaunchStep> steps = [];
        var result = await service.LaunchAsync("123", steps.Add);
        Assert.Equal(LaunchOutcome.PlayerUnavailable, result.Outcome);
        Assert.Equal(status, result.Player?.Status);
        Assert.Equal([LaunchStep.Validate, LaunchStep.CheckPlayer], steps);
        Assert.Equal(2, _player.FindCount);
        Assert.Empty(_player.Requests);
    }

    [Theory]
    [InlineData(DispatchResult.NoAssociation, LaunchOutcome.PlayerUnavailable)]
    [InlineData(DispatchResult.Failed, LaunchOutcome.Failed)]
    [InlineData(DispatchResult.Cancelled, LaunchOutcome.Cancelled)]
    public async Task FailedDispatchIsRetryableImmediately(DispatchResult dispatch, LaunchOutcome outcome)
    {
        var service = CreateService();
        _player.Result = dispatch;
        var result = await service.LaunchAsync("123");
        Assert.Equal(outcome, result.Outcome);
        if (dispatch == DispatchResult.NoAssociation)
            Assert.Equal(PlayerStatus.RegistrationMissing, result.Player?.Status);
        _player.Result = DispatchResult.Sent;
        Assert.Equal(LaunchOutcome.Sent, (await service.LaunchAsync("123")).Outcome);
        Assert.Equal(2, _player.Requests.Count);
    }

    [Fact]
    public async Task PreventsDoubleEnterEvenAfterVeryFastDispatch()
    {
        var service = CreateService();
        Assert.Equal(LaunchOutcome.Sent, (await service.LaunchAsync("00123")).Outcome);
        Assert.Equal(LaunchOutcome.Duplicate, (await service.LaunchAsync("123")).Outcome);
        Assert.Single(_player.Requests);
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(LaunchOutcome.Sent, (await service.LaunchAsync("123")).Outcome);
        Assert.Equal(2, _player.Requests.Count);
    }

    [Fact]
    public async Task DifferentJobIsNotADuplicate()
    {
        var service = CreateService();
        await service.LaunchAsync("123");
        var result = await service.LaunchAsync("123:84684d57-3d9b-4281-8515-bc99fe9c2764");
        Assert.Equal(LaunchOutcome.Sent, result.Outcome);
        Assert.Equal(2, _player.Requests.Count);
    }

    [Fact]
    public async Task DoesNotRunTwoConcurrentLaunches()
    {
        using var release = new ManualResetEventSlim();
        _player.OnFind = () => Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        var service = CreateService();
        var first = service.LaunchAsync("123");
        try
        {
            Assert.Equal(LaunchOutcome.Busy, (await service.LaunchAsync("456")).Outcome);
        }
        finally
        {
            release.Set();
        }
        Assert.Equal(LaunchOutcome.Sent, (await first).Outcome);
        Assert.Single(_player.Requests);
    }

    private sealed class FakePlayer : IPlayerLocator, IPlayerLauncher
    {
        public PlayerInstallation Installation { get; set; } = new(PlayerStatus.Ready, "0.1");
        public int FindCount { get; private set; }
        public List<string> Requests { get; } = [];
        public DispatchResult Result { get; set; } = DispatchResult.Sent;
        public Action? OnFind { get; set; }

        public PlayerInstallation Find()
        {
            FindCount++;
            OnFind?.Invoke();
            return Installation;
        }

        public DispatchResult Open(LaunchTarget target)
        {
            Requests.Add(target.ToRobloxUri());
            return Result;
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void Advance(TimeSpan amount) => _now += amount.Ticks;
    }
}
