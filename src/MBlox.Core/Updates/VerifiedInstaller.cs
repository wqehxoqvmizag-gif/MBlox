using System.Diagnostics;

namespace MBlox.Core.Updates;

public sealed class VerifiedInstaller : IDisposable
{
    private readonly FileStream _file;
    private bool _started;

    internal VerifiedInstaller(FileStream file) => _file = file;

    public void Start(string installation, Action<ProcessStartInfo> launch)
    {
        if (_started || !_file.CanRead) throw new InvalidOperationException();
        var info = new ProcessStartInfo(_file.Name)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(_file.Name)!,
            ArgumentList = { "/SP-", "/NORESTART", "/MBUPDATE=1", "/DIR=" + Path.TrimEndingDirectorySeparator(installation) }
        };
        launch(info);
        _started = true;
    }

    public void Dispose()
    {
        _file.Dispose();
        if (!_started) Clean(_file.Name);
    }

    internal static void Clean(string path)
    {
        try
        {
            File.Delete(path);
            Directory.Delete(Path.GetDirectoryName(path)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
