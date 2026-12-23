using System.Diagnostics;
using System.Globalization;

namespace Classroom.Client;

public sealed class ScreenPublisher : IDisposable
{
    private readonly string executable;
    private readonly string? certificateSha256;
    private readonly bool gdiCapture;
    private Process? process;
    private CancellationTokenSource? framePump;
    private ChildProcessLifetime? job;
    private WhipRelay? relay;
    private volatile bool video;
    private volatile string? error;
    private volatile bool useGdiFallback;
    private volatile bool useSoftwareFallback;
    private volatile bool retryCapture;
    public string Mode { get; private set; } = "off";
    public bool CursorSeparated { get; private set; }
    public bool Active => process is { HasExited: false };
    public bool Video => Active && video;
    public bool RetryCapture => retryCapture && !Active;
    public string? Error => error;

    public ScreenPublisher(string? path, string? certificateSha256 = null, bool gdiCapture = false)
    {
        executable = path ?? Environment.GetEnvironmentVariable("CLASSROOM_FFMPEG")
            ?? Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        this.certificateSha256 = certificateSha256;
        this.gdiCapture = gdiCapture;
    }

    public void Start(Uri origin, MediaTicket ticket, string mode, nint window = default, bool separateCursor = false,
        Func<CancellationToken, IAsyncEnumerable<byte[]>>? windowFrames = null)
    {
        Stop();
        if (windowFrames != null && (window == 0 || mode != "broadcast"))
            throw new ArgumentException("Window frames require a selected broadcast window.");
        Mode = mode;
        CursorSeparated = separateCursor;
        var (width, height, fps, bitrate, buffer, preset) = mode switch
        {
            "preview" => (320, 180, 4, "180k", "180k", "ultrafast"),
            "focus" => (1920, 1080, 30, "6000k", "1200k", "ultrafast"),
            "focus-native" => (0, 0, 24, "8000k", "1600k", "ultrafast"),
            "broadcast" => (1920, 1080, 15, "2500k", "2500k", "ultrafast"),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        var info = new ProcessStartInfo(executable)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = windowFrames != null,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        try { relay = origin.Scheme == "https" ? new WhipRelay(origin, ticket, certificateSha256) : null; }
        catch (Exception failure) when (failure is System.Net.HttpListenerException or System.Net.Sockets.SocketException)
        {
            error = "เปิดช่องส่งภาพบนเครื่องไม่ได้ · กำลังลองใหม่";
            throw;
        }
        var target = relay?.Address ?? new Uri(origin, $"media/{ticket.Path}/whip");
        var scale = width == 0 ? "pad=ceil(iw/2)*2:ceil(ih/2)*2"
            : $"scale=w='min(iw,{width})':h='min(ih,{height})':force_original_aspect_ratio=decrease:force_divisible_by=2";
        var rate = fps.ToString(CultureInfo.InvariantCulture);
        var drawCursor = separateCursor ? "0" : "1";
        var usesDuplication = window == 0 && !gdiCapture && !useGdiFallback;
        var usesHardwareEncoder = usesDuplication && !useSoftwareFallback && mode is ("focus" or "focus-native");
        string[] source = windowFrames != null
            ? ["-f", "image2pipe", "-vcodec", "mjpeg", "-framerate", rate, "-probesize", "32", "-analyzeduration", "0",
                "-i", "pipe:0", "-vf", scale] :
            window != 0 ? WindowCapture.Input(window, fps, scale, !separateCursor) : usesDuplication
            ? ["-filter_complex", $"ddagrab=output_idx=0:framerate={fps}:draw_mouse={drawCursor},hwdownload,format=bgra,{scale}"]
            : ["-f", "gdigrab", "-draw_mouse", drawCursor, "-framerate", rate, "-i", "desktop", "-vf", scale];
        string[] encoder = usesHardwareEncoder
            ? ["-c:v", "h264_qsv", "-preset", "veryfast", "-async_depth", "1", "-look_ahead", "0",
                "-profile:v", "baseline", "-pix_fmt", "nv12"]
            : ["-c:v", "libx264", "-threads", "2", "-preset", preset, "-tune", "zerolatency",
                "-profile:v", "baseline", "-pix_fmt", "yuv420p"];
        foreach (var argument in new[] {
            "-hide_banner", "-nostdin", "-loglevel", "error", "-progress", "pipe:1", "-stats_period", "0.5",
            "-filter_complex_threads", "1", "-filter_threads", "1" }.Concat(source).Concat(encoder).Concat(new[] {
            "-an", "-bf", "0", "-r", rate, "-g", rate,
            "-b:v", bitrate, "-maxrate", bitrate, "-bufsize", buffer, "-f", "whip", "-ts_buffer_size", "262144" })
            .Concat(relay is null ? new[] { "-authorization", ticket.Token } : [])
            .Append(target.AbsoluteUri))
            info.ArgumentList.Add(argument);
        var instance = new Process { StartInfo = info };
        instance.ErrorDataReceived += (_, line) =>
        {
            if (!ReferenceEquals(process, instance) || string.IsNullOrWhiteSpace(line.Data) || retryCapture) return;
            if (usesHardwareEncoder && (line.Data.Contains("h264_qsv", StringComparison.OrdinalIgnoreCase) ||
                line.Data.Contains("Failed to parse SPS/PPS", StringComparison.OrdinalIgnoreCase)))
            {
                useSoftwareFallback = true;
                retryCapture = true;
                error = "กำลังเปลี่ยนไปเข้ารหัสภาพด้วย CPU";
                return;
            }
            if (usesDuplication && DesktopDuplicationFailed(line.Data))
            {
                useGdiFallback = true;
                retryCapture = true;
                error = "กำลังเปลี่ยนวิธีจับภาพให้รองรับเดสก์ท็อปเครื่องนี้";
                return;
            }
            // FFmpeg can include the server or command details in diagnostics.
            error = "เริ่มส่งภาพไม่ได้ ตรวจเซสชันเดสก์ท็อป, FFmpeg และ LAN";
        };
        instance.OutputDataReceived += (_, line) =>
        {
            if (ReferenceEquals(process, instance) && line.Data is { } value &&
                value.StartsWith("frame=", StringComparison.Ordinal) && int.TryParse(value[6..], out var frame) && frame > 0)
            {
                video = true;
                error = null;
            }
        };
        try
        {
            if (!instance.Start()) throw new InvalidOperationException("FFmpeg did not start.");
            job = new ChildProcessLifetime(instance);
            process = instance;
            instance.BeginOutputReadLine();
            instance.BeginErrorReadLine();
            if (windowFrames != null)
            {
                framePump = new CancellationTokenSource();
                var token = framePump.Token;
                var input = instance.StandardInput.BaseStream;
                _ = Task.Run(() => PumpFrames(input, windowFrames, token));
            }
        }
        catch
        {
            try { if (!instance.HasExited) instance.Kill(); }
            catch (InvalidOperationException) { }
            instance.Dispose();
            process = null;
            job?.Dispose();
            job = null;
            relay?.Dispose();
            relay = null;
            error = "เปิด FFmpeg ไม่สำเร็จ ตรวจตำแหน่ง ffmpeg.exe";
            throw;
        }
    }

    private static async Task PumpFrames(Stream input, Func<CancellationToken, IAsyncEnumerable<byte[]>> frames,
        CancellationToken stop)
    {
        try
        {
            await foreach (var jpeg in frames(stop))
                await input.WriteAsync(jpeg, stop);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException) { }
        finally
        {
            // EOF stops the encoder and lets the next plan refresh retry the same HWND.
            try { input.Dispose(); } catch (IOException) { }
        }
    }

    private static bool DesktopDuplicationFailed(string line) =>
        line.Contains("ddagrab", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("hwdownload", StringComparison.OrdinalIgnoreCase);

    public void Stop()
    {
        framePump?.Cancel();
        framePump?.Dispose();
        framePump = null;
        var previous = process;
        process = null;
        Mode = "off";
        CursorSeparated = false;
        video = false;
        retryCapture = false;
        error = null;
        job?.Dispose();
        job = null;
        relay?.Dispose();
        relay = null;
        if (previous is null) return;
        try
        {
            if (!previous.HasExited) previous.Kill();
        }
        catch (InvalidOperationException) { }
        finally
        {
            previous.Dispose();
        }
    }

    public void Dispose() => Stop();
}
