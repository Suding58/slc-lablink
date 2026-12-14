using System.IO;
using System.Net;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Classroom.Client;
using static Classroom.Desktop.DesktopTheme;
using Classroom.Desktop;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private const string StudentRosterCsvTemplate =
        "studentCode,prefix,firstName,lastName,classroom\r\n" +
        "00123,เด็กหญิง,ทดสอบ,ตัวอย่าง,ป.6/1\r\n";

    private async Task StudentSourceDialog()
    {
        if (api is not { Token: not null } service) return;

        var active = theme.Text("กำลังอ่านแหล่งข้อมูล…", 15, theme.Muted);
        var endpoint = theme.Input("URL สำหรับค้นหานักเรียน", "https://school.example/api/external/students");
        endpoint.MaxLength = 2048;
        var key = theme.Input("API Key", "กรอก API Key", secret: true);
        key.MaxLength = 4096;
        var keyStatus = theme.Text("กำลังตรวจสอบสถานะ API Key…", 13, theme.Muted);
        var save = theme.Action("บันทึกและใช้ API", "check-circle", true);
        var import = theme.Action("นำเข้าและใช้ข้อมูล", "folder-with-files");
        var download = theme.Action("ดาวน์โหลดเทมเพลต CSV", "download-square");
        var close = theme.Action("ปิด", "close-circle");
        var feedback = theme.Text("", 14, theme.Warn);
        var dialog = Dialog("แหล่งข้อมูลนักเรียน", Column(13,
            theme.Text("แหล่งข้อมูลนักเรียน", 24, bold: true),
            active,
            theme.GlassCard(Column(8, theme.Text("API ของโรงเรียน", 17, bold: true),
                Column(3, theme.Text("URL แบบ HTTPS"), endpoint),
                Column(3, theme.Text("API Key"), key, keyStatus), save), 14, new Thickness(13)),
            theme.GlassCard(Column(8, theme.Text("ไฟล์ทะเบียนหรือฐานข้อมูล SQLite", 17, bold: true),
                theme.Text("รองรับ CSV, JSON และ SQLite · ไม่เกิน 8 MiB", 13, theme.Muted),
                theme.Text("studentCode · prefix · firstName · lastName · classroom", 12, theme.Muted),
                Row(8, download, import)), 14, new Thickness(13)),
            theme.Text("เมื่อบันทึกหรือนำเข้า ระบบจะใช้แหล่งใหม่ในการเข้าสู่ระบบครั้งถัดไป", 13, theme.Muted),
            feedback, close));
        dialog.Width = 530;

        StudentSourceStatus? savedSource = null;
        bool working = false;
        void Busy(bool value)
        {
            working = value;
            save.IsEnabled = import.IsEnabled = download.IsEnabled = endpoint.IsEnabled = key.IsEnabled = close.IsEnabled = !value;
        }

        void RefreshKeyStatus()
        {
            if (savedSource is null) return;

            var enteredUrl = endpoint.Text?.Trim() ?? "";
            var sameUrl = enteredUrl == savedSource.Endpoint ||
                (Uri.TryCreate(enteredUrl, UriKind.Absolute, out var uri) && uri.AbsoluteUri == savedSource.Endpoint);
            var hasSavedKey = sameUrl && savedSource.HasKey;
            key.Watermark = hasSavedKey ? "พิมพ์เฉพาะเมื่อต้องการเปลี่ยนคีย์" : "กรอก API Key";
            keyStatus.Foreground = Paint(hasSavedKey ? theme.Success : theme.Muted);
            keyStatus.Text = hasSavedKey ? "ตั้งค่า API Key แล้ว · เว้นว่างเพื่อใช้คีย์เดิม"
                : sameUrl ? "ยังไม่ได้ตั้งค่า API Key"
                : "กรอก API Key สำหรับ URL ใหม่";
        }

        void Display(StudentSourceStatus source)
        {
            var label = source.Mode switch
            {
                "api" => "API ของโรงเรียน",
                "csv" => $"ไฟล์ CSV · {source.Count:N0} รายการ",
                "json" => $"ไฟล์ JSON · {source.Count:N0} รายการ",
                "sqlite" => $"ข้อมูลนำเข้าจาก SQLite · {source.Count:N0} รายการ",
                "mock" => "ข้อมูลทดสอบ",
                _ => $"รายชื่อในเครื่อง · {source.Count:N0} รายการ"
            };
            active.Text = "กำลังใช้ " + label;
            savedSource = source;
            endpoint.Text = source.Endpoint;
            key.Text = "";
            RefreshKeyStatus();
        }

        async Task Run(Func<Task<StudentSourceStatus>> action, string success, string invalid)
        {
            if (working) return;
            Busy(true);
            try
            {
                Display(await action());
                feedback.Text = success;
            }
            catch (HttpRequestException error)
            {
                WindowFeedback.Show(dialog, error.StatusCode switch
                {
                    HttpStatusCode.BadRequest => invalid,
                    HttpStatusCode.RequestEntityTooLarge => "ไฟล์ใหญ่กว่า 8 MiB",
                    HttpStatusCode.NotFound when success.Length == 0 => "อัปเดตเครื่องผู้ดูแลเป็นรุ่นที่รองรับการตั้งค่าแหล่งข้อมูล",
                    _ => "ติดต่อเซิร์ฟเวอร์เพื่อจัดการแหล่งข้อมูลไม่สำเร็จ"
                });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
            { WindowFeedback.Show(dialog, "เปิดไฟล์หรือดำเนินการไม่สำเร็จ ลองอีกครั้ง"); }
            finally { Busy(false); }
        }

        dialog.Opened += async (_, _) =>
        {
            await Run(() => service.Get<StudentSourceStatus>("api/teacher/student-source", lifetime.Token), "", "");
            if (savedSource is null) keyStatus.Text = "ตรวจสอบสถานะ API Key ไม่สำเร็จ";
        };
        dialog.Closing += (_, args) => args.Cancel = working;
        close.Click += (_, _) => dialog.Close();
        endpoint.TextChanged += (_, _) => RefreshKeyStatus();
        save.Click += async (_, _) => await Run(() =>
            service.Post<StudentSourceStatus>("api/teacher/student-source/api",
                new StudentApiSource(endpoint.Text?.Trim() ?? "", key.Text?.Trim()), lifetime.Token),
            "บันทึกแหล่งข้อมูล API แล้ว", "ตรวจ URL แบบ HTTPS และกรอกคีย์สำหรับ URL ที่เปลี่ยน");
        download.Click += async (_, _) =>
        {
            if (working) return;
            Busy(true);
            try
            {
                var file = await dialog.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "บันทึกเทมเพลตทะเบียนนักเรียน",
                    SuggestedFileName = "students-template.csv",
                    DefaultExtension = "csv",
                    FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
                });
                if (file is null) return;
                await using (var stream = await file.OpenWriteAsync())
                {
                    if (stream.CanSeek) stream.SetLength(0);
                    await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true);
                    await writer.WriteAsync(StudentRosterCsvTemplate);
                }
                feedback.Text = "บันทึกเทมเพลต CSV แล้ว";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { WindowFeedback.Show(dialog, "บันทึกเทมเพลตไม่สำเร็จ ลองเลือกโฟลเดอร์อื่น"); }
            finally { Busy(false); }
        };
        import.Click += async (_, _) =>
        {
            var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "เลือกไฟล์ทะเบียนนักเรียน",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("ทะเบียนนักเรียน") { Patterns = ["*.csv", "*.json", "*.sqlite", "*.sqlite3", "*.db"] }]
            });
            if (files.Count == 0) return;
            var file = files[0];
            var format = Path.GetExtension(file.Name).ToLowerInvariant() switch
            {
                ".csv" => "csv", ".json" => "json", ".sqlite" or ".sqlite3" or ".db" => "sqlite", _ => null
            };
            if (format is null) { WindowFeedback.Show(dialog, "เลือกไฟล์ CSV, JSON หรือ SQLite"); return; }
            await Run(async () =>
            {
                await using var stream = await file.OpenReadAsync();
                return await service.Upload<StudentSourceStatus>("api/teacher/student-source/roster?format=" + format, stream, lifetime.Token);
            }, "นำเข้าและเปิดใช้ทะเบียนชุดนี้แล้ว", "ตรวจชื่อฟิลด์ รูปแบบไฟล์ และเลขประจำตัวที่ซ้ำ");
        };
        await dialog.ShowDialog(this);
    }
}
