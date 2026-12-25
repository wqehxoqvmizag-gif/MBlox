using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MBlox.Core.Updates;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow
{
    private static readonly Version CurrentVersion = typeof(App).Assembly.GetName().Version!;
    private static readonly string UpdateStaging = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MBlox", "Temp", "Updates");
    private static readonly HttpClient UpdateHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    });
    private readonly GitHubUpdates _updates = new(UpdateHttp, CurrentVersion);
    private readonly CancellationTokenSource _updateLifetime = new();
    private CancellationTokenSource? _transfer;
    private ReleasePackage? _offer;
    private VerifiedInstaller? _verified;
    private byte[]? _publicKey;
    private readonly UpdateNotice _notice = new();
    private UpdateOfferWindow? _noticeWindow;

    private static bool IsInstalledCopy()
    {
        using var entry = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{00B175B8-40DA-43AF-835F-C0D83848AB08}_is1");
        return entry?.GetValue("InstallLocation") is string directory
            && Path.IsPathFullyQualified(directory)
            && string.Equals(Path.Combine(directory, "MBlox.exe"), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
    }

    private void InitializeUpdates()
    {
        InstalledVersion.Text = $"M|B   {CurrentVersion.ToString(3)}";
        Activated += (_, _) => QueueUpdateNotice();
        Shell.IsEnabledChanged += (_, _) => QueueUpdateNotice();
        IsVisibleChanged += (_, _) => OnUpdateVisibilityChanged();
        StateChanged += (_, _) => OnUpdateVisibilityChanged();
        Closed += (_, _) =>
        {
            _updateLifetime.Cancel();
            _verified?.Dispose();
        };
        _ = Task.Run(() => ToolStorage.ClearOldInstallers(UpdateStaging, DateTime.UtcNow.AddDays(-1)));
        _ = CheckUpdatesAsync();
    }

    private async void ManualCheck(object sender, RoutedEventArgs e) => await CheckUpdatesAsync(manual: true);

    private bool UpdateOwnerVisible => !_inTray && IsVisible && WindowState != WindowState.Minimized;

    private void OnUpdateVisibilityChanged()
    {
        if (!UpdateOwnerVisible) _noticeWindow?.Close();
        else QueueUpdateNotice();
    }

    private void QueueUpdateNotice()
    {
        if (_closed || _notice.Pending == null) return;
        // Activation and tray restoration can occur in either order. Check the final foreground
        // state on the dispatcher; an offer never activates a hidden or background launcher.
        _ = Dispatcher.InvokeAsync(ShowUpdateNotice, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void ShowUpdateNotice()
    {
        var offer = _offer;
        if (_closed || _noticeWindow != null || offer == null || _transfer != null || _verified != null ||
            !_notice.TryShow(offer.Version, UpdateOwnerVisible && IsActive && IsEnabled && !_busy && Shell.IsEnabled)) return;
        var dialog = new UpdateOfferWindow(CurrentVersion, offer.Version) { Owner = this };
        _noticeWindow = dialog;
        bool? download;
        try { download = dialog.ShowDialog(); }
        finally { _noticeWindow = null; }
        if (_closed || _offer != offer) return;
        if (!UpdateOwnerVisible)
        {
            _notice.Set(offer.Version, manual: true); // hidden by the launcher, not deferred by the user
            return;
        }
        if (download == true) AcceptUpdate(UpdateAction, new RoutedEventArgs());
        else DeferUpdate(UpdateLater, new RoutedEventArgs());
    }

    private void ShowRateLimit(TextBlock target, DateTimeOffset until) =>
        target.Text = string.Format((string)FindResource("UpdateRateLimited"), until.ToLocalTime());

    private async Task CheckUpdatesAsync(bool manual = false)
    {
        if (!UpdateCheck.IsEnabled) return;
        if (_updates.RetryAt is DateTimeOffset until)
        {
            ShowRateLimit(UpdateStatus, until);
            return;
        }
        UpdateCheck.IsEnabled = false;
        _notice.Set(null);
        UpdateCard.Visibility = Visibility.Collapsed;
        UpdateStatus.SetResourceReference(TextBlock.TextProperty, "UpdateChecking");
        var token = _updateLifetime.Token;
        try
        {
            _offer = await Task.Run(() => _updates.CheckAsync(token), token);
            if (_closed) return;
            if (_offer == null)
            {
                UpdateStatus.SetResourceReference(TextBlock.TextProperty, "UpdateCurrent");
                return;
            }
            if (!IsInstalledCopy())
            {
                UpdateStatus.SetResourceReference(TextBlock.TextProperty, "UpdatePortable");
                return;
            }
            using var stream = typeof(App).Assembly.GetManifestResourceStream("MB-update.pub");
            if (stream == null)
            {
                UpdateStatus.SetResourceReference(TextBlock.TextProperty, "UpdateUnconfigured");
                return;
            }
            _publicKey = new byte[stream.Length];
            stream.ReadExactly(_publicKey);
            UpdateStatus.SetResourceReference(TextBlock.TextProperty, "UpdateAvailable");
            UpdateVersion.Text = _offer.Version.ToString(3);
            if (_offer.Notes.Length == 0) UpdateNotes.SetResourceReference(TextBlock.TextProperty, "UpdateNoNotes");
            else UpdateNotes.Text = _offer.Notes;
            UpdateCard.Visibility = Visibility.Visible;
            _notice.Set(_offer.Version, manual);
            QueueUpdateNotice();
        }
        catch (UpdateRateLimitException ex)
        {
            if (!_closed) ShowRateLimit(UpdateStatus, ex.RetryAt);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closed) UpdateStatus.SetResourceReference(TextBlock.TextProperty,
                ex is InvalidDataException ? "UpdateIncomplete" : "UpdateOffline");
        }
        finally { UpdateCheck.IsEnabled = true; }
    }

    private void DeferUpdate(object sender, RoutedEventArgs e)
    {
        _notice.Set(null);
        _transfer?.Cancel();
        _verified?.Dispose();
        _verified = null;
        _offer = null;
        UpdateCard.Visibility = Visibility.Collapsed;
        UpdateAction.SetResourceReference(ContentControl.ContentProperty, "UpdateActionLabel");
        if (_transfer == null) UpdateCheck.IsEnabled = true;
    }

    private async void AcceptUpdate(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed || _transfer != null || _offer == null || _publicKey == null) return;
        _notice.Set(null);
        if (_verified != null)
        {
            try
            {
                if (!IsInstalledCopy()) throw new InvalidOperationException();
                _verified.Start(AppContext.BaseDirectory, info =>
                {
                    using var setup = Process.Start(info) ?? throw new InvalidOperationException();
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                UpdateNotes.SetResourceReference(TextBlock.TextProperty, "UpdateLaunchFailed");
                return;
            }
            Close();
            return;
        }

        if (_updates.RetryAt is DateTimeOffset until)
        {
            ShowRateLimit(UpdateNotes, until);
            return;
        }
        using var transfer = _transfer = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        UpdateCheck.IsEnabled = false;
        UpdateAction.Visibility = Visibility.Collapsed;
        UpdateLater.SetResourceReference(ContentControl.ContentProperty, "Text78");
        UpdateProgress.Value = 0;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateNotes.SetResourceReference(TextBlock.TextProperty, "UpdateDownload");
        var progress = new Progress<int>(value =>
        {
            if (_transfer != transfer || transfer.IsCancellationRequested) return;
            UpdateProgress.Value = value;
            UpdatePercent.Text = $"{value}%";
            if (value == 100) UpdateNotes.SetResourceReference(TextBlock.TextProperty, "UpdateVerify");
        });
        try
        {
            var offer = _offer;
            var installer = await Task.Run(() =>
                _updates.DownloadAsync(offer, _publicKey, UpdateStaging, progress, transfer.Token));
            if (transfer.IsCancellationRequested) { installer.Dispose(); return; }
            _verified = installer;
            UpdateNotes.SetResourceReference(TextBlock.TextProperty, "UpdateReady");
            UpdateAction.SetResourceReference(ContentControl.ContentProperty, "UpdateInstall");
        }
        catch (UpdateRateLimitException ex)
        {
            if (!transfer.IsCancellationRequested) ShowRateLimit(UpdateNotes, ex.RetryAt);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!transfer.IsCancellationRequested)
                UpdateNotes.SetResourceReference(TextBlock.TextProperty,
                    ex is CryptographicException or InvalidDataException ? "UpdateInvalid" : "UpdateFailed");
        }
        finally
        {
            _transfer = null;
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdatePercent.Text = "";
            UpdateLater.SetResourceReference(ContentControl.ContentProperty, "UpdateLaterLabel");
            UpdateAction.Visibility = Visibility.Visible;
            UpdateCheck.IsEnabled = _verified == null;
        }
    }
}
