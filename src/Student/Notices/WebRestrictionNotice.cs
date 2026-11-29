using Classroom.Client;

namespace Classroom.Student;

internal sealed class WebRestrictionNotice
{
    private RestrictionNotice? banner;

    public void Update(string? process, AccessMode mode)
    {
        var browser = process?.ToLowerInvariant();
        var supported = browser is "msedge" or "chrome" or "firefox" ||
            (mode == AccessMode.BlockAll && browser is "brave" or "vivaldi" or "opera");
        if (!supported || mode == AccessMode.Open)
        {
            Hide();
            return;
        }

        var (title, detail) = mode switch
        {
            AccessMode.BlockAll => ("ไม่อนุญาตให้เข้าเว็บไซต์", "ผู้ดูแลบล็อกการเข้าเว็บไซต์ทั้งหมดบนเครื่องนี้"),
            AccessMode.AllowOnly => ("อนุญาตเฉพาะบางเว็บไซต์", "เปิดได้เฉพาะเว็บที่ผู้ดูแลอนุญาต"),
            AccessMode.BlockListed => ("มีเว็บไซต์ที่ถูกบล็อก", "เว็บในรายการบล็อกจะเปิดไม่ได้"),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        var bounds = RestrictionNotice.BannerBounds(ForegroundEvents.CurrentScreen().WorkingArea, bottom: true);
        if (banner?.Text == title && banner.Bounds == bounds) return;

        Hide();
        banner = new RestrictionNotice(title, detail, ["global", "lock-keyhole"], bounds, warning: true);
        banner.Show();
    }

    public void Hide()
    {
        banner?.Dispose();
        banner = null;
    }
}
