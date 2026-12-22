using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using MBlox.Core.FastFlags;
using MBlox.Core.Launch;
using MBlox.Desktop.Windows;
using Microsoft.Web.WebView2.Core;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow
{
    private int _inspection;

    private void InitializeTools()
    {
        _model.PropertyChanged += (_, e) =>
        {
            if (_page == 6 && e.PropertyName == nameof(LaunchViewModel.Player)) RefreshTools();
        };
        _discord.ConnectionChanged += () => Dispatcher.InvokeAsync(RefreshIpc);
    }

    private void RefreshIpc()
    {
        if (_closed || _inTray || _page != 6) return;
        IpcBadge.Text = Words.T(_discord.Status switch
        {
            DiscordPresence.Connection.Connected => "Подключён",
            DiscordPresence.Connection.Connecting => "Подключение…",
            DiscordPresence.Connection.Offline => "Не в сети",
            _ => "Отключён"
        });
        WebStatus.Text = Words.T(_ready ? "Загружен" : _view?.CoreWebView2 != null ? "Загрузка…" : "Недоступен");
    }

    private void RefreshFlags()
    {
        var profile = _portal.Profile;
        var flags = _model.SelectedPlan?.Profile;
        if (flags == null && profile.GlobalFlags != null)
        {
            try { flags = _library.Load(out _).FirstOrDefault(f => f.Name == profile.GlobalFlags); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FlagException) { }
        }
        var count = flags?.Count ?? 0;
        FlagsSummary.Text = $"{Words.T("Флагов")} {count}  ·  {Words.T("Игр")} {profile.GameFlags.Count}";
        FlagsSummary.ToolTip = flags?.Name ?? profile.GlobalFlags ?? Words.T("Без изменений");
    }

    private void OpenToolFlags(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedPlan == null && _portal.Profile.GlobalFlags is string name) Review(name);
        else OpenFlags(sender, e);
    }

    private void CheckClient(object sender, RoutedEventArgs e)
    {
        if (_model.RefreshCommand.CanExecute(null)) _model.RefreshCommand.Execute(null);
    }

    private async void RefreshTools(bool showBackup = false)
    {
        RefreshIpc();
        RefreshFlags();
        var request = ++_inspection;
        var player = _model.Player;
        ProtocolBadge.Text = Words.T(player?.Status switch
        {
            PlayerStatus.Ready => "Готов",
            PlayerStatus.NotInstalled => "Нет Player",
            PlayerStatus.RegistrationMissing => "Не назначен",
            PlayerStatus.DifferentHandler => "Другой клиент",
            null => "Проверка…",
            _ => "Ошибка"
        });
        ProtocolBadge.ToolTip = Words.T(_model.PlayerLabel);
        CopyPlayer.IsEnabled = player?.Path != null;
        ClientBuild.Text = player?.Version ?? (player?.Path == null ? "Roblox Player" : Path.GetFileName(Path.GetDirectoryName(player.Path)));
        ClientPath.Text = player?.Path ?? Words.T(_model.PlayerLabel);
        FontBadge.Text = CursorBadge.Text = "—";
        try
        {
            if (player == null) return;
            var version = PlayerSettings.Resolve(player);
            var root = Path.Combine(_root, "AssetBackups");
            var cursors = new Dictionary<string, byte[]> { ["Кристалл"] = CursorBytes("crystal"), ["Прицел"] = CursorBytes("cross") };
            var (font, cursor) = await Task.Run(() => (AssetStore.InspectFonts(version, root), AssetStore.Inspect(version, root, false, cursors)));
            if (request != _inspection || _closed || _page != 6 || _inTray) return;
            FontBadge.Text = Words.T(font.Label);
            CursorBadge.Text = Words.T(cursor.Label);
            if (showBackup)
            {
                static string Result(AssetStore.Inspection info) =>
                    $"{info.Originals}/{info.Files} · {Words.T(info.Complete ? "Полный" : info.Originals == 0 ? "Нет копии" : "Неполный")}";
                Report($"{Path.GetFileName(version)}\n\n{Words.T("Шрифт")}   {Result(font)}\n{Words.T("Курсор")}   {Result(cursor)}");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FlagException)
        {
            if (_closed || request != _inspection || _page != 6) return;
            FontBadge.Text = CursorBadge.Text = Words.T("Недоступен");
            if (showBackup) Report(ex.Message);
        }
    }

    private void CheckBackup(object sender, RoutedEventArgs e) => RefreshTools(true);

    private void CopyPlayerPath(object sender, RoutedEventArgs e)
    {
        if (_model.Player?.Path is not string path) return;
        try { Clipboard.SetText(path); ModStatus.Text = Words.T("Скопировано"); }
        catch (ExternalException) { ModStatus.Text = Words.T("Буфер обмена занят"); }
    }

    private void OpenToolPath(object sender, RoutedEventArgs e)
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "logs");
            var action = (string)((FrameworkElement)sender).Tag;
            if (action == "version") path = PlayerSettings.Resolve(new WindowsPlayerLocator().Find());
            else if (!Directory.Exists(path)) { Report("Логи Roblox пока отсутствуют."); return; }
            if (action == "latest")
            {
                var latest = new DirectoryInfo(path).EnumerateFiles("*.log")
                    .Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint)).MaxBy(f => f.LastWriteTimeUtc);
                if (latest == null) { Report("Логи Roblox пока отсутствуют."); return; }
                path = latest.FullName;
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FlagException or System.ComponentModel.Win32Exception)
        { Report(ex.Message); }
    }

    private async void ClearCache(object sender, RoutedEventArgs e)
    {
        bool art = (string)((FrameworkElement)sender).Tag == "art";
        var confirm = art ? "Очистить кэш обложек и изображений портала?" :
            "Очистить дисковый кэш портала и временные файлы M|B старше суток?";
        if (MessageBox.Show(this, Words.T(confirm) + "\n" + Words.T("Вход, история и профили сохранятся."),
            "M|B", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunBusy(async () =>
        {
            long freed = 0;
            int skipped = 0;
            try
            {
                _refresh?.Cancel();
                if (art)
                {
                    _pictures.Clear();
                    _rpcIcons.Clear();
                    _games.Icons.Clear();
                    _games.Covers.Clear();
                    if (_gameCache != null && File.Exists(_gameCache))
                    {
                        var before = new FileInfo(_gameCache).Length;
                        _games.Save(_gameCache, reportFailure: true);
                        freed += Math.Max(0, before - new FileInfo(_gameCache).Length);
                    }
                }
                else
                {
                    (freed, skipped) = await Task.Run(() => ToolStorage.ClearTemporary(_root, DateTime.UtcNow.AddDays(-1)));
                }
                // Only the local portal profile. Never clear cookies, storage or the signed-in reader.
                if (_view?.CoreWebView2?.Profile is { } profile)
                {
                    var path = profile.ProfilePath;
                    var before = await Task.Run(() => ToolStorage.CacheSize(path));
                    await profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache);
                    freed += Math.Max(0, before - await Task.Run(() => ToolStorage.CacheSize(path)));
                }
                else skipped++;
            }
            catch (Exception ex)
            {
                skipped++;
                ModStatus.Text = Words.T("Не удалось очистить кэш.") + " " + ex.GetType().Name;
            }
            Report($"{Words.T("Освобождено")} ≈ {freed / 1048576d:N2} {Words.T("МБ")}" +
                (skipped > 0 ? $"\n{Words.T("Пропущено")} {skipped}" : ""));
        });
    }

    private void OpenRpcSettings(object sender, RoutedEventArgs e)
    {
        DiscordTab.IsChecked = true;
        Navigate(SettingsButton, e);
    }

    private void MinimizeRpc(object sender, RoutedEventArgs e)
    {
        if (!_trayAvailable) { Report("Значок в трее недоступен."); return; }
        _joinCheck?.Cancel();
        HideToTray(false);
    }
}
