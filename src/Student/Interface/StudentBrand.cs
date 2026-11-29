using Classroom.Desktop;
using SkiaSharp;

namespace Classroom.Student;

internal static class StudentBrand
{
    private static readonly Lazy<Icon> Window = new(() => LoadIcon("SLC-LabLink.ico", SystemInformation.IconSize));
    private static readonly Lazy<Icon> Tray = new(() => LoadIcon("SLC-LabLink.ico", SystemInformation.SmallIconSize));
    private static readonly Lazy<Icon> Sharing = new(() => LoadIcon("SLC-LabLink-Sharing.ico", SystemInformation.SmallIconSize));
    private static readonly Lazy<Icon> Controlling = new(() => LoadIcon("SLC-LabLink-Control.ico", SystemInformation.SmallIconSize));

    public static Icon WindowIcon => Window.Value;
    public static Icon TrayIcon(bool sharing, bool controlling = false) =>
        controlling ? Controlling.Value : sharing ? Sharing.Value : Tray.Value;

    public static Bitmap MenuGlyph(string name) => Glyph(name, SystemColors.MenuText, 24);

    public static Bitmap Glyph(string name, Color ink, int size)
    {
        using var icon = new SKBitmap(size, size);
        using var canvas = new SKCanvas(icon);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(size / 24f);
        using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(ink.R, ink.G, ink.B) };
        foreach (var source in DesktopTheme.GetIconPaths(name))
        {
            using var path = SKPath.ParseSvgPathData(source);
            path.FillType = SKPathFillType.EvenOdd;
            canvas.DrawPath(path, paint);
        }
        using var png = icon.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = png.AsStream();
        using var decoded = new Bitmap(stream);
        return new Bitmap(decoded);
    }

    private static Icon LoadIcon(string name, Size size)
    {
        using var asset = Open(name);
        return new Icon(asset, size);
    }

    private static Stream Open(string name) => typeof(StudentBrand).Assembly.GetManifestResourceStream(name)
        ?? throw new InvalidDataException($"ไม่พบไฟล์โลโก้หรือไอคอน {name}");
}
