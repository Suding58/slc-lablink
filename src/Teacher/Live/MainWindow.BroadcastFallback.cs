using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Classroom.Client;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private string? captureExecutable;
    private CancellationTokenSource? broadcastFallback;
    private DateTimeOffset fallbackSentAt;
    private bool broadcastFallbackUnsupported;

    private bool BroadcastFallbackActive => DateTimeOffset.UtcNow - fallbackSentAt < TimeSpan.FromSeconds(3);

    private async Task UpdateBroadcastFallback(ClassroomApi service, string credential)
    {
        if (!BroadcastLives || broadcastControlsOpen || broadcastFallbackUnsupported) return;
        try
        {
            var requested = await service.Get<bool>("api/teacher/broadcast-fallback", lifetime.Token);
            if (closing || !BroadcastLives || credential != service.Token) return;
            if (!requested || broadcastControlsOpen || broadcastSource.Problem is not null) { StopBroadcastFallback(); return; }
            if (broadcastFallback is not null) return;
            var worker = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            broadcastFallback = worker;
            _ = SendBroadcastFallback(service, credential, broadcastSource.Handle, worker);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        { broadcastFallbackUnsupported = true; }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException) { }
    }

    private async Task SendBroadcastFallback(ClassroomApi service, string credential, nint window, CancellationTokenSource worker)
    {
        var stop = worker.Token;
        try
        {
            await foreach (var frame in compatibilityFrames?.Backup(stop) ?? JpegScreenCapture.Read(captureExecutable, window, stop))
            {
                if (!BroadcastLives || service.Token != credential) break;
                await service.PostImage("api/teacher/broadcast-fallback", frame, stop);
                fallbackSentAt = DateTimeOffset.UtcNow;
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or
            System.ComponentModel.Win32Exception or System.IO.IOException or InvalidOperationException)
        {
            if (!stop.IsCancellationRequested) Program.Journal.Write("broadcast_fallback_failed", error: error);
        }
        finally
        {
            if (ReferenceEquals(broadcastFallback, worker)) broadcastFallback = null;
            worker.Dispose();
        }
    }

    private void StopBroadcastFallback()
    {
        broadcastFallback?.Cancel();
        broadcastFallback = null;
        fallbackSentAt = default;
    }
}
