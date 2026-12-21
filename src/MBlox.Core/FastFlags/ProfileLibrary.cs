using System.Text;

namespace MBlox.Core.FastFlags;

public sealed class ProfileLibrary(string directory)
{
    public IReadOnlyList<FlagProfile> Load(out IReadOnlyList<string> rejected)
    {
        var profiles = FlagProfile.Presets.ToList();
        List<string> errors = [];
        rejected = errors;
        if (!Directory.Exists(directory)) return profiles;
        AtomicFile.RejectLink(directory);
        foreach (var file in Directory.EnumerateFiles(directory, "profile-*.json").Order())
        {
            try
            {
                var name = Path.GetFileNameWithoutExtension(file)["profile-".Length..];
                var bytes = AtomicFile.Read(file, 64 * 1024);
                if (bytes == null) continue;
                var profile = FlagProfile.Parse(name, new UTF8Encoding(false, true).GetString(bytes));
                if (profiles.Any(p => string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new FlagException("Название уже занято.");
                profiles.Add(profile);
            }
            catch (Exception ex) when (ex is FlagException or IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                errors.Add(Path.GetFileName(file));
            }
        }
        return profiles;
    }

    public void SaveCopy(FlagProfile profile)
    {
        if (FlagProfile.Presets.Any(p => StringComparer.OrdinalIgnoreCase.Equals(p.Name, profile.Name)))
            throw new FlagException("Для копии встроенного профиля укажите новое название.");
        string path = Path.Combine(directory, $"profile-{profile.Name}.json");
        if (File.Exists(path)) throw new FlagException("Профиль с таким названием уже есть. Укажите новое название.");
        AtomicFile.Replace(path, null, Encoding.UTF8.GetBytes(profile.Json));
    }
}
