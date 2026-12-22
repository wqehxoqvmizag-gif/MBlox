using System.IO;

namespace MBlox.Desktop.UI;

internal static class AssetStore
{
    private static void CheckPath(string file)
    {
        for (string? path=file; path!=null; path=Path.GetDirectoryName(path))
            if ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Ссылки на файлы или каталоги не поддерживаются.");
    }

    private static void Replace(string path,byte[] content,bool overwrite)
    {
        var temp = path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using (var stream = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                stream.Write(content);
                stream.Flush(true);
            }
            File.Move(temp,path,overwrite);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static IEnumerable<string> Paths(bool font) => font
            ? new[]{"Regular","Medium","Bold","ExtraBold"}.Select(weight=>$"fonts/BuilderSans-{weight}.otf")
            : new[]{"textures/","textures/Cursors/KeyboardMouse/"}.SelectMany(dir=>new[]{"ArrowCursor.png","ArrowFarCursor.png"}.Select(name=>dir+name));

    internal record Inspection(string Label, int Originals, int Files)
    {
        public bool Complete => Files > 0 && Originals == Files;
    }

    private static byte[] ReadAsset(string path)
    {
        CheckPath(path);
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > 16777216) throw new InvalidDataException("Размер файла клиента не поддерживается.");
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal static Inspection Inspect(string version, string root, bool font, Dictionary<string, byte[]> presets)
    {
        int files = 0, originals = 0;
        var states = new HashSet<string>();
        foreach (var relative in Paths(font))
        {
            var target = Path.Combine(version, "content", relative);
            var original = Path.Combine(root, Path.GetFileName(version), relative);
            if (!File.Exists(target)) continue;
            files++;
            var current = ReadAsset(target);
            bool saved = File.Exists(original);
            if (saved)
            {
                originals++;
                if (current.AsSpan().SequenceEqual(ReadAsset(original)))
                {
                    states.Add("Стандарт");
                    continue;
                }
            }
            var match = presets.FirstOrDefault(pair => current.AsSpan().SequenceEqual(pair.Value));
            states.Add(match.Key ?? (saved ? "Свой файл" : "Без замены"));
        }
        return new(states.Count switch { 0 => "Нет файлов", 1 => states.Single(), _ => "Смешанный" }, originals, files);
    }

    internal static Inspection InspectFonts(string version, string root)
    {
        var fonts = new Dictionary<string, byte[]>();
        foreach (var name in new[] { "Roboto", "Montserrat" })
        {
            var file = Path.Combine(version, "content", "fonts", name + "-Regular.ttf");
            if (File.Exists(file)) fonts.Add(name, ReadAsset(file));
        }
        return Inspect(version, root, true, fonts);
    }

    public static void Apply(string version,string root,bool font,byte[]? content,Func<bool> running)
    {
        void EnsureClosed()
        {
            if (running()) throw new IOException("Закройте Roblox Player и повторите.");
        }
        EnsureClosed();
        var backup = Path.Combine(root,Path.GetFileName(version));
        CheckPath(backup);
        Directory.CreateDirectory(backup);
        using var guard = new FileStream(Path.Combine(backup,"assets.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        var changes = new List<(string Target,string Backup,byte[] Before,byte[] After)>();
        foreach (var relative in Paths(font))
        {
            var target = Path.Combine(version,"content",relative);
            var original = Path.Combine(backup,relative);
            CheckPath(target);
            CheckPath(original);
            if (!File.Exists(target) || content == null && !File.Exists(original)) continue;
            using var source = new FileStream(target,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            if (source.Length is <=0 or >16777216) throw new InvalidDataException("Размер файла клиента не поддерживается.");
            byte[] before = new byte[source.Length];
            source.ReadExactly(before);
            changes.Add((target,original,before,content ?? ReadAsset(original)));
        }
        if (changes.Count == 0) throw new IOException("Не найдены файлы или резервная копия этой версии.");
        foreach (var entry in changes)
        {
            if (File.Exists(entry.Backup)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(entry.Backup)!);
            Replace(entry.Backup,entry.Before,false);
        }
        int completed=0;
        try
        {
            foreach (var entry in changes)
            {
                EnsureClosed();
                CheckPath(entry.Target);
                if (!File.ReadAllBytes(entry.Target).AsSpan().SequenceEqual(entry.Before))
                    throw new IOException("Файлы клиента изменились. Повторите после обновления.");
                Replace(entry.Target,entry.After,true);
                completed++;
            }
        }
        catch
        {
            bool failed=false;
            while (completed>0)
            {
                var entry=changes[--completed];
                try { CheckPath(entry.Target); Replace(entry.Target,entry.Before,true); }
                catch (Exception) { failed=true; }
            }
            if (failed) throw new IOException("Откат неполный. Закройте Player и выполните сброс.");
            throw;
        }
    }
}
