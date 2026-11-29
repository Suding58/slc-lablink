using System.Net;
using Classroom.Client;

namespace Classroom.Student;

internal sealed class ScreenNoticeDisplay(ClassroomApi api)
{
    private readonly Dictionary<Guid, ScreenNoticeStage> receipts = [];
    private readonly Queue<Guid> completed = new();
    private ScreenNoticeCard? card;
    private bool sending;

    public void Update(ScreenNotice? notice, bool allow)
    {
        if (!allow || notice is null || completed.Contains(notice.Id))
        {
            Hide();
            return;
        }
        if (card?.NoticeId == notice.Id) return;
        Hide();
        ScreenNoticeCard? next = null;
        next = new ScreenNoticeCard(notice, ForegroundEvents.CurrentScreen().WorkingArea, stage =>
        {
            if (card != next) return;
            receipts[notice.Id] = stage;
            if (stage == ScreenNoticeStage.Displayed) return;
            completed.Enqueue(notice.Id);
            if (completed.Count > 100) completed.Dequeue();
            Hide();
        });
        card = next;
        next.Show();
    }

    public void Hide()
    {
        var previous = card;
        card = null;
        previous?.Dispose();
    }

    public void Clear()
    {
        Hide();
        receipts.Clear();
        completed.Clear();
    }

    public async Task Flush(CancellationToken stop)
    {
        if (sending || receipts.Count == 0) return;
        sending = true;
        var next = receipts.Take(40).Select(item => new ScreenNoticeReceipt(item.Key, item.Value)).ToArray();
        try
        {
            await api.Post("api/station/screen-notices/report", next, stop);
            foreach (var receipt in next)
                if (receipts.TryGetValue(receipt.Id, out var current) && current == receipt.Stage) receipts.Remove(receipt.Id);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        { receipts.Clear(); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
        finally { sending = false; }
    }
}

internal sealed class ScreenNoticeCard : Form
{
    private static readonly Color Navy = Color.FromArgb(17, 32, 57);
    private static readonly Color Pale = Color.FromArgb(227, 236, 255);
    private readonly Font titleFont = new("Segoe UI", 24, FontStyle.Bold);
    private readonly Font bodyFont = new("Segoe UI", 16);
    private readonly Font smallFont = new("Segoe UI", 11, FontStyle.Bold);
    private readonly Bitmap icon;
    private readonly System.Windows.Forms.Timer? countdown;
    public Guid NoticeId { get; }

    public ScreenNoticeCard(ScreenNotice notice, Rectangle desktop, Action<ScreenNoticeStage> report)
    {
        NoticeId = notice.Id;
        var seconds = notice.Kind.Seconds();
        var ink = notice.Kind switch
        {
            ScreenNoticeKind.Warning => Color.FromArgb(255, 210, 138),
            ScreenNoticeKind.Task => Color.FromArgb(218, 196, 255),
            ScreenNoticeKind.Urgent => Color.FromArgb(255, 170, 170),
            _ => Color.FromArgb(160, 204, 255)
        };
        var width = Math.Min(desktop.Width - 28, Math.Clamp(desktop.Width * 65 / 100, 390, 740));
        var height = Math.Min(desktop.Height - 24, Math.Clamp(desktop.Height * 52 / 100, 280, 448));
        Bounds = new Rectangle(desktop.Left + (desktop.Width - width) / 2, desktop.Top + (desktop.Height - height) / 2, width, height);
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ControlBox = false;
        TopMost = true;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Navy;
        ForeColor = Pale;
        Text = AccessibleName = notice.Title;
        AccessibleDescription = notice.Message;
        using var outline = RestrictionNotice.Rounded(new Rectangle(Point.Empty, new Size(width, height)), 23);
        Region = new Region(outline);

        var surface = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(24, 18, 24, 18)
        };
        surface.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        surface.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        surface.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        surface.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        surface.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var header = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        icon = StudentBrand.Glyph(notice.Kind.Glyph(), ink, 38);
        header.Controls.Add(new PictureBox { Image = icon, Size = new Size(38, 38), SizeMode = PictureBoxSizeMode.CenterImage });
        header.Controls.Add(Line(notice.Kind.Label(), smallFont, ink, width - 110, new Padding(8, 8, 0, 0)));
        surface.Controls.Add(header, 0, 0);
        surface.Controls.Add(Line(notice.Title, titleFont, Color.White, width - 65, new Padding(0, 8, 0, 8)), 0, 1);
        var content = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        content.Controls.Add(Line(notice.Message, bodyFont, Pale, width - 82, Padding.Empty));
        surface.Controls.Add(content, 0, 2);
        if (notice.Kind != ScreenNoticeKind.Announcement)
        {
            var label = notice.Kind == ScreenNoticeKind.Warning ? "ปิด" : "รับทราบ";
            var button = new Button
            {
                Text = label, AccessibleName = label, Font = smallFont, BackColor = ink, ForeColor = Navy,
                MinimumSize = new Size(126, 40), AutoSize = true, FlatStyle = FlatStyle.Flat,
                Anchor = AnchorStyles.Right, Margin = new Padding(0, 10, 0, 0)
            };
            button.FlatAppearance.BorderSize = 0;
            button.Click += (_, _) => report(notice.Kind == ScreenNoticeKind.Warning ? ScreenNoticeStage.Dismissed : ScreenNoticeStage.Acknowledged);
            surface.Controls.Add(button, 0, 3);
        }
        Controls.Add(surface);

        if (seconds is { } duration)
        {
            countdown = new System.Windows.Forms.Timer { Interval = duration * 1000 };
            countdown.Tick += (_, _) => { countdown.Stop(); report(ScreenNoticeStage.Finished); };
        }
        Shown += (_, _) =>
        {
            if (!Visible) return;
            Refresh();
            report(ScreenNoticeStage.Displayed);
            countdown?.Start();
        };
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
    }

    private static Label Line(string text, Font font, Color color, int width, Padding margin) => new()
    {
        Text = text, Font = font, ForeColor = color, UseMnemonic = false, AutoSize = true,
        MaximumSize = new Size(Math.Max(1, width), 0), Margin = margin
    };

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        countdown?.Dispose();
        icon.Dispose();
        titleFont.Dispose();
        bodyFont.Dispose();
        smallFont.Dispose();
    }
}
