using System.IO;
using System.Windows;
using MBlox.Core.FastFlags;
using MBlox.Core.Launch;
using MBlox.Desktop.UI;
using MBlox.Desktop.Windows;

namespace MBlox.Desktop;

public partial class App : Application
{
    // Held until process exit, including cleanup of WebView2, tray and Discord.
    private readonly Mutex _running = new(false, "MBloxRunning-00B175B8-40DA-43AF-835F-C0D83848AB08");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MBlox");
        var store = new FastFlagStore(Path.Combine(root, "Backups"), PlayerSettings.Resolve, PlayerSettings.IsRunning);
        var library = new ProfileLibrary(Path.Combine(root, "Profiles"));
        var service = new LaunchService(new WindowsPlayerLocator(), new WindowsPlayerLauncher(), flags: store);
        MainWindow = new LaunchWindow(new LaunchViewModel(service), library, new PortalViewModel(Path.Combine(root, "Portal")),
            plan => new FlagEditorModel(service, store, library, plan));
        MainWindow.Show();
    }
}
