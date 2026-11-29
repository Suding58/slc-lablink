using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Classroom.Client;

public sealed record RoomPairingView(string Message, string? Comparison = null);
public sealed record RoomPairingResult(AgentConfig Profile, bool Reused);

public static class RoomPairingFlow
{
    public static async Task<RoomPairingResult?> Run(DeferredStationPairing pending, AgentConfig? previous,
        Action<RoomPairingView> display, Func<RoomPairingView, CancellationToken, Task> confirm, CancellationToken stop,
        Func<bool>? retainRequestOnShutdown = null, string? stationName = null)
    {
        var roomName = pending.RoomName;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var rooms = await LanDiscovery.Find(stop, receiveRoomOffers: true);
                var matches = rooms.Where(room => string.Equals(room.Name, roomName, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (previous?.CertificateSha256 is { } savedPin && matches.Any(room => IsPinned(room, savedPin)))
                    matches = matches.Where(room => IsPinned(room, savedPin)).ToArray();

                if (matches.Select(room => room.CertificateSha256).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
                    display(new("พบหลายเครื่องผู้ดูแลใช้ชื่อห้องนี้ ให้ผู้ดูแลตั้งชื่อห้องให้ต่างกัน"));
                else if (matches.Length == 0)
                    display(new("ยังไม่พบห้อง · ระบบจะค้นหาต่อเมื่อโปรแกรมผู้ดูแลเปิดอยู่ใน LAN เดียวกัน"));
                else
                {
                    display(new("พบห้องแล้ว · กำลังส่งคำขอจับคู่"));
                    foreach (var room in matches)
                    {
                        try
                        {
                            if (await Pair(room) is { } result) return result;
                        }
                        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
                        { display(new("รอเครื่องผู้ดูแลที่รองรับการจับคู่ด้วยชื่อห้อง · กำลังตรวจอีกครั้ง")); }
                        catch (Exception error) when (Transient(error, stop))
                        { display(new("การเชื่อมต่อขาดชั่วคราว · กำลังค้นหาห้องอีกครั้ง")); }
                    }
                }
            }
            catch (PairingDeniedException)
            {
                display(new("ผู้ดูแลปฏิเสธคำขอนี้ ติดต่อผู้ดูแลก่อนลองอีกครั้ง"));
                return null;
            }
            catch (Exception error) when (!stop.IsCancellationRequested && error is InvalidDataException or JsonException or HttpRequestException)
            {
                display(new("ยืนยันห้องไม่สำเร็จ ตรวจการตั้งค่าของเครื่องผู้ดูแล"));
                return null;
            }
            catch (SocketException) when (!stop.IsCancellationRequested)
            { display(new("ค้นหาใน LAN ไม่สำเร็จ · ระบบจะลองใหม่อัตโนมัติ")); }
            await Task.Delay(Random.Shared.Next(1500, 2201), stop);
        }
        return null;

        async Task<RoomPairingResult?> Pair(LanRoom room)
        {
            using var api = new ClassroomApi(room.Origin.AbsoluteUri, room.CertificateSha256, TimeSpan.FromSeconds(3));
            if (previous is { DeviceId: { } previousId, DeviceKey: { } previousKey, CertificateSha256: { } pin } && IsPinned(room, pin))
            {
                api.Token = $"{previousId}.{previousKey}";
                try
                {
                    var identity = await api.Get<JsonElement>("api/station/connection", stop);
                    if (identity.ValueKind != JsonValueKind.Object || !identity.TryGetProperty("deviceId", out var id) ||
                        id.ValueKind != JsonValueKind.String || id.GetString() != previousId) throw new InvalidDataException();
                    return new(previous with { Origin = api.Origin.AbsoluteUri, RoomName = room.Name }, true);
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                { api.Token = null; }
            }

            var request = await api.Post<EnrollmentRequest>("api/enrollment/discover",
                new RoomEnrollmentStart(roomName, Environment.MachineName, pending.Secret, stationName), stop);
            if (request.Id == Guid.Empty || !string.Equals(request.RoomName, roomName, StringComparison.OrdinalIgnoreCase) ||
                request.ComputerName != Environment.MachineName) throw new InvalidDataException();
            var number = request.ApprovalWithoutCode ? null : StationEnrollment.Code(request.Id, pending.Secret, room.CertificateSha256);
            var path = $"api/enrollment/{request.Id}";
            api.Token = pending.Secret;
            bool closeRequest = false;
            try
            {
                EnrollmentStatus state;
                do
                {
                    display(number is null ? new("ส่งคำขอแล้ว · รอผู้ดูแลกดยอมรับ") :
                        new("ให้ผู้ดูแลเทียบหมายเลขนี้กับหน้าจอผู้ดูแล แล้วกดอนุมัติ", number));
                    await Task.Delay(1300, stop);
                    state = await api.Get<EnrollmentStatus>(path, stop);
                } while (state.State == "pending");
                if (state.State == "denied")
                {
                    closeRequest = true;
                    throw new PairingDeniedException();
                }
                if (state.State != "approved" || state.DeviceId is not { } assigned || StationEnrollment.DeviceId(assigned) != assigned)
                    throw new InvalidDataException();
                if (number is not null)
                {
                    using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    confirmation.CancelAfter(TimeSpan.FromMinutes(3));
                    try
                    {
                        await confirm(new($"ผู้ดูแลอนุมัติเป็น {assigned.ToUpperInvariant()} แล้ว ยืนยันว่าเห็นหมายเลขตรงกันก่อนกดเชื่อมต่อ", number),
                            confirmation.Token);
                    }
                    catch (OperationCanceledException) when (!stop.IsCancellationRequested && confirmation.IsCancellationRequested)
                    {
                        closeRequest = true;
                        display(new("หมดเวลายืนยัน · ระบบจะส่งคำขอใหม่"));
                        return null;
                    }
                }
                display(new("ผู้ดูแลยอมรับแล้ว · กำลังบันทึกการจับคู่"));
                var profile = await api.Post<AgentConfig>(path + "/claim", new { }, stop);
                if (profile.PendingPairing is not null || profile.DeviceId != assigned ||
                    profile.DeviceKey is not { Length: 48 } key || !key.All(Uri.IsHexDigit) ||
                    !string.Equals(profile.CertificateSha256, room.CertificateSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
                return new(profile with { Origin = api.Origin.AbsoluteUri, RoomName = room.Name }, false);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
            {
                display(new("คำขอหมดอายุ · ระบบจะส่งคำขอใหม่"));
                return null;
            }
            finally
            {
                if (closeRequest || stop.IsCancellationRequested && retainRequestOnShutdown?.Invoke() != true)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await api.Post(path + "/cancel", new { }, cleanup.Token); }
                    catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
                }
            }
        }
    }

    private static bool IsPinned(LanRoom room, string pin) => string.Equals(room.CertificateSha256, pin, StringComparison.OrdinalIgnoreCase);

    private static bool Transient(Exception error, CancellationToken stop) => !stop.IsCancellationRequested && error switch
    {
        HttpRequestException request => request.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
            (int)request.StatusCode.Value >= 500,
        IOException or SocketException or OperationCanceledException => error is not InvalidDataException,
        _ => false
    };

    private sealed class PairingDeniedException : Exception;
}
