using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace MBlox.Desktop.Windows;

// The browser sends the normal roblox-player Play URI. This class never asks for
// credentials, stores the URI, sends it over HTTP, or rewrites it as CLI switches.
internal static class BrowserProtocol
{
    private const string Prefix = "roblox-player:1+";
    private const string PlayerName = "RobloxPlayerBeta.exe";
    private const string ProgId = "MBlox.RobloxPlayer";
    private const string Classes = @"Software\Classes\" + ProgId;
    private const string Capabilities = @"Software\MBlox\BrowserCapabilities";
    private const string Registered = @"Software\RegisteredApplications";
    private const string AppName = "MBlox";
    private const string Scheme = "roblox-player";
    private const uint AssocfIsProtocol = 0x1000, AssocfIgnoreUnknown = 0x400, AssocfNoFixups = 0x100;
    private const uint AssocstrCommand = 1, AssocstrProgId = 20;

    internal enum IntegrationStatus { NotRegistered, ChooseInWindows, Active, NeedsRepair, CheckFailed }

    // Values collected read-only from HKCU; no UserChoice edits. Kept separate
    // from the Shell's effective association so a registered candidate cannot
    // be mistaken for the handler that Windows will actually launch.
    internal readonly record struct Candidate(bool HasProgId, string? Command, bool HasCapabilities,
        string? OwnerCommand, string? Association, string? RegisteredPath);

    internal static IntegrationStatus ClassifyIntegration(Candidate candidate, string expected,
        string? effectiveProgId, string? effectiveCommand, bool querySucceeded)
    {
        bool complete = candidate.HasProgId && candidate.HasCapabilities &&
            SameValue(candidate.Command, expected) && SameValue(candidate.OwnerCommand, expected) &&
            SameValue(candidate.Association, ProgId) && SameValue(candidate.RegisteredPath, Capabilities);
        bool isOurs = SameValue(effectiveProgId, ProgId);
        bool active = isOurs && SameValue(effectiveCommand, expected);
        if (complete && active && querySucceeded) return IntegrationStatus.Active;
        if (complete) return !querySucceeded ? IntegrationStatus.CheckFailed :
            isOurs ? IntegrationStatus.NeedsRepair : IntegrationStatus.ChooseInWindows;
        if (isOurs || candidate.HasProgId || candidate.HasCapabilities || candidate.RegisteredPath != null)
            return IntegrationStatus.NeedsRepair;
        return querySucceeded ? IntegrationStatus.NotRegistered : IntegrationStatus.CheckFailed;
    }

    internal static IntegrationStatus GetIntegrationStatus()
    {
        if (!OperatingSystem.IsWindows() || CurrentCommand() is not string command) return IntegrationStatus.CheckFailed;
        try
        {
            using var user = Registry.CurrentUser;
            var candidate = ReadCandidate(user);
            bool progKnown = TryQueryAssociation(AssocstrProgId, out var effectiveProgId);
            // Another ProgID means this candidate will not receive the website URI.
            // Only inspect the command if the Shell says it selected our ProgID.
            string? effectiveCommand = null;
            bool commandKnown = !SameValue(effectiveProgId, ProgId) || TryQueryAssociation(AssocstrCommand, out effectiveCommand);
            return ClassifyIntegration(candidate, command, effectiveProgId, effectiveCommand, progKnown && commandKnown);
        }
        catch (Exception e) when (IsExpected(e)) { return IntegrationStatus.CheckFailed; }
    }

