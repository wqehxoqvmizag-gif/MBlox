using MBlox.Desktop.Windows;

namespace MBlox.Tests;

public sealed class BrowserProtocolTests
{
    private const string Play = "roblox-player:1+launchmode:play";
    // Deliberately fake. No real tickets, instances, account IDs or network requests in this suite.
    private static string WithEndpoint(string endpoint) =>
        Play + "+gameinfo:dummy-only+placelauncherurl:" + Uri.EscapeDataString(endpoint) +
        "+browsertrackerid:0+robloxLocale:en_us+gameLocale:en_us+channel:+LaunchExp:InApp";

    [Fact]
    public void ReadsOnlyPlaceFromExpectedEndpointAndPreservesOriginalAsOneArgument()
    {
        string raw = WithEndpoint("https://www.roblox.com/Game/PlaceLauncher.ashx?request=RequestGame&placeId=123");
        Assert.True(BrowserProtocol.IsValidLaunch(raw));
        Assert.True(BrowserProtocol.TryReadLaunch(raw, out long? place));
        Assert.Equal(123L, place);
        var path = Path.Combine(Path.GetTempPath(), "fixture with spaces", "RobloxPlayerBeta.exe");
        var info = BrowserProtocol.PlayerStartInfo(path, raw);
        Assert.Equal(path, info.FileName);
        Assert.Equal(Path.GetDirectoryName(path), info.WorkingDirectory);
        Assert.False(info.UseShellExecute);
        Assert.Empty(info.Arguments);
        Assert.Equal(raw, Assert.Single(info.ArgumentList));
    }

    [Theory]
    [InlineData("Roblox-player:1+robloxLocale:en_us+LAUNCHMODE:PLAY")]
    [InlineData("roblox-player:1+launchmode:play+LaunchExp:InApp")]
    public void OrdinaryPlayNeedNotContainPlaceMetadata(string raw)
    {
        Assert.True(BrowserProtocol.TryReadLaunch(raw, out var place));
        Assert.Null(place);
    }

    [Theory]
    [InlineData("roblox-player:1+launchmode:app")]
    [InlineData("roblox-player:1+launchmode:App+robloxLocale:en_us+gameLocale:en_us+LaunchExp:InApp")]
    [InlineData("roblox-player:1+channel:+gameLocale:en_us+launchmode:app")]
    public void DocumentedDesktopAppLaunchIsForwardedButIsNotGamePlay(string raw)
    {
        Assert.True(BrowserProtocol.IsValidLaunch(raw));
        Assert.True(BrowserProtocol.IsAppLaunch(raw));
        Assert.True(BrowserProtocol.TryReadLaunch(raw, out var place));
        Assert.Null(place);
        Assert.False(BrowserProtocol.IsOrdinaryPublicLaunch(raw));
        Assert.False(BrowserProtocol.IsAppLaunch(Play));
    }

    [Theory]
    [InlineData("roblox-player:1+launchmode:app+gameinfo:dummy")]
    [InlineData("roblox-player:1+launchmode:app+launchtime:1")]
    [InlineData("roblox-player:1+launchmode:app+browsertrackerid:0")]
    [InlineData("roblox-player:1+launchmode:app+channel:%2Fnotanidentifier")]
    [InlineData("roblox-player:1+launchmode:app+LaunchExp:other")]
    [InlineData("roblox-player:1+launchmode:app+robloxLocale:https://example.invalid")]
    [InlineData("roblox-player:1+launchmode:app+launchmode:play")]
    [InlineData("roblox-player:1+launchmode:app+placelauncherurl:https://www.roblox.com/Game/PlaceLauncher.ashx?placeId=123")]
    public void HomeLaunchNeverAcceptsGameJoinOrUnexpectedFields(string raw)
    {
        Assert.False(BrowserProtocol.IsValidLaunch(raw));
        Assert.False(BrowserProtocol.IsAppLaunch(raw));
        Assert.False(BrowserProtocol.IsOrdinaryPublicLaunch(raw));
        Assert.False(BrowserProtocol.TryReadLaunch(raw, out var place));
        Assert.Null(place);
    }

    [Theory]
    [InlineData("placeId=1&placeId=777")]
    [InlineData("placeId=0")]
    [InlineData("placeId=-3")]
    [InlineData("placeId=18446744073709551615")]
    [InlineData("placeId=abcd")]
    [InlineData("request=RequestFollowUser")]
    public void MissingOrAmbiguousMetadataDoesNotPublishWrongPlace(string query)
    {
        string raw = WithEndpoint("https://assetgame.roblox.com/game/PlaceLauncher.ashx?" + query);
        Assert.True(BrowserProtocol.TryReadLaunch(raw, out long? place));
        Assert.Null(place);
    }

