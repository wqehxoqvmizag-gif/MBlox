using System.Text;
using System.Text.Json;
using MBlox.Core.FastFlags;
using MBlox.Core.Launch;
using MBlox.Desktop.UI;
using MBlox.Desktop.Windows;

namespace MBlox.Tests;

public sealed class FastFlagStoreTests : IDisposable, IPlayerLocator, IPlayerLauncher
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mblox-ff-");
    private readonly string _version;
    private readonly string _file;
    private readonly string _backups;
    private readonly ProfileLibrary _library;
    private readonly PlayerInstallation _player;
    private readonly FastFlagStore _store;
    private bool _running;
    private int _dispatches;
    private Func<DispatchResult>? _dispatch;
    private static readonly FlagProfile Sky = FlagProfile.Parse("Небо", """{"FFlagDebugSkyGray": true}""");
    private static readonly FlagProfile Texture = FlagProfile.Parse("Текстуры", """{"DFIntTextureQualityOverride": 3}""");

    public FastFlagStoreTests()
    {
        _version = Path.Combine(_root.FullName, "Roblox", "Versions", "version-001");
        _file = Path.Combine(_version, "ClientSettings", "ClientAppSettings.json");
        _backups = Path.Combine(_root.FullName, "Backups");
        _library = new(Path.Combine(_root.FullName, "Profiles"));
        Directory.CreateDirectory(_version);
        string executable = Path.Combine(_version, "RobloxPlayerBeta.exe");
        File.WriteAllText(executable, "");
        _player = new(PlayerStatus.Ready, "1.0", executable);
        _store = Reopen();
    }

    private FastFlagStore Reopen() => new(_backups, p => PlayerSettings.Resolve(p, [_root.FullName]), () => _running);
    private LaunchService Service() => new(this, this, flags: _store);
    PlayerInstallation IPlayerLocator.Find() => _player;
    DispatchResult IPlayerLauncher.Open(LaunchTarget target)
    {
        _dispatches++;
        return _dispatch?.Invoke() ?? DispatchResult.Sent;
    }

    private void Write(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        File.WriteAllText(_file, text);
    }

    private FlagPlan Preview(FlagProfile profile) => _store.Open(_player).Preview(profile);
    private string BackupFile() => Assert.Single(Directory.GetFiles(_backups, "*.json", SearchOption.AllDirectories));

    [Fact]
    public void PreviewIsReadOnlyAndCreationCanBeUndoneAfterRestart()
    {
        var plan = Preview(Sky);
        Assert.Equal(new FlagChange("FFlagDebugSkyGray", "—", "true"), Assert.Single(plan.Changes));
        Assert.False(Directory.Exists(Path.GetDirectoryName(_file)));
        Assert.False(Directory.Exists(_backups));
        _store.Apply(_player, plan);
        Assert.True(File.Exists(_file));
        Assert.True(File.Exists(BackupFile()));
        var restarted = Reopen();
        var snapshot = restarted.Open(_player);
        Assert.True(snapshot.CanRestore);
        restarted.Restore(_player, snapshot);
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public void PreservesOtherPropertiesAndRestoresExactBytesIncludingBom()
    {
        Write("\uFEFF{\r\n \"other\": [true, {\"key\": \"ё\"}], \"FFlagDebugSkyGray\": false }\r\n");
        byte[] before = File.ReadAllBytes(_file);
        var plan = Preview(Sky);
        Assert.Equal(new FlagChange("FFlagDebugSkyGray", "false", "true"), Assert.Single(plan.Changes));
        Assert.Equal(before, File.ReadAllBytes(_file));
        _store.Apply(_player, plan);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(_file));
        Assert.Equal("ё", doc.RootElement.GetProperty("other")[1].GetProperty("key").GetString());
        Assert.True(doc.RootElement.GetProperty("FFlagDebugSkyGray").GetBoolean());
        _store.Restore(_player, _store.Open(_player));
        Assert.Equal(before, File.ReadAllBytes(_file));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void SwitchingProfilesStartsFromBaselineAndShowsRemovedOverrides()
    {
        Write("{\"UserSetting\": 88}");
        _store.Apply(_player, Preview(Sky));
        var second = Preview(Texture);
        Assert.Equal(2, second.Changes.Count);
        Assert.Contains(new FlagChange("FFlagDebugSkyGray", "true", "—"), second.Changes);
        _store.Apply(_player, second);
        Assert.DoesNotContain("FFlagDebugSkyGray", File.ReadAllText(_file));
        _store.Restore(_player, _store.Open(_player));
        Assert.Equal("{\"UserSetting\": 88}", File.ReadAllText(_file));
    }

    [Fact]
    public void NoChangePreservesFormattingAndCreatesNoBackup()
    {
        const string input = " { \"FFlagDebugSkyGray\" : true }  ";
        Write(input);
        var plan = Preview(Sky);
        Assert.Empty(plan.Changes);
        _store.Apply(_player, plan);
        Assert.Equal(input, File.ReadAllText(_file));
        Assert.False(Directory.Exists(_backups));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[1,2]")]
    [InlineData("null")]
    [InlineData("{\"a\":2,\"a\":3}")]
    [InlineData("{\"a\":2,\"A\":3}")]
    [InlineData("{\"a\":\"\\uD800\"}")]
    [InlineData("{\"a\":{\"b\":1,\"b\":2}}")]
    [InlineData("{\"fflagDebugSkyGray\": false}")]
    public void MalformedOrAmbiguousConfigurationIsUntouched(string content)
    {
        Write(content);
        Assert.Throws<FlagException>(() => Preview(Sky));
        Assert.Equal(content, File.ReadAllText(_file));
        Assert.False(Directory.Exists(_backups));
    }

    [Fact]
    public void RejectsInvalidUtf8WithoutRepairingTheFile()
    {
        Write("{}");
        byte[] invalid = [.. "{\"key\":\""u8, 0xFF, .. "\"}"u8];
        File.WriteAllBytes(_file, invalid);
        Assert.Throws<FlagException>(() => Preview(Sky));
        Assert.Equal(invalid, File.ReadAllBytes(_file));
    }

    [Fact]
    public void CorruptSavedProfileDoesNotHideValidProfilesOrGetOverwritten()
    {
        _library.SaveCopy(Sky);
        string broken = Path.Combine(_root.FullName, "Profiles", "profile-битый.json");
        File.WriteAllText(broken, "{");
        var profiles = _library.Load(out var errors);
        Assert.Equal(4, profiles.Count);
        Assert.Equal(Path.GetFileName(broken), Assert.Single(errors));
        Assert.Throws<FlagException>(() => _library.SaveCopy(Sky));
        Assert.Equal("{", File.ReadAllText(broken));
    }

    [Fact]
    public void RestoreAfterRestartIsBoundToTheSamePlayerVersion()
    {
        _store.Apply(_player, Preview(Sky));
        var updated = _player with { Version = "2.0" };
        Assert.False(Reopen().Open(updated).CanRestore);
    }

    [Fact]
    public async Task EditBetweenPreviewAndEnterBlocksDispatch()
    {
        var plan = Preview(Sky);
        Write("{\"user\": 1}");
        var result = await Service().LaunchAsync("42", plan: plan);
        Assert.Equal(LaunchOutcome.FlagsBlocked, result.Outcome);
        Assert.Equal(0, _dispatches);
        Assert.Equal("{\"user\": 1}", File.ReadAllText(_file));
    }

    [Fact]
    public void ConflictingRendererInExistingFileMustBeResolvedExplicitly()
    {
        Write("""{"FFlagDebugGraphicsPreferVulkan":true}""");
        var d3d = FlagProfile.Parse("D3D", """{"FFlagDebugGraphicsPreferD3D11":true}""");
        Assert.Throws<FlagException>(() => Preview(d3d));
        var switchToD3d = FlagProfile.Parse("D3D",
            """{"FFlagDebugGraphicsPreferD3D11":true,"FFlagDebugGraphicsPreferVulkan":false}""");
        Assert.Equal(2, Preview(switchToD3d).Changes.Count);
    }

    [Fact]
    public void FinalCompareProtectsEditsAfterBackupAndCleansUpTemporaryFile()
    {
        Write("{}");
        var plan = Preview(Sky);
        var store = new FastFlagStore(_backups, _ => _version, () =>
        {
            if (Directory.Exists(_backups) && Directory.EnumerateFiles(_backups, "*.json", SearchOption.AllDirectories).Any())
                Write("{\"external\": true}");
            return false;
        });
        Assert.Throws<FlagException>(() => store.Apply(_player, plan));
        Assert.Equal("{\"external\": true}", File.ReadAllText(_file));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void RedirectedSettingsFolderIsRefused()
    {
        // Creating a symlink can require elevation on Windows. The same guard
        // checks the ReparsePoint attribute for both junctions and links.
        if (OperatingSystem.IsWindows()) return;
        var target = Directory.CreateDirectory(Path.Combine(_root.FullName, "outside"));
        Directory.CreateSymbolicLink(Path.GetDirectoryName(_file)!, target.FullName);
        Assert.Throws<FlagException>(() => Preview(Sky));
        Assert.Empty(target.GetFiles());
    }

    [Fact]
    public void ApplyAndRestoreRefuseExternalEditsEvenIfOnlyWhitespace()
    {
        Write("{}");
        var plan = Preview(Sky);
        Write("{ }");
        Assert.Throws<FlagException>(() => _store.Apply(_player, plan));
        Assert.Equal("{ }", File.ReadAllText(_file));
        _store.Apply(_player, Preview(Sky));
        var applied = _store.Open(_player);
        File.AppendAllText(_file, " ");
        var changed = File.ReadAllBytes(_file);
        Assert.Throws<FlagException>(() => _store.Restore(_player, applied));
        Assert.False(Reopen().Open(_player).CanRestore);
        Assert.Equal(changed, File.ReadAllBytes(_file));
    }

    [Fact]
    public void DeletedSettingsAreNotRecreatedByRollback()
    {
        Write("{}");
        _store.Apply(_player, Preview(Sky));
        var applied = _store.Open(_player);
        File.Delete(_file);
        Assert.Throws<FlagException>(() => _store.Restore(_player, applied));
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public void DamagedBackupCannotReplaceSettings()
    {
        Write("{}");
        _store.Apply(_player, Preview(Sky));
        var snapshot = _store.Open(_player);
        var applied = File.ReadAllBytes(_file);
        File.WriteAllText(BackupFile(), "{");
        Assert.Throws<FlagException>(() => _store.Restore(_player, snapshot));
        Assert.Equal(applied, File.ReadAllBytes(_file));
    }

    [Fact]
    public void ChangedPlayerOrUntrustedFolderCannotReceiveThePlan()
    {
        var plan = Preview(Sky);
        Assert.Throws<FlagException>(() => _store.Apply(_player with { Version = "2.0" }, plan));
        var other = Path.Combine(_root.FullName, "RobloxPlayerBeta.exe");
        File.WriteAllText(other, "");
        Assert.Throws<FlagException>(() => _store.Open(_player with { Path = other }));
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public void RunningPlayerBlocksChangesInBothDirections()
    {
        var plan = Preview(Sky);
        _running = true;
        Assert.Throws<FlagException>(() => _store.Apply(_player, plan));
        _running = false;
        _store.Apply(_player, plan);
        _running = true;
        Assert.Throws<FlagException>(() => _store.Restore(_player, _store.Open(_player)));
        Assert.True(File.Exists(_file));
    }

    [Fact]
    public async Task BackupFailureBlocksWriteAndDispatch()
    {
        Write("{}");
        var plan = Preview(Sky);
        File.WriteAllText(_backups, "A file blocks backup directory creation");
        var result = await Service().LaunchAsync("42", plan: plan);
        Assert.Equal(LaunchOutcome.FlagsBlocked, result.Outcome);
        Assert.Equal(0, _dispatches);
        Assert.Equal("{}", File.ReadAllText(_file));
    }

    [Fact]
    public async Task UnselectedProfileBypassesBrokenJson()
    {
        Write("{");
        Assert.Equal(LaunchOutcome.Sent, (await Service().LaunchAsync("42")).Outcome);
        Assert.Equal("{", File.ReadAllText(_file));
        Assert.False(Directory.Exists(_backups));
    }

    [Theory]
    [InlineData(DispatchResult.Cancelled, LaunchOutcome.Cancelled)]
    [InlineData(DispatchResult.Failed, LaunchOutcome.Failed)]
    [InlineData(DispatchResult.NoAssociation, LaunchOutcome.PlayerUnavailable)]
    public async Task FailedDispatchRestoresPreviouslyAppliedProfile(DispatchResult dispatch, LaunchOutcome expected)
    {
        _store.Apply(_player, Preview(Sky));
        var first = File.ReadAllBytes(_file);
        _dispatch = () =>
        {
            Assert.Contains("DFIntTextureQualityOverride", File.ReadAllText(_file));
            return dispatch;
        };
        List<LaunchStep> steps = [];
        var result = await Service().LaunchAsync("123", steps.Add, Preview(Texture));
        Assert.Equal(expected, result.Outcome);
        Assert.Equal([LaunchStep.Validate, LaunchStep.CheckPlayer, LaunchStep.ApplyFlags, LaunchStep.Dispatch], steps);
        Assert.Equal(first, File.ReadAllBytes(_file));
    }

    [Fact]
    public async Task RollbackOnLaunchFailureWillNotOverwriteExternalChange()
    {
        _dispatch = () =>
        {
            Write("{\"other\": 123}");
            return DispatchResult.Failed;
        };
        Assert.Equal(LaunchOutcome.RestoreBlocked, (await Service().LaunchAsync("123", plan: Preview(Sky))).Outcome);
        Assert.Equal("{\"other\": 123}", File.ReadAllText(_file));
    }

    [Fact]
    public async Task EditorSupportsCustomProfilePreviewSelectionAndRecovery()
    {
        var service = Service();
        var editor = new FlagEditorModel(service, _store, _library);
        await editor.InitializeAsync();
        Assert.True(editor.CanSelect);
        editor.Name = "Свой профиль";
        editor.Json = "{\"Unknown\":1}";
        Assert.False(editor.CanSelect);
        Assert.False(editor.CanSave);
        editor.Json = Sky.Json;
        await editor.SaveAsync();
        Assert.Contains(_library.Load(out _), p => p.Name == "Свой профиль");
        var main = new LaunchViewModel(service) { TargetText = "42" };
        main.SelectProfile(editor.Plan);
        Assert.False(File.Exists(_file));
        await main.LaunchCommand.ExecuteAsync(null);
        Assert.Equal(1, _dispatches);
        Assert.True(File.Exists(_file));
        Assert.Null(main.SelectedPlan);
        var reopened = new FlagEditorModel(service, Reopen(), _library);
        await reopened.InitializeAsync();
        Assert.True(reopened.CanRestore);
        Assert.True(await reopened.RestoreAsync());
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public async Task EditorDoesNotOfferToReplaceCorruptFile()
    {
        Write("{");
        var editor = new FlagEditorModel(Service(), _store, _library);
        await editor.InitializeAsync();
        Assert.False(editor.CanSelect);
        Assert.False(editor.CanRestore);
        Assert.Null(editor.Plan);
        Assert.Contains("JSON", editor.Summary);
        Assert.Equal("{", File.ReadAllText(_file));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
