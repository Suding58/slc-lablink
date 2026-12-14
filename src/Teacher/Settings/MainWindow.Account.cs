using System.Net;
using Avalonia;
using Avalonia.Controls;
using Classroom.Client;
using Classroom.Desktop;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private async Task AccountDialog(bool recover)
    {
        if (api is not { } service || (!recover && service.Token is null) || webEnvironment is null)
        {
            ShowFeedback("รอให้เซิร์ฟเวอร์พร้อมแล้วลองอีกครั้ง");
            return;
        }

        var title = recover ? "กู้คืนบัญชีผู้ดูแล" : "ตั้งค่าบัญชีผู้ดูแล";
        var proofLabel = recover ? "รหัสกู้คืน" : "รหัสผ่านปัจจุบัน";
        var proof = theme.Input(proofLabel, secret: true);
        proof.MaxLength = recover ? 64 : 256;
        var user = theme.Input("ชื่อบัญชี", "ชื่อบัญชีที่จะใช้");
        user.MaxLength = 64;
        user.Text = UserName.Text;
        var password = theme.Input("รหัสผ่านใหม่", "อย่างน้อย 8 ตัวอักษร", secret: true);
        var confirm = theme.Input("ยืนยันรหัสผ่านใหม่", secret: true);
        password.MaxLength = confirm.MaxLength = 256;
        var submit = theme.Action("บันทึกบัญชี", "check-circle", true);
        submit.IsDefault = true;
        var cancel = theme.Action("ยกเลิก", "close-circle");
        var fields = Column(10, theme.Text(title, 24, bold: true),
            theme.Text(recover ? "ใช้รหัสกู้คืนที่บันทึกจากตัวติดตั้งหรือจากเมนูตั้งค่าบัญชี" :
                "เมื่อบันทึกแล้วจะออกจากระบบทุกเครื่องและออกรหัสกู้คืนใหม่", 14, theme.Muted),
            Column(3, theme.Text(proofLabel), proof), Column(3, theme.Text("ชื่อบัญชี"), user),
            Column(3, theme.Text("รหัสผ่านใหม่"), password), Column(3, theme.Text("ยืนยันรหัสผ่านใหม่"), confirm),
            Row(8, cancel, submit));
        var dialog = Dialog(title, fields);
        var working = false;
        dialog.Closing += (_, e) => e.Cancel = working;
        dialog.Opened += (_, _) => proof.Focus();
        cancel.Click += (_, _) => dialog.Close();
        submit.Click += async (_, _) =>
        {
            var account = new Login(user.Text?.Trim() ?? "", password.Text ?? "");
            if (!TeacherCredentials.ValidNew(account) || account.Password != confirm.Text)
            {
                WindowFeedback.Show(dialog, "กรอกชื่อบัญชีและรหัสผ่านอย่างน้อย 8 ตัวอักษรให้ตรงกัน");
                return;
            }
            var key = proof.Text ?? "";
            if (recover ? !TeacherCredentials.ValidRecoveryCode(key) : key.Length == 0)
            {
                WindowFeedback.Show(dialog, $"ตรวจสอบ{proofLabel}");
                return;
            }
            working = true;
            submit.IsEnabled = cancel.IsEnabled = false;
            try
            {
                var result = await service.Post<TeacherRecoveryCode>(recover ? "api/teacher/recover" : "api/teacher/account",
                    new TeacherAccountChange(account, key), lifetime.Token);
                working = false;
                dialog.Close(result);
            }
            catch (HttpRequestException failure)
            {
                WindowFeedback.Show(dialog, failure.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => $"ตรวจสอบ{proofLabel}แล้วลองอีกครั้ง",
                    HttpStatusCode.TooManyRequests => "ลองหลายครั้งเกินไป รอสักครู่แล้วลองใหม่",
                    _ => "บันทึกบัญชีไม่ได้ ตรวจสอบการเชื่อมต่อแล้วลองอีกครั้ง"
                });
            }
            catch (OperationCanceledException) { WindowFeedback.Show(dialog, "คำขอใช้เวลานานเกินไป"); }
            finally
            {
                working = false;
                submit.IsEnabled = cancel.IsEnabled = true;
            }
        };
        var saved = await dialog.ShowDialog<TeacherRecoveryCode?>(this);
        if (saved is null) return;
        ClearSession();
        UserName.Text = user.Text?.Trim();
        await ShowRecoveryCode(saved.RecoveryCode);
        Password.Focus();
    }

    private async Task ShowRecoveryCode(string code)
    {
        var text = new SelectableTextBlock { Text = code, FontSize = 20, Foreground = Paint(theme.Ink) };
        var copied = theme.Text("", 13, theme.Success);
        var copy = theme.Action("คัดลอก", "card-2");
        var done = theme.Action("บันทึกแล้ว", "check-circle", true);
        var dialog = Dialog("รหัสกู้คืนบัญชีผู้ดูแล",
            Column(12, theme.Text("รหัสกู้คืนใหม่", 23, bold: true),
                theme.Text("เก็บรหัสนี้ไว้ในที่ปลอดภัย ใช้ได้หนึ่งครั้งเมื่อลืมรหัสผ่าน", 14, theme.Muted),
                text, copied, Row(8, copy, done)));
        copy.Click += async (_, _) =>
        {
            if (dialog.Clipboard is not { } clipboard) return;
            await clipboard.SetTextAsync(code);
            copied.Text = "คัดลอกแล้ว";
        };
        done.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    private Window Dialog(string title, Control body)
    {
        var dialog = new Window
        {
            Title = title, Width = 476, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Icon = WindowIcon(),
            Content = Box(theme.Surface, body, padding: new Thickness(23))
        };
        theme.Apply(dialog);
        return dialog;
    }
}