    [Fact]
    public void OnlyOrdinaryPlayCanRequestSeparatePublicServerVerification()
    {
        const string endpoint = "https://www.roblox.com/Game/PlaceLauncher.ashx?request=RequestGame&placeId=123" +
            "&isPlayTogetherGame=false&referredByPlayerId=0&browserTrackerId=100" +
            "&joinAttemptId=a704df46-7886-45f1-bc21-dd2205e157f0&joinAttemptOrigin=PlayButton";
        Assert.True(BrowserProtocol.IsOrdinaryPublicLaunch(WithEndpoint(endpoint)));
        Assert.False(BrowserProtocol.IsOrdinaryPublicLaunch(Play));
    }

    [Theory]
    [InlineData("placeId=123")]
    [InlineData("request=RequestGame")]
    [InlineData("request=RequestGame&placeId=123&linkCode=example")]
    [InlineData("request=RequestGame&placeId=123&gameId=opaque")]
    [InlineData("request=RequestGame&placeId=123&followUserId=7")]
    [InlineData("request=RequestGame&placeId=123&isPlayTogetherGame=true")]
    [InlineData("request=RequestGame&placeId=123&referredByPlayerId=7")]
    [InlineData("request=RequestGame&placeId=123&unknown=0")]
    [InlineData("request=RequestGame&placeId=123&request=RequestGame")]
    [InlineData("request=RequestGame&placeId=123&placeId=456")]
    [InlineData("request=RequestGameJob&placeId=123")]
    [InlineData("request=RequestPrivateGame&placeId=123")]
    public void OtherRequestsStillLaunchButCannotEnableFriendJoin(string query)
    {
        var raw = WithEndpoint("https://www.roblox.com/game/PlaceLauncher.ashx?" + query);
        Assert.True(BrowserProtocol.IsValidLaunch(raw));
        Assert.False(BrowserProtocol.IsOrdinaryPublicLaunch(raw));
    }

    [Fact]
    public void PrivateServerParametersAreNotExposedAsJoinDataOrIdentity()
    {
        string raw = WithEndpoint("https://www.roblox.com/Game/PlaceLauncher.ashx?request=RequestPrivateGame&placeId=987&linkCode=example-only");
        Assert.True(BrowserProtocol.TryReadLaunch(raw, out long? place));
        Assert.Equal(987L, place); // The only public metadata available is a place, never a server or account.
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("roblox://placeId=123")]
    [InlineData("roblox-studio:1+launchmode:play")]
    [InlineData("roblox-player:2+launchmode:play")]
    [InlineData("roblox-player:1+launchmode:edit")]
    [InlineData("roblox-player:1+gameLocale:en_us")]
    [InlineData(Play + "+launchmode:play")]
    [InlineData(Play + "+-other")]
    [InlineData(Play + "+unknowncommand:value")]
    [InlineData(Play + "+gameinfo:dummy\" --switch")]
    [InlineData(Play + "+channel:a\nanother")]
    [InlineData(Play + "+channel:a\0b")]
    public void RejectsUnsupportedOrMalformedCommands(string? raw)
    {
        Assert.False(BrowserProtocol.TryReadLaunch(raw, out long? place));
        Assert.Null(place);
    }

    [Fact]
    public void OversizeCommandNeverEnteredTheLauncher() =>
        Assert.False(BrowserProtocol.IsValidLaunch(Play + "+channel:" + new string('a', 24000)));

    [Theory]
    [InlineData("http://www.roblox.com/Game/PlaceLauncher.ashx?placeId=1")]
    [InlineData("https://www.roblox.com.example.invalid/Game/PlaceLauncher.ashx?placeId=1")]
    [InlineData("https://example.invalid@www.roblox.com/Game/PlaceLauncher.ashx?placeId=1")]
    [InlineData("https://www.roblox.com:444/Game/PlaceLauncher.ashx?placeId=1")]
    [InlineData("https://www.roblox.com/some/other/path?placeId=1")]
    [InlineData("file:///C:/bad")]
    public void RejectsOtherNestedDestinations(string endpoint) =>
        Assert.False(BrowserProtocol.IsValidLaunch(WithEndpoint(endpoint)));

    [Fact]
    public void CandidateCommandQuotesExecutableAndExactlyOnePlaceholder()
    {
        string exe = Path.Combine(Path.GetTempPath(), "spaces in folder", "MBlox.exe");
        Assert.Equal($"\"{exe}\" \"%1\"", BrowserProtocol.RegistrationCommand(exe));
        Assert.Null(BrowserProtocol.RegistrationCommand(Path.ChangeExtension(exe, ".cmd")));
        Assert.Null(BrowserProtocol.RegistrationCommand("MBlox.exe"));
        Assert.Null(BrowserProtocol.RegistrationCommand(exe.Replace("spaces", "%1")));
    }

    private const string CandidateProgId = "MBlox.RobloxPlayer";
    private const string CandidateCapabilities = @"Software\MBlox\BrowserCapabilities";
    private static string CandidateCommand(string folder = "fixture") =>
        BrowserProtocol.RegistrationCommand(Path.Combine(Path.GetTempPath(), folder, "MBlox.exe"))!;
    private static BrowserProtocol.Candidate RegisteredCandidate(string command) =>
        new(true, command, true, command, CandidateProgId, CandidateCapabilities);

