using System.IO;
using System.Runtime.InteropServices;

namespace MBlox.Desktop.Windows;

// Follow the launched Windows process, never an unrelated Player that is still running.
internal readonly record struct PlayerIdentity(int Pid, long Created)
{
    internal static PlayerIdentity[] Running()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        int session = self.SessionId;
        var found = new List<PlayerIdentity>();
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("RobloxPlayerBeta"))
        {
            using (p)
                try { if (p.SessionId == session) found.Add(new(p.Id, p.StartTime.ToUniversalTime().ToFileTimeUtc())); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return found.ToArray();
    }

    internal bool Alive()
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(Pid);
            return !p.HasExited && p.StartTime.ToUniversalTime().ToFileTimeUtc() == Created;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}

// Read only lifecycle markers from the active player's own log. No URLs, auth,
// user names or raw lines are retained. Unavailable or ambiguous logs are ignored.
internal sealed class PlayerGameWatch(PlayerIdentity process, DateTimeOffset since, long? expectedPlace)
{
    internal PlayerIdentity Process { get; } = process;
    internal bool Joined { get; private set; }
    internal long? ObservedPlace { get; private set; }
    internal bool Ended { get; private set; }
    internal Guid? Instance { get; private set; }
    internal DateTimeOffset? ConfirmedSince { get; private set; }
    internal long Confirmation { get; private set; }
    private Guid? _candidate;
    private FileStream? _file;
    private DateTime _nextSearch;
    private bool _disposed, _skipPartial;
    private readonly object _io = new();
    private const int BatchBytes = 64 * 1024;

    internal void Close()
    {
        lock (_io) { _disposed = true; _file?.Dispose(); _file = null; }
    }

    // True would mean the *requested* place has loaded. It is not proof of a public server.
    internal void ObserveLine(ReadOnlySpan<char> line)
    {
        line = line.TrimStart('\uFEFF');
        var separator = line.IndexOf(' ');
        int comma = line.IndexOf(',');
        if (comma is < 1 or > 40 || separator <= comma ||
            !DateTimeOffset.TryParse(line[..comma], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var time) || time < since) return;
        var msg = line[(separator + 1)..].TrimEnd();
        if (msg.StartsWith("[FLog::SingleSurfaceApp] leaveUGCGameInternal", StringComparison.Ordinal) ||
            msg.StartsWith("[FLog::Network] Time to disconnect replication data:", StringComparison.Ordinal) ||
            msg.StartsWith("[FLog::Network] Client has been disconnected with reason:", StringComparison.Ordinal))
        { _candidate = Instance = null; ConfirmedSince = null; Joined = false; Ended = Confirmation > 0; return; }
        const string join = "[FLog::Output] ! Joining game '";
        if (msg.StartsWith(join, StringComparison.Ordinal))
        {
            Joined = false;
            ConfirmedSince = null;
            _candidate = Instance = null;
            var rest = msg[join.Length..];
            const string place = "' place ";
            int suffix = rest.IndexOf(place, StringComparison.Ordinal);
            if (suffix != 36 || !Guid.TryParseExact(rest[..suffix], "D", out var job) || job == Guid.Empty) return;
            rest = rest[(suffix + place.Length)..];
            int space = rest.IndexOf(' ');
            var placeText = space < 0 ? rest : rest[..space];
            if (!long.TryParse(placeText, out long id) || id <= 0 ||
                (expectedPlace ?? ObservedPlace) is { } known && id != known)
            { Ended = Confirmation > 0; Joined = false; return; }
            ObservedPlace = id;
            Ended = Joined = false;
            _candidate = job;
        }
        if (_candidate.HasValue && !Joined && msg.StartsWith("[FLog::Network] Replicator created:", StringComparison.Ordinal))
        {
            Instance = _candidate;
            ConfirmedSince = time.ToUniversalTime();
            Confirmation++;
            Joined = true;
        }
    }

