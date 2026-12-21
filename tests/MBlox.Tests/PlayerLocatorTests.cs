using MBlox.Core.Launch;
using MBlox.Desktop.Windows;

namespace MBlox.Tests;

public sealed class PlayerLocatorTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mblox-test-");
    private PlayerInstallation Detect(string? handler) =>
        WindowsPlayerLocator.Inspect(handler, [_root.FullName]);

    [Theory]
    [InlineData("RobloxPlayerBeta.exe")]
    [InlineData("ROBLOXPLAYERLAUNCHER.EXE")]
    public void ReadsRegisteredFileAndHandlesSpaces(string name)
    {
        string path = CreateFile(name);
        var player = Detect($"\"{path}\"");
        Assert.Equal(PlayerStatus.Ready, player.Status);
        Assert.Equal(path, player.Path);
    }

    [Fact]
    public void AnotherHandlerDoesNotGetReplacedOrUsed()
    {
        CreateFile("RobloxPlayerBeta.exe");
        Assert.Equal(PlayerStatus.DifferentHandler, Detect(CreateFile("Other.exe")).Status);
    }

    [Fact]
    public void StaleRegistrationDoesNotCountAsReady() =>
        Assert.Equal(PlayerStatus.RegistrationMissing, Detect(Path.Combine(_root.FullName, "RobloxPlayerBeta.exe")).Status);

    [Fact]
    public void VersionFolderAloneCannotLaunchTheGame()
    {
        CreateFile("RobloxPlayerBeta.exe");
        Assert.Equal(PlayerStatus.RegistrationMissing, Detect(null).Status);
    }

    [Fact]
    public void StudioAloneIsNotPlayer()
    {
        CreateFile("RobloxStudioBeta.exe");
        Assert.Equal(PlayerStatus.NotInstalled, Detect(null).Status);
    }

    [Fact]
    public void NoInstallation() => Assert.Equal(PlayerStatus.NotInstalled, Detect(null).Status);

    private string CreateFile(string name)
    {
        string directory = Path.Combine(_root.FullName, "Roblox", "Versions", "version-test 01");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, name);
        // A managed PE file provides real version metadata without installing or running Roblox.
        File.Copy(typeof(PlayerLocatorTests).Assembly.Location, file);
        return file;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
