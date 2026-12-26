using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using MBlox.Desktop.Windows;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow
{
    // Browser integration is opt-in. A URI can contain an authentication ticket:
    // never include it in history, logs, errors or metadata.
    private void BrowserRegister(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!IsInstalledCopy())
            {
                Report("Для подключения браузера установите M|B через установщик.");
                return;
            }
            if (!BrowserProtocol.RegisterCandidate() || !BrowserProtocol.OpenDefaultApps())
                Report("Не удалось зарегистрировать M|B для запуска из браузера.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException
            or System.Security.SecurityException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Report("Не удалось зарегистрировать M|B для запуска из браузера.");
        }
        finally { RefreshBrowserIntegrationStatus(); }
    }

    private void BrowserDefaults(object sender, RoutedEventArgs e)
    {
        var status = BrowserProtocol.GetIntegrationStatus();
        if (!BrowserProtocol.OpenDefaultApps(status is BrowserProtocol.IntegrationStatus.Active or BrowserProtocol.IntegrationStatus.ChooseInWindows))
            Report("Откройте приложения по умолчанию в параметрах Windows.");
    }

    private void BrowserStatusLoaded(object sender, RoutedEventArgs e)
    {
        Activated -= BrowserWindowActivated;
        Activated += BrowserWindowActivated;
        RefreshBrowserIntegrationStatus();
    }

    private void BrowserWindowActivated(object? sender, EventArgs e) => RefreshBrowserIntegrationStatus();
    private void BrowserStatusVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) RefreshBrowserIntegrationStatus();
    }

    private void RefreshBrowserIntegrationStatus()
    {
        if (_closed || BrowserStatusText is not { IsVisible: true }) return;
        string key;
        try
        {
            key = !IsInstalledCopy() ? "BrowserStatusInstall" : BrowserProtocol.GetIntegrationStatus() switch
            {
                BrowserProtocol.IntegrationStatus.Active => "BrowserStatusActive",
                BrowserProtocol.IntegrationStatus.ChooseInWindows => "BrowserStatusChoose",
                BrowserProtocol.IntegrationStatus.NotRegistered => "BrowserStatusNotRegistered",
                BrowserProtocol.IntegrationStatus.NeedsRepair => "BrowserStatusRepair",
                _ => "BrowserStatusUnknown"
            };
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException
            or System.Security.SecurityException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { key = "BrowserStatusUnknown"; }
        BrowserStatusText.SetResourceReference(TextBlock.TextProperty, key);
    }

    private void BrowserNotice(string text)
    {
        if (_closed) return;
        if (_trayAvailable && _tray != null)
            _tray.ShowBalloonTip(5000, "M|B", Words.T(text), System.Windows.Forms.ToolTipIcon.Info);
        else Report(text);
    }

    internal async Task HandleBrowserLaunchAsync(string uri)
    {
        if (_closed) return;
        if (!BrowserProtocol.IsValidLaunch(uri))
        {
            BrowserNotice("Не удалось передать запуск официальному Roblox Player.");
            return;
        }
        // Don't interrupt an existing launcher job or dispatch the same request twice.
        var wait = Stopwatch.StartNew();
        while (_busy && !_closed && wait.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(100);
        if (_closed) return;
        if (_busy)
        {
            BrowserNotice("M|B занят другим запуском. Попробуйте ещё раз.");
            return;
        }

        await RunBusy(async () =>
        {
            // Eligibility is not proof of a public server. The game watcher must
            // independently observe the exact PID's job and verify the public list.
            var allowLookup = BrowserProtocol.IsOrdinaryPublicLaunch(uri);
            var openHome = BrowserProtocol.IsAppLaunch(uri);
            var dispatch = await Task.Run(() =>
            {
                var baseline = PlayerIdentity.Running();
                var since = DateTimeOffset.UtcNow;
                bool sent = BrowserProtocol.TryForward(uri, out var place, out var pid);
                return (sent, place, pid, baseline, since);
            });
            if (_closed) return;
            if (!dispatch.sent)
            {
                BrowserNotice("Не удалось передать запуск официальному Roblox Player.");
                return;
            }

            // A plain Open Roblox (Home) request is legitimate but never an
            // in-game session. Leave existing trackers to observe their own exits.
            if (openHome)
            {
                if (!IsVisible && !_inTray && _trayAvailable) HideToTray(false);
                return;
            }
            // CreateProcess is only a dispatch, not evidence that the game joined.
            // Its first PID can exit during Roblox startup; hand off the baseline
            // to the common observer instead of rejecting an early replacement.
            if (dispatch.pid is not int playerPid)
            {
                BrowserNotice("Roblox получил ссылку, но новую игровую сессию подтвердить не удалось.");
                return;
            }

            // This target contains only a numeric place ID, never a browser ticket or URL.
            var id = dispatch.place?.ToString(CultureInfo.InvariantCulture) ?? "";
            var name = _games.Games.GetValueOrDefault(id)?.Name ?? "Roblox";
            var visit = new Place(name, id);
            AfterLaunch(visit, publicServer: false, browser: true, browserPid: playerPid,
                allowBrowserJoin: allowLookup, browserBaseline: dispatch.baseline, browserSince: dispatch.since);
        });
    }
}
