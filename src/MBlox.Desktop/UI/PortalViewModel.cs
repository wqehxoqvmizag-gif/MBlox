using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using MBlox.Core.Launch;

namespace MBlox.Desktop.UI;

internal sealed record Place(string Name, string Target, string? Flags = null, string Note = "",
    bool Favorite = false, int Cover = 0)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FromRoblox { get; init; }

    internal static IEnumerable<Place> PresetGames(IEnumerable<Place> library, Place? original)
    {
        // Preserve old server bindings when editing. New presets use the game even for server visits.
        var seen = new HashSet<string>();
        if (original != null)
        {
            seen.Add(original.Id);
            yield return original;
        }
        foreach (var game in library)
        {
            var id = game.Id;
            if (id.Length > 0 && seen.Add(id)) yield return new Place(game.Name, id);
        }
    }

    [JsonIgnore] public string Config => Flags ?? "Без изменений";
    [JsonIgnore] public string Star => Favorite ? "★" : "☆";
    [JsonIgnore] public string Tint => new[] { "#8460EF", "#278DA6", "#CE637E", "#4273D5" }[Cover];
    [JsonIgnore] public string Id => LaunchTarget.TryParse(Target, out var target, out _)
        ? target.PlaceId.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
}

internal sealed record Visit(DateTimeOffset Time, Place Place)
{
    [JsonIgnore] public string When => Time.LocalDateTime.ToString("dd.MM.yyyy   HH:mm");
}

internal sealed record PortalProfile(int Version, string Name, List<Place> Cards, List<Visit> History,
    int Density = 1, int Radius = 12, bool Covers = true, bool Notes = true)
{
    public Dictionary<string, string> GameFlags { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GlobalFlags { get; init; }

    public Dictionary<long, HashSet<long>> FavoriteFriends { get; init; } = [];

    public HashSet<long> OnlyFavorites { get; init; } = [];

    public PortalProfile ToggleFavoritesFilter(long account)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(account);
        var selected = new HashSet<long>(OnlyFavorites);
        if (!selected.Add(account)) selected.Remove(account);
        return this with { OnlyFavorites = selected };
    }

    public PortalProfile ToggleFriend(long account, long id)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(account);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        var all = new Dictionary<long, HashSet<long>>(FavoriteFriends);
        var pins = new HashSet<long>(all.GetValueOrDefault(account) ?? []);
        if (!pins.Add(id)) pins.Remove(id);
        if (pins.Count == 0) all.Remove(account);
        else all[account] = pins;
        var updated = this with { FavoriteFriends = all };
        return pins.Count == 0 && OnlyFavorites.Contains(account) ? updated.ToggleFavoritesFilter(account) : updated;
    }

    public string? FlagsFor(Place game, string? pending = null) =>
        GameFlags.GetValueOrDefault(game.Id) ?? (game.FromRoblox ? null : game.Flags) ?? pending ?? GlobalFlags;

    public IEnumerable<Visit> Recent() => History.OrderByDescending(x => x.Time).DistinctBy(x => x.Place.Id);

    public static PortalProfile Empty(string name) => new(1, name, [], []);

    public static PortalProfile Read(string path)
    {
        if (new FileInfo(path).Length > 16 * 1024 * 1024)
            throw new InvalidDataException("Профиль больше 16 МБ.");
        var data = JsonSerializer.Deserialize<PortalProfile>(File.ReadAllBytes(path));
        if (data is null) throw new InvalidDataException("Пустой профиль.");
        data.Validate();
        return data;
    }

    private void Validate()
    {
        static bool Invalid(Place? p) => p == null || string.IsNullOrWhiteSpace(p.Name)
            || p.Name.Length > 80 || p.Target is not { Length: <= 128 }
            || !LaunchTarget.TryParse(p.Target, out _, out _) || p.Note is not { Length: <= 500 }
            || p.Flags?.Length > 128 || p.Cover is < 0 or > 3;

        if (Version != 1 || string.IsNullOrWhiteSpace(Name) || Name.Length > 48
            || OnlyFavorites is not { Count: <= 500 } || OnlyFavorites.Any(id => id <= 0)
            || FavoriteFriends is not { Count: <= 500 } || FavoriteFriends.Any(pair =>
                pair.Key <= 0 || pair.Value is not { Count: <= 5000 } || pair.Value.Any(id => id <= 0))
            || GlobalFlags is { Length: 0 or > 128 }
            || GameFlags is not { Count: <= 5000 } || GameFlags.Any(pair =>
                !long.TryParse(pair.Key, out var id) || id <= 0 || pair.Value is not { Length: > 0 and <= 128 })
            || Density is < 0 or > 2 || Radius is < 0 or > 24
            || Cards is not { Count: <= 1000 } || Cards.Any(Invalid)
            || History is not { Count: <= 100 } || History.Any(v => v == null || Invalid(v.Place)))
            throw new InvalidDataException("Проверьте версию профиля, карточки и историю (до 1000 карточек и 100 запусков).");
    }

    public void Write(string path)
    {
        Validate();
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}

