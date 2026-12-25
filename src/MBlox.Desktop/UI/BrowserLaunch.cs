using System.Diagnostics;
using System.Globalization;
using System.Windows;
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
    }

    private void BrowserDefaults(object sender, RoutedEventArgs e)
    {
        if (!BrowserProtocol.OpenDefaultApps())
            Report("Откройте приложения по умолчанию в параметрах Windows.");
    }

    private void BrowserNotice(string text)
    {
        if (_closed) return;
        if (_trayAvailable && _tray != null)
            _tray.ShowBalloonTip(5000, "M|B", Words.T(text), System.Windows.Forms.ToolTipIcon.Info);
        else Report(text);
    }

    private static bool IsPlayerAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.ProcessName.Equals("RobloxPlayerBeta", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException)
        { return false; }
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
                bool sent = BrowserProtocol.TryForward(uri, out var place, out var pid);
                return (sent, place, pid);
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
            // Only the exact process returned by CreateProcess counts, never
            // another Roblox window (including a pre-existing game or Home).
            if (dispatch.pid is not int playerPid || !IsPlayerAlive(playerPid))
            {
                BrowserNotice("Roblox получил ссылку, но новую игровую сессию подтвердить не удалось.");
                return;
            }

            // This target contains only a numeric place ID, never a browser ticket or URL.
            var id = dispatch.place?.ToString(CultureInfo.InvariantCulture) ?? "";
            var name = _games.Games.GetValueOrDefault(id)?.Name ?? "Roblox";
            var visit = new Place(name, id);
            AfterLaunch(visit, publicServer: false, browser: true, browserPid: playerPid,
                allowBrowserJoin: allowLookup);
        });
    }
}
