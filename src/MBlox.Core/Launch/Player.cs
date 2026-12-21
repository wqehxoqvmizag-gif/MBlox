namespace MBlox.Core.Launch;

public enum PlayerStatus
{
    Ready,
    NotInstalled,
    RegistrationMissing,
    DifferentHandler,
    CheckFailed
}

public sealed record PlayerInstallation(PlayerStatus Status, string? Version = null, string? Path = null);

public enum DispatchResult { Sent, Cancelled, NoAssociation, Failed }

public interface IPlayerLocator
{
    PlayerInstallation Find();
}

public interface IPlayerLauncher
{
    DispatchResult Open(LaunchTarget target);
}
