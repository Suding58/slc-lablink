using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Classroom.Client;

namespace Classroom.Teacher;

// All paths capture only the window explicitly selected for presentation.
internal sealed class WindowFrames(BroadcastSource source)
{
    private static readonly SemaphoreSlim Printing = new(1, 1);
    private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders()
        .First(codec => codec.FormatID == ImageFormat.Jpeg.Guid);

    internal static async Task<WindowFrames?> Select(BroadcastSource source, string? executable,
        bool compatibility, CancellationToken stop)
    {
        if (source.Handle == 0) return null;
        if (source.Problem is { } problem) throw new InvalidOperationException(problem);
        if (!compatibility)
        {
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(stop);
            probe.CancelAfter(2400);
            try
            {
                await foreach (var jpeg in JpegScreenCapture.Read(executable, source.Handle, probe.Token))
                {
                    using var data = new MemoryStream(jpeg);
                    using var bitmap = new Bitmap(data);
                    if (!Blank(bitmap)) return null;
                }
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
            catch (IOException) { }
            finally { probe.Cancel(); }
        }
        stop.ThrowIfCancellationRequested();
        var backup = new WindowFrames(source);
        using var check = CancellationTokenSource.CreateLinkedTokenSource(stop);
        check.CancelAfter(2200);
        try
        {
            if (await backup.Frame(960, 60, check.Token) != null) return backup;
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
        throw new InvalidOperationException("อ่านภาพหน้าต่างไม่ได้หรือภาพว่าง กรุณาเปิดเนื้อหาในหน้าต่างนั้นแล้วลองใหม่");
    }

    // Ignore title bars and shadows. A solid red/blue slide is valid content.
    internal static bool Blank(Bitmap image, bool includeEdges = false)
    {
        bool white = true, black = true;
        for (int y = includeEdges ? 0 : image.Height / 6; y < image.Height * 19 / 20; y += Math.Max(1, image.Height / 24))
        for (int x = image.Width / 20; x < image.Width * 19 / 20; x += Math.Max(1, image.Width / 36))
        {
            var pixel = image.GetPixel(x, y);
            white &= pixel.R >= 246 && pixel.G >= 246 && pixel.B >= 246;
            black &= pixel.R <= 9 && pixel.G <= 9 && pixel.B <= 9;
            if (!white && !black) return false;
        }
        return true;
    }

    internal IAsyncEnumerable<byte[]> Video(CancellationToken stop) => Read(true, stop);
    internal IAsyncEnumerable<byte[]> Backup(CancellationToken stop) => Read(false, stop);

    private async IAsyncEnumerable<byte[]> Read(bool video, [EnumeratorCancellation] CancellationToken stop)
    {
        while (!stop.IsCancellationRequested && source.Problem is null)
        {
            var start = Environment.TickCount64;
            var frame = await Frame(video ? 1600 : 960, video ? 85 : 60, stop);
            if (!video && frame is { Length: > 256 * 1024 }) frame = await Frame(640, 42, stop);
            if (frame == null) yield break;
            yield return frame;
            await Task.Delay((int)Math.Max(1, (video ? 67 : 250) - (Environment.TickCount64 - start)), stop);
        }
    }

    private async Task<byte[]?> Frame(int width, long quality, CancellationToken stop)
    {
        // PrintWindow is synchronous. Never block the UI or create an unbounded
        // number of workers if the selected application stops responding.
        return await Task.Run(async () =>
        {
            await Printing.WaitAsync(stop);
            try { return Capture(width, quality); }
            catch (Exception error) when (error is ExternalException or ArgumentException)
            { throw new InvalidOperationException("อ่านภาพจากหน้าต่างที่เลือกไม่ได้", error); }
            finally { Printing.Release(); }
        }, stop).WaitAsync(stop).ConfigureAwait(false);
    }

    private byte[]? Capture(int maxWidth, long quality)
    {
        if (source.Problem != null || IsHungAppWindow(source.Handle) ||
            !GetWindowRect(source.Handle, out var bounds)) return null;
        int width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top;
        if (width < 2 || height < 2 || (long)width * height > 34000000) return null;
        using var original = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        using (var graphics = Graphics.FromImage(original))
        {
            var dc = graphics.GetHdc();
            try { if (!PrintWindow(source.Handle, dc, 2 /* PW_RENDERFULLCONTENT */)) return null; }
            finally { graphics.ReleaseHdc(dc); }
        }
        // A white document with a real toolbar is still a valid window.
        if (source.Problem != null || Blank(original, includeEdges: true)) return null;
        var factor = Math.Min(1, Math.Min((double)maxWidth / width, (double)maxWidth / height));
        using var scaled = new Bitmap(original, Math.Max(2, (int)(width * factor)), Math.Max(2, (int)(height * factor)));
        using var stream = new MemoryStream();
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
        scaled.Save(stream, Jpeg, parameters);
        return stream.ToArray();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect area);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint window);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint window, nint dc, uint flags);
}
