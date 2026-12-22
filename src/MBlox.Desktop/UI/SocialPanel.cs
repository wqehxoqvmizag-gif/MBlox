using System.IO;
using System.Text.Json;
using System.Windows;
using MBlox.Core.Launch;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow
{
    private readonly System.Windows.Threading.DispatcherTimer _limitTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private CancellationTokenSource? _panelRequest;
    private Place? _serverGame;
    private readonly List<PublicServer> _servers = [];
    private string? _cursor, _lookup, _panelError;
    private PortalItem? _person;

    private void UpdateLimits()
    {
        var summary = _session?.Limits.Summary(DateTimeOffset.UtcNow);
        if (_closed || _inTray || string.IsNullOrEmpty(summary))
        {
            _limitTimer.Stop();
            LimitStatus.Visibility = Visibility.Collapsed;
            ProtocolButton.Visibility = Visibility.Visible;
            return;
        }
        LimitStatus.Visibility = Visibility.Visible;
        ProtocolButton.Visibility = Visibility.Collapsed;
        LimitStatus.Text = "429 · " + summary;
        LimitStatus.ToolTip = Words.T("Временный лимит Roblox") + " · " + summary;
        _limitTimer.Start();
    }

    private void ClearPanel()
    {
        _panelRequest?.Cancel();
        _panelRequest = null;
        _serverGame = null;
        _person = null;
        _cursor = _lookup = _panelError = null;
        _servers.Clear();
    }

    private object? PanelState()
    {
        if (_serverGame == null && _lookup == null) return null;
        return new
        {
            Loading = _panelRequest != null, Error = _panelError, Person = _person, Lookup = _lookup,
            Game = _serverGame?.Name, PlaceId = _serverGame?.Id,
            Flags = _serverGame == null ? null : _portal.Profile.FlagsFor(_serverGame),
            Servers = _servers, HasNext = _cursor != null,
            Best = PublicServer.BestPing(_servers)?.Id, Low = PublicServer.LowPop(_servers)?.Id
        };
    }

    private async Task LoadPanelAsync(bool force = false)
    {
        if (_panelRequest != null) return;
        using var request = new CancellationTokenSource();
        var token = request.Token;
        _panelRequest = request;
        _panelError = null;
        Publish();
        try
        {
            if (_session == null) { _panelError = Words.T("Сессия WebView2 недоступна."); return; }
            if (_serverGame != null)
            {
                var url = PortalReader.ServersUrl(long.Parse(_serverGame.Id), _cursor);
                var page = await _session.GetGamesAsync(url, token);
                token.ThrowIfCancellationRequested();
                var next = page.TryGetProperty("nextPageCursor", out var c) ? c.GetString() : null;
                var ids = _servers.Select(x => x.Id).ToHashSet();
                var rows = PublicServer.Parse(page).Where(x => ids.Add(x.Id)).ToList();
                _servers.AddRange(rows);
                _cursor = string.IsNullOrEmpty(next) || next == _cursor ? null : next;
            }
            else if (_lookup != null && _sessionData is { UserId: > 0 } data)
            {
                var user = await _session.FindUserAsync(data.UserId, _lookup, force, token);
                token.ThrowIfCancellationRequested();
                _person = user;
                if (user == null) _panelError = Words.T("Игрок не найден");
                else
                {
                    int friend = Array.FindIndex(data.Items, x => x.Id == user.Id);
                    if (friend >= 0) data.Items[friend] = user;
                    if (!_pictures.ContainsKey($"face:{user.Id}"))
                        await LoadThumbnailsAsync(data, token, user.Id);
                }
            }
            else _panelError = Words.T("Войти в Roblox");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or JsonException
            or KeyNotFoundException or InvalidOperationException or ArgumentException or FormatException
            or OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            if (!token.IsCancellationRequested) _panelError = PortalReader.Describe("Roblox", ex);
        }
        finally
        {
            if (_panelRequest == request) { _panelRequest = null; Publish(); }
        }
    }

    private async void BrowseServers(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            Report(Words.T("Сессия WebView2 недоступна."));
            return;
        }
        if (!LaunchTarget.TryParse(_model.TargetText, out var target, out _))
        {
            TargetInput.Focus();
            return;
        }
        Manual.IsOpen = false;
        if (_page >= 2) Navigate(NavBar.Children[0], e);
        ClearPanel();
        _serverGame = new Place(target.PlaceId.ToString(), target.PlaceId.ToString()) { FromRoblox = true };
        await LoadPanelAsync();
    }

    private async Task PanelActionAsync(PortalAction command)
    {
        var i = command.Index;
        switch (command.Action)
        {
            case "dismiss":
                ClearPanel();
                Publish();
                return;
            case "friend" when _page == 0 && _sessionData?.Items.ElementAtOrDefault(i) is { } friend:
                ClearPanel();
                _person = friend;
                _lookup = friend.Id.ToString();
                Publish();
                return;
            case "lookup" when _page == 0 && !string.IsNullOrWhiteSpace(command.Query):
                ClearPanel();
                _lookup = command.Query.Trim();
                await LoadPanelAsync();
                return;
            case "servers" when _visible.ElementAtOrDefault(i) is { } card:
                ClearPanel();
                _serverGame = card;
                await LoadPanelAsync();
                return;
            case "serverFlags" when _serverGame != null:
                ShowGameFlags(_serverGame);
                return;
            case "moreServers" when _cursor != null:
                await LoadPanelAsync();
                return;
            case "reloadPanel" when _panelRequest == null:
                _servers.Clear();
                _cursor = null;
                _person = null;
                await LoadPanelAsync(true);
                return;
            case "join" or "link":
                break;
            default: return;
        }

        // Resolve indices against the current native snapshot. Never accept a URI from JavaScript.
        LaunchTarget? target = _person?.Destination;
        if (_serverGame != null)
        {
            var server = i switch
            {
                -2 => PublicServer.BestPing(_servers),
                -3 => PublicServer.LowPop(_servers),
                _ => _servers.ElementAtOrDefault(i)
            };
            if (server == null || (!server.Available && command.Action == "join")) return;
            LaunchTarget.TryParse($"{_serverGame.Id}:{server.Id:D}", out target, out _);
        }
        if (target?.JobId == null) return;
        if (command.Action == "link")
        {
            try
            {
                Clipboard.SetText(target.ToRobloxUri());
                _view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { Copied = i, Revision = _revision }));
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                _panelError = Words.T("Буфер обмена недоступен");
                Publish();
            }
            return;
        }
        var game = _serverGame ?? new Place(_person!.Detail, target.PlaceId.ToString()) { FromRoblox = true };
        await Start(game with { Target = $"{target.PlaceId}:{target.JobId:D}" }, publicServer: _serverGame != null);
    }
}
