using System.IO;
using System.Windows;
using System.Windows.Threading;
using MBlox.Core.FastFlags;
using MBlox.Core.Launch;
using MBlox.Desktop.UI;
using MBlox.Desktop.Windows;

namespace MBlox.Desktop;

public partial class App : Application
{
    // Keep ownership through cleanup of WebView2, tray and Discord.
    private readonly SingleInstance _instance = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!SingleInstance.TryReadArgs(e.Args, out var browserUri))
        {
            Shutdown();
            return;
        }

        if (!_instance.TryBecomePrimary())
        {
            var forwarded = _instance.ForwardAsync(browserUri).GetAwaiter().GetResult();
            // The first instance may have exited before the connection. Only retry
            // ownership if no payload was sent; never launch a duplicate on lost ACK.
            if (forwarded != SingleInstance.ForwardResult.NotConnected || !_instance.TryBecomePrimary())
            {
                Shutdown();
                return;
            }
        }

        _instance.Listen(QueueActivation);
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MBlox");
        var store = new FastFlagStore(Path.Combine(root, "Backups"), PlayerSettings.Resolve, PlayerSettings.IsRunning);
        var library = new ProfileLibrary(Path.Combine(root, "Profiles"));
        var service = new LaunchService(new WindowsPlayerLocator(), new WindowsPlayerLauncher(), flags: store);
        var window = new LaunchWindow(new LaunchViewModel(service), library, new PortalViewModel(Path.Combine(root, "Portal")),
            plan => new FlagEditorModel(service, store, library, plan));
        MainWindow = window;
        if (browserUri != null)
        {
            window.ShowActivated = false;
            window.WindowState = WindowState.Minimized;
        }
        window.Show();
        if (browserUri != null)
        {
            window.Hide();
            window.ShowActivated = true;
            QueueActivation(browserUri);
        }
    }

    private void QueueActivation(string? browserUri)
    {
        if (!Dispatcher.HasShutdownStarted)
            _ = Dispatcher.InvokeAsync(() => ActivateAsync(browserUri), DispatcherPriority.Background);
    }

    private async void ActivateAsync(string? browserUri)
    {
        if (MainWindow is not LaunchWindow window) return;
        if (browserUri == null)
        {
            window.RestoreWindow();
            return;
        }
        try { await window.HandleBrowserLaunchAsync(browserUri); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or ArgumentException)
        {
            // Do not include an opaque browser launch URI or exception message in UI/logs.
            MessageBox.Show("Could not start Roblox.", "M|B", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { base.OnExit(e); }
        finally { _instance.Dispose(); }
    }
}