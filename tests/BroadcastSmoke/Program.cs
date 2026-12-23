using System.Drawing.Imaging;
using Classroom.Client;
using Classroom.Teacher;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.WinForms;

namespace Classroom.Student;

internal static class Program
{
    internal static readonly TestLog Journal = new();
    internal sealed class TestLog
    {
        public void Write(string kind, Exception? error = null, string? reason = null) =>
            Console.WriteLine($"{kind} {reason} {error?.GetType().Name}");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        // Stand in for a window encoder that successfully returns an all-white JPEG.
        if (args is ["-hide_banner", .., "pipe:1"])
        {
            Console.OpenStandardOutput().Write(Jpeg(Color.White));
            return 0;
        }
        if (args is ["--chrome-source", var encoder, var chrome, var directory])
            return ChromeSource.Run(encoder, chrome, directory).GetAwaiter().GetResult();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var frame = Jpeg(Color.RoyalBlue);
        var page = 0;
        var deny = 0;
        var requests = 0;
        app.MapGet("/player.html", () => Interlocked.Increment(ref page) == 1
            ? Results.StatusCode(503) : Results.File(Path.Combine(root, "player.html"), "text/html"));
        app.MapGet("/player.js", () => Results.File(Path.Combine(root, "player.js"), "text/javascript"));
        app.MapGet("/player.css", () => Results.File(Path.Combine(root, "player.css"), "text/css"));
        app.MapGet("/api/media/fallback/teacher", (HttpContext context) =>
        {
            if (context.Request.Headers.Authorization != "Bearer test-read")
            {
                Interlocked.Increment(ref deny);
                return Results.Unauthorized();
            }
            Interlocked.Increment(ref requests);
            return Results.Bytes(frame, "image/jpeg");
        });
        app.StartAsync().GetAwaiter().GetResult();
        var cache = Path.Combine(Path.GetTempPath(), "slc-player-" + Guid.NewGuid());
        using var api = new ClassroomApi(app.Urls.Single()) { Token = "never-send-station-key" };
        using var window = new BroadcastWindow(api, null, cache) { ShowInTaskbar = false, Opacity = 0 };
        var exit = 1;
        window.Shown += async (_, _) =>
        {
            try
            {
                using (var source = new Form { ShowInTaskbar = false, Opacity = 0 })
                {
                    var target = new BroadcastSource(source.Handle, (uint)Environment.ProcessId);
                    if (default(BroadcastSource).Problem is not null || target.Problem is null)
                        throw new Exception("Desktop or hidden window state incorrect");
                    source.Show();
                    if (target.Problem is not null) throw new Exception("Visible source unavailable");
                    source.WindowState = FormWindowState.Minimized;
                    if (target.Problem is null) throw new Exception("Minimized source still being captured");
                    source.WindowState = FormWindowState.Normal;
                    if (target.Problem is not null) throw new Exception("Restored source unavailable");
                    source.Close();
                    if (target.Problem is null) throw new Exception("Closed source still being captured");
                    Console.WriteLine("PASS desktop, hidden, visible, minimized, restored and closed source checks");
                }
                var image = window.Controls.OfType<PictureBox>().Single();
                var ticket = new MediaTicket("teacher", "test-read");
                window.SetTicket(ticket);
                await Until(() => image.Visible && image.Image is Bitmap b && b.GetPixel(8, 8).B > 200, "native JPEG");
                Console.WriteLine("PASS initial HTTP failure covered by native JPEG");
                await Until(() => page >= 2 && !image.Visible, "reload and web fallback");
                var core = window.Controls.OfType<WebView2>().Single().CoreWebView2;
                if (await core.ExecuteScriptAsync("document.querySelector('#focus .tile').dataset.state") != "\"fallback\"")
                    throw new Exception("No decoded fallback image in WebView2");
                Console.WriteLine("PASS real player restarted with a decoded frame");
                window.SetPresentation(true);
                var id = Guid.NewGuid();
                window.SetSnapshot(id);
                using var still = new MemoryStream(Jpeg(Color.Red));
                window.ShowSnapshot(id, still);
                await Task.Delay(1200);
                var before = requests;
                await Task.Delay(1200);
                if (!window.TopMost || window.DisplayedSnapshot != id || requests != before ||
                    image.Image is not Bitmap frozen || frozen.GetPixel(8, 8).R < 220)
                    throw new Exception("Snapshot overwritten or requests continued while frozen");
                window.SetSnapshot(null);
                window.SetTicket(ticket);
                if (!image.Visible) throw new Exception("Snapshot removed before first resumed frame");
                await Until(() => !image.Visible && requests > before, "fullscreen resume");
                window.SetPresentation(false);
                before = requests;
                await Until(() => requests > before && !image.Visible, "windowed resume");
                if (deny != 0) throw new Exception("Wrong credentials on fallback");
                Console.WriteLine("PASS fullscreen freeze, resume and return to windowed mode");
                await core.ExecuteScriptAsync("window.fetch = () => new Promise(() => {})");
                await Until(() => image.Visible && image.Image is not null, "stalled player covered");
                // WebView2 may reuse a cached page. Verify the new renderer directly.
                await Until(() => !image.Visible &&
                    window.Controls.OfType<WebView2>().Single().CoreWebView2 != core, "stalled player restart");
                Console.WriteLine("PASS stalled player replaced without a manual restart");
                if (args is [var ffmpeg]) await CheckWindowCapture(ffmpeg);
                exit = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { window.EndBroadcast(); }
        };
        Application.Run(window);
        app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return exit;
    }

