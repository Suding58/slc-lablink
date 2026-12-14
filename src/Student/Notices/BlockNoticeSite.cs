using System.Net;
using System.Net.Sockets;
using System.Text;
using Classroom.Client;

namespace Classroom.Student;

// A read-only local page, not a forwarding proxy. No credentials, original paths,
// query strings or destination URLs are accepted from HTTP requests.
internal sealed class BlockNoticeSite : IDisposable
{
    private const string Prefix = "/slc/blocked/";
    private readonly TcpListener listener = new(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
    private readonly CancellationTokenSource stop = new();
    private readonly Dictionary<string, string> domains = new(StringComparer.Ordinal);
    private readonly string authority;
    private readonly object gate = new();
    private AccessSettings policy;
    private Guid revision = Guid.NewGuid();
    private int connections;

    internal BlockNoticeSite(AccessSettings initial)
    {
        policy = initial;
        listener.Start(16);
        authority = listener.LocalEndpoint.ToString()!;
        _ = Accept(stop.Token);
    }

    internal void Update(AccessSettings settings)
    {
        lock (gate)
        {
            if (policy.Web == settings.Web && policy.WebList(policy.Web).SequenceEqual(settings.WebList(settings.Web))) return;
            policy = settings;
            revision = Guid.NewGuid();
        }
    }

    internal Uri Address(string domain)
    {
        lock (gate)
        {
            var path = domains.FirstOrDefault(pair => pair.Value == domain).Key;
            if (path is null)
            {
                if (domains.Count >= 128) domains.Remove(domains.Keys.First());
                path = Prefix + Guid.NewGuid().ToString("N");
                domains.Add(path, domain);
            }
            return new Uri("http://" + authority + path);
        }
    }

    internal bool IsNotice(BrowserAddress? address)
    {
        if (address is null || address.Url.Authority != authority) return false;
        lock (gate) return domains.ContainsKey(address.Url.AbsolutePath);
    }

    private async Task Accept(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                if (Interlocked.Increment(ref connections) > 16)
                {
                    Interlocked.Decrement(ref connections);
                    client.Dispose();
                    continue;
                }
                _ = Serve(client, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
    }

    private async Task Serve(TcpClient client, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(3000);
        try
        {
            using var stream = client.GetStream();
            var buffer = new byte[8192];
            var length = 0;
            do
            {
                if (length == buffer.Length) return;
                var read = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token).ConfigureAwait(false);
                if (read == 0) return;
                length += read;
            } while (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0);
            var headers = Encoding.ASCII.GetString(buffer, 0, length).Split("\r\n");
            var request = headers[0].Split(' ');
            var hosts = headers.Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (request.Length != 3 || request[0] is not ("GET" or "HEAD") ||
                hosts.Length != 1 || hosts[0][5..].Trim() != authority) return;
            AccessSettings settings;
            string? domain;
            Guid version;
            lock (gate)
            {
                domains.TryGetValue(request[1], out domain);
                settings = policy;
                version = revision;
            }

            var body = domain is null || request[0] == "HEAD" ? Array.Empty<byte>() :
                Encoding.UTF8.GetBytes(new WebBlockPage(settings, domain, version).Html);
            var result = domain is null ? "404 Not Found" : "200 OK";
            var response = $"HTTP/1.1 {result}\r\nContent-Type: text/html; charset=utf-8\r\n" +
                "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\n" +
                "Content-Security-Policy: frame-ancestors 'none'\r\nX-Content-Type-Options: nosniff\r\n" +
                $"X-SLC-Revision: {version:N}\r\n" +
                (request[0] == "HEAD" ? "" : $"Content-Length: {body.Length}\r\n") + "Connection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token).ConfigureAwait(false);
            if (body.Length != 0) await stream.WriteAsync(body, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
        finally
        {
            client.Dispose();
            Interlocked.Decrement(ref connections);
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        stop.Dispose();
    }
}
