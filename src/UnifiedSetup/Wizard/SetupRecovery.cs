using System.Text.Json;
using Avalonia.Controls;

namespace ClassroomSetupPreview;

internal sealed partial class SetupWindow
{
    private async Task CheckRecoveryAsync()
    {
        foreach (var roleName in new[] { "teacher", "student" })
        {
            try { recovery[roleName] = await Task.Run(() => Installer.InspectRecovery(roleName)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
            {
                recoveryScanErrors.Add(roleName);
            }
        }
        if (step == Step.Role && !busy && IsVisible) RenderPage();
    }

    private Control RecoveryCallout(RecoveryInfo info)
    {
        var actions = Row(8);
        if (info.Previous is { } previous)
            actions.Children.Add(MakeButton($"กู้รุ่น {previous.ToString(3)}", "refresh", () =>
            {
                mode = SetupMode.Recover;
                StartProgress();
            }, true));
        if (info.CanRepair)
            actions.Children.Add(MakeButton("ซ่อมแซมโดยเก็บค่าเดิม", "settings-minimalistic", () =>
            {
                mode = SetupMode.Repair;
                GoTo(Step.Repair);
            }));
        var active = info.Active is { } version ? $"พบไฟล์รุ่น {version.ToString(3)} แต่ขั้นตอนก่อนหน้าถูกขัดจังหวะ" :
            "ไฟล์โปรแกรมปัจจุบันไม่ครบ";
        var description = (info.Previous is not null, info.CanRepair) switch
        {
            (true, true) => active + " เลือกกู้รุ่นเดิมหรือซ่อมแซม",
            (true, false) => active + " เลือกกู้ไฟล์รุ่นเดิมได้",
            (false, true) => active + " เลือกซ่อมแซมโดยเก็บการตั้งค่าได้",
            _ => active + " ให้ตั้งค่าและติดตั้งต่อ"
        };
        return Callout("info-circle", "พบการติดตั้งที่ถูกขัดจังหวะ", description, actions);
    }
}