    private static async Task CheckWindowCapture(string ffmpeg)
    {
        using var source = new Form
        {
            BackColor = Color.RoyalBlue, Text = "SLC LabLink · ทดสอบภาพ", ShowInTaskbar = false,
            ClientSize = new Size(320, 180)
        };
        source.Show();
        source.Refresh();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var target = new BroadcastSource(source.Handle, (uint)Environment.ProcessId);
        var replacement = await WindowFrames.Select(target, Environment.ProcessPath, false, stop.Token)
            ?? throw new Exception("Automatic selection accepted an all-white JPEG");
        await foreach (var frame in replacement.Backup(stop.Token))
        {
            using var data = new MemoryStream(frame);
            using var image = new Bitmap(data);
            if (image.GetPixel(image.Width / 2, image.Height / 2).R > 130)
                throw new Exception("Replacement did not capture the selected blue window");
            Console.WriteLine("PASS white JPEG switched automatically to a blue window frame");
            break;
        }
        var blue = false;
        try
        {
            await foreach (var jpeg in JpegScreenCapture.Read(Path.GetFullPath(ffmpeg), source.Handle, stop.Token))
            {
                using var data = new MemoryStream(jpeg);
                using var bitmap = new Bitmap(data);
                var center = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
                if (!blue && center.B > 190 && center.R < 130)
                {
                    blue = true;
                    source.BackColor = Color.Red;
                    source.Refresh();
                }
                else if (blue && center.R > 210 && center.B < 60)
                {
                    Console.WriteLine("PASS FFmpeg captured blue then red from the test window only");
                    return;
                }
            }
            throw new Exception("Missing test window colors");
        }
        finally { stop.Cancel(); }
    }

    private static async Task Until(Func<bool> condition, string step)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        while (!condition())
        {
            if (timeout.IsCancellationRequested) throw new TimeoutException(step);
            await Task.Delay(50);
        }
    }

    private static byte[] Jpeg(Color color)
    {
        using var bitmap = new Bitmap(160, 90);
        using (var g = Graphics.FromImage(bitmap)) g.Clear(color);
        using var image = new MemoryStream();
        bitmap.Save(image, ImageFormat.Jpeg);
        return image.ToArray();
    }
}
