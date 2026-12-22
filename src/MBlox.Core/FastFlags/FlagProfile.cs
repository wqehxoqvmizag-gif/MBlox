using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MBlox.Core.FastFlags;

public sealed class FlagException(string message) : Exception(message);

public enum FlagType { Boolean, Integer }

public sealed class FlagProfile
{
    // Roblox's published list, revision 2025-10-16. No prefix-based permissions.
    // https://devforum.roblox.com/t/allowlist-for-local-client-configuration-via-fast-flags/3966569
    public static readonly FrozenDictionary<string, FlagType> Allowed = new Dictionary<string, FlagType>
    {
        ["DFIntCSGLevelOfDetailSwitchingDistance"] = FlagType.Integer,
        ["DFIntCSGLevelOfDetailSwitchingDistanceL12"] = FlagType.Integer,
        ["DFIntCSGLevelOfDetailSwitchingDistanceL23"] = FlagType.Integer,
        ["DFIntCSGLevelOfDetailSwitchingDistanceL34"] = FlagType.Integer,
        ["FFlagHandleAltEnterFullscreenManually"] = FlagType.Boolean,
        ["DFFlagTextureQualityOverrideEnabled"] = FlagType.Boolean,
        ["DFIntTextureQualityOverride"] = FlagType.Integer,
        ["FIntDebugForceMSAASamples"] = FlagType.Integer,
        ["DFFlagDisableDPIScale"] = FlagType.Boolean,
        ["FFlagDebugGraphicsPreferD3D11"] = FlagType.Boolean,
        ["FFlagDebugSkyGray"] = FlagType.Boolean,
        ["DFFlagDebugPauseVoxelizer"] = FlagType.Boolean,
        ["DFIntDebugFRMQualityLevelOverride"] = FlagType.Integer,
        ["FIntFRMMaxGrassDistance"] = FlagType.Integer,
        ["FIntFRMMinGrassDistance"] = FlagType.Integer,
        ["FFlagDebugGraphicsPreferVulkan"] = FlagType.Boolean,
        ["FFlagDebugGraphicsPreferOpenGL"] = FlagType.Boolean,
        ["FIntGrassMovementReducedMotionFactor"] = FlagType.Integer
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static IReadOnlyList<FlagProfile> Presets { get; } = Array.AsReadOnly(new[]
    {
        Preset("Макс. FPS", 0, 0), Preset("Баланс", 2, 2), Preset("Графика", 3, 4)
    });

    private static FlagProfile Preset(string name, int texture, int samples) => Parse(name,
        $$"""
        {
          "DFFlagTextureQualityOverrideEnabled": true,
          "DFIntTextureQualityOverride": {{texture}},
          "FIntDebugForceMSAASamples": {{samples}}
        }
        """);

    private FlagProfile(string name, JsonObject values) => (Name, Values) = (name, values);
    public string Name { get; }
    internal JsonObject Values { get; }
    public int Count => Values.Count;
    public string Json => Values.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    public static FlagProfile Parse(string name, string json)
    {
        name = name.Trim();
        if (name.Length is 0 or > 40 || name.Any(c => !char.IsLetterOrDigit(c) && !" ._-".Contains(c)))
            throw new FlagException("В названии допустимы буквы, цифры, пробелы, точки, дефис и подчёркивание (до 40 знаков).");

        var values = ReadObject(Encoding.UTF8.GetBytes(json), "Профиль");
        if (values.Count == 0) throw new FlagException("Добавьте хотя бы один флаг.");
        int renderers = 0;
        foreach (var (key, node) in values)
        {
            if (!Allowed.TryGetValue(key, out var type))
                throw new FlagException($"Флаг «{key}» отсутствует в списке разрешённых Roblox.");

            if (type == FlagType.Boolean)
            {
                if (node?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                    throw new FlagException($"{key} ожидает true или false без кавычек.");
                if (key.StartsWith("FFlagDebugGraphicsPrefer", StringComparison.Ordinal) && node.GetValue<bool>())
                    renderers++;
            }
            else
            {
                if (node is not JsonValue value || !value.TryGetValue<int>(out int number))
                    throw new FlagException($"{key} ожидает целое число Int32 без кавычек.");
                if (key == "DFIntTextureQualityOverride" && number is < 0 or > 3)
                    throw new FlagException("Качество текстур должно быть от 0 до 3.");
                if (key == "FIntDebugForceMSAASamples" && number is not (0 or 1 or 2 or 4 or 8))
                    throw new FlagException("Для MSAA укажите 0, 1, 2, 4 или 8.");
            }
        }
        if (renderers > 1) throw new FlagException("Выберите только один рендерер.");
        return new FlagProfile(name, values);
    }

    internal static JsonObject ReadObject(ReadOnlySpan<byte> bytes, string label)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        try
        {
            // JsonNode decodes strings lazily. Force every string, including unknown
            // nested values, through UTF-8 and Unicode escape validation up front.
            var reader = new Utf8JsonReader(bytes);
            while (reader.Read())
                if (reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String)
                    _ = reader.GetString();

            if (JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })
                is not JsonObject obj)
                throw new FlagException($"{label} должен содержать объект JSON.");
            if (obj.Select(pair => pair.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != obj.Count)
                throw new FlagException($"{label} содержит повторяющиеся имена флагов.");
            return obj;
        }
        catch (JsonException ex)
        {
            throw new FlagException($"{label} содержит ошибку JSON или повтор ключа. Строка {(ex.LineNumber ?? 0) + 1}.");
        }
        catch (InvalidOperationException)
        {
            throw new FlagException($"{label} содержит некорректный текст Unicode. Проверьте кодировку UTF-8.");
        }
    }
}