    [Fact]
    public void RegisteredCandidateDoesNotMeanWindowsUsesMblox()
    {
        var command = CandidateCommand();
        var candidate = RegisteredCandidate(command);
        Assert.Equal(BrowserProtocol.IntegrationStatus.NotRegistered,
            BrowserProtocol.ClassifyIntegration(default, command, "Roblox.Protocol", null, true));
        Assert.Equal(BrowserProtocol.IntegrationStatus.ChooseInWindows,
            BrowserProtocol.ClassifyIntegration(candidate, command, "Roblox.Protocol", null, true));
        Assert.Equal(BrowserProtocol.IntegrationStatus.ChooseInWindows,
            BrowserProtocol.ClassifyIntegration(candidate, command, null, null, true));
        Assert.Equal(BrowserProtocol.IntegrationStatus.Active,
            BrowserProtocol.ClassifyIntegration(candidate, command, CandidateProgId, command, true));
        Assert.Equal(BrowserProtocol.IntegrationStatus.CheckFailed,
            BrowserProtocol.ClassifyIntegration(candidate, command, null, null, false));
        Assert.Equal(BrowserProtocol.IntegrationStatus.CheckFailed,
            BrowserProtocol.ClassifyIntegration(candidate, command, CandidateProgId, command, false));
    }

    [Fact]
    public void StaleOrIncompleteRegistrationNeverShowsConnected()
    {
        var command = CandidateCommand();
        var candidate = RegisteredCandidate(command);
        Assert.Equal(BrowserProtocol.IntegrationStatus.NeedsRepair,
            BrowserProtocol.ClassifyIntegration(candidate, command, CandidateProgId, CandidateCommand("old"), true));
        Assert.Equal(BrowserProtocol.IntegrationStatus.NeedsRepair,
            BrowserProtocol.ClassifyIntegration(candidate with { Association = null }, command, CandidateProgId, command, true));
        Assert.Equal(BrowserProtocol.IntegrationStatus.NeedsRepair,
            BrowserProtocol.ClassifyIntegration(candidate with { RegisteredPath = null }, command, "Roblox.Protocol", null, true));
        Assert.Equal(BrowserProtocol.IntegrationStatus.NeedsRepair,
            BrowserProtocol.ClassifyIntegration(default, command, CandidateProgId, null, true));
    }

    [Fact]
    public void ExplicitSetupMayRepairOnlyOurOwnMissingOrIncompleteRegistration()
    {
        var command = CandidateCommand();
        var candidate = RegisteredCandidate(command);
        Assert.True(BrowserProtocol.MayRegisterCandidate(default, command, _ => false));
        Assert.True(BrowserProtocol.MayRegisterCandidate(candidate, command, _ => true));
        Assert.True(BrowserProtocol.MayRegisterCandidate(candidate with { OwnerCommand = null }, command, _ => true));
        Assert.True(BrowserProtocol.MayRegisterCandidate(candidate with { Command = null }, command, _ => true));
        var stale = RegisteredCandidate(CandidateCommand("removed installation"));
        string? testedPath = null;
        Assert.True(BrowserProtocol.MayRegisterCandidate(stale, command, path => { testedPath = path; return false; }));
        Assert.Equal(Path.Combine(Path.GetTempPath(), "removed installation", "MBlox.exe"), testedPath);
        Assert.False(BrowserProtocol.MayRegisterCandidate(stale, command, _ => true));
        Assert.False(BrowserProtocol.MayRegisterCandidate(stale with { OwnerCommand = command }, command, _ => false));
        Assert.False(BrowserProtocol.MayRegisterCandidate(stale with { RegisteredPath = @"Software\Other" }, command, _ => false));
        Assert.False(BrowserProtocol.MayRegisterCandidate(stale with { Association = "Other.Program" }, command, _ => false));
        Assert.False(BrowserProtocol.MayRegisterCandidate(RegisteredCandidate(stale.Command + " --other"), command, _ => false));
    }

    [Fact]
    public void AFileWithTheRightNameIsNotNecessarilyTheRobloxPlayer()
    {
        var root = Directory.CreateTempSubdirectory("mblox-browser-test-");
        try
        {
            string path = Path.Combine(root.FullName, "Roblox", "Versions", "version-test", "RobloxPlayerBeta.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "unsigned test fixture");
            Assert.True(BrowserProtocol.IsStockPlayer(path, new[] { root.FullName }));
            Assert.False(BrowserProtocol.IsStockPlayer(path, new[] { Directory.GetParent(root.FullName)!.FullName }));
            using var file = File.OpenRead(path);
            Assert.False(BrowserProtocolTrust.IsRobloxPublisher(file));
        }
        finally { root.Delete(recursive: true); }
    }
}