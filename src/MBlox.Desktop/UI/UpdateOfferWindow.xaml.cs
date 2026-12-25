using System.Windows;

namespace MBlox.Desktop.UI;

// This window collects a choice only. It never downloads files or starts an installer.
public partial class UpdateOfferWindow : Window
{
    public UpdateOfferWindow(Version installed, Version version)
    {
        InitializeComponent();
        InstalledVersionBadge.Text = $"v{installed.ToString(3)}";
        VersionBadge.Text = $"v{version.ToString(3)}";
        // An Enter key left over from opening the launcher must not start a download.
        Loaded += (_, _) => Later.Focus();
    }

    private void ChooseDownload(object sender, RoutedEventArgs e) => DialogResult = true;
}