    // True includes a readable, unchanged log. False means this poll cannot
    // support another observed interval for local playtime tracking.
    internal bool Poll()
    {
        try
        {
            // Search and verify file ownership off the UI thread, not while holding
            // _io. Closing/replacing the tracked session never waits for Windows lookup.
            FileStream? candidate = null;
            if (_file == null && DateTime.UtcNow >= _nextSearch)
            {
                _nextSearch = DateTime.UtcNow.AddSeconds(5);
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "logs");
                if (Directory.Exists(folder) && !File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) &&
                    !File.GetAttributes(Path.GetDirectoryName(folder)!).HasFlag(FileAttributes.ReparsePoint))
                {
                    candidate = FindOwnedLog(new DirectoryInfo(folder).EnumerateFiles("*Player*.log"),
                        Process, PlayerLogOwner.Matches);
                }
            }
            lock (_io)
            {
                if (_disposed) { candidate?.Dispose(); return false; }
                if (_file == null && candidate != null)
                {
                    _file = candidate;
                    // A fresh launch owns a new log: keep its early join markers.
                    // A reused, long-running Player needs only post-request events,
                    // not an unbounded scan of its earlier activity.
                    if (since > DateTime.FromFileTimeUtc(Process.Created).AddSeconds(3))
                    {
                        _file.Position = Math.Max(0, _file.Length - BatchBytes);
                        _skipPartial = _file.Position != 0;
                    }
                }
                else candidate?.Dispose();
                return _file != null && ReadAvailable(_file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        { return false; }
    }

    // Recent unowned logs must not cause a false ambiguity. Keep the candidate
    // search bounded and require exact process ownership even when several
    // previous Player logs were created around the same time.
    internal static FileStream? FindOwnedLog(IEnumerable<FileInfo> files, PlayerIdentity process,
        Func<string, PlayerIdentity, bool> matches)
    {
        var started = DateTime.FromFileTimeUtc(process.Created);
        FileStream? selected = null;
        try
        {
            foreach (var file in files.Where(x => !x.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                         Math.Abs((x.CreationTimeUtc - started).TotalSeconds) <= 120)
                     .OrderBy(x => Math.Abs((x.CreationTimeUtc - started).TotalSeconds)).Take(12))
            {
                FileStream? opened = null;
                try
                {
                    opened = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (!matches(file.FullName, process)) continue;
                    if (selected != null) return null; // still fail closed if ownership itself is ambiguous
                    selected = opened;
                    opened = null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
                { /* a concurrently deleted/rotated log is not the selected one */ }
                finally { opened?.Dispose(); }
            }
            var result = selected;
            selected = null;
            return result;
        }
        finally { selected?.Dispose(); }
    }

    // Read one bounded batch per poll, rather than silently jumping over a join
    // when several tens of KB are appended between polls. False means backlog,
    // a partial read or failure; do not treat intermediate lifecycle events as final.
    internal bool ReadAvailable(Stream file)
    {
        long end = file.Length;
        if (file.Position > end) { file.Position = 0; _skipPartial = false; }
        long start = file.Position;
        int count = (int)Math.Min(end - start, BatchBytes);
        if (count == 0) return true;
        var bytes = new byte[count];
        int read = file.Read(bytes);
        if (read == 0) { file.Position = start; return false; }
        int first = 0;
        if (_skipPartial)
        {
            int boundary = Array.IndexOf(bytes, (byte)'\n', 0, read);
            if (boundary < 0) { file.Position = start + read; return false; }
            first = boundary + 1;
            _skipPartial = false;
        }
        int lastBreak = Array.LastIndexOf(bytes, (byte)'\n', read - 1, read);
        if (lastBreak >= first)
        {
            var tail = System.Text.Encoding.UTF8.GetString(bytes, first, lastBreak + 1 - first);
            foreach (var line in tail.AsSpan().EnumerateLines()) ObserveLine(line);
            file.Position = start + lastBreak + 1;
        }
        else if (read == BatchBytes && first == 0)
        {
            // An overlong non-marker line cannot become a trusted event just
            // because the next batch contains text resembling a new marker.
            _skipPartial = true;
            file.Position = start + read;
            return false;
        }
        else file.Position = start + first;
        return read == count && start + read >= end;
    }
}

// Restart Manager's read-only owner query identifies the specific writer. Never
// request shutdown/restart of any process; close the query even when registration fails.
internal static class PlayerLogOwner
{
    [StructLayout(LayoutKind.Sequential)] private struct Unique { public int Pid; public System.Runtime.InteropServices.ComTypes.FILETIME Time; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AppInfo
    {
        public Unique Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service;
        public uint Type, Status, Session;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int RmStartSession(out uint handle, int flags, System.Text.StringBuilder key);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int RmRegisterResources(uint handle, uint files,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType=UnmanagedType.LPWStr)] string[] paths, uint apps, IntPtr processes, uint services, IntPtr names);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int RmGetList(uint handle, out uint needed, ref uint count, [In, Out] AppInfo[] apps, out uint reason);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("rstrtmgr.dll")] private static extern int RmEndSession(uint handle);

    internal static bool Matches(string path, PlayerIdentity expected)
    {
        if (!OperatingSystem.IsWindows() || RmStartSession(out uint handle, 0, new System.Text.StringBuilder(33)) != 0) return false;
        try
        {
            if (RmRegisterResources(handle, 1, [path], 0, IntPtr.Zero, 0, IntPtr.Zero) != 0) return false;
            var owners = new AppInfo[8]; uint count = (uint)owners.Length;
            if (RmGetList(handle, out _, ref count, owners, out _) != 0) return false;
            return owners.Take((int)count).Any(a => a.Process.Pid == expected.Pid &&
                (((long)a.Process.Time.dwHighDateTime << 32) | (uint)a.Process.Time.dwLowDateTime) == expected.Created);
        }
        finally { RmEndSession(handle); }
    }
}
