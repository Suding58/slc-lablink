using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Layout;
using Classroom.Client;
using static Classroom.Desktop.DesktopTheme;

namespace Classroom.Teacher;

public partial class MainWindow
{
    private bool renamingStation;

    private async Task RenameStation(Desk desk)
    {
        if (renamingStation || closing || api is not { Token: not null } service) return;
        if (desk.PairingId is not { } pairingId)
        {
            ShowFeedback("อัปเดตซอฟต์แวร์บนเครื่องผู้ดูแลเพื่อเปลี่ยนชื่อเครื่อง");
            return;
        }

        var id = desk.Id.ToUpperInvariant();
        var name = theme.Input("ชื่อแสดงของเครื่อง", "เช่น โต๊ะหน้าห้อง 01");
        name.Text = desk.StationName;
        name.MaxLength = StationEnrollment.MaxStationNameLength;
        theme.InputIcon(name, "notebook");
        var status = theme.Text("", 14, theme.Warn);
        status.IsVisible = false;
        var cancel = theme.Action("ยกเลิก", "close-circle");
        var save = theme.Action("บันทึก", "check", primary: true);
        save.IsDefault = true;
        var reset = theme.Action("ใช้ชื่อจากเครื่องผู้ใช้", "refresh");
        reset.IsVisible = desk.HasAdministratorName;
        var buttons = Row(8, cancel, save);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var actions = reset.IsVisible ? Row(9, reset, buttons) : buttons;
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var dialog = Dialog($"เปลี่ยนชื่อเครื่อง {id}", Column(10,
            Row(9, DeviceMark(desk.Online), theme.Text($"เปลี่ยนชื่อเครื่อง {id}", 23, bold: true)),
            theme.Text("ชื่อที่ใช้ใน SLC LabLink สำหรับเครื่องนี้", 14, theme.Muted), name, status, actions));
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var stop = request.Token;
        bool saving = false;
        void Error(string text) { status.Text = text; status.IsVisible = true; }
        async Task Apply(string? alias)
        {
            if (saving) return;
            saving = true;
            name.IsEnabled = save.IsEnabled = reset.IsEnabled = false;
            status.IsVisible = false;
            try
            {
                await service.Post($"api/teacher/pairings/{desk.Id}/name", new RenamePairedStation(pairingId, alias), stop);
                if (!stop.IsCancellationRequested)
                {
                    dialog.Close();
                    ShowFeedback(alias is null ? $"กลับไปใช้ชื่อจากเครื่อง {id} แล้ว" : $"บันทึกชื่อเครื่อง {id} แล้ว", warning: false);
                }
                await Refresh();
            }
            catch (HttpRequestException error) when (!stop.IsCancellationRequested)
            {
                Error(error.StatusCode switch
                {
                    HttpStatusCode.Conflict => "การจับคู่เปลี่ยนแล้ว ปิดหน้าต่างแล้วเลือกเครื่องอีกครั้ง",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "เซสชันหมดอายุ กรุณาเข้าสู่ระบบอีกครั้ง",
                    _ => "บันทึกชื่อไม่ได้ ตรวจการเชื่อมต่อแล้วลองอีกครั้ง"
                });
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException)
            {
                if (!stop.IsCancellationRequested) Error("เซิร์ฟเวอร์ใช้เวลาตอบกลับนาน ลองใหม่อีกครั้ง");
            }
            finally
            {
                saving = false;
                if (!stop.IsCancellationRequested) name.IsEnabled = save.IsEnabled = reset.IsEnabled = true;
            }
        }
        cancel.Click += (_, _) => dialog.Close();
        save.Click += async (_, _) =>
        {
            if (StationEnrollment.StationName(name.Text) is { } valid) await Apply(valid);
            else { Error("กรอกชื่อแสดงของเครื่องที่ต้องการใช้"); name.Focus(); }
        };
        reset.Click += async (_, _) => await Apply(null);
        dialog.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        dialog.Closed += (_, _) => request.Cancel();
        renamingStation = true;
        try { await dialog.ShowDialog(this); }
        finally { renamingStation = false; }
    }
}
