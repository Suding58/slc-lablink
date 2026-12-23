using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classroom.Client;
using Classroom.Desktop;
using Classroom.Student;
using Forms = System.Windows.Forms;

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint handle, uint message, nint id, nint data);

    [DllImport("user32.dll")]
    private static extern bool GetKeyboardState([Out] byte[] state);

    [DllImport("user32.dll")]
    private static extern bool SetKeyboardState(byte[] state);

    // Exercise the window's actual Win32 key handling on our test thread.
    // SetKeyboardState affects this thread's queue only. Never inject desktop input.
    private static void NativeShortcut(StudentEntryWindow entry, bool alternate)
    {
        var handle = entry.TryGetPlatformHandle()!.Handle;
        var saved = new byte[256];
        if (!GetKeyboardState(saved)) throw new Exception("No test keyboard state");
        var keys = new byte[256];
        void Send(int key, bool down, int scan)
        {
            keys[key] = down ? (byte)128 : (byte)0;
            if (key == 0x11) keys[0xa2] = keys[key];
            if (key == 0x12) keys[0xa4] = keys[key];
            if (key == 0x10) keys[0xa0] = keys[key];
            if (!SetKeyboardState(keys)) throw new Exception("Test keyboard state unavailable");
            var flags = 1 | (scan << 16) | (down ? 0 : unchecked((int)0xc0000000));
            SendMessageW(handle, down ? 0x0100u : 0x0101u, key, flags);
        }
        try
        {
            Send(0x11, true, 0x1d);
            var (modifier, scan, key, keyScan) = alternate ? (0x10, 0x2a, 0x47, 0x22) : (0x12, 0x38, 0x79, 0x44);
            Send(modifier, true, scan);
            Send(key, true, keyScan);
            if (Field<CancellationTokenSource>(entry, "guestAttempt") != null)
                throw new Exception("Login started while key held");
            Send(key, false, keyScan);
            Send(modifier, false, scan);
            Send(0x11, false, 0x1d);
        }
        finally { SetKeyboardState(saved); }
    }

    private static T? Field<T>(object instance, string name) => (T?)instance.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance);

    private static void Wait(Func<bool> done, string step, int maxMs = 5000)
    {
        var watch = Stopwatch.StartNew();
        while (!done())
        {
            if (watch.ElapsedMilliseconds > maxMs) throw new TimeoutException(step);
            using var slice = new CancellationTokenSource(15);
            Dispatcher.UIThread.MainLoop(slice.Token);
        }
        Console.WriteLine($"PASS {step} ({watch.ElapsedMilliseconds} ms)");
    }

    [STAThread]
    public static void Main(string[] args)
    {
        var app = AppBuilder.Configure<Avalonia.Application>();
        if (args.Contains("--windows")) app.UsePlatformDetect().SetupWithoutStarting();
        else app.UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        Avalonia.Application.Current!.Styles.Add(new FluentTheme());
        Avalonia.Application.Current.Styles.Add(DesktopTheme.InputStyles());
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var data = Directory.CreateTempSubdirectory("slc-entry-");
        var config = new AgentConfig($"http://{server.LocalEndpoint}", "pc01", "test", Data: data.FullName);
        var home = new StudentHomeWindow(config);
        var ready = new TaskCompletionSource<StudentWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var context = new Forms.ApplicationContext();
                using var agent = new StudentWindow(config, home, probingStartup: true);
                agent.StartAgent();
                ready.SetResult(agent);
                Forms.Application.Run(context);
            }
            catch (Exception error) { Console.Error.WriteLine(error); ready.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Wait(() => ready.Task.IsCompleted, "local agent ready", 15000);
        var agent = ready.Task.Result;
        StudentEntryWindow? Entry() => Field<StudentEntryWindow>(home, "entry");
        void Press(bool alternate = false)
        {
            if (args.Contains("--windows")) NativeShortcut(Entry()!, alternate);
            else PressInField(alternate);
        }
        void CheckGuest(string label)
        {
            Wait(() => Entry() is null && home.IsVisible && Field<EntryState>(home, "state") == EntryState.Guest, label);
        }
        void PressInField(bool alternate = false)
        {
            var field = Field<Avalonia.Controls.TextBox>(Entry()!, "number")!;
            field.Focus();
            if (!field.IsFocused) throw new Exception("ID field did not receive focus");
            field.Text = "001";
            field.CaretIndex = 3;
            var key = new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = alternate ? Key.G : Key.F10,
                KeyModifiers = KeyModifiers.Control | (alternate ? KeyModifiers.Shift : KeyModifiers.Alt)
            };
            field.RaiseEvent(key);
            if (!key.Handled) throw new Exception("Shortcut not handled by the ID field");
            field.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = InputElement.KeyUpEvent, Key = key.Key, KeyModifiers = key.KeyModifiers
            });
        }
        try
        {
            home.BringEntry(true);
            Wait(() => Entry() is { IsVisible: true }, "entry available");
            var number = Field<Avalonia.Controls.TextBox>(Entry()!, "number")!;
            var submit = Entry()!.GetVisualDescendants().OfType<Avalonia.Controls.Button>().Single(b => b.IsDefault);
            void Submit() => submit.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            number.Text = "00123";
            using (var unblock = new ManualResetEventSlim())
            {
                using var busy = new ManualResetEventSlim();
                agent.BeginInvoke(() => { busy.Set(); unblock.Wait(18000); });
                try
                {
                    Wait(() => busy.IsSet, "agent busy before login");
                    Submit();
                    if (submit.IsEnabled || number.IsEnabled) throw new Exception("No login guard");
                    Submit();
                    Wait(() => submit.IsEnabled && number.IsEnabled, "ID timeout restores input", 14500);
                }
                finally { unblock.Set(); }
                var flush = agent.InvokeAsync(() => true);
                Wait(() => flush.IsCompleted, "delayed ID requests drained");
                if (server.Pending() || number.Text != "00123") throw new Exception("Expired login ran late or lost input");
            }
            Submit();
            Submit();
            Wait(server.Pending, "retry after timeout");
            using (var conflict = server.AcceptTcpClient())
            {
                var stream = conflict.GetStream();
                Wait(() => stream.DataAvailable, "single login request");
                stream.Write("HTTP/1.1 409 Conflict\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8);
                Wait(() => number.IsEnabled && submit.IsEnabled, "duplicate refused, retry available");
                if (server.Pending() || Field<EntryState>(home, "state") != EntryState.Waiting)
                    throw new Exception("Duplicate submission or incorrect session after conflict");
            }
            Submit();
            Wait(server.Pending, "retry against new server");
            using (var conflict = server.AcceptTcpClient())
            {
                var stream = conflict.GetStream();
                Wait(() => stream.DataAvailable, "named conflict request");
                var detail = System.Text.Encoding.UTF8.GetBytes("""{"stationName":"โต๊ะหน้าห้อง 07"}""");
                stream.Write(System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 409 Conflict\r\nContent-Type: application/json\r\nContent-Length: {detail.Length}\r\nConnection: close\r\n\r\n"));
                stream.Write(detail);
                Wait(() => number.IsEnabled && submit.IsEnabled && Entry()!.GetVisualDescendants()
                    .OfType<Avalonia.Controls.TextBlock>().Any(label => label.IsVisible &&
                        label.Text?.Contains("โต๊ะหน้าห้อง 07") == true), "duplicate warning displays the named station");
            }
            var pending = agent.RequestLogin("00123");
            Wait(server.Pending, "pending login received on loopback");
            using var connection = server.AcceptTcpClient();
            Press();
            CheckGuest("Ctrl+Alt+F10 during pending login");
            Wait(() => pending.IsCompletedSuccessfully, "pending login cancelled");
            agent.RequestSignOut();
            Wait(() => Entry() is { IsVisible: true }, "entry for ID login");
            var login = agent.RequestLogin("00123");
            Wait(server.Pending, "normal login received on loopback");
            using (var normal = server.AcceptTcpClient())
            {
                var stream = normal.GetStream();
                Wait(() => stream.DataAvailable, "login request sent");
                const string json = """{"id":"test-session","user":"00123"}""";
                stream.Write(System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n{json}"));
                Wait(() => login.IsCompletedSuccessfully && Entry() is null &&
                    Field<EntryState>(home, "state") == EntryState.Student, "normal ID login still works");
            }
            var disconnect = agent.InvokeAsync(() =>
            {
                agent.ReviewDisconnectedLogin(true, 0);
                agent.ReviewDisconnectedLogin(false, 8000);
                agent.ReviewDisconnectedLogin(true, 10000);
                agent.ReviewDisconnectedLogin(true, 21999);
                if (Field<StudentSession>(agent, "session") is null) throw new Exception("Short interruption lost login");
                agent.ReviewDisconnectedLogin(true, 22000);
            });
            Wait(() => disconnect.IsCompleted, "simulated terminal disconnect");
            disconnect.GetAwaiter().GetResult();
            Wait(() => Entry() is { IsVisible: true }, "entry reopened after sustained disconnect");
            Wait(server.Pending, "logout sent without waiting for the next pulse");
            using (var signout = server.AcceptTcpClient())
            {
                var stream = signout.GetStream();
                Wait(() => stream.DataAvailable, "logout request received");
                using var reader = new StreamReader(stream);
                if (reader.ReadLine() != "POST /api/station/logout HTTP/1.1") throw new Exception("Expected logout request");
                stream.Write("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8);
            }
            server.Stop();
            Press();
            CheckGuest("Ctrl+Alt+F10 offline");
            agent.RequestSignOut();
            Wait(() => Entry() is { IsVisible: true }, "entry reopened offline");
            using var release = new ManualResetEventSlim();
            using var started = new ManualResetEventSlim();
            using var drained = new ManualResetEventSlim();
            agent.BeginInvoke(() => { started.Set(); release.Wait(8000); });
            try
            {
                Wait(() => started.IsSet, "busy agent");
                Press();
                Wait(() => Field<string>(Entry()!, "guestPhase") == "agent_queue", "shortcut received");
                Wait(() => Field<CancellationTokenSource>(Entry()!, "guestAttempt") == null, "timeout releases shortcut", 4600);
            }
            finally { release.Set(); }
            agent.BeginInvoke(() => drained.Set());
            Wait(() => drained.IsSet, "agent queue drained");
            if (Entry() is not { IsVisible: true } || Field<EntryState>(home, "state") != EntryState.Waiting)
                throw new Exception("Delayed shortcut changed login after timeout");
            Press();
            CheckGuest("retry after timeout");
            agent.RequestSignOut();
            Wait(() => Entry() is { IsVisible: true }, "entry for focused field");
            agent.BeginInvoke(() => agent.RestoreIdentity((null, false, true)));
            PressInField();
            Wait(() => Field<CancellationTokenSource>(Entry()!, "guestAttempt") == null, "shortcut refused on locked desktop");
            if (Entry() is not { IsVisible: true }) throw new Exception("Locked desktop accepted the shortcut");
            agent.BeginInvoke(() => agent.RestoreIdentity((null, false, false)));
            // Simulate the UI being stuck before it can paint any pending message.
            PressInField();
            var stalled = Field<CancellationTokenSource>(Entry()!, "guestAttempt")!;
            if (!stalled.Token.WaitHandle.WaitOne(4300)) throw new Exception("Timeout required a running UI");
            Wait(() => Field<CancellationTokenSource>(Entry()!, "guestAttempt") == null, "stale key discarded after UI stall");
            if (Entry() is not { IsVisible: true } || Field<Avalonia.Controls.TextBox>(Entry()!, "number")!.Text != "001")
                throw new Exception("UI stall lost the login field");
            Press(true);
            CheckGuest("Ctrl+Shift+G on focused ID field");
            var count = agent.InvokeAsync(() => Field<Outbox>(agent, "outbox")!.Read().Count(row => row.Type == "guest_login"));
            Wait(() => count.IsCompleted, "guest log read");
            if (count.Result != 4) throw new Exception($"Expected four guest entries, got {count.Result}");
            Console.WriteLine("PASS no duplicate or late guest logins");
        }
        finally
        {
            agent.BeginInvoke(() => { agent.StopAgent(); Forms.Application.ExitThread(); });
            if (thread.Join(4000))
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                data.Delete(true);
            }
        }
    }
}
