using System.Security.Principal;
using System.Text.Json;
using Classroom.Client;

namespace Classroom.Student;

internal static class StudentConfiguration
{
    internal static string? Save(string path, AgentConfig config, AgentConfig expected)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using var identity = WindowsIdentity.GetCurrent();
        using var maintenance = new Mutex(false, $@"Local\ClassroomStudentMaintenance-{identity.User!.Value}");
        bool acquired;
        try { acquired = maintenance.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) return "โปรแกรมกำลังอัปเดต ลองบันทึกอีกครั้งเมื่ออัปเดตเสร็จ";
        try
        {
            if (Config.Read([path], "student.json") != expected)
                return "ตัวติดตั้งเปลี่ยนห้องของเครื่องนี้แล้ว ให้เปิดโปรแกรมอีกครั้ง";
            File.WriteAllText(temporary, JsonSerializer.Serialize(config, Config.Json));
            File.Move(temporary, path, overwrite: true);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Program.Journal.Write("configuration_error", error: error);
            return "บันทึกไฟล์ตั้งค่าไม่ได้ ตรวจสิทธิ์และพื้นที่บนเครื่องนี้";
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            maintenance.ReleaseMutex();
        }
    }

    internal static AgentConfig ForRoom(AgentConfig config, string room, string? name)
    {
        var pending = DeferredStationPairing.Create(room);
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClassroomMvp", "rooms", Guid.NewGuid().ToString("N"));
        return new AgentConfig("", Ffmpeg: config.Ffmpeg, Data: data, GdiCapture: config.GdiCapture,
            PendingPairing: pending, StationName: name, RoomName: room);
    }
}
