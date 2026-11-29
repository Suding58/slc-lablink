using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Classroom.Client;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private sealed record HistoryRow(string Id, DateTimeOffset Occurred, string Device, string Student, string Kind,
        string Value, bool TeacherControl, string? Code = null, bool IsLocal = false)
    {
        public string Time => Occurred.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public string Date => Occurred.ToLocalTime().ToString("dd/MM/yyyy", ThaiUiCulture);
        public string Control => TeacherControl ? "ผู้ดูแลกำลังควบคุมเครื่อง" : "ไม่มีการควบคุมในช่วงเหตุการณ์นี้";
    }

    private static readonly CultureInfo ThaiUiCulture = CultureInfo.GetCultureInfo("th-TH");
    private sealed record HistoryFilter(string Device, string Student, string Kind, DateTimeOffset? Since, DateTimeOffset? Until);
    private readonly DispatcherTimer historyTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly TextBlock HistoryStatus = new() { Text = "กำลังรอข้อมูล", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private CancellationTokenSource? historyRead;
    private HistoryFilter? historyFilter;

    private void StopHistory()
    {
        historyTimer.Stop();
        historyRead?.Cancel();
    }

    private void ClearHistoryFilters()
    {
        FilterDevice.Text = FilterStudent.Text = "";
        ChooseHistoryPreset(2, apply: false);
        Since.SelectedDate = Until.SelectedDate = null;
        FilterType.SelectedIndex = 0;
        ApplyHistoryFilters();
    }

    private void ApplyHistoryFilters()
    {
        CloseHistoryDetail();
        if (Since.SelectedDate is { } since && Until.SelectedDate is { } until && since.Date > until.Date)
        {
            historyFilter = null;
            historyRead?.Cancel();
            HistoryStatus.Text = "วันที่เริ่มต้นต้องมาก่อนวันสิ้นสุด";
            return;
        }
        var type = ((FilterType.SelectedItem as ComboBoxItem)?.Tag as string) ?? "all";
        historyFilter = new(FilterDevice.Text?.Trim().ToLowerInvariant() ?? "", FilterStudent.Text?.Trim() ?? "", type,
            Since.SelectedDate is { } first ? new DateTimeOffset(first.Date) : null,
            Until.SelectedDate is { } last && last.Date != DateTime.MaxValue.Date
                ? new DateTimeOffset(last.Date.AddDays(1)).AddTicks(-1) : null);
        _ = RefreshHistory(showLoading: true);
    }

    private async Task RefreshHistory(bool showLoading = false)
    {
        if (api is not { Token: not null } service || historyFilter is not { } filter || page != "history") return;
        historyRead?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        historyRead = request;
        var stop = request.Token;
        var credential = service.Token;
        if (showLoading) HistoryStatus.Text = "กำลังอ่านประวัติ…";
        var local = filter.Kind is "all" or "runtime" or "errors" && filter.Student.Length == 0 &&
            filter.Device is "" or "teacher" or "ผู้ดูแล";
        var remote = filter.Device is not ("teacher" or "ผู้ดูแล");
        try
        {
            var rows = local ? (await Task.Run(() => ReadLocalHistory(filter), stop)).ToList() : [];
            var serverFailed = false;
            if (remote)
            {
                var parameters = new (string Key, string? Value)[]
                {
                    ("device", filter.Device), ("student", filter.Student), ("type", filter.Kind == "all" ? null : filter.Kind),
                    ("since", filter.Since?.ToString("O")), ("until", filter.Until?.ToString("O"))
                };
                var query = string.Join("&", parameters.Where(parameter => !string.IsNullOrEmpty(parameter.Value))
                    .Select(parameter => $"{parameter.Key}={Uri.EscapeDataString(parameter.Value!)}"));
                try
                {
                    var activity = await service.Get<HistoryItem[]>("api/teacher/history?" + query, stop);
                    rows.AddRange(activity.Select(item =>
                    {
                        var code = item.Type == "runtime" ? item.Value : null;
                        return new HistoryRow(item.Id, item.Occurred, item.Device.ToUpperInvariant(), item.Student ?? "—",
                            item.Type == "runtime" && IsErrorEvent(code) ? "error" : item.Type,
                            item.Type == "runtime" ? JournalCaption(code) : item.Value ?? "—", item.TeacherControl, code);
                    }));
                }
                catch (Exception error) when (!stop.IsCancellationRequested &&
                    error is HttpRequestException or OperationCanceledException or JsonException)
                { serverFailed = true; }
            }
            if (stop.IsCancellationRequested || closing || credential != service.Token || page != "history") return;
            if (!serverFailed || local)
            {
                var shown = rows.OrderByDescending(item => item.Occurred).Take(500).ToArray();
                SetHistoryRows(shown);
                HistoryStatus.Text = serverFailed ? "แสดงบันทึกในเครื่อง เครื่องผู้ใช้ยังติดต่อไม่ได้" :
                    shown.Length == 0 ? "ไม่พบรายการตามตัวกรอง" : $"แสดง {shown.Length:N0} รายการล่าสุด";
            }
            else HistoryStatus.Text = "อ่านประวัติจากเซิร์ฟเวอร์ไม่ได้ ระบบจะลองใหม่";
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { if (ReferenceEquals(historyRead, request)) historyRead = null; }
    }

    private static HistoryRow[] ReadLocalHistory(HistoryFilter filter)
    {
        var rows = new List<HistoryRow>();
        foreach (var name in new[] { "application.jsonl.old", "application.jsonl" })
        {
            try
            {
                using var stream = new FileStream(Path.Combine(Program.Journal.Folder, name), FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    try
                    {
                        using var json = JsonDocument.Parse(line);
                        var entry = json.RootElement;
                        if (!entry.TryGetProperty("time", out var time) || !time.TryGetDateTimeOffset(out var date) ||
                            date < filter.Since || date > filter.Until) continue;
                        var code = entry.TryGetProperty("event", out var action) ? action.GetString() : null;
                        var kind = IsErrorEvent(code) ? "error" : "runtime";
                        if (filter.Kind == "errors" && kind != "error") continue;
                        var details = JournalCaption(code);
                        if (entry.TryGetProperty("exitCode", out var exit) && exit.ValueKind == JsonValueKind.Number)
                            details += $" · รหัส {exit.GetInt32()}";
                        if (entry.TryGetProperty("error", out var failure) && failure.ValueKind == JsonValueKind.String)
                            details += $" · {failure.GetString()}";
                        rows.Add(new($"{date:O}/{code}", date, "ผู้ดูแล", "—", kind, details, false, code, IsLocal: true));
                    }
                    catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException) { }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return rows.ToArray();
    }

    private static bool IsErrorEvent(string? code) =>
        code is "previous_run_interrupted" or "startup_error" or "application_error" or "unhandled_error" or "configuration_error";

    private static string JournalCaption(string? code) => code switch
    {
        "started" or "agent_started" => "เปิดโปรแกรม", "exited" => "โปรแกรมจบการทำงาน",
        "previous_run_interrupted" => "โปรแกรมรอบก่อนหยุดโดยไม่ปิดตามปกติ",
        "windows_lock" => "ล็อก Windows", "windows_unlock" => "ปลดล็อก Windows",
        "startup_error" => "เปิดโปรแกรมไม่สำเร็จ", "application_error" or "unhandled_error" => "ข้อผิดพลาดของโปรแกรม",
        "window_closed_by_user" => "ผู้ใช้ปิดหน้าต่าง", _ => code ?? "—"
    };
}
