using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Classroom.Client;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private bool readingRemoteClipboard;

    private async void PasteFromClipboard(ScreenWindow screen)
    {
        if (readingRemoteClipboard || !ReferenceEquals(viewer, screen) || !screen.CanPaste ||
            screen.Clipboard is not { } clipboard || api is not { Token: { } credential } service) return;
        var revision = screen.InputRevision;
        bool StillControlling() => !closing && ReferenceEquals(viewer, screen) && screen.CanPaste &&
            screen.InputRevision == revision && service.Token == credential;
        readingRemoteClipboard = true;
        int uploaded = 0;
        try
        {
            var files = await clipboard.TryGetFilesAsync();
            if (!StillControlling()) return;
            if (files is { Length: > 0 })
            {
                foreach (var item in files)
                {
                    if (!StillControlling()) return;
                    if (item is not IStorageFile file || !ManagementLimits.ValidFilename(file.Name))
                        throw new IOException("รองรับการคัดลอกไฟล์ที่มีชื่อถูกต้อง");
                    await using var source = await file.OpenReadAsync();
                    if (!StillControlling()) return;
                    if (!source.CanSeek || source.Length < 1)
                        throw new IOException("เลือกไฟล์ที่มีข้อมูลและเปิดอ่านได้");
                    if (!screen.CanReceiveFile(source.Length))
                        throw new IOException("อัปเดตเครื่องผู้ใช้เพื่อรองรับไฟล์ขนาดนี้");
                    var device = Uri.EscapeDataString(screen.DeviceId);
                    var name = Uri.EscapeDataString(file.Name);
                    await service.Upload<bool>($"api/teacher/input-files?device={device}&name={name}", source, lifetime.Token,
                        ManagementLimits.TransferTimeout(source.Length));
                    uploaded++;
                }
                screen.SetClipboardFeedback($"ส่งไฟล์เข้าคิว {uploaded} รายการ");
                return;
            }
            var text = await clipboard.TryGetTextAsync();
            if (!StillControlling()) return;
            if (string.IsNullOrEmpty(text))
            {
                screen.SetClipboardFeedback("คลิปบอร์ดไม่มีข้อความหรือไฟล์");
                return;
            }
            var input = new InputAction("paste", ClipboardText: text);
            if (!input.Valid())
            {
                screen.SetClipboardFeedback($"วางได้ไม่เกิน {InputAction.MaxClipboardLength:N0} อักขระ");
                return;
            }
            SendInput(screen, input);
            screen.SetClipboardFeedback("ส่งคำสั่งวางข้อความ");
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or
            UnauthorizedAccessException or InvalidOperationException or ExternalException)
        {
            if (!closing)
            {
                var detail = error switch
                {
                    IOException => error.Message,
                    HttpRequestException { StatusCode: HttpStatusCode.InsufficientStorage } => "พื้นที่สำหรับพักไฟล์บนเครื่องผู้ดูแลไม่พอ",
                    HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "คิวส่งไฟล์เต็ม ลองอีกครั้งหลังไฟล์ก่อนหน้าเสร็จ",
                    _ => "อ่านหรือส่งคลิปบอร์ดไม่สำเร็จ"
                };
                screen.SetClipboardFeedback(uploaded > 0 ? $"ส่งเข้าคิว {uploaded} รายการ · {detail}" : detail);
            }
        }
        finally { readingRemoteClipboard = false; }
    }
}
