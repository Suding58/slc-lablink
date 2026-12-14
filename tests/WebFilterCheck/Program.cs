using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using Classroom.WebFirewall;

ApplicationConfiguration.Initialize();
var form = new Form { Text = "SLC LabLink Web Filter • WFP test", Size = new Size(740, 440), StartPosition = FormStartPosition.CenterScreen };
var results = new TextBox { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Segoe UI", 12) };
form.Controls.Add(results);
void Log(string line) => results.AppendText(line + Environment.NewLine);
form.Shown += async (_, _) =>
{
    try
    {
        Log("Testing HTTPS access from this test program only.");
        using var identity = WindowsIdentity.GetCurrent();
        var account = identity.User!;
        string[] program = [Environment.ProcessPath!];
        if (program[0].StartsWith(@"\\")) throw new InvalidOperationException("Please copy this test program onto the VM Desktop first.");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var a = (await Dns.GetHostAddressesAsync("example.com", AddressFamily.InterNetwork, stop.Token)).First();
        var b = (await Dns.GetHostAddressesAsync("www.microsoft.com", AddressFamily.InterNetwork, stop.Token)).First(ip => !ip.Equals(a));
        async Task Check(string title, IPAddress target, bool blocked)
        {
            using var tcp = new TcpClient();
            var watch = Stopwatch.StartNew();
            try
            {
                await tcp.ConnectAsync(target, 443, stop.Token);
                if (blocked) throw new InvalidOperationException(title + " unexpectedly connected");
            }
            catch (SocketException ex) when (blocked && ex.SocketErrorCode == SocketError.AccessDenied) { }
            Log($"PASS   {title}    {watch.ElapsedMilliseconds} ms");
        }
        await Check("Baseline example.com", a, false);
        await Check("Baseline www.microsoft.com", b, false);
        using (var filter = new WfpBrowserFilter())
        {
            var watch = Stopwatch.StartNew();
            filter.Replace(account, program, false, [a, IPAddress.Parse("2001:db8::10")]);
            Log($"Block list installed in {watch.ElapsedMilliseconds} ms");
            await Check("Block list denies example.com", a, true);
            await Check("Block list allows www.microsoft.com", b, false);
            watch.Restart();
            filter.Replace(account, program, true, [a, IPAddress.Loopback, IPAddress.IPv6Loopback]);
            Log($"Allow list installed in {watch.ElapsedMilliseconds} ms");
            await Check("Allow list allows example.com", a, false);
            await Check("Allow list denies www.microsoft.com", b, true);
        }
        await Check("Released www.microsoft.com", b, false);
        Log("ALL PASSED");
    }
    catch (Exception ex) { Log("FAILED   " + ex.Message + "   " + ex.HResult.ToString("X8")); }
    finally { Log("Test session closed. You can close this window."); }
};
Application.Run(form);
