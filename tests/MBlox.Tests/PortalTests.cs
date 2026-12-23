using MBlox.Desktop.UI;

namespace MBlox.Tests;

public sealed class PortalTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("MBloxPortal").FullName;
    private readonly Place _card = new("Сервер", "123:12345678-1234-1234-1234-123456789012",
        "Баланс", "Вечер", true, 3);

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void PresetPickerKeepsLegacyServerAndOffersEachOtherGameOnce()
    {
        var other = _card with { Name = "Another", Target = "456:12345678-1234-1234-1234-123456789012" };
        Place[] library = [_card, other, new("Duplicate", "456"), new("Invalid", "0")];

        var choices = Place.PresetGames(library, _card).ToArray();
        Assert.Same(_card, choices[0]);
        Assert.Equal(2, choices.Length);
        Assert.Equal("456", choices[1].Target);
        Assert.Equal(new[] { "123", "456" }, Place.PresetGames(library, null).Select(p => p.Target));
        Assert.Same(_card, Assert.Single(Place.PresetGames([], _card)));
        Assert.Empty(Place.PresetGames([], null));
    }

    private PortalViewModel Load()
    {
        var portal = new PortalViewModel(_root);
        Assert.Equal(0, portal.Load());
        return portal;
    }

    [Fact]
    public void FriendsFilterIsLocalAndResetsAfterLastUnpin()
    {
        var portal = Load();
        portal.Save(portal.Profile.ToggleFriend(7, 123).ToggleFriend(8, 456).ToggleFavoritesFilter(7));
        var profile = Load().Profile;
        Assert.Contains(7, profile.OnlyFavorites);
        Assert.DoesNotContain(8, profile.OnlyFavorites);
        Assert.Empty(profile.ToggleFriend(7, 123).OnlyFavorites);
        Assert.Empty(profile.ToggleFavoritesFilter(7).OnlyFavorites);
        Assert.Contains(7, profile.OnlyFavorites);
    }

    [Fact]
    public void FavoriteFriendsPersistWithoutChangingOtherAccountsOrBindings()
    {
        var portal = Load();
        var original = portal.Profile with { GameFlags = new() { ["123"] = "Default" } };
        portal.Save(original.ToggleFriend(7, 45).ToggleFriend(8, 41));
        Assert.Empty(original.FavoriteFriends);
        var loaded = Load();
        Assert.Equal(45, Assert.Single(loaded.Profile.FavoriteFriends[7]));
        loaded.Save(loaded.Profile.ToggleFriend(7, 45));
        var saved = Load().Profile;
        Assert.False(saved.FavoriteFriends.ContainsKey(7));
        Assert.Equal(41, Assert.Single(saved.FavoriteFriends[8]));
        Assert.Equal("Default", saved.GameFlags["123"]);
        loaded.Add(PortalProfile.Empty("Second"));
        Assert.Empty(loaded.Profile.FavoriteFriends);
    }

    [Fact]
    public void LegacyProfileStartsWithoutFavoriteFriends()
    {
        var json = """{"Version":1,"Name":"Legacy","Cards":[],"History":[]}""";
        var file = Path.Combine(_root, "legacy.json");
        File.WriteAllText(file, json);
        Assert.Empty(PortalProfile.Read(file).FavoriteFriends);
    }

    [Fact]
    public void ImportKeepsOriginalAndRestoresLastSelection()
    {
        var portal = Load();
        portal.Replace(null, _card);
        portal.Save(portal.Profile with { Density = 2, Radius = 0, Covers = false, Notes = false });
        var export = Path.Combine(_root, "export.txt");
        portal.Profile.Write(export);
        portal.Add(PortalProfile.Read(export));
        Assert.Equal(_card, Assert.Single(portal.Cards));
        portal.Replace(portal.Cards.Single(), null);
        var restored = Load();
        Assert.Empty(restored.Cards);
        Assert.Equal("Основной (2)", restored.Profile.Name);
        restored.Switch(restored.Profiles.FindIndex(x => x.Data.Name == "Основной"));
        Assert.Equal(_card, Assert.Single(restored.Cards));
        Assert.Equal(2, restored.Profile.Density);
        Assert.False(restored.Profile.Covers);
        Assert.False(restored.Profile.Notes);
        Assert.Equal(0, restored.Profile.Radius);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    [InlineData(24)]
    public void CornerRadiusPersistsAfterReload(int radius)
    {
        var portal = Load();
        portal.Save(portal.Profile with { Radius = radius });
        Assert.Equal(radius, Load().Profile.Radius);
    }

    [Fact]
    public void IdenticalCardsCanBeEditedIndependently()
    {
        var portal = Load();
        var copy = _card with { };
        portal.Replace(null, _card);
        portal.Replace(null, copy);
        portal.Replace(copy, copy with { Favorite = false });
        portal.ShowFavorites(true);
        Assert.Same(_card, Assert.Single(portal.Cards));
        Assert.Equal(2, portal.Profile.Cards.Count);
    }

    [Fact]
    public void HistoryIsBoundedAndIsolated()
    {
        var portal = Load();
        portal.Save(portal.Profile with { History = Enumerable.Repeat(new Visit(DateTimeOffset.Now, _card), 100).ToList() });
        portal.Record(_card with { Name = "Новый" });
        var history = Load().Profile.History;
        Assert.Equal(100, history.Count);
        Assert.Equal("Новый", history[0].Place.Name);
        portal.Add(PortalProfile.Empty("Другой"));
        Assert.Empty(portal.Profile.History);
    }

    [Fact]
    public void CorruptFilesAreSkippedWithoutOverwriting()
    {
        var path = Path.Combine(_root, "bad.json");
        File.WriteAllText(path, "{");
        var portal = new PortalViewModel(_root);
        Assert.Equal(1, portal.Load());
        Assert.Equal("{", File.ReadAllText(path));
        Assert.Single(portal.Profiles);
    }

    [Fact]
    public void InvalidTargetCannotReplaceSavedProfile()
    {
        var portal = Load();
        portal.Replace(null, _card);
        Assert.Throws<InvalidDataException>(() => portal.Replace(_card, _card with { Target = "invalid" }));
        Assert.Equal(_card, Assert.Single(Load().Cards));
    }
}
