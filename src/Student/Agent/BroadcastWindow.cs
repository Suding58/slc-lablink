using System.Runtime.InteropServices;
using Classroom.Client;
using Classroom.Desktop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Classroom.Student;

internal sealed class BroadcastWindow : Form
{
    private const int NoCloseSystemMenu = 0x0200;
    private static readonly Color Background = Color.FromArgb(16, 22, 24);
    private readonly ClassroomApi api;
    private readonly string? certificateSha256;
    private readonly string videoCache;
    private readonly System.Windows.Forms.Timer watchdog = new() { Interval = 500 };
    private readonly CancellationTokenSource lifetime = new();
    private WebView2? web;
    private long startedAt;
    private long retryAt;
    private long lastFrame;
    private bool reportsFrames;
    private bool hasShownFrame;
    private bool readingFrame;
    private bool nativeFallback;
    private bool readFailed;
    private int revision;
    private readonly Label playbackError = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = Color.White, BackColor = Background, Visible = false
    };
    private readonly PictureBox stillImage = new()
    {
        Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Background,
        Visible = true, TabStop = false
    };
    private PlayerBridge? bridge;
    private MediaTicket? latest;
    private Guid? requestedSnapshot;
    public Guid? DisplayedSnapshot { get; private set; }
    private bool fullScreen;
    private bool ending;
    private Rectangle windowedBounds;
    private FormWindowState windowedState;

    public BroadcastWindow(ClassroomApi api, string? certificateSha256, string videoCache)
    {
        this.api = api;
        this.certificateSha256 = certificateSha256;
        this.videoCache = videoCache;
        Text = "หน้าจอผู้ดูแล";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(400, 260);
        ClientSize = new Size(960, 570);
        BackColor = Background;
        Controls.Add(playbackError);
        Controls.Add(stillImage);
        watchdog.Tick += (_, _) => CheckPlayback();
        Shown += (_, _) =>
        {
            if (fullScreen) CoverDisplay();
            watchdog.Start();
            if (requestedSnapshot is null) _ = StartPlayer();
        };
    }

    private async Task StartPlayer()
    {
        startedAt = Environment.TickCount64;
        retryAt = lastFrame = 0;
        reportsFrames = false;
        bridge = null;
        var previous = web;
        web = null;
        WebView2? view = null;
        try
        {
            previous?.Dispose();
            view = web = new WebView2
            {
                Dock = DockStyle.Fill, TabStop = false, AllowExternalDrop = false, DefaultBackgroundColor = Background
            };
            Controls.Add(view);
            view.SendToBack();
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: videoCache);
            if (ending || web != view) return;
            await view.EnsureCoreWebView2Async(environment);
            if (ending || web != view) return;
            var core = view.CoreWebView2;
            core.Settings.IsBuiltInErrorPageEnabled = false;
            core.ProcessFailed += (_, e) =>
            {
                if (web == view) RetryPlayer(e.ProcessFailedKind.ToString());
            };
            core.NavigationCompleted += (_, e) =>
            {
                if (web == view && (!e.IsSuccess || e.HttpStatusCode >= 400))
                    RetryPlayer($"navigation {e.HttpStatusCode} {e.WebErrorStatus}");
            };
            bridge = new PlayerBridge(core, api.Origin, certificateSha256, expanded: true, presentation: true);
            bridge.MessageReceived += message =>
            {
                if (ending || web != view || requestedSnapshot is not null || latest is null ||
                    message.Id != "teacher" || message.Kind is not ("state" or "frame")) return;
                if (message.State is not ("live" or "fallback"))
                {
                    if (lastFrame != 0) startedAt = Environment.TickCount64;
                    lastFrame = 0;
                    return;
                }
                reportsFrames |= message.Kind == "frame";
                hasShownFrame = true;
                lastFrame = Environment.TickCount64;
                retryAt = 0;
                playbackError.Visible = false;
                if (nativeFallback) Program.Journal.Write("broadcast_player_restored", reason: message.State);
                nativeFallback = false;
                ClearSnapshot();
            };
            UpdateFeed();
        }
        catch (Exception error)
        {
            if (web == view) RetryPlayer("initialization", error);
        }
    }

    private void RetryPlayer(string reason, Exception? error = null)
    {
        if (ending || retryAt != 0) return;
        // Recreate outside WebView2 callbacks. Keep any available still until a new frame arrives.
        retryAt = Environment.TickCount64 + 2500;
        lastFrame = 0;
        stillImage.Visible = true;
        Program.Journal.Write("broadcast_player_retry", error: error, reason: reason);
    }

    private void CheckPlayback()
    {
        if (ending || requestedSnapshot is not null || WindowState == FormWindowState.Minimized) return;
        var now = Environment.TickCount64;
        if (retryAt == 0 ? web is null : now >= retryAt) _ = StartPlayer();
        if (retryAt == 0 && bridge?.IsReady != true && now - startedAt > 10000) RetryPlayer("ready_timeout");
        if (latest is not { } ticket || readingFrame) return;
        // Older servers only send a state change. Do not time out a healthy legacy stream.
        if (lastFrame != 0 && (!reportsFrames || now - lastFrame < 3500)) return;
        if (!nativeFallback && retryAt == 0 && now - startedAt < (bridge?.IsReady == true ? 3500 : 1000)) return;
        _ = ReadBackup(ticket, revision);
    }

    private async Task ReadBackup(MediaTicket ticket, int expectedRevision)
    {
        readingFrame = true;
        try
        {
            var bytes = await api.ReadBroadcastFrame(ticket, lifetime.Token);
            if (ending || expectedRevision != revision || requestedSnapshot is not null ||
                lastFrame != 0 && Environment.TickCount64 - lastFrame < 3500) return;
            if (bytes is null)
            {
                if (!hasShownFrame && Environment.TickCount64 - startedAt > 7500)
                    ShowPlaybackError("ยังไม่ได้รับภาพจากผู้ดูแล · กำลังลองใหม่");
                return;
            }
            using var stream = new MemoryStream(bytes, writable: false);
            DisplayImage(stream, null);
            if (!nativeFallback) Program.Journal.Write("broadcast_native_fallback");
            nativeFallback = true;
            readFailed = false;
            if (bridge?.IsReady == true && Environment.TickCount64 - Math.Max(startedAt, lastFrame) > 10000)
                RetryPlayer("frame_timeout");
        }
        catch (Exception error)
        {
            if (ending || expectedRevision != revision || readFailed) return;
            readFailed = true;
            Program.Journal.Write("broadcast_fallback_failed", error: error);
        }
        finally { readingFrame = false; }
    }

    public void SetTicket(MediaTicket ticket)
    {
        latest = ticket;
        UpdateFeed();
    }

    public void SetSnapshot(Guid? id)
    {
        if (requestedSnapshot == id) return;
        revision++;
        lastFrame = 0;
        startedAt = Environment.TickCount64;
        nativeFallback = false;
        requestedSnapshot = id;
        latest = null;
    }

    public void ShowSnapshot(Guid id, Stream stream)
    {
        if (requestedSnapshot != id) return;
        DisplayImage(stream, id);
        UpdateFeed();
    }

    private void DisplayImage(Stream stream, Guid? id)
    {
        using var decoded = Image.FromStream(stream);
        var next = new Bitmap(decoded);
        var previous = stillImage.Image;
        stillImage.Image = next;
        previous?.Dispose();
        DisplayedSnapshot = id;
        playbackError.Visible = false;
        stillImage.Visible = true;
        stillImage.BringToFront();
    }

    private void ClearSnapshot()
    {
        stillImage.Visible = false;
        if (stillImage.Image is null) return;
        var previous = stillImage.Image;
        stillImage.Image = null;
        previous?.Dispose();
        DisplayedSnapshot = null;
    }

    private void UpdateFeed()
    {
        if (ending || retryAt != 0 || bridge is null) return;
        try
        {
            if (latest is { } ticket) bridge.SetFeeds([new("teacher", "ภาพสดจากผู้ดูแล", ticket.Path, ticket.Token, true)]);
            else bridge.SetFeeds([]);
        }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            RetryPlayer("feed", error);
        }
    }

    private void ShowPlaybackError(string message)
    {
        if (IsDisposed || ending || stillImage.Image is not null) return;
        playbackError.Text = message;
        playbackError.Visible = true;
        playbackError.BringToFront();
    }

    private void CoverDisplay()
    {
        var bounds = (Screen.PrimaryScreen ?? Screen.FromControl(this)).Bounds;
        if (Bounds != bounds) Bounds = bounds;
    }

    public void SetPresentation(bool showFullScreen)
    {
        if (fullScreen == showFullScreen)
        {
            if (fullScreen) CoverDisplay();
            return;
        }
        var wasVisible = Visible;
        fullScreen = showFullScreen;
        if (fullScreen)
        {
            windowedState = WindowState;
            windowedBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            if (!wasVisible)
            {
                var area = (Screen.PrimaryScreen ?? Screen.FromControl(this)).WorkingArea;
                windowedBounds.Size = new Size(Math.Min(windowedBounds.Width, area.Width),
                    Math.Min(windowedBounds.Height, area.Height));
                windowedBounds.Location = new Point(area.Left + (area.Width - windowedBounds.Width) / 2,
                    area.Top + (area.Height - windowedBounds.Height) / 2);
            }
            StartPosition = FormStartPosition.Manual;
            WindowState = FormWindowState.Normal;
            ControlBox = false;
            MinimizeBox = false;
            MaximizeBox = false;
            FormBorderStyle = FormBorderStyle.None;
            TopMost = true;
            CoverDisplay();
        }
        else
        {
            TopMost = false;
            FormBorderStyle = FormBorderStyle.Sizable;
            ControlBox = true;
            MinimizeBox = true;
            MaximizeBox = true;
            Bounds = windowedBounds;
            WindowState = windowedState;
        }
        if (wasVisible && !Visible) Show();
        if (wasVisible && fullScreen) Activate();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ClassStyle |= NoCloseSystemMenu;
            return parameters;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && !ending) e.Cancel = true;
        base.OnFormClosing(e);
    }

    public void EndBroadcast()
    {
        ending = true;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            ending = true;
            watchdog.Dispose();
            lifetime.Cancel();
            lifetime.Dispose();
            ClearSnapshot();
        }
        base.Dispose(disposing);
    }
}
