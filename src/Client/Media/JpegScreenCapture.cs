using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Classroom.Client;

public static class JpegScreenCapture
{
    private const int MaxFrame = 256 * 1024;

    public static async IAsyncEnumerable<byte[]> Read(string? executable, nint window,
        [EnumeratorCancellation] CancellationToken stop)
    {
        var source = window == 0 ? "desktop" : $"hwnd={window.ToInt64()}";
        var start = new ProcessStartInfo(executable ?? Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-f", "gdigrab",
            "-framerate", "4", "-i", source, "-vf", "scale=w='min(960,iw)':h=-2", "-an", "-threads", "1",
            "-c:v", "mjpeg", "-q:v", "7", "-f", "image2pipe", "pipe:1" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start JPEG screen capture.");
        using var job = new ChildProcessLifetime(process);
        using var registration = stop.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        var buffer = new byte[8192];
        var frame = new byte[MaxFrame];
        var length = 0;
        var previous = -1;
        var output = process.StandardOutput.BaseStream;
        for (int count; (count = await output.ReadAsync(buffer, stop).ConfigureAwait(false)) > 0;)
        {
            for (var index = 0; index < count; index++)
            {
                var next = buffer[index];
                if (length == 0)
                {
                    if (previous == 0xff && next == 0xd8)
                    {
                        frame[0] = 0xff;
                        frame[1] = 0xd8;
                        length = 2;
                    }
                }
                else if (length == frame.Length) length = 0;
                else
                {
                    frame[length++] = next;
                    if (previous == 0xff && next == 0xd9)
                    {
                        yield return frame.AsSpan(0, length).ToArray();
                        length = 0;
                    }
                }
                previous = next;
            }
        }
    }
}
