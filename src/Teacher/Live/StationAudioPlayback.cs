using Avalonia.Threading;
using Classroom.Client;
using NAudio.Wave;

namespace Classroom.Teacher;

internal sealed class StationAudioPlayback(ClassroomApi api) : IDisposable
{
    private sealed record Listening(object Owner, string Device, string Name);

    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly SemaphoreSlim requests = new(1);
    private Listening? current;
    private object? failedOwner;
    private WaveOutEvent? output;
    private BufferedWaveProvider? samples;
    private long after;
    private bool initialized;
    private bool reading;
    private bool disposed;
    internal event Action? Changed;

    internal bool IsListening(object owner) => ReferenceEquals(current?.Owner, owner);

    internal string Message(object owner) => IsListening(owner)
        ? (samples is null ? "กำลังรอเสียงจาก " : "กำลังฟังเสียงระบบจาก ") + current!.Name
        : ReferenceEquals(failedOwner, owner) ? "รับเสียงไม่ได้ ตรวจการเชื่อมต่อหรืออุปกรณ์เสียง" : "";

    internal void Start(object owner, string device, string name)
    {
        if (disposed || api.Token is null) return;
        if (!initialized)
        {
            timer.Tick += (_, _) => _ = Read();
            initialized = true;
        }
        ResetOutput();
        current = new(owner, device, name);
        failedOwner = null;
        timer.Start();
        Changed?.Invoke();
        _ = Read();
    }

    internal void Stop(object owner)
    {
        if (IsListening(owner)) StopCurrent();
        else if (ReferenceEquals(failedOwner, owner))
        {
            failedOwner = null;
            Changed?.Invoke();
        }
    }

    internal void StopCurrent()
    {
        if (current is null) return;
        current = null;
        timer.Stop();
        ResetOutput();
        Changed?.Invoke();
        if (api.Token is { } credential) _ = Release(credential);
    }

    private async Task Release(string credential)
    {
        await requests.WaitAsync();
        try
        {
            if (current is null && api.Token == credential)
                await api.Post("api/teacher/tools/audio/stop", new { });
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or ObjectDisposedException) { }
        finally { requests.Release(); }
    }

    private async Task Read()
    {
        if (reading || current is not { } selected) return;
        reading = true;
        await requests.WaitAsync();
        try
        {
            if (!ReferenceEquals(current, selected)) return;
            var frames = await api.Get<AudioFrame[]>($"api/teacher/tools/audio/{Uri.EscapeDataString(selected.Device)}?after={after}");
            if (!ReferenceEquals(current, selected) || frames.Length == 0) return;
            var started = samples is null;
            foreach (var frame in frames)
            {
                if (samples is null || samples.WaveFormat.SampleRate != frame.Rate || samples.WaveFormat.Channels != frame.Channels)
                {
                    ResetOutput();
                    var buffer = new BufferedWaveProvider(new WaveFormat(frame.Rate, 16, frame.Channels))
                    {
                        BufferDuration = TimeSpan.FromMilliseconds(600), DiscardOnBufferOverflow = true
                    };
                    output = new WaveOutEvent { DesiredLatency = 150 };
                    output.Init(buffer);
                    output.Play();
                    samples = buffer;
                }
                samples.AddSamples(frame.Data, 0, frame.Data.Length);
                after = frame.Id;
            }
            if (started) Changed?.Invoke();
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or NAudio.MmException)
        {
            if (ReferenceEquals(current, selected))
            {
                failedOwner = selected.Owner;
                StopCurrent();
            }
        }
        finally
        {
            requests.Release();
            reading = false;
            if (current is { } next && !ReferenceEquals(next, selected)) _ = Read();
        }
    }

    private void ResetOutput()
    {
        output?.Dispose();
        output = null;
        samples = null;
        after = 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopCurrent();
    }
}
