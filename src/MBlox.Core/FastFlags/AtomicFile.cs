namespace MBlox.Core.FastFlags;

internal static class AtomicFile
{
    internal const string Conflict = "Файл изменился после предпросмотра. Откройте FastFlags заново. Чужие изменения сохранены.";

    internal static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new FlagException("Запись через символические ссылки и точки перенаправления отключена.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static FileStream? OpenCurrent(string path)
    {
        RejectLink(path);
        try
        {
            // Keep the handle open through the swap. On Windows this denies new
            // in-place writers while still permitting the atomic rename.
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static byte[]? Read(string path, int maxBytes = 1024 * 1024)
    {
        using var stream = OpenCurrent(path);
        return Read(stream, maxBytes);
    }

    private static byte[]? Read(FileStream? stream, int maxBytes)
    {
        if (stream == null) return null;
        if (stream.Length > maxBytes) throw new FlagException("Файл слишком большой для безопасного редактирования.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public static bool Same(byte[]? a, byte[]? b) =>
        a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    // A null value means the file must be absent. Zero bytes is an existing, invalid JSON file.
    public static void Replace(string path, byte[]? expected, byte[]? next)
    {
        string directory = Path.GetDirectoryName(path)!;
        RejectLink(directory);
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $".mblox-{Guid.NewGuid():N}.tmp");
        bool staged = false;
        try
        {
            if (next != null)
            {
                using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                staged = true;
                output.Write(next);
                output.Flush(flushToDisk: true);
            }

            using var current = OpenCurrent(path);
            if (!Same(expected, Read(current, 2 * 1024 * 1024))) throw new FlagException(Conflict);
            if (next == null)
            {
                if (current != null) File.Delete(path);
            }
            else if (current == null)
                File.Move(temporary, path, overwrite: false);
            else
                File.Replace(temporary, path, destinationBackupFileName: null);
        }
        finally
        {
            if (staged && File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