internal sealed class PortalViewModel(string directory) : ObservableObject
{
    private string _path = "";
    public PortalProfile Profile { get; private set; } = PortalProfile.Empty("Основной");
    public List<(string Path, PortalProfile Data)> Profiles { get; } = [];
    public int Index => Profiles.FindIndex(x => x.Path == _path);
    public IEnumerable<Place> Cards => Profile.Cards.Where(c => !Favorites || c.Favorite);
    public bool Favorites { get; private set; }

    public int Load()
    {
        Directory.CreateDirectory(directory);
        int skipped = 0;
        foreach (var path in Directory.GetFiles(directory, "*.json").Order())
        {
            try { Profiles.Add((path, PortalProfile.Read(path))); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            { skipped++; }
        }
        if (Profiles.Count == 0) Add(Profile);
        else
        {
            string current = ReadCurrent();
            Switch(Profiles.FindIndex(x => Path.GetFileName(x.Path) == current));
        }
        return skipped;
    }

    private string ReadCurrent()
    {
        var file = Path.Combine(directory, "current");
        return File.Exists(file) ? File.ReadAllText(file) : "";
    }

    public void Switch(int index)
    {
        var entry = Profiles[Math.Max(index, 0)];
        File.WriteAllText(Path.Combine(directory, "current"), Path.GetFileName(entry.Path));
        (_path, Profile) = entry;
        Refresh();
    }

    public void Add(PortalProfile data)
    {
        var name = data.Name;
        for (int i = 2; Profiles.Any(x => StringComparer.OrdinalIgnoreCase.Equals(x.Data.Name, name)); i++)
            name = data.Name[..Math.Min(38, data.Name.Length)] + $" ({i})";
        data = data with { Name = name };
        var path = Path.Combine(directory, Guid.NewGuid() + ".json");
        data.Write(path);
        Profiles.Add((path, data));
        Switch(Profiles.Count - 1);
    }

    public void ShowFavorites(bool value)
    {
        Favorites = value;
        Refresh();
    }

    public void Save(PortalProfile data)
    {
        data.Write(_path);
        Profiles[Index] = (_path, Profile = data);
        Refresh();
    }

    public void Replace(Place? original, Place? replacement)
    {
        var cards = Profile.Cards.ToList();
        if (original == null) cards.Add(replacement!);
        else
        {
            int index = cards.FindIndex(c => ReferenceEquals(c, original));
            if (replacement == null) cards.RemoveAt(index);
            else cards[index] = replacement;
        }
        Save(Profile with { Cards = cards });
    }

    public void Record(Place place) => Save(Profile with
    {
        History = [new Visit(DateTimeOffset.Now, place), .. Profile.History.Take(99)]
    });

    private void Refresh() => OnPropertyChanged(string.Empty);
}
