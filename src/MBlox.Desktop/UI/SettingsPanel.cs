using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow
{
    private bool _publicServer;
    private long _rpcUser;
    private string? _rpcNick, _rpcAvatar;
    private (string Id, RpcCard Card)? _lastRpc;
    private (string Game, string Transport, string Join)? _lastDiagnostics;
    private long? _previewStart;
    private readonly System.Windows.Threading.DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private void SettingsClick(object sender, RoutedEventArgs e)
    {
        PageScroll.ScrollToTop();
        SelectSettingsTab();
    }

    private void SelectSettingsTab()
    {
        GeneralPanel.Visibility = Show(_page == 5 && GeneralTab.IsChecked == true);
        ProfilePanel.Visibility = Show(_page == 5 && ProfilesTab.IsChecked == true);
        RpcPanel.Visibility = Show(_page == 5 && DiscordTab.IsChecked == true);
        UpdatePreview();
    }

    private void InitRpc()
    {
        var rpc = _options.Rpc ?? new();
        RpcEnabled.IsChecked = rpc.Enabled;
        RpcJoin.IsChecked = rpc.Join;
        RpcNick.IsChecked = rpc.Nick;
        RpcAvatar.IsChecked = rpc.Avatar;
        RpcCover.IsChecked = rpc.Cover;
        RpcTimer.IsChecked = rpc.Timer;
        RpcServer.IsChecked = rpc.Server;
        DiscordId.Text = _options.DiscordId ?? "";
        DiscordHint.SetResourceReference(TextBlock.TextProperty, "DiscordHelp");
        _previewTimer.Tick += (_, _) =>
        {
            UpdateRpcDiagnostics();
            if (_previewStart is long start) ShowPreviewElapsed(start);
        };
        _discord.ConnectionChanged += () => Dispatcher.InvokeAsync(() =>
        {
            if (!_closed && !_inTray && _page == 5 && DiscordTab.IsChecked == true) UpdateRpcDiagnostics();
        });
        Closed += (_, _) => _previewTimer.Stop();
    }

    private RpcOptions Draft() => new(RpcEnabled.IsChecked == true, RpcJoin.IsChecked == true,
        RpcNick.IsChecked == true, RpcAvatar.IsChecked == true, RpcCover.IsChecked == true,
        RpcTimer.IsChecked == true, RpcServer.IsChecked == true);

    private void DefaultDiscord(object sender, RoutedEventArgs e) => DiscordId.Text = DiscordPresence.DefaultId;
    private void PreviewChanged(object sender, TextChangedEventArgs e) => RpcChanged(sender, e);
    private void RpcChanged(object sender, RoutedEventArgs e)
    {
        DiscordHint.Text = Words.T("Сохраните изменения для Discord");
        UpdatePreview();
        if (RpcAvatar.IsChecked == true && _sessionData is { UserId: > 0 } data) LoadRpcAvatar(data);
    }

    private void ResetRpcAccount()
    {
        if (!_browserGame && _playing != null && _launchAccount > 0)
        {
            _accountChanged = true;
            _publicServer = false;
            _joinCheck?.Cancel();
        }
        _rpcUser = 0;
        _rpcNick = _rpcAvatar = null;
        PublishPresence();
    }

    private void UpdateRpcAccount(SessionData data)
    {
        if (data.State == "AuthRequired") { ResetRpcAccount(); return; }
        if (data.UserId <= 0) return;
        if (_playing != null && !_browserGame && _launchAccount != 0 && _launchAccount != data.UserId)
        {
            _accountChanged = true;
            _publicServer = false;
            _joinCheck?.Cancel();
        }
        else if (_playing != null && !_browserGame && !_accountChanged) _launchAccount = data.UserId;
        if (_rpcUser != data.UserId) _rpcAvatar = null;
        _rpcUser = data.UserId;
        _rpcNick = data.Account;
        PublishPresence();
        if (_options.Rpc is { Enabled:true, Avatar:true } || (_page == 5 && RpcAvatar.IsChecked == true))
            LoadRpcAvatar(data);
    }

    private async void LoadRpcAvatar(SessionData data)
    {
        if (_rpcAvatar != null || _rpcUser != data.UserId || data.UserId <= 0) return;
        try
        {
            await LoadThumbnailsAsync(data, _refresh?.Token ?? default, data.UserId);
            if (_sessionData != data || _closed || _rpcUser != data.UserId) return;
            _rpcAvatar = _pictures.GetValueOrDefault($"face:{data.UserId}");
            PublishPresence();
        }
        catch (OperationCanceledException) { }
    }

    private RpcCard? CurrentCard(RpcOptions settings)
    {
        if (!_seenJoined || _watch == null || _playing == null) return null;
        if (Core.Launch.LaunchTarget.TryParse(_playing.Target, out var target, out _))
        {
            return DiscordPresence.Card(settings, RpcGameName(_playing), target.PlaceId, target.JobId, _started,
                _publicServer, _browserGame || _accountChanged ? null : _rpcNick, _browserGame || _accountChanged ? null : _rpcAvatar,
                settings.Cover ? RpcIcon(_playing.Id) : null);
        }
        // An observed browser game with no safe place ID can show only generic play.
        return DiscordPresence.Card(settings, "Roblox", null, null, _started, false, null, null, null);
    }

    private void PublishPresence()
    {
        UpdatePreview();
        var settings = _options.Rpc;
        var card = !_closed && DiscordPresence.CanPublish(_seenJoined && _watch != null && _playing != null, settings, _options.DiscordId)
            ? CurrentCard(settings!) : null;
        if (card == null)
        {
            _lastRpc = null;
            // The dashboard sends no activity while idle. Preserve only a requested,
            // one-shot IPC probe for the same enabled saved Application ID.
            _discord.Clear(!_closed && DiscordPresence.CanPublish(true, settings, _options.DiscordId) ? _options.DiscordId : null);
            return;
        }
        if (_lastRpc == (_options.DiscordId, card)) return;
        _lastRpc = (_options.DiscordId, card);
        _discord.Set(_options.DiscordId, card.Payload());
    }

    private void ReconnectDiscord(object sender, RoutedEventArgs e)
    {
        if (_closed || !DiscordPresence.CanPublish(true, _options.Rpc, _options.DiscordId)) return;
        if (_watch != null && !_watch.Process.Alive() && _launchFlow?.EverConfirmed == true) EndPlaying();
        var card = CurrentCard(_options.Rpc!);
        _lastRpc = card == null ? null : (_options.DiscordId, card);
        _discord.Reconnect(_options.DiscordId, card?.Payload());
        UpdateRpcDiagnostics();
    }

    private void UpdateRpcDiagnostics()
    {
        bool pending = (_watch != null || _launchProbe != null) && _playing != null;
        bool joined = pending && _seenJoined;
        bool publicJoin = joined && _publicServer && _playing != null &&
            Core.Launch.LaunchTarget.TryParse(_playing.Target, out var target, out _) && target.JobId is { } job && job != Guid.Empty;
        var diagnosis = DiscordPresence.Diagnose(_options.Rpc, _options.DiscordId, pending, joined,
            _joinCheck is { IsCancellationRequested:false }, publicJoin, _discord.Status,
            _discord.CurrentActivityAcknowledged, _discord.FinishingPublication);
        bool enabled = DiscordPresence.CanPublish(true, _options.Rpc, _options.DiscordId);
        var health = enabled && !joined ? _discord.HealthStatus(_options.DiscordId) : DiscordPresence.Health.NotChecked;
        if (RpcHealthStatus.Tag is not DiscordPresence.Health shown || shown != health)
        {
            RpcHealthStatus.Tag = health;
            RpcHealthStatus.Visibility = Show(health != DiscordPresence.Health.NotChecked);
            RpcHealthStatus.SetResourceReference(TextBlock.TextProperty, health switch
            {
                DiscordPresence.Health.Checking => "RpcHealthChecking",
                DiscordPresence.Health.Ready => "RpcHealthReady",
                _ => "RpcHealthUnavailable"
            });
        }
        RpcReconnect.IsEnabled = enabled && health != DiscordPresence.Health.Checking;
        if (_lastDiagnostics == diagnosis) return;
        _lastDiagnostics = diagnosis;
        RpcGameStatus.SetResourceReference(TextBlock.TextProperty, diagnosis.Game);
        RpcTransportStatus.SetResourceReference(TextBlock.TextProperty, diagnosis.Transport);
        RpcJoinStatus.SetResourceReference(TextBlock.TextProperty, diagnosis.Join);
    }

    private void ShowPreviewElapsed(long start) => PreviewTime.Text =
        (DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(start)).ToString(@"hh\:mm\:ss");

    private static BitmapImage? Thumbnail(string? url, System.Windows.Media.ImageSource? current)
    {
        if (url == null) return null;
        if (current is BitmapImage old && old.UriSource.AbsoluteUri == url) return old;
        var image = new BitmapImage();
        image.BeginInit();
        image.DecodePixelWidth = 212;
        image.UriSource = new Uri(url);
        image.EndInit();
        return image;
    }

    private void UpdatePreview()
    {
        _previewTimer.Stop();
        if (_page != 5 || DiscordTab.IsChecked != true || _inTray || _closed) return;
        UpdateRpcDiagnostics();
        var settings = Draft();
        var card = CurrentCard(settings);
        bool example = card == null;
        if (card == null)
        {
            var game = _games.Favorites.FirstOrDefault();
            card = DiscordPresence.Card(settings, game == null ? "Roblox" : _games.Games.GetValueOrDefault(game)?.Name ?? "Roblox",
                1, Guid.Parse("12345678-0000-0000-0000-000000000000"), DateTimeOffset.UtcNow.AddMinutes(-12),
                true, _rpcNick ?? "DisplayName", _rpcAvatar, game == null || !settings.Cover ? null : RpcIcon(game));
        }
        bool draft = settings != (_options.Rpc ?? new()) || DiscordId.Text.Trim() != (_options.DiscordId ?? "");
        PreviewNote.SetResourceReference(TextBlock.TextProperty, draft ? "RpcPreviewDraft" :
            example ? "RpcPreviewExample" : "RpcPreviewLocal");
        PreviewTitleText.Text = card.Details;
        PreviewState.Text = card.State;
        PreviewTime.Visibility = Show(card.Start != null);
        if (card.Start is long start) ShowPreviewElapsed(start);
        else PreviewTime.Text = "";
        _previewStart = example ? null : card.Start;
        PreviewJoin.Visibility = Show(card.Join != null);
        CoverFrame.Visibility = Show(settings.Cover && (example || card.Cover != null));
        AvatarFrame.Visibility = Show(settings.Avatar && (example || card.Avatar != null));
        var avatar = Thumbnail(card.Avatar, (PreviewAvatar.Fill as System.Windows.Media.ImageBrush)?.ImageSource);
        PreviewAvatar.Fill = avatar == null ? null : new System.Windows.Media.ImageBrush(avatar);
        PreviewCover.Source = Thumbnail(card.Cover, PreviewCover.Source);
        // Poll only volatile status and elapsed time while this tab is visible.
        // Do not refetch images or rerender the example card on each tick.
        _previewTimer.Start();
    }
}
