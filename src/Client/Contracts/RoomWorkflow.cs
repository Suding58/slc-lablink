using System.Text.Json;

namespace Classroom.Client;

public sealed record PowerOrderRequest(string[] Devices, DeviceAction? Action, int Seconds = 0);
public sealed record PowerOrder(Guid Id, string Device, DeviceAction Action, DateTimeOffset Due, int SecondsLeft,
    string Status, int? WindowsError = null, bool ServiceManaged = false);
public enum PowerBlockReason { None, SharedHost, UnverifiedHost }
public sealed record PowerReceipt(Guid Id, bool Success, int? WindowsError = null, PowerBlockReason BlockReason = PowerBlockReason.None);
public sealed record PowerServiceDispatch(PowerOrder? Order);
public sealed record RoomSeat(string Device, Guid Pairing, int Row, int Column, string? Issue = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public RoomCell? Cell => Row >= 0 && Column >= 0 ? new(Row, Column) : null;
    public RoomSeat At(RoomCell? cell) => this with { Row = cell?.Row ?? -1, Column = cell?.Column ?? -1 };
}

public sealed record RoomCell(int Row, int Column);
public enum RoomFront { Top, Right, Bottom, Left }
public enum RoomGrouping { Horizontal, Vertical, Both }
public enum RoomDockAlignment { Start, Center, End }
public sealed record RoomAdministratorDock(RoomFront Side, RoomDockAlignment Alignment = RoomDockAlignment.Center);
public sealed record RoomMapSettings(int Rows, int Columns, RoomFront Front, RoomGrouping Grouping, RoomCell[] Aisles,
    RoomCell? Administrator = null, RoomAdministratorDock? AdministratorDock = null, RoomCell[]? Doors = null)
{
    public const int MaxRows = 100;
    public const int MaxColumns = 16;

    public bool Contains(RoomCell cell) => cell.Row >= 0 && cell.Row < Rows && cell.Column >= 0 && cell.Column < Columns;

    public bool IsBoundary(RoomCell cell) => Contains(cell) &&
        (cell.Row == 0 || cell.Row == Rows - 1 || cell.Column == 0 || cell.Column == Columns - 1);

    [System.Text.Json.Serialization.JsonIgnore]
    public RoomCell[] DoorCells => Doors ?? [];
}

public sealed record RoomMap(long Revision, RoomMapSettings Settings, RoomSeat[] Seats);
public sealed record RoomSeatIssue(string Device, Guid Pairing, string? Issue);
public sealed record HelpTicket(Guid Id, string Device, Guid Pairing, DateTimeOffset Opened, DateTimeOffset? Resolved = null);
public sealed record CollectionStart(string Title, string[] Devices);
public sealed record CollectionTarget(string Device, Guid Pairing);
public sealed record CollectionFile(Guid Id, string Device, string Name, int Bytes, DateTimeOffset Submitted);
public sealed record FileCollection(Guid Id, string Title, DateTimeOffset Opened, bool Closed,
    CollectionTarget[] Targets, CollectionFile[] Files);
public sealed record StationCollection(Guid Id, string Title, bool Submitted);
public sealed record WebPolicyLease(DateTimeOffset Expires, AccessSettings Restore);
public sealed record FirewallPolicyLease(bool Enabled, DateTimeOffset? Expires = null, bool Restore = false,
    Guid? WebLogRequest = null, AccessSettings? BrowserSettings = null, AccessSettings? BrowserRestore = null,
    Guid? BrowserLogRequest = null, Guid? ChangeToken = null);

public static class PolicyLeaseFile
{
    public static T? Read<T>(string path) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Config.Json); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static void Save<T>(string path, T? value) where T : class
    {
        if (value is null) { File.Delete(path); return; }
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, Config.Json));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
