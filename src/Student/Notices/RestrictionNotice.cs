using System.Drawing.Drawing2D;

namespace Classroom.Student;

internal sealed class RestrictionNotice : StatusBadge
{
    private static readonly Color Navy = Color.FromArgb(13, 25, 46);
    private static readonly Color Slate = Color.FromArgb(26, 47, 79);
    private static readonly Color Pale = Color.FromArgb(217, 229, 248);
    private static readonly Color Blue = Color.FromArgb(156, 201, 255);
    private static readonly Color Amber = Color.FromArgb(255, 207, 136);
    private readonly string detail;
    private readonly bool fullScreen;
    private readonly Color accent;
    private readonly Bitmap[] glyphs;
    private readonly Font titleFont;
    private readonly Font detailFont;

    public RestrictionNotice(string title, string detail, string[] icons, Rectangle bounds,
        bool fullScreen = false, bool warning = false)
    {
        this.detail = detail;
        this.fullScreen = fullScreen;
        accent = warning ? Amber : Blue;
        glyphs = icons.Select(icon => StudentBrand.Glyph(icon, accent, 80)).ToArray();
        titleFont = new Font("Segoe UI", fullScreen ? 25 : 13, FontStyle.Bold);
        detailFont = new Font("Segoe UI", fullScreen ? 13 : 10);

        Text = AccessibleName = title;
        AccessibleDescription = detail;
        FormBorderStyle = FormBorderStyle.None;
        ControlBox = false;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = bounds.Size;
        Bounds = bounds;
        BackColor = Navy;
        DoubleBuffered = true;
        if (!fullScreen)
        {
            using var outline = Rounded(ClientRectangle, 18);
            Region = new Region(outline);
        }
    }

    public static Rectangle BannerBounds(Rectangle area, bool bottom = false)
    {
        const int margin = 14;
        int width = Math.Min(490, Math.Max(1, area.Width - 2 * margin));
        int height = Math.Min(82, Math.Max(1, area.Height - 2 * margin));
        return new Rectangle(area.Left + (area.Width - width) / 2,
            bottom ? area.Bottom - height - margin : area.Top + margin, width, height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var canvas = e.Graphics;
        canvas.SmoothingMode = SmoothingMode.AntiAlias;
        canvas.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var area = ClientRectangle;
        if (area.Width < 60 || area.Height < 50) return;
        using var background = new LinearGradientBrush(area, fullScreen ? Color.FromArgb(8, 17, 34) : Slate,
            fullScreen ? Color.FromArgb(27, 54, 97) : Navy, 40f);
        canvas.FillRectangle(background, area);
        if (fullScreen) DrawFullScreen(canvas, area);
        else DrawBanner(canvas, area);
    }

    private void DrawFullScreen(Graphics canvas, Rectangle area)
    {
        var width = Math.Min(580, area.Width - 40);
        var height = Math.Min(270, area.Height - 36);
        if (width < 120 || height < 130) return;
        var card = new Rectangle((area.Width - width) / 2, (area.Height - height) / 2, width, height);
        DrawSurface(canvas, card, 28, Slate, Color.FromArgb(87, accent));
        int iconSize = Math.Min(78, height / 3);
        DrawIcons(canvas, card.X + (card.Width - iconSize) / 2, card.Y + height / 8, iconSize);
        int textTop = card.Y + height / 8 + iconSize + 8;
        int textHeight = card.Bottom - textTop - 12;
        var title = new Rectangle(card.X + 12, textTop, card.Width - 24, textHeight / 2);
        var body = new Rectangle(title.X, title.Bottom, title.Width, textHeight - title.Height);
        DrawText(canvas, title, body, TextFormatFlags.HorizontalCenter);
    }

    private void DrawBanner(Graphics canvas, Rectangle area)
    {
        DrawSurface(canvas, Rectangle.Inflate(area, -1, -1), 17, null, Color.FromArgb(104, accent));
        int size = glyphs.Length == 1 ? 44 : 34;
        int iconsWidth = glyphs.Length * (size + 4) - 4;
        DrawIcons(canvas, 12, (area.Height - size) / 2, size);
        int x = 12 + iconsWidth + 12;
        if (area.Right - x <= 12) return;
        var title = new Rectangle(x, 8, area.Right - x - 12, area.Height / 2 - 8);
        var body = new Rectangle(x, title.Bottom, title.Width, area.Height - title.Bottom - 7);
        DrawText(canvas, title, body, TextFormatFlags.Left);
    }

    private void DrawText(Graphics canvas, Rectangle title, Rectangle body, TextFormatFlags alignment)
    {
        const TextFormatFlags flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(canvas, Text, titleFont, title, Color.White, flags | alignment);
        TextRenderer.DrawText(canvas, detail, detailFont, body, Pale, flags | alignment);
    }

    private void DrawIcons(Graphics canvas, int x, int y, int size)
    {
        int inset = Math.Max(6, size / 5);
        foreach (var glyph in glyphs)
        {
            DrawSurface(canvas, new Rectangle(x, y, size, size), size / 3,
                Color.FromArgb(33, accent), Color.FromArgb(82, accent));
            canvas.DrawImage(glyph, new Rectangle(x + inset, y + inset, size - 2 * inset, size - 2 * inset));
            x += size + 4;
        }
    }

    private static void DrawSurface(Graphics canvas, Rectangle bounds, int corner, Color? fill, Color outline)
    {
        using var path = Rounded(bounds, corner);
        if (fill is { } color)
        {
            using var brush = new SolidBrush(color);
            canvas.FillPath(brush, path);
        }
        using var pen = new Pen(outline);
        canvas.DrawPath(pen, path);
    }

    internal static GraphicsPath Rounded(Rectangle bounds, int radius)
    {
        int diameter = Math.Max(1, Math.Min(2 * radius, Math.Min(bounds.Width, bounds.Height)));
        var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        foreach (var glyph in glyphs) glyph.Dispose();
        titleFont.Dispose();
        detailFont.Dispose();
    }
}
