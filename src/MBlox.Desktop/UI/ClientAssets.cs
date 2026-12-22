using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MBlox.Desktop.Windows;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow
{
    private static byte[] CursorBytes(string mode)
    {
        using var file = Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/{mode}.png")).Stream;
        using var buffer = new MemoryStream();
        file.CopyTo(buffer);
        return buffer.ToArray();
    }

    private async void Customize(object sender, RoutedEventArgs e)
    {
        string mode = (string)((FrameworkElement)sender).Tag;
        bool font = mode is "font" or "fontReset" or "Roboto" or "Montserrat";
        string? path = null;
        if (mode is "font" or "cursor")
        {
            var picker = new OpenFileDialog { Filter = font ? "TrueType / OpenType|*.ttf;*.otf" : "PNG|*.png" };
            if (picker.ShowDialog(this) != true) return;
            path = picker.FileName;
        }
        if (MessageBox.Show(this,Words.T(font ? "Изменить локальные файлы Builder Sans?" : "Изменить ArrowCursor и ArrowFarCursor?"),
            "M|B", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunBusy(async () => {
            try
            {
                var version = PlayerSettings.Resolve(new WindowsPlayerLocator().Find());
                byte[]? content = null;
                if (mode is "crystal" or "cross")
                {
                    content = CursorBytes(mode);
                }
                else if (!mode.EndsWith("Reset"))
                {
                    path ??= Path.Combine(version,"content","fonts",mode+"-Regular.ttf");
                    var info = new FileInfo(path);
                    if (info.Length is < 32 or > 16777216) throw new InvalidDataException("Проверьте размер файла (до 16 МБ).");
                    content = File.ReadAllBytes(path);
                    if (font)
                    {
                        if (info.Extension.ToLowerInvariant() is not (".ttf" or ".otf") ||
                            !(content.AsSpan(0,4).SequenceEqual("OTTO"u8) || content.AsSpan(0,4).SequenceEqual(new byte[]{0,1,0,0})))
                            throw new InvalidDataException("Нужен шрифт TTF или OTF.");
                        _ = new GlyphTypeface(new Uri(path)).GlyphCount;
                    }
                    else
                    {
                        var decoder = new PngBitmapDecoder(new MemoryStream(content),BitmapCreateOptions.None,BitmapCacheOption.OnDemand);
                        var image = decoder.Frames[0];
                        if (image.PixelWidth != 64 || image.PixelHeight != 64) throw new InvalidDataException("Выберите PNG 64 × 64 с активной точкой в центре.");
                        using var clean = new MemoryStream();
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(image);
                        encoder.Save(clean);
                        content = clean.ToArray();
                    }
                }
                await Task.Run(()=>AssetStore.Apply(version,Path.Combine(_root,"AssetBackups"),font,content,PlayerSettings.IsRunning));
                RefreshTools();
                ModStatus.Text = Words.T(content == null ? "Оригиналы восстановлены." : "Готово. Изменения действуют в текущей версии Player.");
            }
            catch (Exception ex) { ModStatus.Text = Words.T(ex.Message); }
        });
    }
}
