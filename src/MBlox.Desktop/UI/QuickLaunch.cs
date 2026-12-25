namespace MBlox.Desktop.UI;

// Quick launch uses the existing profile, not a second store or stale server links.
internal static class QuickLaunch
{
    internal static Place[] Build(PortalProfile profile) =>
        profile.Cards.Where(game => game.Favorite)
            .Concat(profile.History.OrderByDescending(visit => visit.Time).Select(visit => visit.Place))
            .Select(game => (Game: game, Id: game.Id))
            .Where(item => item.Id.Length > 0)
            .DistinctBy(item => item.Id)
            .Take(5)
            .Select(item => item.Game with { Target = item.Id })
            .ToArray();

    // WinForms interprets & as a keyboard mnemonic; show a game's literal name.
    internal static string Label(Place game)
    {
        var name = new string(game.Name.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return name.Length == 0 ? game.Id : name.Replace("&", "&&", StringComparison.Ordinal);
    }
}