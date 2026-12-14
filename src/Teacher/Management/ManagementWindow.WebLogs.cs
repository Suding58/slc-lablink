using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Classroom.Client;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class ManagementWindow
{
    private async void OnReadWebLog(object? sender, RoutedEventArgs e)
    {
        if (Selected() is not [{ Online: true, Management: true } desk]) return;
        var theme = QuickTheme();
        var caption = $"Log การกรองเว็บ · {desk.Name}";
        var hint = theme.Text("กำลังขอ Log จากเครื่องผู้ใช้…", 13, theme.Muted);
        var browser = LogTextBox();
        var firewall = LogTextBox();
        var tabs = new TabControl
        {
            Height = 355,
            ItemsSource = new[]
            {
                new TabItem { Header = "นโยบายเบราว์เซอร์", Content = browser },
                new TabItem { Header = "Windows Firewall", Content = firewall }
            },
            SelectedIndex = 0
        };
        var save = theme.Action("ดาวน์โหลด Log", "download-square", primary: true);
        save.IsEnabled = false;
        var close = theme.Action("ปิด", "close-circle");
        var actions = Row(8, close, save);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var dialog = QuickDialog(theme, caption, Column(12, theme.Text(caption, 23, bold: true), hint, tabs, actions), 660);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        dialog.Closed += (_, _) => stop.Cancel();
        close.Click += (_, _) => dialog.Close();
        WebLogSnapshot? snapshot = null;
        save.Click += async (_, _) =>
        {
            if (snapshot is not { } captured) return;
            save.IsEnabled = false;
            try
            {
                var file = await dialog.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "บันทึก Log การกรองเว็บ",
                    SuggestedFileName = $"SLC-web-log-{desk.Id}-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                    DefaultExtension = "json",
                    FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
                });
                if (file is null) return;
                await using var output = await file.OpenWriteAsync();
                if (output.CanSeek) output.SetLength(0);
                var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    WriteIndented = true, Converters = { new JsonStringEnumConverter() }
                };
                await JsonSerializer.SerializeAsync(output, new
                {
                    station = desk.Id, name = desk.Name, exported = DateTimeOffset.Now, captured.Browser, captured.Firewall
                }, options, stop.Token);
                hint.Text = "บันทึก Log แล้ว";
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            { hint.Text = "บันทึกไฟล์ไม่ได้ ลองเลือกโฟลเดอร์อื่น"; }
            finally { if (!stop.IsCancellationRequested) save.IsEnabled = true; }
        };

        browser.Text = firewall.Text = "กำลังรอเครื่องตอบกลับ…";
        var showing = dialog.ShowDialog(OwnerWindow);
        var route = $"api/teacher/tools/web-log/{Uri.EscapeDataString(desk.Id)}";
        try
        {
            var started = Stopwatch.StartNew();
            var current = await api.Post<WebLogSnapshot>(route, new { }, stop.Token);
            while (!stop.IsCancellationRequested)
            {
                snapshot = current;
                var waiting = started.Elapsed < TimeSpan.FromSeconds(16);
                browser.Text = DescribeLog(current.Browser, waiting);
                firewall.Text = DescribeLog(current.Firewall, waiting);
                if (!waiting || current.Browser is not null && current.Firewall is not null)
                {
                    hint.Text = current.Browser is not null && current.Firewall is not null
                        ? "ได้รับผลจากเครื่องผู้ใช้ครบแล้ว" : "บางส่วนยังไม่มีผลตอบกลับจากเครื่องผู้ใช้";
                    save.IsEnabled = current.Browser is not null || current.Firewall is not null;
                    break;
                }
                await Task.Delay(750, stop.Token);
                current = await api.Get<WebLogSnapshot>($"{route}/{current.Request:D}", stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            hint.Text = "ขอ Log ไม่สำเร็จ ตรวจการเชื่อมต่อและรุ่นโปรแกรมของเครื่องผู้ใช้";
            save.IsEnabled = snapshot is { } partial && (partial.Browser is not null || partial.Firewall is not null);
        }
        await showing;
    }

    private static TextBox LogTextBox() => new()
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        VerticalContentAlignment = VerticalAlignment.Top
    };

    private static string DescribeLog(WebLogReport? report, bool waiting)
    {
        if (report is null) return waiting ? "กำลังรอเครื่องตอบกลับ…" : "ยังไม่ได้รับ Log จากส่วนนี้";
        if (report.State == WebLogRead.Unavailable) return "เครื่องผู้ใช้อ่านไฟล์ Log ไม่สำเร็จ";
        if (report.Entries.Length == 0) return "ยังไม่มีเหตุการณ์ที่บันทึก";
        return string.Join(Environment.NewLine, report.Entries.Reverse().Select(entry =>
        {
            var result = entry.Event switch
            {
                WebLogEvent.Recovered => "กลับมาใช้กฎได้",
                WebLogEvent.Cleared => "ปิดกฎแล้ว",
                _ => WebIssueLabel(entry.Issue) ?? "ใช้กฎไม่สำเร็จ"
            };
            var browser = entry.Browser is { } name ? $" · {name}" : "";
            var code = entry.HResult is { } value ? $" · 0x{value:X8}" : "";
            var writer = entry.Writer switch
            {
                WebLogWriter.StudentApp => " · แอปผู้ใช้",
                WebLogWriter.SystemService => " · บริการ SLC",
                _ => ""
            };
            var step = entry.Step switch
            {
                WebLogStep.Ownership => " · บันทึกสิทธิ์ของกฎ",
                WebLogStep.CheckExisting => " · ตรวจนโยบายเดิม",
                WebLogStep.AllowList => " · เขียนรายการอนุญาต",
                WebLogStep.BlockList => " · เขียนรายการบล็อก",
                WebLogStep.AccountHive => " · เปิด Registry ของบัญชี Windows",
                _ => ""
            };
            return $"{entry.Time.ToLocalTime():dd/MM/yyyy HH:mm:ss}{browser}{writer} · {result}{step}{code}";
        }));
    }
}