    [SupportedOSPlatform("windows")]
    private static Candidate ReadCandidate(RegistryKey user)
    {
        using var prog = user.OpenSubKey(Classes);
        using var open = prog?.OpenSubKey(@"shell\open\command");
        using var caps = user.OpenSubKey(Capabilities);
        using var urls = caps?.OpenSubKey("URLAssociations");
        using var apps = user.OpenSubKey(Registered);
        return new(prog != null, ReadValue(open, null), caps != null, ReadValue(caps, "OwnerCommand"),
            ReadValue(urls, Scheme), ReadValue(apps, AppName));
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadValue(RegistryKey? key, string? name) =>
        key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) switch
        {
            null => null,
            string text => text,
            _ => "" // unexpected registry type is a conflict, not a missing value
        };

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint str, string association, string? extra,
        [Out] StringBuilder output, ref uint length);

    [SupportedOSPlatform("windows")]
    private static bool TryQueryAssociation(uint str, out string? value)
    {
        var buffer = new StringBuilder(32768);
        uint length = (uint)buffer.Capacity;
        // The extra parameter is an open verb for commands, not for ProgIDs.
        int hr = AssocQueryStringW(AssocfIsProtocol | AssocfIgnoreUnknown | AssocfNoFixups, str, Scheme,
            str == AssocstrCommand ? "open" : null, buffer, ref length);
        value = hr == 0 ? buffer.ToString() : null;
        // No associated app is a legitimate state, rather than a failed query.
        return hr == 0 || hr == unchecked((int)0x80070483); // ERROR_NO_ASSOCIATION
    }

    internal static bool MayRegisterCandidate(Candidate prior, string expected, Func<string, bool> exists)
    {
        if (prior.RegisteredPath != null && !SameValue(prior.RegisteredPath, Capabilities)) return false;
        if (prior.Association != null && !SameValue(prior.Association, ProgId)) return false;
        bool commandMatches = SameValue(prior.Command, expected);
        bool ownerMatches = SameValue(prior.OwnerCommand, expected);
        // Complete an interrupted registration only if a remaining marker is ours.
        if ((!prior.HasProgId || commandMatches || prior.Command == null && ownerMatches) &&
            (!prior.HasCapabilities || ownerMatches || prior.OwnerCommand == null && commandMatches)) return true;
        // Explicit setup may repair our own paired records from a removed install.
        // Never overwrite another live MBlox copy or a foreign/custom command.
        const string suffix = "\" \"%1\"";
        string? old = prior.Command;
        if (!prior.HasProgId || !prior.HasCapabilities || old == null || !SameValue(prior.OwnerCommand, old) ||
            !old.StartsWith('"') || !old.EndsWith(suffix, StringComparison.Ordinal) || old.Length <= suffix.Length + 1)
            return false;
        string path = old[1..^suffix.Length];
        return SameValue(RegistrationCommand(path), old) && !exists(path);
    }

    // Supported website Play fields only. Other protocols, Studio and future
    // unrecognised switches must not turn M|B into a general-purpose launcher.
    private static readonly HashSet<string> Fields = new(StringComparer.OrdinalIgnoreCase)
    {
        "launchmode", "gameinfo", "launchtime", "placelauncherurl", "browsertrackerid",
        "robloxLocale", "gameLocale", "channel", "LaunchExp"
    };

    internal static bool IsValidLaunch(string? raw) => TryReadLaunch(raw, out _);

    internal static bool TryReadLaunch(string? raw, out long? placeId) => TryReadLaunch(raw, out placeId, out _, out _);

    // The traditional protocol is also used to open Roblox Home. The documented app
    // mode is forwarded for compatibility without initiating a game watcher or RPC.
    internal static bool IsAppLaunch(string? raw) =>
        TryReadLaunch(raw, out _, out _, out bool app) && app;

    // Permission to try an independent public-server lookup; never proof that this is public.
    internal static bool IsOrdinaryPublicLaunch(string? raw) =>
        TryReadLaunch(raw, out _, out bool ordinary, out _) && ordinary;

    private static bool TryReadLaunch(string? raw, out long? placeId, out bool ordinary, out bool app)
    {
        placeId = null;
        ordinary = false;
        app = false;
        // Reserve headroom for the quoted executable in the Win32 command line.
        if (raw is not { Length: > 0 and <= 24000 } ||
            !raw.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ||
            raw.Any(c => c <= ' ' || c >= 127 || c is '"' or '\\' or '<' or '>')) return false;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tail = raw.AsSpan(Prefix.Length);
        long? candidate = null;
        bool publicLookupEligible = false, appMode = false, appFieldsValid = true;
        foreach (var range in tail.Split('+'))
        {
            var field = tail[range];
            int i = field.IndexOf(':');
            if (i is < 1 or > 32) return false;
            string name = field[..i].ToString();
            if (!Fields.Contains(name) || !seen.Add(name)) return false;
            var value = field[(i + 1)..];
            if (name.Equals("launchmode", StringComparison.OrdinalIgnoreCase))
            {
                appMode = value.Equals("app", StringComparison.OrdinalIgnoreCase);
                if (!appMode && !value.Equals("play", StringComparison.OrdinalIgnoreCase)) return false;
            }
            else appFieldsValid &= IsAppField(name, value);
            if (name.Equals("placelauncherurl", StringComparison.OrdinalIgnoreCase) &&
                !ReadPlaceEndpoint(value, out candidate, out publicLookupEligible)) return false;
            // Do not decode/copy gameinfo or extract user, private-server or tracking fields.
        }
        if (!seen.Contains("launchmode") || appMode && !appFieldsValid) return false;
        placeId = candidate;
        ordinary = !appMode && publicLookupEligible;
        app = appMode;
        return true;
    }

    private static bool IsAppField(string field, ReadOnlySpan<char> value)
    {
        // App-mode only opens the client, not a game. No authentication, join URLs,
        // timing or tracking fields. Optional locale/experience/channel values are
        // narrow identifiers, never free text or nested command arguments.
        if (field.Equals("LaunchExp", StringComparison.OrdinalIgnoreCase))
            return value.Equals("InApp", StringComparison.OrdinalIgnoreCase);
        if (field.Equals("channel", StringComparison.OrdinalIgnoreCase))
            return IsIdentifier(value, 48, allowEmpty: true);
        return (field.Equals("robloxLocale", StringComparison.OrdinalIgnoreCase) ||
                field.Equals("gameLocale", StringComparison.OrdinalIgnoreCase)) &&
            IsIdentifier(value, 32, allowEmpty: false);
    }

    private static bool IsIdentifier(ReadOnlySpan<char> value, int maxLength, bool allowEmpty)
    {
        if (value.Length > maxLength || !allowEmpty && value.IsEmpty) return false;
        foreach (char c in value)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return false;
        return true;
    }

    private static bool ReadPlaceEndpoint(ReadOnlySpan<char> value, out long? placeId, out bool ordinary)
    {
        placeId = null;
        ordinary = false;
        string decoded = value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? value.ToString() : Uri.UnescapeDataString(value.ToString());
        if (decoded.Any(c => char.IsControl(c) || c is '\\' or '"' or '#') ||
            !Uri.TryCreate(decoded, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "https" ||
            !endpoint.IsDefaultPort || endpoint.UserInfo.Length != 0 ||
            endpoint.Host is not ("www.roblox.com" or "assetgame.roblox.com") ||
            !endpoint.AbsolutePath.Equals("/game/placelauncher.ashx", StringComparison.OrdinalIgnoreCase))
            return false;

        long? id = null;
        bool clean = true, ambiguousId = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var query = endpoint.Query.AsSpan().TrimStart('?');
        foreach (var range in query.Split('&'))
        {
            var pair = query[range];
            int eq = pair.IndexOf('=');
            if (eq <= 0) { clean = false; continue; }
            var key = pair[..eq];
            var v = pair[(eq + 1)..];
            if (key.Equals("placeId", StringComparison.OrdinalIgnoreCase))
            {
                if (id.HasValue || !long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ||
                    n <= 0) ambiguousId = true;
                else id = n;
            }
            else if (!clean) continue; // still seek a safe placeId, never inspect private values
            else if (key.Equals("request", StringComparison.OrdinalIgnoreCase))
                clean = v.SequenceEqual("RequestGame");
            else if (key.Equals("isPlayTogetherGame", StringComparison.OrdinalIgnoreCase))
                clean = v.Equals("false", StringComparison.OrdinalIgnoreCase);
            else if (key.Equals("referredByPlayerId", StringComparison.OrdinalIgnoreCase))
                clean = v.SequenceEqual("0");
            else if (key.Equals("browserTrackerId", StringComparison.OrdinalIgnoreCase))
                clean = v.Length is > 0 and <= 20 && v.IndexOfAnyExceptInRange('0', '9') < 0;
            else if (key.Equals("joinAttemptId", StringComparison.OrdinalIgnoreCase))
                clean = Guid.TryParseExact(v, "D", out _);
            else if (key.Equals("joinAttemptOrigin", StringComparison.OrdinalIgnoreCase))
                clean = v.SequenceEqual("PlayButton");
            else clean = false; // includes VIP, reserved, specific instance, follow, launch data and future fields
            if (clean && !seen.Add(key.ToString())) clean = false;
        }
        placeId = ambiguousId ? null : id;
        ordinary = clean && placeId.HasValue && seen.Contains("request");
        return true;
    }

    internal static bool TryForward(string raw, out long? placeId) => TryForward(raw, out placeId, out _);

    internal static bool TryForward(string raw, out long? placeId, out int? launchedPid)
    {
        placeId = null;
        launchedPid = null;
        if (!OperatingSystem.IsWindows() || !TryReadLaunch(raw, out long? candidatePlace)) return false;
        try
        {
            string[] roots = WindowsPlayerLocator.InstallRoots().Where(r => r.Length != 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (string path in CandidatePlayers(roots).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!IsStockPlayer(path, roots)) continue;
                // Keep the exact file (not only the filename) stable through CreateProcess.
                using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!BrowserProtocolTrust.IsRobloxPublisher(locked)) continue;
                using var process = Process.Start(PlayerStartInfo(path, raw));
                if (process == null) return false;
                launchedPid = process.Id;
                placeId = candidatePlace;
                return true; // one activation, one dispatch
            }
        }
        catch (Exception e) when (IsExpected(e)) { }
        return false;
    }

    internal static ProcessStartInfo PlayerStartInfo(string path, string raw)
    {
        var info = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)! };
        info.ArgumentList.Add(raw);
        return info;
    }

    private static IEnumerable<string> CandidatePlayers(string[] roots)
    {
        // Different from roblox-player: this query doesn't resolve straight back to M|B.
        var registered = new WindowsPlayerLocator().Find().Path;
        if (registered != null && Path.IsPathFullyQualified(registered) && Path.GetDirectoryName(registered) is string dir)
            yield return Path.Combine(dir, PlayerName);

        // A custom roblox:// handler can coexist. Only consider official stock installation
        // trees, never a basename on PATH, a command string, the shell or another launcher.
        foreach (string root in roots)
        {
            var versions = new DirectoryInfo(Path.Combine(root, "Roblox", "Versions"));
            if (!versions.Exists || IsLink(versions) || IsLink(versions.Parent!)) continue;
            foreach (var version in versions.EnumerateDirectories("version-*").Where(v => !IsLink(v))
                         .OrderByDescending(v => v.LastWriteTimeUtc))
                yield return Path.Combine(version.FullName, PlayerName);
        }
    }

    internal static bool IsStockPlayer(string path, IEnumerable<string> roots)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        var file = new FileInfo(path);
        var dir = file.Directory;
        if (!file.Exists || !file.Name.Equals(PlayerName, StringComparison.OrdinalIgnoreCase) ||
            dir?.Parent?.Parent == null || !dir.Name.StartsWith("version-", StringComparison.OrdinalIgnoreCase) ||
            !roots.Any(root => string.Equals(Path.Combine(root, "Roblox", "Versions"), dir.Parent.FullName,
                 StringComparison.OrdinalIgnoreCase))) return false;
        return !IsLink(file) && !IsLink(dir) && !IsLink(dir.Parent) && !IsLink(dir.Parent.Parent);
    }

    private static bool IsLink(FileSystemInfo node) => (node.Attributes & FileAttributes.ReparsePoint) != 0;

    // Registration adds only a candidate, never the default. Windows owns the user's choice.
    // These functions are invoked only by explicit UI actions / uninstall, not startup.
    internal static bool RegisterCandidate()
    {
        if (!OperatingSystem.IsWindows() || CurrentCommand() is not string command) return false;
        try
        {
            using var user = Registry.CurrentUser;
            if (!MayRegisterCandidate(ReadCandidate(user), command, File.Exists)) return false;
            using var apps = user.CreateSubKey(Registered);

            using var prog = user.CreateSubKey(Classes);
            prog.SetValue(null, "M|B Roblox Player");
            prog.SetValue("URL Protocol", "");
            using (var open = prog.CreateSubKey(@"shell\open\command")) open.SetValue(null, command);
            using (var icon = prog.CreateSubKey("DefaultIcon")) icon.SetValue(null, $"\"{Environment.ProcessPath}\",0");
            using var caps = user.CreateSubKey(Capabilities);
            caps.SetValue("OwnerCommand", command);
            caps.SetValue("ApplicationName", AppName);
            caps.SetValue("ApplicationDescription", "Open Roblox website Play links through M|B.");
            using (var urls = caps.CreateSubKey("URLAssociations")) urls.SetValue(Scheme, ProgId);
            apps.SetValue(AppName, Capabilities);
            NotifyAssociationChange();
            return true;
        }
        catch (Exception e) when (IsExpected(e)) { return false; }
    }

    internal static bool UnregisterCandidate()
    {
        if (!OperatingSystem.IsWindows() || CurrentCommand() is not string command) return false;
        try
        {
            using var user = Registry.CurrentUser;
            using (var prog = user.OpenSubKey(Classes))
                if (prog == null || !HasCommand(prog, command)) return false;
            using (var caps = user.OpenSubKey(Capabilities))
                if (caps != null && !SameValue(caps.GetValue("OwnerCommand"), command)) return false;
            using var apps = user.OpenSubKey(Registered, writable: true);
            if (SameValue(apps?.GetValue(AppName), Capabilities)) apps!.DeleteValue(AppName, false);
            user.DeleteSubKeyTree(Capabilities, throwOnMissingSubKey: false);
            user.DeleteSubKeyTree(Classes, throwOnMissingSubKey: false);
            NotifyAssociationChange();
            return true;
        }
        catch (Exception e) when (IsExpected(e)) { return false; }
    }

    private static bool SameValue(object? value, string expected) =>
        value is string text && text.Equals(expected, StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("windows")]
    private static bool HasCommand(RegistryKey key, string expected)
    {
        using var entry = key.OpenSubKey(@"shell\open\command");
        return string.Equals(entry?.GetValue(null, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
            expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string? CurrentCommand() =>
        Environment.ProcessPath is string exe && File.Exists(exe) ? RegistrationCommand(exe) : null;

    internal static string? RegistrationCommand(string exe) =>
        Path.IsPathFullyQualified(exe) && !exe.StartsWith(@"\\", StringComparison.Ordinal) &&
        Path.GetFileName(exe).Equals("MBlox.exe", StringComparison.OrdinalIgnoreCase) &&
        !exe.Any(c => char.IsControl(c) || c is '"' or '%') ? $"\"{exe}\" \"%1\"" : null;

    internal static bool OpenDefaultApps(bool focusCandidate = true)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            string settings = focusCandidate && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
                ? "ms-settings:defaultapps?registeredAppUser=" + Uri.EscapeDataString(AppName) : "ms-settings:defaultapps";
            using var process = Process.Start(new ProcessStartInfo(settings) { UseShellExecute = true });
            return true;
        }
        catch (Exception e) when (IsExpected(e)) { return false; }
    }

    private static bool IsExpected(Exception e) => e is IOException or UnauthorizedAccessException or SecurityException
        or Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException
        or ExternalException or EntryPointNotFoundException or DllNotFoundException;

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
    private static void NotifyAssociationChange() => SHChangeNotify(0x08000000, 0, 0, 0);
}