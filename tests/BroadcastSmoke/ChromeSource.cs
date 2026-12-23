using System.Diagnostics;
using Classroom.Client;
using Classroom.Teacher;

namespace Classroom.Student;

// Optional Chrome for Testing fixture for tests/smoke.mjs. Never read an existing profile.
internal static class ChromeSource
{
    public static async Task<int> Run(string ffmpeg, string browser, string directory)
    {
        var token = Console.ReadLine() ?? throw new InvalidOperationException("Missing loopback ticket");
        var title = "SLC test " + Guid.NewGuid().ToString("N");
        string Page(string suffix, string body)
        {
            var path = Path.GetFullPath(Path.Combine(directory, suffix + ".html"));
            File.WriteAllText(path, $"<title>{title} {suffix}</title><body>{body}");
            return new Uri(path).AbsoluteUri;
        }
        var url = Page("colors", """
            <style>body {background:blue}</style>
            <script>
            const name = document.title;
            document.title = name + " " + document.visibilityState;
            document.addEventListener('visibilitychange', () => document.title = name + " " + document.visibilityState);
            let blue = true;
            setTimeout(() => setInterval(() => document.body.style.background = (blue = !blue) ? 'blue' : 'red', 450), 5000);
            </script>
            """);
        var profile = Path.GetFullPath(Path.Combine(directory, "test-profile"));
        var start = new ProcessStartInfo(browser) { UseShellExecute = false, RedirectStandardError = true };
        // A background CI desktop can leave even a focused browser in document.hidden.
        // Keep the fixture rendering as a visible tab. No flags are changed on user browsers.
        foreach (var arg in new[] { "--user-data-dir=" + profile, "--no-first-run", "--no-default-browser-check",
            "--disable-background-networking", "--disable-sync", "--disable-backgrounding-occluded-windows",
            "--disable-features=CalculateNativeWinOcclusion", "--window-size=720,540", url })
            start.ArgumentList.Add(arg);
        using var chrome = Process.Start(start) ?? throw new InvalidOperationException("Chrome failed to start");
        using var job = new ChildProcessLifetime(chrome);
        chrome.BeginErrorReadLine();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task<BroadcastSource> Find(string suffix)
        {
            while (true)
            {
                var selected = BroadcastSource.ListWindows().FirstOrDefault(entry =>
                    entry.Source.ProcessId == chrome.Id && entry.Title.StartsWith(title + " " + suffix)).Source;
                if (selected.Handle != 0) return selected;
                await Task.Delay(150, deadline.Token);
            }
        }
        var target = await Find("colors visible");
        target.Present();
        var compatibility = Environment.GetEnvironmentVariable("SLC_TEST_COMPATIBILITY") == "1";
        var frames = await WindowFrames.Select(target, ffmpeg, compatibility, deadline.Token);
        Console.WriteLine(frames == null ? "Testing Windows Graphics Capture" : "Testing window compatibility mode");
        bool first = false;
        using (var still = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
        {
            await foreach (var jpeg in frames?.Backup(still.Token) ?? JpegScreenCapture.Read(ffmpeg, target.Handle, still.Token))
            {
                using var data = new MemoryStream(jpeg);
                using var image = new Bitmap(data);
                var color = image.GetPixel(image.Width / 2, image.Height / 2);
                if (color.B < 160 || color.R > 100) continue;
                Console.WriteLine("PASS initial static Chrome frame");
                first = true;
                break;
            }
        }
        if (!first) throw new Exception("Static Chrome capture failed");
        start.ArgumentList.Remove(url);
        start.ArgumentList.Add("--new-window");
        start.ArgumentList.Add(Page("other", "<style>body {background:lime}</style>"));
        using var other = Process.Start(start)!;
        other.BeginErrorReadLine();
        if ((await Find("other")).Handle == target.Handle || (await Find("colors")) != target)
            throw new Exception("Window selection did not preserve both browser windows");
        target.Present();
        await Task.Delay(350);
        using var publisher = new ScreenPublisher(ffmpeg);
        publisher.Start(new Uri("http://127.0.0.1:5078"), new MediaTicket("teacher", token), "broadcast", target.Handle,
            windowFrames: frames == null ? null : frames.Video);
        var red = false;
        var blue = false;
        var previous = Color.Empty;
        await foreach (var jpeg in frames?.Backup(deadline.Token) ?? JpegScreenCapture.Read(ffmpeg, target.Handle, deadline.Token))
        {
            using var stream = new MemoryStream(jpeg);
            using var bitmap = new Bitmap(stream);
            var pixel = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
            if (pixel != previous) Console.WriteLine($"Chrome test pixel {pixel}");
            previous = pixel;
            red |= pixel.R > 160 && pixel.B < 100;
            blue |= pixel.B > 160 && pixel.R < 100;
            if (red && blue) break;
        }
        if (!red || !blue) throw new Exception("No red/blue JPEG frames from Chrome");
        Console.WriteLine("PASS Chrome window selection and JPEG");
        await Task.Delay(TimeSpan.FromMinutes(3));
        return 0;
    }
}
