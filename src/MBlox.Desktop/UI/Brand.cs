using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace MBlox.Desktop.UI;

public partial class LaunchWindow
{
    private System.Windows.Forms.NotifyIcon? _tray;
    private System.Drawing.Icon? _brandIcon;
    private string? _brandAccent;

    private void ApplyBrand()
    {
        if (_brandAccent == _options.Accent) return;
        using var svg = Application.GetResourceStream(new Uri("/Assets/MBlox.svg", UriKind.Relative)).Stream;
        var paths = XDocument.Load(svg).Root!.Elements();
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 64, 64));
            foreach (var path in paths)
            {
                var fill = path.Attribute("fill")!.Value;
                var brush = (string?)path.Attribute("id") == "accent"
                    ? (Brush)Application.Current.Resources["Accent"]
                    : new SolidColorBrush((Color)ColorConverter.ConvertFromString(fill));
                dc.PushOpacity((double?)path.Attribute("opacity") ?? 1);
                dc.DrawGeometry(brush, null, Geometry.Parse(path.Attribute("d")!.Value));
                dc.Pop();
            }
        }
        drawing.Freeze();
        Icon = new DrawingImage(drawing);
        Resources["BrandIcon"] = Icon;

        // A PNG-backed ICO avoids allocating unmanaged HICON handles on accent changes.
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) dc.DrawDrawing(drawing);
        var bitmap = new RenderTargetBitmap(64,64,96,96,PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var bytes = new MemoryStream();
        png.Save(bytes);
        using var ico = new MemoryStream();
        using var writer = new BinaryWriter(ico);
        writer.Write(new byte[] { 0,0,1,0,1,0,64,64,0,0,1,0,32,0 });
        writer.Write((int)bytes.Length);
        writer.Write(22);
        writer.Write(bytes.ToArray());
        ico.Position = 0;
        using var source = new System.Drawing.Icon(ico,64,64);
        var previous = _brandIcon;
        _brandIcon = (System.Drawing.Icon)source.Clone();
        if (_tray != null) _tray.Icon = _brandIcon;
        previous?.Dispose();
        _brandAccent = _options.Accent;
    }
}
