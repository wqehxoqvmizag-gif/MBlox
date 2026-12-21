using MBlox.Core.FastFlags;

namespace MBlox.Core.Launch;

public enum LaunchStep { Validate, CheckPlayer, ApplyFlags, Dispatch }
public enum LaunchOutcome { Sent, InvalidTarget, PlayerUnavailable, Cancelled, Failed, Busy, Duplicate, FlagsBlocked, RestoreBlocked }

public sealed record LaunchResult(LaunchOutcome Outcome,
    PlayerInstallation? Player = null, TargetError Error = TargetError.None, string? Message = null);

/// <summary>Runs a single request through validation, fresh detection and OS handoff.</summary>
public sealed class LaunchService(IPlayerLocator locator, IPlayerLauncher launcher, TimeProvider? clock = null,
    FastFlagStore? flags = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(2);
    private LaunchTarget? _lastSent;
    private long _sentAt;
    private int _launching;

    public Task<PlayerInstallation> CheckPlayerAsync() => Task.Run(locator.Find);

    public async Task<LaunchResult> LaunchAsync(string? input, Action<LaunchStep>? onStep = null,
        FlagPlan? plan = null)
    {
        if (Interlocked.Exchange(ref _launching, 1) != 0)
            return new(LaunchOutcome.Busy);

        try
        {
            onStep?.Invoke(LaunchStep.Validate);
            if (!LaunchTarget.TryParse(input, out var target, out var error))
                return new(LaunchOutcome.InvalidTarget, Error: error);

            if (target == _lastSent && _clock.GetElapsedTime(_sentAt) < RepeatWindow)
                return new(LaunchOutcome.Duplicate);

            // Never rely on the startup probe. Roblox may have updated since then.
            onStep?.Invoke(LaunchStep.CheckPlayer);
            var player = await CheckPlayerAsync();
            if (player.Status != PlayerStatus.Ready)
                return new(LaunchOutcome.PlayerUnavailable, player);

            if (plan != null)
            {
                if (flags == null) return new(LaunchOutcome.FlagsBlocked, player, Message: "FastFlags недоступны.");
                onStep?.Invoke(LaunchStep.ApplyFlags);
                try
                {
                    await Task.Run(() => flags.Apply(player, plan));
                }
                catch (Exception ex) when (FlagErrors.IsExpected(ex))
                {
                    return new(LaunchOutcome.FlagsBlocked, player, Message: FlagErrors.Describe(ex));
                }
            }

            DispatchResult result;
            try
            {
                onStep?.Invoke(LaunchStep.Dispatch);
                result = await Task.Run(() => launcher.Open(target));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or System.ComponentModel.Win32Exception)
            {
                result = DispatchResult.Failed;
            }
            if (result != DispatchResult.Sent && plan is { Changes.Count: > 0 })
            {
                try
                {
                    await Task.Run(() => flags!.UndoFailedLaunch(player, plan));
                }
                catch (Exception ex) when (FlagErrors.IsExpected(ex))
                {
                    return new(LaunchOutcome.RestoreBlocked, player, Message: FlagErrors.Describe(ex));
                }
            }
            switch (result)
            {
                case DispatchResult.Sent:
                    _lastSent = target;
                    _sentAt = _clock.GetTimestamp();
                    return new(LaunchOutcome.Sent, player);
                case DispatchResult.Cancelled:
                    return new(LaunchOutcome.Cancelled, player);
                case DispatchResult.NoAssociation:
                    return new(LaunchOutcome.PlayerUnavailable, new(PlayerStatus.RegistrationMissing));
                default:
                    return new(LaunchOutcome.Failed, player);
            }
        }
        finally
        {
            Volatile.Write(ref _launching, 0);
        }
    }
}
