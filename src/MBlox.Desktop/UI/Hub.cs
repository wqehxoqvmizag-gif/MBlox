using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MBlox.Core.Sessions;
using MBlox.Desktop.Windows;
using Forms = System.Windows.Forms;

namespace MBlox.Desktop.UI;

internal sealed record Options(string Language = "ru", string Accent = "#B6A1FF", int Behavior = 3, bool Probe = true, string DiscordId = DiscordPresence.DefaultId, RpcOptions? Rpc = null)
{
    static string FileName => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MBlox","launcher.json");
    public static Options Load()
    {
        try {
            var settings = JsonSerializer.Deserialize<Options>(File.ReadAllText(FileName));
            if (settings is { Language: "ru" or "en", Accent: "#B6A1FF" or "#72DFCF" or "#91C6FF", Behavior: >=0 and <=3 })
                return settings.Rpc == null && string.IsNullOrEmpty(settings.DiscordId)
                    ? settings with { DiscordId = DiscordPresence.DefaultId } : settings;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }
    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
        string temp = FileName + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(this));
        File.Move(temp,FileName,true);
    }
}

public partial class LaunchWindow
{
    private Options _options = Options.Load();
    private sealed record Hit(Place Game, string? Image);

    private void SetupHub()
    {
        ApplyOptions();
        Deactivated += (_,_) => Matches.IsOpen = false;
        PreviewMouseDown += (_,_) => { if (!Search.IsMouseOver && !Matches.IsMouseOver) Matches.IsOpen = false; };
        var tray = _tray = new Forms.NotifyIcon { Icon = _brandIcon, Text = "M|B", Visible = true };
        _trayAvailable = _brandIcon != null;
        var menu = new Forms.ContextMenuStrip();
        var open = menu.Items.Add("M|B", null, (_, _) => RestoreWindow());
        var quick = new Forms.ToolStripMenuItem("Quick launch");
        menu.Items.Add(quick);
        var exit = menu.Items.Add("Exit", null, (_, _) => Close());
        menu.Opening += (_, _) =>
        {
            quick.Text = Words.T("Быстрый запуск");
            // Refresh from the active profile every time; don't retain old menu handlers.
            foreach (var old in quick.DropDownItems.Cast<Forms.ToolStripItem>().ToArray())
                old.Dispose();
            quick.DropDownItems.Clear();
            var candidates = QuickLaunch.Build(_portal.Profile);
            quick.Enabled = !_closed && !_busy && candidates.Length > 0;
            foreach (var game in candidates)
            {
                var id = game.Id;
                var entry = new Forms.ToolStripMenuItem(QuickLaunch.Label(game));
                entry.ToolTipText = id;
                entry.Click += async (_, _) =>
                {
                    if (_closed || _busy) return;
                    // Re-resolve the choice if the profile changed since the menu opened.
                    var choice = QuickLaunch.Build(_portal.Profile).FirstOrDefault(place => place.Id == id);
                    if (choice == null) return;
                    RestoreWindow();
                    await Start(choice);
                };
                quick.DropDownItems.Add(entry);
            }
            open.Text = Words.T("Открыть M|B");
            exit.Text = Words.T("Закрыть M|B");
        };
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) RestoreWindow(); };
        _playerTimer.Tick += CheckPlayer;
        InitRpc();
        PublishPresence();
        Closed += (_,_) =>
        {
            _joinCheck?.Cancel();
            // The final checkpoint ends at the last confirmed poll, not app close time.
            _gameHistory.Finish();
            _watch?.Close();
            _launchProbe?.Dispose();
            _playerTimer.Stop();
            _discord.Dispose();
            tray.Dispose();
            menu.Dispose();
            _brandIcon?.Dispose();
        };
    }
    private void ApplyOptions()
    {
        Words.Apply(_options.Language);
        Application.Current.Resources["Accent"] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_options.Accent));
        ApplyBrand();
        TrayMode.IsChecked = _options.Behavior == 3;
        Russian.IsChecked = _options.Language == "ru";
        English.IsChecked = !Russian.IsChecked;
        Stay.IsChecked = _options.Behavior == 0;
        Minimize.IsChecked = _options.Behavior == 1;
        ExitApp.IsChecked = _options.Behavior == 2;
        Probe.IsChecked = _options.Probe;
    }
    private void Update(Options value) => TryFile(() => {
        value.Save();
        _options = value;
        ApplyOptions();
        foreach (var panel in new FrameworkElement[]{Header,Status})
        {
            panel.DataContext = null;
            panel.DataContext = _model;
        }
        Render();
    });
    private void ChangeLanguage(object sender, RoutedEventArgs e) => Update(_options with { Language = (string)((RadioButton)sender).Tag });
    private void ChangeAccent(object sender, RoutedEventArgs e) => Update(_options with { Accent = (string)((Button)sender).Tag });
    private void Behavior(object sender, RoutedEventArgs e) => Update(_options with { Behavior = int.Parse((string)((RadioButton)sender).Tag) });
    private void ChangeProbe(object sender, RoutedEventArgs e) => Update(_options with { Probe = Probe.IsChecked == true });
    private void Splash()
    {
        if (!SystemParameters.ClientAreaAnimation) { Intro.Visibility = Visibility.Collapsed; return; }
        var fade = new DoubleAnimation(1,0,TimeSpan.FromMilliseconds(240)) { BeginTime = TimeSpan.FromMilliseconds(230) };
        fade.Completed += (_,_) => Intro.Visibility = Visibility.Collapsed;
        Intro.BeginAnimation(OpacityProperty,fade);
    }

    private IEnumerable<Place> LibraryGames()
    {
        var profile = _portal.Profile;
        return _games.Favorites.Select(id => _games.Card(id, profile))
            .Concat(profile.Cards.Where(x => x.Favorite))
            .Concat(_games.Timeline(profile).Select(x => x.Place));
    }

    private void FindGames(object sender, RoutedEventArgs e)
    {
        var query = Search.Text.Trim();
        if (query.Length == 0 || !Search.IsKeyboardFocused) { Matches.IsOpen = false; return; }
        var matches = LibraryGames()
            .Where(x=>x.Name.Contains(query,StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x=>x.Name.StartsWith(query,StringComparison.OrdinalIgnoreCase))
            .DistinctBy(x=>x.Target).Take(24).Select(x=>new Hit(x,_games.Image(x.Id,false))).ToArray();
        Results.ItemsSource = matches;
        Results.SelectedIndex = matches.Length > 0 ? 0 : -1;
        NoResult.Visibility = Show(matches.Length == 0);
        Matches.IsOpen = true;
    }
    private async void SearchKey(object sender, KeyEventArgs e)
    {
        if (!Matches.IsOpen) { if (e.Key == Key.Down) FindGames(sender,e); return; }
        if (e.Key == Key.Tab) Matches.IsOpen = false;
        if (Results.Items.Count == 0) return;
        if (e.Key is Key.Up or Key.Down)
        {
            Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + (e.Key == Key.Up ? -1 : 1),0,Results.Items.Count-1);
            Results.ScrollIntoView(Results.SelectedItem);
            e.Handled = true;
        }
        if (e.Key == Key.Enter && !e.IsRepeat && Results.SelectedItem is Hit hit)
        {
            e.Handled = true;
            await PlayHit(hit);
        }
    }
    private async void PlayResult(object sender, RoutedEventArgs e) => await PlayHit((Hit)((Button)sender).DataContext);
    private Task PlayHit(Hit hit)
    {
        Matches.IsOpen = false;
        Search.Clear();
        return Start(hit.Game);
    }

    private async Task<PlayerLaunchProbe?> TrackLaunch()
    {
        var since = DateTimeOffset.UtcNow;
        long? expected = Core.Launch.LaunchTarget.TryParse(_model.TargetText, out var launch, out _) ? launch.PlaceId : null;
        var probe = new PlayerLaunchProbe(since, expected, PlayerIdentity.Running());
        Stage.Text = Words.T("Подготовка FastFlags…");

        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(LaunchViewModel.Panel)) Stage.Text = Words.T(_model.Panel.Heading == "Открываем Roblox Player…" ? "Передача ссылки roblox://…" : _model.Panel.Heading);
        }
        _model.PropertyChanged += Changed;
        bool transferred = false;
        try
        {
            // The OS dispatch is not confirmation of a running game. Release
            // the UI immediately after dispatch; the observer handles slow
            // bootstraps and same-process rejoins in the background.
            var dispatch = _model.LaunchCommand.ExecuteAsync(null);
            if (!dispatch.IsCompleted && await Task.WhenAny(dispatch, Task.Delay(120)) != dispatch)
                Progress.IsOpen = true;
            await dispatch;
            if (!_model.Sent) return null;
            transferred = true;
            return probe;
        }
        catch (Core.FastFlags.FlagException ex) { Report(ex.Message); return null; }
        finally
        {
            if (!transferred) probe.Dispose();
            Progress.IsOpen = false;
            _model.PropertyChanged -= Changed;
        }
    }

    private readonly GameSessionTracker _gameHistory = new(new GameSessionStore(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MBlox", "sessions.json")));

    private IReadOnlyList<GameSession> ReadGameSessions() => _gameHistory.Read();

    private string? ObservedGameName(PlayerGameWatch watch)
    {
        if (watch.ObservedPlace is not long id) return null;
        var key = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_games.Games.TryGetValue(key, out var game)) return game.Name;
        // Don't infer a private browser destination, portal account or metadata from a URI.
        return _playing?.Id == key && _playing.Name != "Roblox" ? _playing.Name : null;
    }

    private readonly DiscordPresence _discord = new();
    private readonly System.Windows.Threading.DispatcherTimer _playerTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private PlayerGameWatch? _watch, _polling;
    private PlayerLaunchProbe? _launchProbe, _probing;
    private PlayerLaunchFlow? _launchFlow;
    private bool _browserGame, _accountChanged;
    private long _launchAccount;
    private Place? _playing;
    private DateTimeOffset _started;
    private bool _inTray, _trayAvailable;

    private void SaveDiscord(object sender, RoutedEventArgs e)
    {
        var id = DiscordId.Text.Trim();
        if (id.Length > 0 && !DiscordPresence.ValidId(id))
        {
            DiscordHint.Text = Words.T("Проверьте числовой Application ID");
            return;
        }
        if (id.Length == 0) RpcEnabled.IsChecked = false;
        var rpc = Draft();
        Update(_options with { DiscordId = id, Rpc = rpc });
        if (_options.DiscordId == id && _options.Rpc == rpc)
        {
            DiscordHint.Text = Words.T(!rpc.Enabled ? "Discord отключён" : "ID сохранён. Ожидание Discord, если клиент закрыт.");
            if (_watch != null && !_watch.Process.Alive() && _launchFlow?.EverConfirmed == true) { EndPlaying(); return; }
            if (!rpc.Enabled || !rpc.Join)
            {
                _joinCheck?.Cancel();
                _observedJob = null;
                if (_inTray && _joinCheck == null) ReleaseReader();
            }
            PublishPresence();
            if (rpc.Enabled && rpc.Join && _joinCheck == null && !_publicServer) BeginJoinCheck();
        }
    }

    private async void CheckPlayer(object? sender, EventArgs e)
    {
        if (_closed || _launchFlow is not { } flow) { _playerTimer.Stop(); return; }
        if (_watch == null)
        {
            if (flow.Observe(false, false, false, 0, DateTimeOffset.UtcNow) == PlayerLaunchFlow.Decision.End)
            { EndPlaying(); return; }
            if (_launchProbe is not { } probe || _probing == probe) return;
            _probing = probe;
            try
            {
                var candidate = await Task.Run(probe.Find);
                if (_closed || _launchFlow != flow || _launchProbe != probe)
                { candidate?.Close(); return; }
                _watch = candidate;
                UpdateRpcDiagnostics();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                InvalidOperationException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
            { /* a transient process query is not a game exit */ }
            finally { if (_probing == probe) _probing = null; }
        }
        if (_watch is not { } watch || _polling == watch) return;
        _polling = watch;
        try
        {
            bool alive = watch.Process.Alive();
            bool available = alive && await Task.Run(watch.Poll);
            if (_closed || _watch != watch || _launchFlow != flow) return;
            alive = alive && watch.Process.Alive();
            var observed = DateTimeOffset.UtcNow;
            // Some startup hosts remain alive even after the actual game
            // moves to a different fresh Player. Never switch merely by PID:
            // a unique other post-dispatch join must prove the requested place.
            if (_launchProbe is { } expired && observed - expired.Since >= PlayerLaunchFlow.StartupWindow)
            {
                // Keep following the exact live Player, but don't attribute a
                // completely unrelated game opened minutes later to this Play.
                expired.Dispose(); _launchProbe = null;
            }
            if (alive && !flow.EverConfirmed && !(available && watch.Joined) &&
                _launchProbe is { } pending && observed - pending.Since >= TimeSpan.FromSeconds(3))
            {
                var replacement = await Task.Run(() => pending.FindConfirmedAlternative(watch.Process));
                if (_closed || _watch != watch || _launchFlow != flow)
                { replacement?.Close(); return; }
                if (replacement != null)
                {
                    watch.Close();
                    _watch = replacement;
                    return;
                }
            }
            // A partial log backlog or temporarily inaccessible file is not
            // an authoritative lifecycle transition. Never publish/restore
            // based on an intermediate marker.
            if (alive && !available)
            {
                _gameHistory.Observe(watch, ObservedGameName(watch), observed, available: false);
                return;
            }
            var decision = flow.Observe(alive, watch.Joined, watch.Ended, watch.Confirmation, observed);
            if (decision == PlayerLaunchFlow.Decision.End) { EndPlaying(); return; }
            if (!alive)
            {
                // A just-started bootstrap died: look for the actual new
                // Player until the startup deadline, without showing/hiding.
                watch.Close(); _watch = null;
                UpdateRpcDiagnostics();
                return;
            }
            if (!flow.Joined)
            {
                _gameHistory.Finish();
                if (_seenJoined)
                {
                    _seenJoined = false; _publicServer = false; _observedJob = null;
                    _joinCheck?.Cancel();
                    PublishPresence(); // clear old game immediately, but allow reconnect
                }
                return;
            }

            _gameHistory.Observe(watch, ObservedGameName(watch), observed, available);
            bool newJoin = decision == PlayerLaunchFlow.Decision.Confirmed;
            bool first = !_behaviorApplied;
            if (newJoin)
            {
                _seenJoined = true; _started = watch.ConfirmedSince ?? observed;
                // Once the exact Player joins, candidate probes are no longer needed.
                _launchProbe?.Dispose(); _launchProbe = null;
            }
            bool changedJob = _playing != null && watch.Instance is { } current && _observedJob != current;
            if (changedJob && watch.Instance is { } exact)
            {
                _observedJob = exact;
                if (_playing != null && Core.Launch.LaunchTarget.TryParse(_playing.Target, out var target, out _))
                {
                    _publicServer &= target.JobId == exact;
                    if (!_browserGame || _allowBrowserJoin)
                        _playing = _playing with { Target = $"{target.PlaceId}:{exact:D}" };
                }
            }
            if (newJoin || changedJob)
            {
                if (newJoin && !first) { _publicServer = false; _joinCheck?.Cancel(); }
                PublishPresence();
                if (CanCheckJoin()) BeginJoinCheck();
            }
            if (first && !_busy) ApplyConfirmedLaunchBehavior();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        { /* wait for the next poll; process observation cannot crash the UI */ }
        finally { if (_polling == watch) _polling = null; }
    }

    private void EndPlaying()
    {
        bool restore = _inTray && !_browserGame && _launchFlow?.EverConfirmed == true;
        _joinCheck?.Cancel();
        _joinCheck = null;
        _playing = null;
        _publicServer = false;
        _seenJoined = false;
        _observedJob = null;
        _watch?.Close();
        _watch = null;
        _launchProbe?.Dispose();
        _launchProbe = null;
        _launchFlow = null;
        _playerTimer.Stop();
        PublishPresence(); // queue CLEAR before any slow window/WebView restoration
        _gameHistory.Finish();
        if (_inTray) ReleaseReader();
        if (restore) RestoreWindow();
    }

    private bool _allowBrowserJoin, _seenJoined, _behaviorApplied;
    private Guid? _observedJob;

    private void AfterLaunch(Place visit, bool publicServer, bool browser = false, int? browserPid = null,
        bool allowBrowserJoin = false, PlayerLaunchProbe? launchProbe = null,
        PlayerIdentity[]? browserBaseline = null, DateTimeOffset? browserSince = null)
    {
        if (_closed) { launchProbe?.Dispose(); return; }
        if (browser)
        {
            long? expected = Core.Launch.LaunchTarget.TryParse(visit.Target, out var target, out _) ? target.PlaceId : null;
            launchProbe = new PlayerLaunchProbe(browserSince ?? DateTimeOffset.UtcNow, expected,
                browserBaseline ?? PlayerIdentity.Running().Where(p => p.Pid != browserPid).ToArray(), browserPid);
        }
        if (launchProbe == null) return;
        _joinCheck?.Cancel();
        _joinCheck = null;
        _gameHistory.Finish();
        _watch?.Close();
        _watch = null;
        _launchProbe?.Dispose();
        _launchProbe = launchProbe;
        _launchFlow = new PlayerLaunchFlow(launchProbe.Since);
        _browserGame = browser;
        _allowBrowserJoin = browser && allowBrowserJoin;
        _seenJoined = false;
        _behaviorApplied = false;
        _accountChanged = false;
        _launchAccount = browser ? 0 : _rpcUser;
        _observedJob = null;
        if (_games.Games.TryGetValue(visit.Id, out var game)) visit = visit with { Name = game.Name };
        _publicServer = !browser && publicServer;
        _playing = visit;
        _started = DateTimeOffset.UtcNow;
        _playerTimer.Start();
        PublishPresence();
        // A protocol-only cold start remains in the tray, never flashes a
        // dashboard while the bootstrap transfers its launch.
        if (browser && !IsVisible && !_inTray && _trayAvailable) HideToTray(false);
        if (_inTray) ReleaseReader();
    }

    private void ApplyConfirmedLaunchBehavior()
    {
        if (_closed || !_seenJoined || _playing == null || _behaviorApplied) return;
        _behaviorApplied = true;
        if (_browserGame) return;
        // Do not hide, minimize or close on a PID alone. The real game must
        // join first, avoiding tray flicker during bootstrap/reconnect.
        if (_options.Behavior == 2) { Close(); return; }
        if (_options.Behavior == 3 && _trayAvailable) HideToTray(false);
        else if (_options.Behavior is 1 or 3) WindowState = WindowState.Minimized;
    }

    private bool CanCheckJoin() => _seenJoined && _playing != null && !_accountChanged && !_publicServer &&
        _options.Rpc is { Enabled:true, Join:true } && DiscordPresence.ValidId(_options.DiscordId ?? "") &&
        Core.Launch.LaunchTarget.TryParse(_playing.Target, out var t, out _) &&
        DiscordPresence.CanVerifyObservedJob(_observedJob, t.JobId, _browserGame, _allowBrowserJoin);

    private async void BeginJoinCheck()
    {
        _joinCheck?.Cancel();
        _joinCheck = null;
        if (!CanCheckJoin() || _playing is not { } visit || _observedJob is not { } job) return;
        // Both entry points now have a job confirmed by this exact Player process.
        // Only a public listing can make it joinable; an account reader isn't needed.
        using var check = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        _joinCheck = check;
        try { await VerifyBrowserJoinAsync(visit, job, check.Token); }
        finally { if (_joinCheck == check) _joinCheck = null; }
    }

    private ApiLimits? _savedLimits;

    private void ReleaseReader()
    {
        if (_session == null) return;
        _savedLimits = _session.Limits;
        _session.Limited -= UpdateLimits;
        _session.Dispose();
        _session = null;
    }

    private void HideToTray(bool checkingJoin)
    {
        _inTray = true;
        Hide();
        _timer.Stop();
        _limitTimer.Stop();
        _previewTimer.Stop();
        if (_playing != null) _playerTimer.Start();
        else _playerTimer.Stop();
        _refresh?.Cancel();
        ClearPanel();
        DisposeWardrobe();
        _ready = false;
        ++_revision;
        if (_view != null)
        {
            BrowserHost.Children.Remove(_view);
            _view.Dispose();
            _view = null!;
        }
        // A bounded join check may retain its reader while the dashboard is suspended.
        if (!checkingJoin) ReleaseReader();
        _pictures.Clear();
        _sessionData = null;
        _visible = [];
        _recent = [];
        PreviewCover.Source = null;
        PreviewAvatar.Fill = null;
        ClearGames();
    }

    internal void RestoreWindow()
    {
        if (_closed) return;
        bool resume = _inTray;
        _inTray = false;
        if (resume)
        {
            _joinCheck?.Cancel();
            ReleaseReader();
            ResetSession(restoring: true);
            if (CanCheckJoin()) BeginJoinCheck();
            _timer.Start();
            UpdateLimits();
            Render();
            if (_page == 6) RefreshTools();
        }
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
}
