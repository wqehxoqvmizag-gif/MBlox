using MBlox.Desktop.UI;

namespace MBlox.Tests;

public sealed class QuickLaunchTests
{
    [Fact]
    public void FavouritesFirstThenLatestVisitsWithoutDuplicateOrServerTarget()
    {
        var now = DateTimeOffset.UtcNow;
        var job = Guid.NewGuid().ToString("D");
        var profile = new PortalProfile(1, "test",
            [
                new("Pinned", $"0007:{job}", Flags: "saved flags", Favorite: true, Cover: 1),
                new("Second pin", "9", Favorite: true),
                new("Duplicate pin", "7", Favorite: true),
                new("Not a favourite", "10"),
                new("Invalid favourite", "0", Favorite: true)
            ],
            [
                new(now.AddMinutes(-20), new Place("Old", "12")),
                new(now, new Place("Recent", $"8:{job}")),
                new(now.AddMinutes(-1), new Place("Pinned recent", "7")),
                new(now.AddMinutes(-2), new Place("Second recent", "11")),
                new(now.AddMinutes(-3), new Place("Third recent", "13")),
                new(now.AddMinutes(-4), new Place("Recent duplicate", "8"))
            ]);
        var games = QuickLaunch.Build(profile);
        Assert.Equal(new[] { "7", "9", "8", "11", "13" }, games.Select(game => game.Target));
        Assert.Equal(new[] { "Pinned", "Second pin", "Recent", "Second recent", "Third recent" },
            games.Select(game => game.Name));
        Assert.Equal("saved flags", games[0].Flags);
        Assert.Equal(1, games[0].Cover);
    }

    [Fact]
    public void RebuildReflectsProfileChangesAndInvalidOrEmptyEntries()
    {
        var profile = PortalProfile.Empty("test") with
        {
            Cards = [new("Invalid", "-1", Favorite: true), new("Not a pin", "5")]
        };
        Assert.Empty(QuickLaunch.Build(profile));
        profile.Cards.Add(new("Game", "3", Favorite: true));
        Assert.Single(QuickLaunch.Build(profile));
        profile.Cards.Clear();
        Assert.Empty(QuickLaunch.Build(profile));
    }

    [Fact]
    public void MenuLabelsEscapeMnemonicAndRemoveControlCharacters()
    {
        Assert.Equal("A&&B Game", QuickLaunch.Label(new("A&B\nGame", "7")));
        Assert.Equal("7", QuickLaunch.Label(new("\t\n", "7")));
    }
}