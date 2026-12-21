using System.Text.Json;
using System.Text.Json.Nodes;

namespace MBlox.Core.FastFlags;

public sealed record FlagChange(string Key, string Before, string After);

// The reviewed version, paths and bytes never come from the editable profile.
public sealed class SettingsSnapshot
{
    private readonly JsonObject _currentValues;
    private readonly JsonObject _baseline;

    internal SettingsSnapshot(string path, string? version, byte[]? current, byte[]? original, bool canRestore)
    {
        Path = path;
        Version = version;
        Current = current;
        Original = original;
        CanRestore = canRestore;
        _currentValues = Read(current);
        _baseline = ReferenceEquals(original, current) ? _currentValues : Read(original);
    }

    public string Path { get; }
    public string? Version { get; }
    public bool CanRestore { get; }
    internal byte[]? Current { get; }
    internal byte[]? Original { get; }

    public FlagPlan Preview(FlagProfile profile)
    {
        JsonObject after = _baseline.DeepClone().AsObject();
        foreach (var (key, node) in profile.Values)
        {
            if (after.Any(p => p.Key != key && string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)))
                throw new FlagException($"В файле уже есть другое написание ключа {key}.");
            after[key] = node!.DeepClone();
        }
        if (profile.Values.Any(p => IsRenderer(p.Key)) &&
            after.Count(p => IsRenderer(p.Key) && p.Value?.GetValueKind() == JsonValueKind.True) > 1)
            throw new FlagException("В текущем файле уже выбран другой рендерер. Отключите его в профиле.");

        // Only compare allowed keys. Unknown existing settings are never projected into the UI.
        var changes = new List<FlagChange>();
        foreach (string key in FlagProfile.Allowed.Keys.Order(StringComparer.Ordinal))
        {
            bool had = _currentValues.TryGetPropertyValue(key, out var oldValue);
            bool has = after.TryGetPropertyValue(key, out var newValue);
            if (had == has && JsonNode.DeepEquals(oldValue, newValue)) continue;
            changes.Add(new(key, Display(had, oldValue), Display(has, newValue)));
        }
        var result = changes.Count == 0 ? Current :
            JsonSerializer.SerializeToUtf8Bytes(after, new JsonSerializerOptions { WriteIndented = true });
        if (result?.Length > 1024 * 1024)
            throw new FlagException("Результат превышает 1 МиБ. Файл не изменён.");
        return new FlagPlan(this, profile, changes.AsReadOnly(), result);
    }

    private static bool IsRenderer(string key) => FlagProfile.Allowed.ContainsKey(key)
        && key.StartsWith("FFlagDebugGraphicsPrefer", StringComparison.Ordinal);

    private static string Display(bool exists, JsonNode? value)
    {
        if (!exists) return "—";
        var text = value?.ToJsonString() ?? "null";
        return text.Length <= 32 ? text : text[..31] + "…";
    }

    internal static JsonObject Read(byte[]? data) =>
        data == null ? new JsonObject() : FlagProfile.ReadObject(data, "ClientAppSettings.json");
}

public sealed class FlagPlan
{
    internal FlagPlan(SettingsSnapshot snapshot, FlagProfile profile, IReadOnlyList<FlagChange> changes, byte[]? result)
    {
        Snapshot = snapshot;
        Profile = profile;
        Changes = changes;
        Result = result;
    }

    public SettingsSnapshot Snapshot { get; }
    public FlagProfile Profile { get; }
    public IReadOnlyList<FlagChange> Changes { get; }
    internal byte[]? Result { get; }
}
