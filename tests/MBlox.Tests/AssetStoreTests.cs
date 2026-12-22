using MBlox.Desktop.UI;

namespace MBlox.Tests;

public sealed class AssetStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("MBlox-assets-").FullName;
    private string Version => Path.Combine(_root, "version-test");
    private string Backups => Path.Combine(_root,"backup");
    private string Seed(string name)
    {
        string path=Path.Combine(Version,"content",name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,name);
        return path;
    }
    [Theory]
    [InlineData(true,"fonts/BuilderSans-Regular.otf")]
    [InlineData(false,"textures/Cursors/KeyboardMouse/ArrowCursor.png")]
    public void RepeatedReplacementPreservesOriginal(bool font,string name)
    {
        var path=Seed(name);
        AssetStore.Apply(Version,Backups,font,[1],()=>false);
        AssetStore.Apply(Version,Backups,font,[2],()=>false);
        Assert.Equal(2,File.ReadAllBytes(path).Single());
        AssetStore.Apply(Version,Backups,font,null,()=>false);
        Assert.Equal(name,File.ReadAllText(path));
    }
    [Fact]
    public void ClientStartingDuringUpdateRollsBack()
    {
        var first=Seed("textures/ArrowCursor.png");
        var second=Seed("textures/ArrowFarCursor.png");
        int count=0;
        Assert.Throws<IOException>(()=>AssetStore.Apply(Version,Backups,false,[1],()=>++count==3));
        Assert.Equal("textures/ArrowCursor.png",File.ReadAllText(first));
        Assert.Equal("textures/ArrowFarCursor.png",File.ReadAllText(second));
    }
    [Fact]
    public void LockPreventsAllWrites()
    {
        var path=Seed("textures/ArrowCursor.png");
        using var locked=File.Open(Seed("textures/ArrowFarCursor.png"),FileMode.Open,FileAccess.Read,FileShare.None);
        Assert.Throws<IOException>(()=>AssetStore.Apply(Version,Backups,false,[1],()=>false));
        Assert.Equal("textures/ArrowCursor.png",File.ReadAllText(path));
    }
    [Fact]
    public void InspectionTracksVersionPresetsPartialBackupsAndReset()
    {
        Seed("textures/ArrowCursor.png");
        var presets = new Dictionary<string, byte[]> { ["Cross"] = [5] };
        AssetStore.Inspection Inspect() => AssetStore.Inspect(Version, Backups, false, presets);
        Assert.Equal(0, Inspect().Originals);
        Assert.False(Directory.Exists(Backups));
        AssetStore.Apply(Version, Backups, false, [5], () => false);
        Assert.Equal("Cross", Inspect().Label);
        Assert.True(Inspect().Complete);
        AssetStore.Apply(Version, Backups, false, [7], () => false);
        Assert.Equal("Свой файл", Inspect().Label);
        AssetStore.Apply(Version, Backups, false, null, () => false);
        Assert.Equal("Стандарт", Inspect().Label);
        Seed("textures/ArrowFarCursor.png");
        Assert.False(Inspect().Complete);
        Assert.Equal(1, Inspect().Originals);
        Assert.Equal(2, Inspect().Files);
    }

    [Fact]
    public void BrokenBackupCannotReplaceCurrentAsset()
    {
        var path = Seed("textures/ArrowCursor.png");
        AssetStore.Apply(Version, Backups, false, [4], () => false);
        File.WriteAllBytes(Path.Combine(Backups, "version-test", "textures", "ArrowCursor.png"), []);
        Assert.Throws<InvalidDataException>(() => AssetStore.Apply(Version, Backups, false, null, () => false));
        Assert.Equal(4, File.ReadAllBytes(path).Single());
    }

    public void Dispose()=>Directory.Delete(_root,true);
}