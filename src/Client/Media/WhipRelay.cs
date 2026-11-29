using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Classroom.Client;

// Current FFmpeg WHIP builds use their default trust store for signaling.
// Forward only that small HTTP exchange over authenticated .NET HTTPS.
internal sealed class WhipRelay : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly HttpClient server;
    private readonly MediaTicket ticket;
    private readonly Uri publish;
    private readonly string resourcePath;
    private readonly Task running;
    private Uri? session;
    private bool disposed;

    public WhipRelay(Uri origin, MediaTicket ticket, string? pin)
    {
        this.ticket = ticket;
        publish = new Uri(origin, $"media/{ticket.Path}/whip");
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(18)).ToLowerInvariant();
        resourcePath = $"/{nonce}/session";
        using var allocated = new TcpListener(IPAddress.Loopback, 0);
        allocated.Start();
        int port = ((IPEndPoint)allocated.LocalEndpoint).Port;
        allocated.Stop();
        var local = $"http://127.0.0.1:{port}";
        listener.Prefixes.Add(local + "/");
        try { listener.Start(); }
        catch
        {
            listener.Close();
            throw;
        }
        Address = new Uri($"{local}/{nonce}/whip");
        server = new HttpClient(TlsPin.Transport(origin, pin)) { Timeout = TimeSpan.FromSeconds(5) };
        running = Serve();
    }

    public Uri Address { get; }

    private async Task Serve()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is ObjectDisposedException or HttpListenerException) { return; }
            try
            {
                var request = context.Request;
                if (request.HttpMethod == "POST" && request.Url?.AbsolutePath == Address.AbsolutePath &&
                    request.ContentType == "application/sdp" && request.ContentLength64 is > 0 and <= 65536 &&
                    session is null)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    var offer = new byte[(int)request.ContentLength64];
                    await request.InputStream.ReadExactlyAsync(offer, timeout.Token).ConfigureAwait(false);
                    await Publish(context.Response, offer, timeout.Token).ConfigureAwait(false);
                }
                else if (request.HttpMethod == "DELETE" && request.Url?.AbsolutePath == resourcePath)
                {
                    await RemoveSession().ConfigureAwait(false);
                    context.Response.StatusCode = 204;
                }
                else context.Response.StatusCode = 404;
            }
            catch (Exception error) when (error is IOException or HttpRequestException or
                HttpListenerException or OperationCanceledException or ObjectDisposedException)
            {
                try { context.Response.StatusCode = 502; }
                catch (InvalidOperationException) { }
            }
            finally
            {
                try { context.Response.Close(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task Publish(HttpListenerResponse downstream, byte[] offer, CancellationToken stop)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, publish);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ticket.Token);
        request.Content = new ByteArrayContent(offer);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/sdp");
        using var response = await server.SendAsync(request, stop).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Created || response.Headers.Location is not { } location)
        {
            downstream.StatusCode = response.IsSuccessStatusCode ? 502 : (int)response.StatusCode;
            return;
        }
        var candidate = new Uri(publish, location);
        if (candidate.GetLeftPart(UriPartial.Authority) != publish.GetLeftPart(UriPartial.Authority) ||
            !candidate.AbsolutePath.StartsWith(publish.AbsolutePath + "/", StringComparison.Ordinal))
        {
            downstream.StatusCode = 502;
            return;
        }
        session = candidate;
        var answer = await response.Content.ReadAsByteArrayAsync(stop).ConfigureAwait(false);
        downstream.StatusCode = 201;
        downstream.ContentType = "application/sdp";
        downstream.RedirectLocation = resourcePath;
        if (response.Headers.ETag is { } tag) downstream.Headers["ETag"] = tag.ToString();
        downstream.ContentLength64 = answer.Length;
        await downstream.OutputStream.WriteAsync(answer, stop).ConfigureAwait(false);
    }

    private async Task RemoveSession()
    {
        var target = session;
        session = null;
        if (target is null) return;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, target);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ticket.Token);
            using var response = await server.SendAsync(request).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        listener.Close();
        _ = Finish();
    }

    private async Task Finish()
    {
        try { await running.ConfigureAwait(false); }
        finally
        {
            await RemoveSession().ConfigureAwait(false);
            server.Dispose();
        }
    }
}
