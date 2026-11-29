namespace Classroom.Client;

public enum ScreenNoticeKind
{
    Announcement, Warning, Task, Urgent
}

public enum ScreenNoticeStage
{
    Waiting, Displayed, Acknowledged, Dismissed, Finished, Cancelled, Expired
}

public sealed record ScreenNotice(Guid Id, ScreenNoticeKind Kind, string Title, string Message);
public sealed record ScreenNoticeRequest(ScreenNoticeKind Kind, string? Title, string? Message, string[]? Devices, bool All = false);
public sealed record ScreenNoticeReceipt(Guid Id, ScreenNoticeStage Stage);
public sealed record ScreenNoticeTarget(string Device, ScreenNoticeStage Stage, DateTimeOffset? DisplayedAt);
public sealed record ScreenNoticeBatch(ScreenNotice Notice, DateTimeOffset SentAt, ScreenNoticeTarget[] Targets);

public static class ScreenNoticePresentation
{
    public const int MaxTitle = 72;
    public const int MaxMessage = 600;

    public static string Label(this ScreenNoticeKind kind) => kind switch
    {
        ScreenNoticeKind.Warning => "เตือน",
        ScreenNoticeKind.Task => "สิ่งที่ต้องทำ",
        ScreenNoticeKind.Urgent => "เร่งด่วน",
        _ => "ประกาศ"
    };

    public static string Glyph(this ScreenNoticeKind kind) => kind switch
    {
        ScreenNoticeKind.Warning => "bell",
        ScreenNoticeKind.Task => "list-check",
        ScreenNoticeKind.Urgent => "shield-check",
        _ => "volume-loud"
    };

    public static int? Seconds(this ScreenNoticeKind kind) => kind switch
    {
        ScreenNoticeKind.Announcement => 8,
        ScreenNoticeKind.Warning => 15,
        _ => null
    };
}
