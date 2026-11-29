using System.Drawing.Drawing2D;
using Classroom.Client;

namespace Classroom.Student;

internal sealed class RestrictedApplicationWindow : Form
{
    private static readonly Color Navy = Color.FromArgb(17, 30, 53);
    private static readonly Color Ink = Color.FromArgb(19, 40, 76);
    private static readonly Color Muted = Color.FromArgb(66, 87, 120);
    private static readonly Color Accent = Color.FromArgb(49, 91, 217);
    private static readonly Font HeadlineFont = new("Segoe UI", 23, FontStyle.Bold);
    private static readonly Font BrandFont = new("Segoe UI", 11, FontStyle.Bold);
    private static readonly Font BodyFont = new("Segoe UI", 12);
    private readonly Bitmap badge;

    public RestrictedApplicationWindow(string application, Screen screen, Action returnHome)
    {
        Text = "แอปถูกจำกัด";
        AccessibleName = "แอปนี้ถูกจำกัด";
        Tag = application;
        Icon = StudentBrand.WindowIcon;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        Bounds = screen.Bounds;
        BackColor = Navy;

        int width = Math.Min(550, Math.Max(270, screen.Bounds.Width - 52));
        const int inset = 26;
        int contentWidth = width - inset * 2;
        var frame = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 1 };
        frame.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        frame.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var card = new TableLayoutPanel
        {
            AccessibleName = "ข้อจำกัดการใช้แอป", Anchor = AnchorStyles.None, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 6,
            Padding = new Padding(inset), BackColor = Color.FromArgb(248, 251, 255)
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, contentWidth));
        card.SizeChanged += (_, _) => Round(card);

        badge = StudentBrand.WindowIcon.ToBitmap();
        card.Controls.Add(new PictureBox
        {
            Image = badge, SizeMode = PictureBoxSizeMode.CenterImage, Size = new Size(68, 60),
            Anchor = AnchorStyles.None, BackColor = Color.FromArgb(223, 235, 255), Margin = new Padding(0, 1, 0, 10)
        }, 0, 0);
        card.Controls.Add(TextLine(ProductIdentity.Name, BrandFont, Accent, contentWidth, 5), 0, 1);
        card.Controls.Add(TextLine("แอปนี้ถูกจำกัด", HeadlineFont, Ink, contentWidth, 8), 0, 2);
        card.Controls.Add(TextLine(application, BodyFont, Ink, contentWidth, 7), 0, 3);
        card.Controls.Add(TextLine("ติดต่อผู้ดูแลหากจำเป็นต้องใช้แอปนี้", BodyFont, Muted, contentWidth, 19), 0, 4);
        var back = new Button
        {
            Text = "กลับ SLC LabLink", AccessibleName = "กลับ SLC LabLink", Font = BrandFont, AutoSize = true,
            Anchor = AnchorStyles.None, Padding = new Padding(16, 6, 16, 6), Margin = Padding.Empty,
            MinimumSize = new Size(148, 42), FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White
        };
        back.FlatAppearance.BorderSize = 0;
        back.Click += (_, _) => returnHome();
        card.Controls.Add(back, 0, 5);
        AcceptButton = back;
        frame.Controls.Add(card);
        Controls.Add(frame);
    }

    private static Label TextLine(string text, Font font, Color ink, int width, int gap) => new()
    {
        Text = text, Font = font, ForeColor = ink, AutoSize = true, TextAlign = ContentAlignment.MiddleCenter,
        Anchor = AnchorStyles.None, MaximumSize = new Size(width, 0), Margin = new Padding(0, 0, 0, gap)
    };

    private static void Round(Control control)
    {
        const int corner = 44;
        var width = control.ClientSize.Width;
        var height = control.ClientSize.Height;
        if (width < corner || height < corner) return;
        using var outline = new GraphicsPath();
        outline.AddArc(0, 0, corner, corner, 180, 90);
        outline.AddArc(width - corner, 0, corner, corner, 270, 90);
        outline.AddArc(width - corner, height - corner, corner, corner, 0, 90);
        outline.AddArc(0, height - corner, corner, corner, 90, 90);
        outline.CloseFigure();
        var previous = control.Region;
        control.Region = new Region(outline);
        previous?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) badge.Dispose();
    }
}
