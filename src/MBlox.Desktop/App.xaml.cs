using System.Windows;
using MBlox.Core.Launch;
using MBlox.Desktop.UI;
using MBlox.Desktop.Windows;

namespace MBlox.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var service = new LaunchService(new WindowsPlayerLocator(), new WindowsPlayerLauncher());
        MainWindow = new LaunchWindow(new LaunchViewModel(service));
        MainWindow.Show();
    }
}
