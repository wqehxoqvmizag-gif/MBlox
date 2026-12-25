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
    private bool _disposed;
    private readonly object _io = new();
    private const int TailBytes = 64 * 1024;

    internal void Close()
    {
        lock (_io) { _disposed = true; _file?.Dispose(); _file = null; }
    }

    // True would mean the *requested* place has loaded. It is not proof of a public server.
    internal void ObserveLine(ReadOnlySpan<char> line)
    {
        var separator = line.IndexOf(' ');
        int comma = line.IndexOf(',');
        if (comma is < 1 or > 40 || separator <= comma ||
            !DateTimeOffset.TryParse(line[..comma], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var time) || time < since) return;
        var msg = line[(separator + 1)..].TrimEnd();
        if (msg.StartsWith("[FLog::SingleSurfaceApp] leaveUGCGameInternal", StringComparison.Ordinal) ||
            msg.StartsWith("[FLog::Network] Time to disconnect replication data:", StringComparison.Ordinal) ||
            msg.StartsWith("[FLog::Network] Client has been disconnected with reason:", StringComparison.Ordinal))
        { _candidate = Instance = null; ConfirmedSince = null; Joined = false; Ended = true; return; }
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
            if (space <= 0 || !long.TryParse(rest[..space], out long id) || id <= 0 ||
                (expectedPlace ?? ObservedPlace) is { } known && id != known)
            { Ended = true; Joined = false; return; }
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
                var started = DateTime.FromFileTimeUtc(Process.Created);
                if (Directory.Exists(folder) && !File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) &&
                    !File.GetAttributes(Path.GetDirectoryName(folder)!).HasFlag(FileAttributes.ReparsePoint))
                {
                    var recent = new DirectoryInfo(folder).EnumerateFiles("*Player*.log")
                        .Where(x => !x.Attributes.HasFlag(FileAttributes.ReparsePoint) && Math.Abs((x.CreationTimeUtc - started).TotalSeconds) <= 15).Take(2).ToArray();
                    if (recent.Length == 1)
                    {
                        var opened = new FileStream(recent[0].FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        try { if (PlayerLogOwner.Matches(recent[0].FullName, Process)) candidate = opened; }
                        finally { if (candidate == null) opened.Dispose(); }
                    }
                }
            }
            lock (_io)
            {
                if (_disposed) { candidate?.Dispose(); return false; }
                _file ??= candidate;
                var file = _file;
                if (file == null) return false;
                long end = file.Length;
                if (file.Position > end) file.Position = 0;
                long start = Math.Max(file.Position, end - TailBytes);
                int count = (int)(end - start);
                if (count == 0) return true;
                bool skipped = start != file.Position;
                file.Position = start;
                var bytes = new byte[count];
                int read = file.Read(bytes);
                if (read == 0) { file.Position = start; return false; }
                int lastBreak = Array.LastIndexOf(bytes, (byte)'\n', read - 1, read);
                if (lastBreak < 0) { file.Position = start; return true; }
                int first = skipped ? Array.IndexOf(bytes, (byte)'\n', 0, lastBreak + 1) + 1 : 0;
                var tail = System.Text.Encoding.UTF8.GetString(bytes, first, lastBreak + 1 - first);
                foreach (var line in tail.AsSpan().EnumerateLines()) ObserveLine(line);
                file.Position = start + lastBreak + 1;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        { return false; }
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
