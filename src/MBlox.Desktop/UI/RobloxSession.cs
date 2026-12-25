using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MBlox.Desktop.UI;

// The browser manages authentication. No credentials or cookie values cross the bridge.
internal sealed class RobloxSession : IDisposable
{
    private readonly WebView2 _reader = new() { Visibility = Visibility.Hidden };
    private readonly Grid _host;
    private readonly PortalReader _provider;
    internal ApiLimits Limits { get; }
    internal event Action? Limited;
    internal Task<PortalItem?> FindUserAsync(long account, string query, bool force, CancellationToken token) =>
        _provider.FindUserAsync(account, query, force, token);
    private readonly Task<CoreWebView2Environment> _environment;
    private readonly SemaphoreSlim _queue = new(1);
    private readonly CancellationTokenSource _stop = new();

    public RobloxSession(Grid host, Task<CoreWebView2Environment> environment, ApiLimits? limits = null)
    {
        Limits = limits ?? new();
        _provider = new PortalReader(Request, Trace);
        _host = host;
        _host.Children.Add(_reader);
        // Persistent profile for the HTTP image cache. Leave Chromium GPU selection
        // to WebView2 so unsupported drivers keep their software fallback.
        _environment = environment;
    }

    private static bool SameFolder(CoreWebView2Environment a, CoreWebView2Environment b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a.UserDataFolder), Path.TrimEndingDirectorySeparator(b.UserDataFolder),
            StringComparison.OrdinalIgnoreCase);

    private static void Configure(CoreWebView2 web)
    {
        web.Settings.IsWebMessageEnabled = false;
        web.Settings.AreHostObjectsAllowed = false;
        web.Settings.IsPasswordAutosaveEnabled = false;
        web.Settings.IsGeneralAutofillEnabled = false;
        web.Settings.AreDefaultContextMenusEnabled = false;
        web.NewWindowRequested += (_, e) => e.Handled = true;
        web.DownloadStarting += (_, e) => e.Cancel = true;
        web.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
    }

    private async Task<CoreWebView2> ReaderAsync()
    {
        if (_reader.CoreWebView2 == null)
        {
            await _reader.EnsureCoreWebView2Async(await _environment);
            var reader = _reader.CoreWebView2 ?? throw new InvalidOperationException();
            Configure(reader);
            Trace($"reader folderMatch={SameFolder(reader.Environment, await _environment)}");
            reader.Settings.IsScriptEnabled = false;
            try { reader.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low; }
            catch (NotImplementedException) { /* Older WebView2 Runtime */ }
            reader.NavigationStarting += (_, e) => e.Cancel = e.IsRedirected;
        }
        return _reader.CoreWebView2;
    }

    internal static void Trace(string message)
    {
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MBlox", "session.log");
            if (File.Exists(file) && new FileInfo(file).Length >= 512 * 1024)
                File.Move(file, file + ".old", true);
            File.AppendAllText(file, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task<JsonElement> Request(string url, object? body, CancellationToken token)
    {
        var endpoint = PortalReader.Stage(url);
        var uri = new Uri(url);
        var path = uri.Host switch
        {
            "games.roblox.com" when uri.AbsolutePath.EndsWith("/favorite/games") => "/v2/users/{id}/favorite/games",
            "friends.roblox.com" => "/v1/users/{id}/friends",
            "avatar.roblox.com" => "/v4/avatar",
            _ => uri.AbsolutePath
        };
        var route = $"{endpoint} {(body == null ? "GET" : "POST")} https://{uri.Host}{path}";
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        string phase = "environment";
        await _queue.WaitAsync(token);
        try
        {
            int remaining = Limits.Remaining(uri.Host, DateTimeOffset.UtcNow);
            if (remaining > 0) throw new PortalHttpException(429, remaining);
            var web = await ReaderAsync();
            token.ThrowIfCancellationRequested();
            phase = "create";
            var response = new TaskCompletionSource<CoreWebView2WebResourceResponseView>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            void Received(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
            {
                if (e.Request.Uri == url) response.TrySetResult(e.Response);
            }
            ulong? navigation = null;
            void Started(object? sender, CoreWebView2NavigationStartingEventArgs e)
            {
                if (!e.IsRedirected && e.Uri == url) navigation = e.NavigationId;
                if (e.IsRedirected && navigation == e.NavigationId)
                    response.TrySetException(new PortalNetworkException("RedirectFailed"));
            }
            void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs e)
            {
                if (navigation != e.NavigationId || e.IsSuccess || response.Task.IsCompleted) return;
                if (e.HttpStatusCode >= 400)
                    response.TrySetException(new PortalHttpException(e.HttpStatusCode));
                else
                {
                    Trace($"{route} WebErrorStatus={e.WebErrorStatus}");
                    response.TrySetException(new PortalNetworkException(e.WebErrorStatus.ToString()));
                }
            }
            web.NavigationStarting += Started;
            web.NavigationCompleted += Completed;
            web.WebResourceResponseReceived += Received;
            try
            {
                using var content = body == null ? null : new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body));
                var request = web.Environment.CreateWebResourceRequest(url, body == null ? "GET" : "POST",
                    content, "Accept: application/json\r\nCache-Control: no-cache\r\n" +
                    (body == null ? "" : "Content-Type: application/json\r\n"));
                phase = "navigate";
                web.NavigateWithWebResourceRequest(request);
                phase = "response";
                var result = await response.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                Trace($"{route} HTTP {result.StatusCode} {elapsed.ElapsedMilliseconds}ms");
                phase = "status";
                if (result.StatusCode != 200)
                {
                    int retry = 0;
                    if (result.StatusCode == 429 && result.Headers.Contains("Retry-After"))
                        retry = PortalHttpException.RetrySeconds(result.Headers.GetHeader("Retry-After"), DateTimeOffset.UtcNow);
                    throw new PortalHttpException(result.StatusCode, retry);
                }
                phase = "body";
                using var stream = await ReadBodyAsync(result, token);
                phase = "read";
                return PortalReader.ReadJson(stream, token);
            }
            finally
            {
                if (!_stop.IsCancellationRequested)
                {
                    web.NavigationStarting -= Started;
                    web.NavigationCompleted -= Completed;
                    web.WebResourceResponseReceived -= Received;
                    if (token.IsCancellationRequested || !response.Task.IsCompleted) web.Stop();
                }
            }
        }
        catch (Exception ex)
        {
            if (ex is PortalHttpException { StatusCode: 429 } limit && Limits.Remaining(uri.Host, DateTimeOffset.UtcNow) == 0)
            {
                Limits.Record(uri.Host, limit.RetryAfterSeconds, DateTimeOffset.UtcNow);
                Limited?.Invoke();
            }
            Trace($"{route} {phase} {ex.GetType().Name} {elapsed.ElapsedMilliseconds}ms {PortalReader.Describe(endpoint, ex)}");
            throw;
        }
        finally { _queue.Release(); }
    }

    private static async Task<Stream> ReadBodyAsync(CoreWebView2WebResourceResponseView result, CancellationToken token)
    {
        try { return await result.GetContentAsync().WaitAsync(TimeSpan.FromSeconds(10), token); }
        catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x80004005))
        {
            // Retry the same response stream once without repeating the HTTP request.
            await Task.Delay(150, token);
            return await result.GetContentAsync().WaitAsync(TimeSpan.FromSeconds(10), token);
        }
    }

    public void RefreshAvatar() => _provider.RefreshAvatar();

    public async Task<SessionData> ReadAsync(int page, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellation);
        return await _provider.ReadAsync(page, linked.Token);
    }

    internal async Task<Guid?> ConfirmPublicJoinAsync(long place, Guid? job, long account, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        return await PortalReader.ConfirmPublicAsync(place, job, account,
            ct => _provider.SelfPresenceAsync(account, ct), GetGamesAsync, lifetime.Token, trace: Trace);
    }

    internal Task<JsonElement> GetGamesAsync(string url, CancellationToken token) => Request(url, null, token);

    public async Task SignOutAsync()
    {
        await _queue.WaitAsync();
        try { await (await ReaderAsync()).Profile.ClearBrowsingDataAsync(); _provider.ResetAvatar(); _provider.ResetNames(); }
        finally { _queue.Release(); }
    }

    public async Task InitializeSiteAsync(WebView2 editor)
    {
        var env = await _environment;
        _stop.Token.ThrowIfCancellationRequested();
        await editor.EnsureCoreWebView2Async(env);
        _stop.Token.ThrowIfCancellationRequested();
        var web = editor.CoreWebView2;
        Configure(web);
        var reader = await ReaderAsync();
        if (!SameFolder(web.Environment, reader.Environment) || web.Profile.ProfileName != reader.Profile.ProfileName)
            throw new InvalidOperationException();
    }

    public async Task OpenAsync(Window owner, string path)
    {
        if (path == "login")
        {
            // Roblox offers Add account on /login if an active account already exists.
            var check = await ReadAsync(1, CancellationToken.None);
            if (check.State != "AuthRequired") return;
        }
        var env = await _environment;
        using var browser = new WebView2();
        var dialog = new Window { Owner = owner, Title = "Roblox  ·  www.roblox.com", Width = 990,
            Height = 720, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = browser };
        bool failed = false;
        dialog.Loaded += async (_, _) =>
        {
            try
            {
                await browser.EnsureCoreWebView2Async(env);
                if (!dialog.IsVisible) return;
                var web = browser.CoreWebView2;
                Configure(web);
                var reader = await ReaderAsync();
                if (!dialog.IsVisible) return;
                var sameFolder = SameFolder(web.Environment, reader.Environment);
                var sameProfile = web.Profile.ProfileName == reader.Profile.ProfileName;
                Trace($"window sameFolder={sameFolder} sameProfile={sameProfile}");
                if (!sameFolder || !sameProfile) throw new InvalidOperationException();
                bool closing = false;
                void FinishLogin(Uri uri)
                {
                    if (closing || !dialog.IsVisible || uri.Scheme != "https" || uri.Host != "www.roblox.com" ||
                        !uri.AbsolutePath.TrimEnd('/').EndsWith("/home", StringComparison.OrdinalIgnoreCase)) return;
                    closing = true;
                    dialog.Dispatcher.InvokeAsync(() => { if (dialog.IsVisible) dialog.Close(); });
                }
                web.SourceChanged += (_, _) =>
                {
                    if (Uri.TryCreate(web.Source, UriKind.Absolute, out var uri)) FinishLogin(uri);
                };
                web.NavigationStarting += (_, e) =>
                {
                    if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                        uri.Host != "www.roblox.com" || !uri.IsDefaultPort) { e.Cancel = true; return; }
                    FinishLogin(uri);
                    if (closing) e.Cancel = true;
                };
                web.NavigationCompleted += (_, e) =>
                {
                    if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled && dialog.IsVisible)
                        dialog.Title = "Offline · Закройте окно и повторите попытку";
                };
                web.Navigate("https://www.roblox.com/" + path);
            }
            catch (Exception) { if (dialog.IsVisible) { failed = true; dialog.Close(); } }
        };
        dialog.ShowDialog();
        if (failed) throw new InvalidOperationException();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _host.Children.Remove(_reader);
        _reader.Dispose();
    }
}
