// Windows only: render the real compiled dialog without starting the launcher or its updater.
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MBlox.Desktop.UI;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("Supply an output folder for the two previews.");
        var output = Directory.CreateDirectory(args[0]);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("/MBlox;component/UI/Theme.xaml", UriKind.Relative) });
        foreach (var language in new[] { "ru", "en" })
        {
            Words.Apply(language);
            Run(language, output, accept: false);
            Run(language, output, accept: true);
        }
        app.Shutdown();
        Console.WriteLine("OK: RU/EN content, version, Later & Download; saved both native WPF previews.");
    }

    private static void Run(string language, DirectoryInfo output, bool accept)
    {
        var dialog = new UpdateOfferWindow(new Version(0, 4, 2), new Version(0, 4, 3))
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -30000, Top = -30000, ShowActivated = false
        };
        bool exercised = false;
        Exception? error = null;
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        timeout.Tick += (_, _) => { timeout.Stop(); error = new TimeoutException("No dialog action."); dialog.Close(); };
        dialog.ContentRendered += (_, _) =>
        {
            if (exercised) return;
            exercised = true;
            try
            {
                var heading = (TextBlock)dialog.FindName("Heading");
                var installed = (TextBlock)dialog.FindName("InstalledVersionBadge");
                var badge = (TextBlock)dialog.FindName("VersionBadge");
                var download = (Button)dialog.FindName("Download");
                var later = (Button)dialog.FindName("Later");
                if (installed.Text != "v0.4.2" || badge.Text != "v0.4.3" || heading.Text != (language == "ru" ? "Вышла новая версия" : "A new version is out") ||
                    !Equals(download.Content, language == "ru" ? "Скачать" : "Download") ||
                    !Equals(later.Content, language == "ru" ? "Позже" : "Later") || !later.IsCancel || download.IsDefault)
                    throw new InvalidDataException("Incorrect labels, version or default action.");

                if (!accept)
                {
                    var card = (FrameworkElement)dialog.Content;
                    var image = new RenderTargetBitmap((int)Math.Ceiling(card.ActualWidth),
                        (int)Math.Ceiling(card.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                    image.Render(card);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(image));
                    using var file = File.Create(Path.Combine(output.FullName, $"update-{language}.png"));
                    encoder.Save(file);
                }
                var peer = new ButtonAutomationPeer(accept ? download : later);
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!).Invoke();
            }
            catch (Exception ex) { error = ex; dialog.Close(); }
        };
        timeout.Start();
        bool? result = dialog.ShowDialog();
        timeout.Stop();
        if (error != null) throw new InvalidOperationException("Update popup smoke failed.", error);
        if (!exercised || result != accept) throw new InvalidOperationException("Unexpected dialog result.");
    }
}
