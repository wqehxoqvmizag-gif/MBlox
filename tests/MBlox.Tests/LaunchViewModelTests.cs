using MBlox.Core.Launch;
using MBlox.Desktop.UI;

namespace MBlox.Tests;

public sealed class LaunchViewModelTests : IPlayerLocator, IPlayerLauncher
{
    private PlayerStatus _status = PlayerStatus.Ready;
    private DispatchResult _dispatch = DispatchResult.Sent;
    private int _queries;
    private Action? _onFirstProbe;

    PlayerInstallation IPlayerLocator.Find()
    {
        if (Interlocked.Increment(ref _queries) == 1 && _onFirstProbe is not null)
        {
            _onFirstProbe();
            return new(PlayerStatus.NotInstalled);
        }
        return new(_status);
    }

    DispatchResult IPlayerLauncher.Open(LaunchTarget target) => _dispatch;

    private LaunchViewModel CreateModel() => new(new LaunchService(this, this));

    [Fact]
    public async Task EmptySubmissionShowsFeedbackAndEditingClearsIt()
    {
        var model = CreateModel();
        Assert.False(model.InputError);
        await model.LaunchCommand.ExecuteAsync(null);
        Assert.True(model.InputError);
        Assert.Equal(StepState.Problem, model.Panel.Target);
        model.TargetText = "123:";
        Assert.True(model.InputError);
        model.TargetText = "123";
        Assert.False(model.InputError);
        Assert.Equal(StepState.Complete, model.Panel.Target);
        Assert.Equal(0, _queries);
    }

    [Theory]
    [InlineData(PlayerStatus.NotInstalled, true)]
    [InlineData(PlayerStatus.RegistrationMissing, true)]
    [InlineData(PlayerStatus.DifferentHandler, false)]
    [InlineData(PlayerStatus.CheckFailed, false)]
    public async Task DetectionExplainsTheProblemAndF5Recovers(PlayerStatus status, bool install)
    {
        var model = CreateModel();
        model.TargetText = "920587237";
        _status = status;
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.False(model.PlayerReady);
        Assert.Equal(install, model.Panel.OfferInstall);
        Assert.Equal(StepState.Problem, model.Panel.Player);
        _status = PlayerStatus.Ready;
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.True(model.PlayerReady);
        Assert.False(model.Panel.OfferInstall);
        Assert.Equal("920587237", model.TargetText);
    }

    [Fact]
    public async Task LateStartupProbeCannotReplaceNewerLaunchState()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _onFirstProbe = () =>
        {
            entered.SetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        };
        var model = CreateModel();
        var initial = model.RefreshCommand.ExecuteAsync(null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            model.TargetText = "123";
            await model.LaunchCommand.ExecuteAsync(null);
        }
        finally
        {
            release.Set();
        }
        await initial;
        Assert.False(model.Checking);
        Assert.True(model.PlayerReady);
        Assert.Equal(StepState.Complete, model.Panel.Launch);
        Assert.Equal("Запрос передан Windows", model.Panel.Heading);
    }

    [Theory]
    [InlineData(DispatchResult.Failed, StepState.Problem)]
    [InlineData(DispatchResult.Cancelled, StepState.Pending)]
    [InlineData(DispatchResult.Sent, StepState.Complete)]
    public async Task DispatchUpdatesStatusAndReleasesInput(DispatchResult dispatch, StepState expected)
    {
        var model = CreateModel();
        model.TargetText = "123";
        _dispatch = dispatch;
        await model.LaunchCommand.ExecuteAsync(null);
        Assert.Equal(expected, model.Panel.Launch);
        Assert.False(model.Launching);
        Assert.True(model.LaunchCommand.CanExecute(null));
        model.TargetText = "";
        Assert.Equal(StepState.Active, model.Panel.Target);
        Assert.Equal(StepState.Pending, model.Panel.Launch);
    }
}
