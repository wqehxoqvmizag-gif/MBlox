using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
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
    private bool _observed;

    private void SetupHub()
    {
        ApplyOptions();
        Deactivated += (_,_) => Matches.IsOpen = false;
        PreviewMouseDown += (_,_) => { if (!Search.IsMouseOver && !Matches.IsMouseOver) Matches.IsOpen = false; };
        var tray = _tray = new Forms.NotifyIcon { Icon = _brandIcon, Text = "M|B", Visible = true };
        _trayAvailable = _brandIcon != null;
        var menu = new Forms.ContextMenuStrip();
        var open = menu.Items.Add("M|B", null, (_, _) => RestoreWindow());
        var exit = menu.Items.Add("Exit", null, (_, _) => Close());
        menu.Opening += (_, _) =>
        {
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

    private void OpenId(object sender, RoutedEventArgs e)
    {
        Matches.IsOpen = false;
        Manual.IsOpen = true;
        TargetInput.Focus();
        TargetInput.SelectAll();
    }
    private void IdKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Manual.IsOpen = false;
        if (e.Key == Key.Enter && !e.IsRepeat && !e.Handled) { e.Handled = true; Launch(sender,e); }
    }
    private void FindGames(object sender, RoutedEventArgs e)
    {
        var query = Search.Text.Trim();
        if (query.Length == 0 || !Search.IsKeyboardFocused) { Matches.IsOpen = false; return; }
        var profile = _portal.Profile;
        var matches = _games.Favorites.Select(id => _games.Card(id,profile))
            .Concat(profile.Cards.Where(x => x.Favorite)).Concat(_games.Timeline(profile).Select(x=>x.Place))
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

    private async Task TrackLaunch()
    {
        _observed = false;
        Stage.Text = Words.T("Подготовка FastFlags…");

        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(LaunchViewModel.Panel)) Stage.Text = Words.T(_model.Panel.Heading == "Открываем Roblox Player…" ? "Передача ссылки roblox://…" : _model.Panel.Heading);
        }
        _model.PropertyChanged += Changed;
        try
        {
            // Dispatch first. Popup creation and rendering must not delay the protocol handler.
            var dispatch = _model.LaunchCommand.ExecuteAsync(null);
            if (!dispatch.IsCompleted && await Task.WhenAny(dispatch, Task.Delay(120)) != dispatch)
                Progress.IsOpen = true;
            await dispatch;
            if (!_model.Sent) return;
            Stage.Text = Words.T("Ожидание процесса Roblox…");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                if (await Task.Run(PlayerSettings.IsRunning)) { _observed = true; break; }
                if (watch.ElapsedMilliseconds >= 5000) break;
                if (!Progress.IsOpen && watch.ElapsedMilliseconds >= 120) Progress.IsOpen = true;
                await Task.Delay(watch.ElapsedMilliseconds < 800 ? 80 : 250);
            }
            if (!_observed)
            {
                Stage.Text = Words.T("Процесс пока не обнаружен");
                await Task.Delay(550);
            }
        }
        catch (Core.FastFlags.FlagException ex) { Report(ex.Message); }
        finally { Progress.IsOpen = false; _model.PropertyChanged -= Changed; }
    }
    private readonly DiscordPresence _discord = new();
    private readonly System.Windows.Threading.DispatcherTimer _playerTimer = new() { Interval = TimeSpan.FromSeconds(10) };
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
            if (id.Length > 0 && _playing != null)
            {
                try { if (!PlayerSettings.IsRunning()) _playing = null; }
                catch (Core.FastFlags.FlagException) { _playing = null; }
            }
            PublishPresence();
        }
    }

    private void CheckPlayer(object? sender, EventArgs e)
    {
        try
        {
            if (PlayerSettings.IsRunning()) return;
            _playing = null;
            _joinCheck?.Cancel();
            if (_inTray) RestoreWindow();
            _playerTimer.Stop();
            PublishPresence();
        }
        catch (Core.FastFlags.FlagException) { }
    }

    private async void AfterLaunch(Place visit, bool publicServer)
    {
        if (_closed) return;
        _joinCheck?.Cancel();
        if (_games.Games.TryGetValue(visit.Id, out var game)) visit = visit with { Name = game.Name };
        _publicServer = publicServer;
        _playing = visit;
        _started = DateTimeOffset.UtcNow;
        PublishPresence();
        if (_options.Behavior == 2) { Close(); return; }
        using var check = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _joinCheck = check;
        var session = _session;
        bool verify = !publicServer && session != null && _options.Rpc is { Enabled:true, Join:true };
        if (_options.Behavior == 3 && _trayAvailable) HideToTray(verify);
        else
        {
            if (_options.Behavior is 1 or 3) WindowState = WindowState.Minimized;
            if (_page < 2 && !_games.Games.ContainsKey(visit.Id)) RefreshSession();
        }
        try
        {
            if (verify) await VerifyJoinAsync(visit, session!, check.Token);
        }
        finally
        {
            if (_joinCheck == check)
            {
                _joinCheck = null;
                if (_inTray && !_closed && _session == session) ReleaseReader();
            }
        }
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
        // An optional one-shot presence check owns the reader for at most 10 seconds.
        if (!checkingJoin) ReleaseReader();
        _pictures.Clear();
        _sessionData = null;
        _visible = [];
        _recent = [];
        PreviewCover.Source = null;
        PreviewAvatar.Fill = null;
        ClearGames();
    }

    private void RestoreWindow()
    {
        if (_closed) return;
        bool resume = _inTray;
        _inTray = false;
        if (resume)
        {
            _joinCheck?.Cancel();
            ReleaseReader();
            ResetSession(restoring: true);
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
