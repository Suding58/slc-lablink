using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Classroom.Client;
using Classroom.Desktop;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private async Task OpenScreenNotices()
    {
        if (api is not { Token: not null } service) return;
        var destinations = desks.ToArray();
        var kinds = Enum.GetValues<ScreenNoticeKind>();
        var target = new ComboBox
        {
            ItemsSource = new[] { "เครื่องพร้อมใช้ทั้งหมด" }.Concat(destinations.Select(desk => desk.Name)).ToArray(),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };
        var targetIndex = Array.FindIndex(destinations, desk => desk.Id == chatDevice);
        target.SelectedIndex = targetIndex + 1;
        var kind = new ComboBox
        {
            ItemsSource = kinds.Select(item => item.Label()).ToArray(), SelectedIndex = 0,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };
        var title = theme.Input("หัวข้อ", "ใช้ชื่อประเภทเป็นหัวข้อเมื่อเว้นว่าง");
        title.MaxLength = ScreenNoticePresentation.MaxTitle;
        var message = theme.Input("ข้อความบนหน้าจอ", "พิมพ์ข้อความถึงผู้ใช้");
        message.MaxLength = ScreenNoticePresentation.MaxMessage;
        message.AcceptsReturn = true;
        message.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        message.Height = 92;
        var behaviour = theme.Text("", 13, theme.Muted);
        var send = theme.Action("ส่งขึ้นหน้าจอ", "bell", true);
        var cancel = theme.Action("ยกเลิกข้อความที่เลือก", "close-circle");
        var close = theme.Action("ปิด", "close-circle");
        var feedback = theme.Text("", 13, theme.Warn);
        var historyCaption = theme.Text("ผลข้อความรายเครื่อง", 17, bold: true);
        var history = new ComboBox { PlaceholderText = "ยังไม่มีข้อความที่ส่ง", MaxDropDownHeight = 280,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        var results = new ListBox
        {
            MinHeight = 45, MaxHeight = 130, Background = Paint("Transparent"),
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<NoticeResultRow>((item, _) =>
                item is null ? null : Row(8, DeviceMark(item.Online), theme.Text(item.Device, 14, bold: true),
                    item.Displayed is { } shown ? Column(1, theme.Text(item.Status, 14, item.Color), theme.Text(shown, 12, theme.Muted))
                        : theme.Text(item.Status, 14, item.Color)))
        };
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 };
        Put(fields, Column(4, theme.Text("ส่งถึง"), target), 0);
        Put(fields, Column(4, theme.Text("ประเภท"), kind), 1);
        var compose = theme.GlassCard(Column(8, fields, Column(4, theme.Text("หัวข้อ"), title),
            Column(4, theme.Text("ข้อความ"), message), behaviour, send), 14, new Thickness(13));
        var report = theme.GlassCard(Column(7, historyCaption, history, results, cancel), 14, new Thickness(13));
        var dialog = Dialog("แจ้งเตือนบนจอ", new ScrollViewer
        {
            Content = Column(10, theme.Text("แจ้งเตือนบนจอ", 24, bold: true), compose, report, feedback, close),
            MaxHeight = 650
        });
        dialog.Width = 612;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.3) };
        ScreenNoticeBatch[] recent = [];
        NoticeResultRow[] displayed = [];
        bool reading = false;
        bool changing = false;
        bool acting = false;
        Guid? preferred = null;

        ScreenNoticeBatch? Selected() => history.SelectedIndex is var index && index >= 0 && index < recent.Length ? recent[index] : null;

        void Render()
        {
            var index = Math.Max(0, kind.SelectedIndex);
            behaviour.Text = kinds[index] switch
            {
                ScreenNoticeKind.Announcement => "แสดง 8 วินาทีแล้วปิดเอง",
                ScreenNoticeKind.Warning => "แสดง 15 วินาที ผู้ใช้ปิดก่อนได้",
                _ => "แสดงจนผู้ใช้กดรับทราบหรือผู้ดูแลยกเลิก"
            };
            send.IsEnabled = !acting && destinations.Length > 0 && target.SelectedIndex >= 0 &&
                !string.IsNullOrWhiteSpace(message.Text);
            var batch = Selected();
            cancel.IsEnabled = !acting && batch?.Targets.Any(item => item.Stage is ScreenNoticeStage.Waiting or ScreenNoticeStage.Displayed) == true;
            var online = desks.ToDictionary(desk => desk.Id);
            var rows = batch?.Targets.Select(item =>
            {
                var desk = online.GetValueOrDefault(item.Device);
                var connected = desk?.Online == true;
                var (label, tone) = item.Stage switch
                {
                    ScreenNoticeStage.Displayed => ("แสดงบนเครื่องแล้ว", theme.Success),
                    ScreenNoticeStage.Acknowledged => ("ผู้ใช้กดรับทราบแล้ว", theme.Success),
                    ScreenNoticeStage.Dismissed => ("แสดงแล้ว · ผู้ใช้ปิด", theme.Muted),
                    ScreenNoticeStage.Finished => ("สิ้นสุดการแสดงแล้ว", theme.Muted),
                    ScreenNoticeStage.Cancelled => ("ยกเลิกแล้ว", theme.Muted),
                    ScreenNoticeStage.Expired => ("หมดเวลาก่อนแสดง", theme.Warn),
                    _ when !connected => ("ออฟไลน์ · รอแสดง", theme.Muted),
                    _ when desk?.ScreenNotices != true => ("รออัปเดตโปรแกรมเครื่องผู้ใช้", theme.Warn),
                    _ => ("รอแสดงบนเครื่อง", theme.Muted)
                };
                var shown = item.DisplayedAt is { } time
                    ? $"แสดงบนเครื่องแล้ว {time.ToLocalTime():HH:mm:ss}" : null;
                return new NoticeResultRow(desk?.Name ?? item.Device.ToUpperInvariant(), connected, label, tone, shown);
            }).ToArray() ?? [];
            if (!displayed.SequenceEqual(rows))
            {
                displayed = rows;
                results.ItemsSource = rows;
            }
        }

        async Task Read()
        {
            if (reading || !dialog.IsVisible) return;
            reading = true;
            try
            {
                var next = (await service.Get<ScreenNoticeBatch[]>("api/teacher/screen-notices", lifetime.Token))
                    .OrderByDescending(batch => batch.SentAt).ToArray();
                if (!dialog.IsVisible) return;
                var selected = preferred ?? Selected()?.Notice.Id;
                var same = recent.Select(batch => batch.Notice.Id).SequenceEqual(next.Select(batch => batch.Notice.Id));
                recent = next;
                changing = true;
                try
                {
                    if (!same) history.ItemsSource = next.Select(batch =>
                        $"{batch.SentAt.ToLocalTime():HH:mm} · {batch.Notice.Kind.Label()} · {batch.Notice.Title}").ToArray();
                    if (!same || preferred is not null)
                    {
                        var index = Array.FindIndex(next, batch => batch.Notice.Id == selected);
                        history.SelectedIndex = index >= 0 ? index : next.Length > 0 ? 0 : -1;
                    }
                    preferred = null;
                }
                finally { changing = false; }
                Render();
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
            { feedback.Text = "อัปเดตเครื่องผู้ดูแลเพื่อใช้ข้อความบนหน้าจอ"; }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
            { if (dialog.IsVisible) feedback.Text = "อ่านสถานะข้อความไม่สำเร็จ"; }
            finally { reading = false; }
        }

        async Task Act(Func<Task> request)
        {
            if (acting || !dialog.IsVisible) return;
            acting = true;
            Render();
            try { await request(); }
            catch (HttpRequestException error)
            {
                feedback.Text = error.StatusCode switch
                {
                    HttpStatusCode.NotFound => "อัปเดตเครื่องผู้ดูแลหรือเลือกข้อความใหม่",
                    HttpStatusCode.Conflict => "ยังไม่มีเครื่องที่จับคู่สำหรับรายการนี้",
                    HttpStatusCode.TooManyRequests => "มีข้อความค้างอยู่หลายรายการ กรุณายกเลิกรายการเดิมก่อน",
                    _ => "ส่งคำขอไม่สำเร็จ ตรวจข้อความและการเชื่อมต่อ"
                };
            }
            catch (OperationCanceledException) { feedback.Text = "การส่งคำขอหมดเวลา"; }
            finally { acting = false; Render(); }
            await Read();
        }

        send.Click += async (_, _) =>
        {
            if (target.SelectedIndex < 0 || kind.SelectedIndex < 0 || string.IsNullOrWhiteSpace(message.Text)) return;
            var all = target.SelectedIndex == 0;
            var request = new ScreenNoticeRequest(kinds[kind.SelectedIndex], title.Text, message.Text,
                all ? destinations.Where(desk => desk.ServiceIssue is null).Select(desk => desk.Id).ToArray() :
                    [destinations[target.SelectedIndex - 1].Id]);
            if (request.Devices is not { Length: > 0 }) { feedback.Text = "ไม่มีเครื่องพร้อมใช้ในรายการ"; return; }
            await Act(async () =>
            {
                var sent = await service.Post<ScreenNoticeBatch>("api/teacher/screen-notices", request, lifetime.Token);
                preferred = sent.Notice.Id;
                title.Text = message.Text = "";
                feedback.Text = $"ส่งคำสั่งไป {sent.Targets.Length} เครื่อง · ดูผลด้านล่าง";
            });
        };
        cancel.Click += async (_, _) =>
        {
            if (Selected() is not { } batch) return;
            await Act(async () =>
            {
                await service.Post($"api/teacher/screen-notices/{batch.Notice.Id}/cancel", new { }, lifetime.Token);
                feedback.Text = "ยกเลิกข้อความแล้ว";
            });
        };
        target.SelectionChanged += (_, _) => Render();
        kind.SelectionChanged += (_, _) => Render();
        history.SelectionChanged += (_, _) => { if (!changing) Render(); };
        message.TextChanged += (_, _) => Render();
        close.Click += (_, _) => dialog.Close();
        timer.Tick += async (_, _) => await Read();
        dialog.Opened += async (_, _) => { timer.Start(); await Read(); };
        dialog.Closed += (_, _) => timer.Stop();
        Render();
        await dialog.ShowDialog(this);
    }

    private sealed record NoticeResultRow(string Device, bool Online, string Status, string Color, string? Displayed);
}
