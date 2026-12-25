using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow
{
    private const string PortalUrl = "https://portal.mblox.invalid/index.html";
    private WebView2 _view = null!;
    private static WebView2 CreatePortalView() => new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(16, 17, 22) };
    private readonly string _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MBlox");
    private int _sessionIndex = -1;
    private RobloxSession? _session;
    private SessionData? _sessionData;
    private int _revision;
    private CancellationTokenSource? _refresh;
    private bool _ready, _closed;
    private Place[] _visible = [];
    private Visit[] _recent = [];
    private int _cloudCount;
    private GameLibrary _games = new();
    private string? _gameCache;
    private string? _favoriteError, _recentError;
    private bool _gamesLoading;

    private void ClearGames()
    {
        _games = new();
        _gameCache = null;
        _favoriteError = _recentError = null;
        _gamesLoading = false;
    }

    private async Task RefreshGamesAsync(SessionData data, bool force, CancellationToken token)
    {
        if (_page >= 2 || data.UserId <= 0 || _session == null) return;
        var path = Path.Combine(_root, "GameCache", _sessionKey, $"{data.UserId}.json");
        if (_gameCache != path)
        {
            _games = GameLibrary.Load(path);
            _gameCache = path;
        }
        _gamesLoading = true;
        _favoriteError = _recentError = null;
        var result = await _games.UpdateAsync(_session, data.UserId, _portal.Profile, path, Images, force, Publish, token);
        token.ThrowIfCancellationRequested();
        (_favoriteError, _recentError) = result;
        _gamesLoading = false;
        PublishPresence();
        Publish();
    }

    private string _sessionKey = "";
    private readonly System.Windows.Threading.DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(1) };

    private void InitializePortal()
    {
        _limitTimer.Tick += (_, _) => UpdateLimits();
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            _limitTimer.Stop();
            ClearPanel();
            _refresh?.Cancel();
            DisposeWardrobe();
            _session?.Dispose();
            _view?.Dispose();
        };
        _timer.Tick += (_, _) => { if (_page == 0 && _lookup == null && _serverGame == null && !_busy && _refresh == null && IsActive) RefreshSession(); };
        _timer.Start();
        ResetSession();
    }

    private async Task ConnectPortalAsync(WebView2 view, Task<CoreWebView2Environment> environment)
    {
        try
        {
            BrowserHost.Children.Add(view);
            var env = await environment;
            if (_closed || view != _view) return;
            // Keep the local shell separate from the existing signed-in Default profile.
            var controller = env.CreateCoreWebView2ControllerOptions();
            controller.ProfileName = "MBloxPortal";
            await view.EnsureCoreWebView2Async(env, controller);
            if (_closed || view != _view) return;
            var web = view.CoreWebView2;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreDevToolsEnabled = false;
            web.NewWindowRequested += (_, e) => e.Handled = true;
            web.DownloadStarting += (_, e) => e.Cancel = true;
            web.NavigationStarting += (_, e) => e.Cancel = e.Uri != PortalUrl;
            web.SetVirtualHostNameToFolderMapping("portal.mblox.invalid", Path.Combine(AppContext.BaseDirectory, "Portal"),
                CoreWebView2HostResourceAccessKind.Deny);
            web.WebMessageReceived += (_, e) =>
            {
                if (_inTray || view != _view || e.Source != PortalUrl || _busy || _closed) return;
                var command = PortalAction.Parse(e.WebMessageAsJson, _revision);
                if (command != null) Dispatcher.InvokeAsync(() => HandleCommand(command));
            };
            web.NavigationCompleted += (_, e) =>
            {
                if (_closed || view != _view) return;
                if (!e.IsSuccess) { FailPortal(e.WebErrorStatus.ToString()); return; }
                Fallback.Text = "";
                _ready = true;
                RefreshIpc();
                Publish();
            };
            web.ProcessFailed += (_, e) => { if (!_closed && view == _view) FailPortal(e.ProcessFailedKind.ToString()); };
            web.Navigate(PortalUrl);
            RefreshSession();
        }
        catch (Exception ex)
        {
            if (!_closed && view == _view) FailPortal($"{ex.GetType().Name} 0x{ex.HResult:X8}");
        }
    }

    private void FailPortal(string reason)
    {
        _ready = false;
        RefreshIpc();
        RobloxSession.Trace($"portal {reason}");
        AccountStatus.Text = Words.T("Ошибка WebView2");
        AccountStatus.ToolTip = reason;
        _view.Visibility = Visibility.Collapsed;
        Fallback.Text = Words.T($"Портал недоступен ({reason}). Проверьте WebView2 Runtime и папку Portal, затем перезапустите M|B. Редактор FastFlags доступен по Ctrl+P.");
    }

    private async void ResetSession(bool restoring = false)
    {
        _refresh?.Cancel();
        ClearPanel();
        Search.Clear();
        _pictures.Clear();
        ClearGames();
        DisposeWardrobe();
        _ready = false;
        ++_revision;
        _sessionIndex = _portal.Index;
        _joinCheck?.Cancel();
        if (!restoring) { ResetRpcAccount(); _savedLimits = null; }
        _session?.Dispose();
        _session = null;
        UpdateLimits();
        _sessionData = null;
        if (_view != null)
        {
            BrowserHost.Children.Remove(_view);
            _view.Dispose();
        }
        _view = CreatePortalView();
        try
        {
            var folder = Path.Combine(_root, "WebPortal");
            if (_portal.Index >= 0)
            {
                _sessionKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_portal.Profiles[_portal.Index].Path)));
                folder = Path.Combine(_root, "Sessions", _sessionKey);
            }
            var options = new CoreWebView2EnvironmentOptions { AreBrowserExtensionsEnabled = false };
            var environment = CoreWebView2Environment.CreateAsync(userDataFolder: folder, options: options);
            if (_portal.Index >= 0)
            {
                _session = new RobloxSession(BrowserHost, environment, _savedLimits);
                _savedLimits = null;
                _session.Limited += UpdateLimits;
            }
            await ConnectPortalAsync(_view, environment);
        }
        catch (Exception ex) { if (!_closed) FailPortal(ex.GetType().Name); }
    }

    private async void RefreshSession(bool forceGames = false)
    {
        if (_inTray) return;
        _refresh?.Cancel();
        if (_session == null)
        {
            _sessionData = new("Offline", null, [], Issue: Words.T("WebView2 · профиль не инициализирован"));
            Publish();
            return;
        }
        using var current = new CancellationTokenSource();
        _refresh = current;
        try
        {
            var data = await _session.ReadAsync(_page, current.Token);
            if (_closed || current.IsCancellationRequested || _refresh != current) return;
            if (data.State == "AuthRequired" || data.UserId <= 0 && _page < 2) ClearGames();
            if (_sessionData?.UserId > 0 && _sessionData.UserId != data.UserId) ClearPanel();
            _sessionData = data;
            _pictures.Clear();
            UpdateRpcAccount(data);
            if (_page == 2 && !_showOutfit && data.Avatar > 0)
            {
                Publish();
                await OpenWardrobeAsync();
                return;
            }
            if (_page == 2 && data.Avatar == 0) DisposeWardrobe();
            var games = RefreshGamesAsync(data, forceGames, current.Token);
            if (!games.IsCompletedSuccessfully || _page >= 2 || data.UserId <= 0) Publish();
            await Task.WhenAll(games, LoadThumbnailsAsync(data, current.Token));
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested || _closed) { }
        finally { if (_refresh == current) _refresh = null; }
    }

    private void Publish()
    {
        if (_closed || _sessionIndex != _portal.Index) return;
        AccountStatus.Text = _sessionData switch
        {
            { Account: string name } => "@" + name,
            { State: "Offline", Issue: string issue } => issue.Split(" · ").ElementAtOrDefault(1) ?? issue,
            { State: "AuthRequired" } => Words.T("Войти в Roblox"),
            _ => Words.T("Подключение…")
        };
        AccountStatus.ToolTip = _sessionData?.Issue ?? AccountStatus.Text;
        if (Search.IsKeyboardFocused && Search.Text.Length > 0 && Matches.IsOpen) FindGames(Search,new RoutedEventArgs());
        if (!_ready || _inTray) return;
        var profile = _portal.Profile;
        _cloudCount = _page < 2 ? _games.Favorites.Count : 0;
        _visible = _page < 2 ? _games.Favorites.Select(id => _games.Card(id, profile))
            .Concat(profile.Cards.Where(x => x.Favorite)).ToArray() : [];
        _recent = _page == 0 ? _games.Timeline(profile) : [];
        var state = new
        {
            Language = _options.Language, Accent = _options.Accent, Words = Words.English, Revision = ++_revision, Page = _page, Profile = _sessionIndex, Session = _sessionData == null ? null : _sessionData with { Issue = _sessionData.Issue == null ? null : Words.T(_sessionData.Issue) },
            Panel = PanelState(),
            OnlyFavorites = profile.OnlyFavorites.Contains(_sessionData?.UserId ?? 0),
            Pins = _page == 0 ? profile.FavoriteFriends.GetValueOrDefault(_sessionData?.UserId ?? 0) : null,
            profile.Density, profile.Radius, profile.Covers, profile.Notes,
            Pictures = _sessionData == null ? null : _pictures,
            GamesLoading = _gamesLoading || _sessionData == null,
            FavoriteError = _favoriteError == null ? null : Words.T(_favoriteError), RecentError = _recentError == null ? null : Words.T(_recentError),
            Cards = _visible.Select((x, i) => new { x.Name, x.Id, Config = profile.FlagsFor(x) ?? "Без изменений", x.Note, x.Tint,
                Synced = i < _cloudCount, Image = _games.Image(x.Id, true) }),
            History = _recent.Select(x => new { x.Place.Name, Config = profile.FlagsFor(x.Place) ?? "Без изменений",
                When = x.Time == default ? "Roblox" : x.When, Image = _games.Image(x.Place.Id, false) })
        };
        _view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(state));
    }

    private async void AccountAction(bool logout, string path = "login")
    {
        if (_session == null) { Report(Words.T("Сессия WebView2 недоступна.")); return; }
        if (logout && MessageBox.Show(this, Words.T("Очистить данные входа Roblox для этого профиля?"),
            "M|B", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        ClearPanel();
        DisposeWardrobe();
        _refresh?.Cancel();
        await RunBusy(async () =>
        {
            try
            {
                if (logout) await _session.SignOutAsync();
                else await _session.OpenAsync(this, path);
            }
            catch (Exception) { Report(Words.T("Не удалось открыть или очистить сессию Roblox.")); }
        });
        ClearGames();
        ResetRpcAccount();
        _sessionData = null;
        Publish();
        RefreshSession();
    }

    private async void HandleCommand(PortalAction command)
    {
        if (_inTray || _busy || _closed || command.Revision != _revision || _page >= 5) return;
        if (_page < 2 && command.Action is "friend" or "lookup" or "servers" or "moreServers"
            or "serverFlags" or "reloadPanel" or "join" or "link" or "dismiss")
        {
            await PanelActionAsync(command);
            return;
        }
        var index = command.Index;
        switch (command.Action)
        {
            case "login": AccountAction(false); return;
            case "activity" when _page == 0: PublishActivity(); return;
            case "filterFriends" when _page == 0 && _sessionData is { UserId: > 0 } owner:
                TryFile(() => _portal.Save(_portal.Profile.ToggleFavoritesFilter(owner.UserId)));
                return;
            case "pin" when _page == 0 && _sessionData is { UserId: > 0 } data &&
                data.Items.ElementAtOrDefault(index) is { Id: > 0 } friend:
                TryFile(() => _portal.Save(_portal.Profile.ToggleFriend(data.UserId, friend.Id)));
                return;
            case "refresh":
                if (_page == 2) _session?.RefreshAvatar();
                RefreshSession();
                return;
            case "sync" when _page < 2: RefreshSession(forceGames: true); return;
            case "avatar" when _page == 2 && _sessionData?.Avatar > 0:
                _refresh?.Cancel();
                _showOutfit = false;
                await OpenWardrobeAsync();
                return;
            case "add" when _page < 2: EditCard(null); return;
            case "recent" when _page == 0:
                if (_recent.ElementAtOrDefault(index) is Visit visit) await Start(visit.Place);
                return;
        }
        if (_page >= 2 || _visible.ElementAtOrDefault(index) is not Place card) return;
        if (command.Action == "bind") { ShowGameFlags(card); return; }
        if (index < _cloudCount)
        {
            if (command.Action == "play") await Start(card);
            return;
        }
        switch (command.Action)
        {
            case "play": await Start(card); break;
            case "edit": EditCard(card); break;
            case "remove": RemoveCard(card); break;
            case "unstar": TryFile(() => _portal.Replace(card, card with { Favorite = false })); break;
            case "copy": TryFile(() => _portal.Replace(null, card with { Name = card.Name[..Math.Min(70, card.Name.Length)] + Words.T(" · копия") })); break;
        }
    }

    private void ShowGameFlags(Place? game) => TryFile(() =>
    {
        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = _view,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint
        };
        int profile = _portal.Index;
        foreach (var name in _library.Load(out _).Select(x => x.Name).Prepend(null))
        {
            var item = new System.Windows.Controls.MenuItem
            {
                Header = new System.Windows.Controls.TextBlock { Text = name ?? Words.T(game == null ? "Без изменений" : "По умолчанию") },
                IsChecked = (game == null ? _portal.Profile.GlobalFlags : _portal.Profile.GameFlags.GetValueOrDefault(game.Id)) == name
            };
            item.Click += (_, _) => TryFile(() =>
            {
                if (_portal.Index != profile) return;
                if (game == null)
                {
                    _portal.Save(_portal.Profile with { GlobalFlags = name });
                    return;
                }
                var flags = new Dictionary<string, string>(_portal.Profile.GameFlags);
                if (name == null) flags.Remove(game.Id);
                else flags[game.Id] = name;
                _portal.Save(_portal.Profile with { GameFlags = flags });
            });
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    });
}
