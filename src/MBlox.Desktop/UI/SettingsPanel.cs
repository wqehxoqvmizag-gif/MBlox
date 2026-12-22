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
        _previewTimer.Tick += (_, _) => UpdatePreview();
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
        _rpcUser = 0;
        _rpcNick = _rpcAvatar = null;
        PublishPresence();
    }

    private void UpdateRpcAccount(SessionData data)
    {
        if (data.State == "AuthRequired") { ResetRpcAccount(); return; }
        if (data.UserId <= 0) return;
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

    private RpcCard CurrentCard(RpcOptions settings)
    {
        if (_playing != null && Core.Launch.LaunchTarget.TryParse(_playing.Target, out var target, out _))
        {
            var name = _games.Games.GetValueOrDefault(_playing.Id)?.Name ?? _playing.Name;
            return DiscordPresence.Card(settings, name == _playing.Id ? "Roblox · " + name : name,
                target.PlaceId, target.JobId, _started, _publicServer, _rpcNick, _rpcAvatar, settings.Cover ? RpcIcon(_playing.Id) : null);
        }
        return DiscordPresence.Card(settings, null, null, null, default, false, _rpcNick, _rpcAvatar, null);
    }

    private void PublishPresence()
    {
        UpdatePreview();
        var settings = _options.Rpc;
        if (settings?.Enabled != true || string.IsNullOrEmpty(_options.DiscordId) || !DiscordPresence.ValidId(_options.DiscordId))
        {
            _lastRpc = null;
            _discord.Dispose();
            if (!_inTray) _playerTimer.Stop();
            return;
        }
        var card = CurrentCard(settings);
        if (_playing != null) _playerTimer.Start();
        else _playerTimer.Stop();
        if (_lastRpc == (_options.DiscordId, card)) return;
        _lastRpc = (_options.DiscordId, card);
        _discord.Set(_options.DiscordId, card.Payload());
    }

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
        var settings = Draft();
        var card = CurrentCard(settings);
        bool example = _playing == null;
        if (example)
        {
            var game = _games.Favorites.FirstOrDefault();
            card = DiscordPresence.Card(settings, game == null ? "Roblox" : _games.Games.GetValueOrDefault(game)?.Name ?? "Roblox",
                1, Guid.Parse("12345678-0000-0000-0000-000000000000"), DateTimeOffset.UtcNow.AddMinutes(-12),
                true, _rpcNick ?? "DisplayName", _rpcAvatar, game == null || !settings.Cover ? null : RpcIcon(game));
        }
        bool active = settings.Enabled && DiscordPresence.ValidId(DiscordId.Text.Trim());
        PreviewNote.Text = (active ? "" : Words.T("Discord отключён") + " · ") +
            Words.T(example ? "Пример для публичного сервера" : "Текущая сессия");
        PreviewTitleText.Text = card.Details;
        PreviewState.Text = card.State;
        PreviewTime.Visibility = Show(card.Start != null);
        PreviewTime.Text = card.Start is long start ? (DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(start)).ToString(@"hh\:mm\:ss") : "";
        PreviewJoin.Visibility = Show(card.Join != null);
        CoverFrame.Visibility = Show(settings.Cover);
        AvatarFrame.Visibility = Show(settings.Avatar);
        var avatar = Thumbnail(card.Avatar, (PreviewAvatar.Fill as System.Windows.Media.ImageBrush)?.ImageSource);
        PreviewAvatar.Fill = avatar == null ? null : new System.Windows.Media.ImageBrush(avatar);
        PreviewCover.Source = Thumbnail(card.Cover, PreviewCover.Source);
        if (!example && card.Start != null) _previewTimer.Start();
    }
}
