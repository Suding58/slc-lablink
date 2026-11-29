using System.IO;
using System.Net;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Classroom.Client;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private async Task RoomSetupDialog()
    {
        if (!signedIn || api is not { Token: not null } service) return;
        const string route = "api/teacher/enrollment/room";
        var status = theme.Text("กำลังตรวจไฟล์ห้อง…", 14, theme.Muted);
        var export = theme.Action("สร้างไฟล์ห้อง…", "folder-with-files", true);
        var revoke = theme.Action("หยุดรับเครื่องใหม่", "close-circle");
        var close = theme.Action("ปิด", "close-circle");
        export.IsEnabled = revoke.IsEnabled = false;
        var dialog = Dialog("จับคู่อัตโนมัติ", Column(12,
            theme.Text("จับคู่อัตโนมัติ", 24, bold: true),
            theme.Text($"วาง {RoomSetupFile.FileName} ข้างไฟล์ตัวติดตั้งในโฟลเดอร์แชร์ที่ผู้ติดตั้งเข้าถึงได้", 14),
            theme.Text("ไฟล์ใช้ได้ 30 นาทีขณะที่โปรแกรมผู้ดูแลเปิดอยู่ ไฟล์ใหม่จะแทนไฟล์เดิม", 14, theme.Muted),
            status, Row(8, export, revoke, close)));
        using var lifetime = new CancellationTokenSource();
        var stop = lifetime.Token;
        dialog.Closed += (_, _) => lifetime.Cancel();
        close.Click += (_, _) => dialog.Close();

        async Task Refresh(string? message = null)
        {
            if (stop.IsCancellationRequested) return;
            try
            {
                var current = await service.Get<RoomSetupStatus>(route, stop);
                if (stop.IsCancellationRequested) return;
                revoke.IsEnabled = current.Expires is not null;
                var availability = current.Expires is { } expires
                    ? $"รับเครื่องใหม่ถึง {expires.ToLocalTime():HH:mm}" : "ยังไม่มีไฟล์ห้องที่ใช้งานได้";
                status.Text = message is null ? availability : $"{message}\n{availability}";
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
            {
                if (!stop.IsCancellationRequested) status.Text = message ?? "อ่านสถานะไฟล์ห้องไม่สำเร็จ";
            }
            finally { if (!stop.IsCancellationRequested) export.IsEnabled = true; }
        }

        dialog.Opened += async (_, _) => await Refresh();
        export.Click += async (_, _) =>
        {
            export.IsEnabled = revoke.IsEnabled = false;
            string? message = null;
            bool issued = false;
            try
            {
                var file = await dialog.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "บันทึกไฟล์ห้องข้างตัวติดตั้ง SLC LabLink",
                    SuggestedFileName = RoomSetupFile.FileName,
                    DefaultExtension = "json",
                    FileTypeChoices = [new FilePickerFileType("ไฟล์ห้อง SLC LabLink") { Patterns = ["*.json"] }]
                });
                if (file is null || stop.IsCancellationRequested) return;
                if (!string.Equals(file.Name, RoomSetupFile.FileName, StringComparison.OrdinalIgnoreCase))
                {
                    message = $"ใช้ชื่อไฟล์ {RoomSetupFile.FileName} เพื่อให้ตัวติดตั้งพบเอง";
                    return;
                }
                var grant = await service.Post<RoomSetupFile>(route, new { }, stop);
                issued = true;
                await using (var stream = await file.OpenWriteAsync())
                {
                    if (stream.CanSeek) stream.SetLength(0);
                    await JsonSerializer.SerializeAsync(stream, grant, Config.Json, stop);
                }
                message = "บันทึกไฟล์ห้องแล้ว เปิดตัวติดตั้งเครื่องผู้ใช้จากโฟลเดอร์เดียวกันได้เลย";
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or
                UnauthorizedAccessException or JsonException or InvalidOperationException or NotSupportedException)
            {
                message = error is HttpRequestException { StatusCode: HttpStatusCode.Conflict }
                    ? "เครื่องผู้ดูแลยังไม่มีที่อยู่ LAN ที่ใช้งานได้"
                    : issued ? "สร้างสิทธิ์แล้ว แต่บันทึกไฟล์ไม่ได้ กรุณาลองบันทึกใหม่หรือหยุดรับเครื่องใหม่"
                    : "สร้างไฟล์ห้องไม่สำเร็จ ตรวจว่าผู้ดูแลและตัวติดตั้งเป็นรุ่นเดียวกัน";
            }
            finally { await Refresh(message); }
        };
        revoke.Click += async (_, _) =>
        {
            export.IsEnabled = revoke.IsEnabled = false;
            string message;
            try
            {
                await service.Post(route + "/revoke", new { }, stop);
                message = "หยุดรับเครื่องใหม่จากไฟล์ห้องแล้ว";
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
            { message = "หยุดรับเครื่องใหม่ไม่สำเร็จ กรุณาลองอีกครั้ง"; }
            await Refresh(message);
        };
        await dialog.ShowDialog(this);
    }
}
