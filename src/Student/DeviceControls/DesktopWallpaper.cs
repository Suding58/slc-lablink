using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Classroom.Student;

internal sealed class DesktopWallpaper(string storage)
{
    private string? previous;

    public async Task Set(Stream image, CancellationToken stop)
    {
        var folder = Path.Combine(storage, "wallpaper");
        Directory.CreateDirectory(folder);
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("ไม่สามารถบันทึกรูปพื้นหลังของห้องคอมได้");
        var path = Path.Combine(folder, $"{Guid.NewGuid():N}.bmp");
        try
        {
            await Task.Run(() => PrepareImage(image, path), stop);
            stop.ThrowIfCancellationRequested();
            const uint setDesktopWallpaper = 0x0014;
            const uint updateProfileAndNotifyDesktop = 0x0001 | 0x0002;
            if (!SystemParametersInfo(setDesktopWallpaper, 0, path, updateProfileAndNotifyDesktop))
                throw new InvalidOperationException("Windows ปฏิเสธการเปลี่ยนพื้นหลัง Desktop");
        }
        catch
        {
            TryDelete(path);
            throw;
        }

        if (previous is { } old && !string.Equals(old, path, StringComparison.OrdinalIgnoreCase)) TryDelete(old);
        previous = path;
    }

    private static void PrepareImage(Stream input, string path)
    {
        using var source = ReadImage(input);
        if (source.Width <= 0 || source.Height <= 0 || (long)source.Width * source.Height > 36_000_000)
            throw new InvalidOperationException("รูปพื้นหลังมีความละเอียดเกิน 36 ล้านพิกเซล");
        double scale = Math.Min(1.0, 3840.0 / Math.Max(source.Width, source.Height));
        using var bitmap = new Bitmap(Math.Max(1, (int)Math.Round(source.Width * scale)),
            Math.Max(1, (int)Math.Round(source.Height * scale)), PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Black);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(source, 0, 0, bitmap.Width, bitmap.Height);
        }
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        bitmap.Save(output, ImageFormat.Bmp);
    }

    private static Image ReadImage(Stream input)
    {
        Image image;
        try { image = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: true); }
        catch (Exception error) when (error is ArgumentException or OutOfMemoryException or ExternalException)
        {
            throw new InvalidOperationException("อ่านรูปพื้นหลังไม่ได้ ให้ใช้ไฟล์ JPG, PNG หรือ BMP ที่เปิดได้");
        }
        var format = image.RawFormat.Guid;
        if (format == ImageFormat.Png.Guid || format == ImageFormat.Jpeg.Guid || format == ImageFormat.Bmp.Guid)
            return image;
        image.Dispose();
        throw new InvalidOperationException("รองรับเฉพาะรูป JPG, PNG หรือ BMP");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint value, string path, uint flags);
}
