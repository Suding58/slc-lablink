using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using Classroom.Client;

namespace Classroom.Server;

sealed class RoomWorkflow(School school, Room room, StationPairings pairings, TimeProvider clock)
{
    private sealed record Saved(RoomSeat[] Seats, HelpTicket[] Help, FileCollection[] Collections,
        RoomMapSettings? Map = null, long MapRevision = 0);
    private sealed record PendingPower(PowerOrder Order, Guid Pairing);
    private sealed record PowerServiceObservation(Guid Pairing, DateTimeOffset Seen, IPAddress? Address);
    private readonly Dictionary<string, PowerServiceObservation> powerServices = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private readonly string path = Path.ChangeExtension(school.Data, ".workflow.json");
    private readonly string files = Path.ChangeExtension(school.Data, ".submissions");
    private Saved state = Load(Path.ChangeExtension(school.Data, ".workflow.json"));
    private readonly Dictionary<string, PendingPower> power = new(StringComparer.Ordinal);
    private readonly HashSet<(Guid Round, string Device)> uploads = [];
    private DateTimeOffset Now => clock.GetUtcNow();

    private static Saved Load(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<Saved>(File.ReadAllText(path), Config.Json) ?? new([], [], [])
        : new([], [], []);

    private void Save(Saved next)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(next, Config.Json));
            File.Move(temp, path, overwrite: true);
            state = next;
        }
        finally { File.Delete(temp); }
    }

    private Dictionary<string, Desk> Paired() => room.Desks().ToDictionary(item => item.Id, StringComparer.Ordinal);
    private static bool Matches(Dictionary<string, Desk> paired, string device, Guid id) =>
        paired.TryGetValue(device, out var desk) && desk.PairingId == id;

    public RoomSeat[] Seats()
    {
        var paired = Paired();
        lock (gate) return state.Seats.Where(seat => seat.Cell is { Column: < 5 } && Matches(paired, seat.Device, seat.Pairing)).ToArray();
    }

    public RoomMap Map()
    {
        var paired = Paired();
        lock (gate) return Snapshot(paired);
    }

    private RoomMap Snapshot(Dictionary<string, Desk> paired)
    {
        var seats = state.Seats.Where(seat => Matches(paired, seat.Device, seat.Pairing)).ToList();
        var settings = state.Map ?? new RoomMapSettings(
            Math.Min(RoomMapSettings.MaxRows, Math.Max(4, Math.Max((paired.Count + 4) / 5, seats.Select(seat => seat.Row + 1)
                .DefaultIfEmpty().Max()) + 1)), 5, RoomFront.Top, RoomGrouping.Horizontal, []);
        var assigned = seats.Select(seat => seat.Device).ToHashSet(StringComparer.Ordinal);
        var occupied = seats.Select(seat => seat.Cell).OfType<RoomCell>().ToHashSet();
        var next = 0;
        foreach (var (id, desk) in paired.OrderBy(item => item.Key.Length).ThenBy(item => item.Key, StringComparer.Ordinal))
        {
            if (assigned.Contains(id)) continue;
            RoomCell? cell = null;
            if (state.Map is null)
            {
                while (next < settings.Rows * settings.Columns)
                {
                    var candidate = new RoomCell(next / settings.Columns, next % settings.Columns);
                    next++;
                    if (occupied.Add(candidate)) { cell = candidate; break; }
                }
            }
            seats.Add(new RoomSeat(id, desk.PairingId!.Value, cell?.Row ?? -1, cell?.Column ?? -1));
        }
        return new(state.MapRevision, settings, seats.OrderBy(seat => seat.Device.Length)
            .ThenBy(seat => seat.Device, StringComparer.Ordinal).ToArray());
    }

    private static bool ValidIssue(string? issue) => issue is null ||
        issue.Length <= 120 && !issue.Any(char.IsControl);

    private static bool ValidMap(RoomMapSettings? map, RoomSeat[]? seats)
    {
        if (map is null || map.Rows is < 1 or > RoomMapSettings.MaxRows ||
            map.Columns is < 1 or > RoomMapSettings.MaxColumns ||
            !Enum.IsDefined(map.Front) || !Enum.IsDefined(map.Grouping) ||
            map.Aisles is null || map.Aisles.Length > map.Rows * map.Columns ||
            map.Aisles.Any(cell => cell is null || !map.Contains(cell)) ||
            map.Administrator is { } administrator && (!map.Contains(administrator) || map.AdministratorDock is not null) ||
            map.AdministratorDock is { } dock && (!Enum.IsDefined(dock.Side) || !Enum.IsDefined(dock.Alignment)) ||
            seats is null) return false;

        var used = map.Aisles.ToHashSet();
        if (used.Count != map.Aisles.Length || map.Administrator is { } position && !used.Add(position)) return false;
        if (map.DoorCells.Length > map.Rows * map.Columns ||
            map.DoorCells.Any(cell => cell is null || !map.IsBoundary(cell) || !used.Add(cell))) return false;
        var devices = new HashSet<string>(StringComparer.Ordinal);
        return seats.All(seat => seat is not null && !string.IsNullOrEmpty(seat.Device) && devices.Add(seat.Device) &&
            ValidIssue(seat.Issue) && (seat.Cell is { } cell ? map.Contains(cell) && used.Add(cell) : seat is { Row: -1, Column: -1 }));
    }

    public IResult SaveMap(RoomMap request)
    {
        var paired = Paired();
        if (request.Seats is null || request.Seats.Length > school.Devices.Length || !ValidMap(request.Settings, request.Seats))
            return Results.BadRequest();
        lock (gate)
        {
            if (state.MapRevision != request.Revision ||
                request.Seats.Any(seat => !Matches(paired, seat.Device, seat.Pairing))) return Results.Conflict();

            var existing = Snapshot(paired).Seats.ToDictionary(seat => seat.Device, StringComparer.Ordinal);
            var submitted = request.Seats.Select(seat => seat.Device).ToHashSet(StringComparer.Ordinal);
            var seats = request.Seats.Select(seat => seat with { Issue = existing[seat.Device].Issue })
                .Concat(existing.Values.Where(seat => !submitted.Contains(seat.Device)).Select(seat => seat.At(null))).ToArray();
            Save(state with { Seats = seats, Map = request.Settings, MapRevision = state.MapRevision + 1 });
            return Results.Ok(Snapshot(paired));
        }
    }

    public IResult SaveIssue(RoomSeatIssue request)
    {
        var paired = Paired();
        if (request.Device is null || !ValidIssue(request.Issue)) return Results.BadRequest();
        if (!Matches(paired, request.Device, request.Pairing)) return Results.Conflict();
        lock (gate)
        {
            var seat = Snapshot(paired).Seats.Single(item => item.Device == request.Device);
            seat = seat with { Issue = string.IsNullOrWhiteSpace(request.Issue) ? null : request.Issue.Trim() };
            var seats = state.Seats.Where(item => item.Device != seat.Device && Matches(paired, item.Device, item.Pairing)).Append(seat).ToArray();
            Save(state with { Seats = seats, MapRevision = state.MapRevision + 1 });
            return Results.Ok(Snapshot(paired));
        }
    }

    public IResult SaveSeats(RoomSeat[] changes)
    {
        var paired = Paired();
        if (changes.Length is < 1 || changes.Length > paired.Count ||
            changes.Any(seat => seat is null || seat.Device is null || !Matches(paired, seat.Device, seat.Pairing) ||
                seat.Row is < 0 or >= RoomMapSettings.MaxRows || seat.Column is < 0 or >= 5 ||
                seat.Issue is { Length: > 120 } || seat.Issue?.Any(char.IsControl) == true) ||
            changes.Select(seat => seat.Device).Distinct(StringComparer.Ordinal).Count() != changes.Length) return Results.BadRequest();

        lock (gate)
        {
            var replaced = changes.Select(seat => seat.Device).ToHashSet(StringComparer.Ordinal);
            var seats = state.Seats.Where(seat => Matches(paired, seat.Device, seat.Pairing) && !replaced.Contains(seat.Device))
                .Concat(changes.Select(seat => seat with { Issue = string.IsNullOrWhiteSpace(seat.Issue) ? null : seat.Issue.Trim() }))
                .ToArray();
            if (state.Map is { } map ? !ValidMap(map, seats) :
                seats.Select(seat => (seat.Row, seat.Column)).Distinct().Count() != seats.Length) return Results.Conflict();
            Save(state with { Seats = seats, MapRevision = state.MapRevision + 1 });
            return Results.NoContent();
        }
    }

    public Desk[] Desks()
    {
        var desks = Paired();
        lock (gate) return desks.Values.Select(desk => desk with
        {
            ServiceIssue = state.Seats.FirstOrDefault(seat => seat.Device == desk.Id && desk.PairingId == seat.Pairing)?.Issue
        }).ToArray();
    }

    public HelpTicket[] Help()
    {
        var paired = Paired();
        lock (gate) return state.Help.Where(item => item.Resolved is null && Matches(paired, item.Device, item.Pairing))
            .OrderBy(item => item.Opened).ToArray();
    }

    public IResult AskHelp(string device)
    {
        if (pairings.PairingId(device) is not { } pairing) return Results.Conflict();
        lock (gate)
        {
            if (state.Help.Any(item => item.Pairing == pairing && item.Resolved is null)) return Results.NoContent();
            var help = state.Help.Where(item => item.Resolved is null && item.Device != device ||
                item.Resolved > Now.AddDays(-7)).ToArray();
            Save(state with { Help = [.. help, new(Guid.NewGuid(), device, pairing, Now)] });
            return Results.NoContent();
        }
    }

    public IResult ResolveHelp(Guid id)
    {
        lock (gate)
        {
            if (!state.Help.Any(item => item.Id == id)) return Results.NotFound();
            Save(state with { Help = state.Help.Select(item => item.Id == id && item.Resolved is null
                ? item with { Resolved = Now } : item).ToArray() });
            return Results.NoContent();
        }
    }

    public FileCollection[] Collections()
    {
        lock (gate) return state.Collections.OrderByDescending(item => item.Opened).ToArray();
    }

    public IResult OpenCollection(CollectionStart request)
    {
        var paired = Paired();
        if (request.Title is not { Length: > 0 and <= 100 } || request.Title.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(request.Title) || !ValidTargets(request.Devices, paired)) return Results.BadRequest();
        var targets = request.Devices.Select(device => new CollectionTarget(device, paired[device].PairingId!.Value)).ToArray();
        lock (gate)
        {
            if (state.Collections.Any(item => !item.Closed)) return Results.Conflict();
            var next = new FileCollection(Guid.NewGuid(), request.Title.Trim(), Now, false, targets, []);
            Save(state with { Collections = [.. state.Collections, next] });
            return Results.Ok(next);
        }
    }

    public IResult CloseCollection(Guid id)
    {
        lock (gate)
        {
            if (!state.Collections.Any(item => item.Id == id)) return Results.NotFound();
            Save(state with { Collections = state.Collections.Select(item =>
                item.Id == id ? item with { Closed = true } : item).ToArray() });
            return Results.NoContent();
        }
    }

    public StationCollection[] StationCollections(string device)
    {
        var pairing = pairings.PairingId(device);
        lock (gate) return state.Collections.Where(item => !item.Closed && item.Targets.Any(target =>
            target.Device == device && target.Pairing == pairing)).Select(item => new StationCollection(item.Id,
                item.Title, item.Files.Any(file => file.Device == device))).ToArray();
    }

    public async Task<IResult> Submit(HttpContext context, string device, Guid id)
    {
        var pairing = pairings.PairingId(device);
        var name = context.Request.Query["name"].ToString();
        if (!ManagementLimits.ValidFilename(name) ||
            context.Request.ContentLength is not (> 0 and <= ManagementLimits.MaxFileBytes)) return Results.BadRequest();
        var size = checked((int)context.Request.ContentLength.Value);
        lock (gate)
        {
            if (state.Collections.FirstOrDefault(item => item.Id == id && !item.Closed &&
                item.Targets.Any(target => target.Device == device && target.Pairing == pairing)) is not { } collection)
                return Results.NotFound();
            if (collection.Files.Any(file => file.Device == device) || !uploads.Add((id, device))) return Results.Conflict();
        }
        var submission = new CollectionFile(Guid.NewGuid(), device, name, size, Now);
        var destination = FilePath(id, submission.Id);
        bool completed = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using (var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                await context.Request.Body.CopyToAsync(stream, context.RequestAborted);
                if (stream.Length != size) return Results.BadRequest();
            }
            var currentPairing = pairings.PairingId(device);
            lock (gate)
            {
                if (pairing != currentPairing || state.Collections.FirstOrDefault(item => item.Id == id && !item.Closed) is not { } collection)
                    return Results.Conflict();
                Save(state with { Collections = state.Collections.Select(item => item.Id == id
                    ? item with { Files = [.. collection.Files, submission] } : item).ToArray() });
                completed = true;
            }
            return Results.Ok(submission);
        }
        finally
        {
            lock (gate) uploads.Remove((id, device));
            if (!completed) File.Delete(destination);
        }
    }

    public IResult Download(Guid id, Guid file)
    {
        lock (gate)
        {
            var entry = state.Collections.FirstOrDefault(item => item.Id == id)?.Files.FirstOrDefault(item => item.Id == file);
            var destination = FilePath(id, file);
            return entry is not null && File.Exists(destination)
                ? Results.File(destination, "application/octet-stream", entry.Name) : Results.NotFound();
        }
    }

    private string FilePath(Guid id, Guid file) => Path.GetFullPath(Path.Combine(files, id.ToString("N"), file.ToString("N")));

    private static bool ValidTargets(string[]? devices, Dictionary<string, Desk> paired) => devices is { Length: > 0 } &&
        devices.Length <= paired.Count && devices.All(id => id is not null && paired.GetValueOrDefault(id)?.PairingId is not null) &&
        devices.Distinct(StringComparer.Ordinal).Count() == devices.Length;

    private PowerOrder View(PendingPower entry)
    {
        var order = entry.Order;
        var left = Math.Max(0, (int)Math.Ceiling((order.Due - Now).TotalSeconds));
        var status = order.Status switch
        {
            "scheduled" when Now > order.Due.AddSeconds(8) => "expired",
            "committed" when Now > order.Due.AddSeconds(20) => "unconfirmed",
            _ => order.Status
        };
        return order with { SecondsLeft = left, Status = status };
    }

    public PowerOrder[] PowerOrders()
    {
        var paired = Paired();
        lock (gate) return power.Values.Where(item => Matches(paired, item.Order.Device, item.Pairing))
            .Select(View).OrderBy(item => item.Device.Length).ThenBy(item => item.Device, StringComparer.Ordinal).ToArray();
    }

    private PowerServiceObservation? ActivePowerService(Desk desk) =>
        powerServices.TryGetValue(desk.Id, out var service) && service.Pairing == desk.PairingId &&
        Now - service.Seen < TimeSpan.FromSeconds(15) ? service : null;

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static HashSet<IPAddress>? LocalAddresses(IPAddress? incoming = null)
    {
        try
        {
            var result = NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(item => Normalize(item.Address)).ToHashSet();
            if (incoming is not null) result.Add(Normalize(incoming));
            return result;
        }
        catch (NetworkInformationException) { return null; }
    }

    private IEnumerable<IPAddress> PowerAddresses(Desk desk)
    {
        if (desk.Online && IPAddress.TryParse(desk.Address, out var station)) yield return Normalize(station);
        if (ActivePowerService(desk)?.Address is { } service) yield return service;
    }

    private PowerBlockReason PowerBlock(Desk desk, IEnumerable<Desk> roomDesks, HashSet<IPAddress>? local, IPAddress? claimant = null)
    {
        var addresses = PowerAddresses(desk).ToHashSet();
        if (claimant is not null) addresses.Add(Normalize(claimant));
        if (desk.PowerBlock == PowerBlockReason.SharedHost ||
            addresses.Any(address => IPAddress.IsLoopback(address) || local?.Contains(address) == true) ||
            roomDesks.Any(other => other.Id != desk.Id && PowerAddresses(other).Any(addresses.Contains)))
            return PowerBlockReason.SharedHost;
        return local is null || addresses.Count == 0 ? PowerBlockReason.UnverifiedHost : desk.PowerBlock;
    }

    private static string BlockStatus(PowerBlockReason reason) =>
        reason == PowerBlockReason.SharedHost ? "shared-host" : "unverified-host";

    public IResult SetPower(PowerOrderRequest request)
    {
        var paired = Paired();
        if (!ValidTargets(request.Devices, paired) || (request.Action is not null &&
            (request.Action is not (DeviceAction.Shutdown or DeviceAction.Restart) || request.Seconds is < 10 or > 600)))
            return Results.BadRequest();
        var local = request.Action is null ? null : LocalAddresses();
        lock (gate)
        {
            var result = new List<PowerOrder>();
            var due = Now.AddSeconds(request.Seconds);
            foreach (var id in request.Devices)
            {
                var desk = paired[id];
                if (power.TryGetValue(id, out var prior) && prior.Pairing != desk.PairingId) prior = null;
                var previous = prior is null ? null : View(prior);
                if (request.Action is { } action)
                {
                    if (previous is { Status: "scheduled" or "committed" })
                    { result.Add(previous); continue; }
                    var serviceManaged = ActivePowerService(desk) is not null;
                    var block = PowerBlock(desk, paired.Values, local);
                    var status = !serviceManaged && !desk.Online ? "offline" :
                        block != PowerBlockReason.None ? BlockStatus(block) :
                        !serviceManaged && !desk.Workflow ? "unsupported" : "scheduled";
                    var order = new PowerOrder(Guid.NewGuid(), id, action, due, request.Seconds, status, ServiceManaged: serviceManaged);
                    power[id] = new(order, desk.PairingId!.Value);
                    result.Add(order);
                }
                else if (prior is not null && previous is not null)
                {
                    if (previous.Status == "scheduled")
                        power[id] = prior with { Order = previous = previous with { Status = "cancelled", SecondsLeft = 0 } };
                    result.Add(previous);
                }
            }
            return Results.Ok(result.ToArray());
        }
    }

    public PowerOrder? Pending(string device)
    {
        var pairing = pairings.PairingId(device);
        lock (gate) return power.TryGetValue(device, out var entry) && entry.Pairing == pairing &&
            View(entry) is { Status: "scheduled" } order ? order : null;
    }

    public PowerServiceDispatch PollPowerService(string device, IPAddress? address)
    {
        var pairing = pairings.PairingId(device);
        if (pairing is null) return new(null);
        lock (gate)
        {
            powerServices[device] = new(pairing.Value, Now, address is null ? null : Normalize(address));
            return new(power.TryGetValue(device, out var entry) && entry.Pairing == pairing &&
                View(entry) is { Status: "scheduled", ServiceManaged: true } order ? order : null);
        }
    }

    public IResult ClaimPower(string device, Guid id, IPAddress? address, IPAddress? localAddress, bool serviceManaged = false)
    {
        var paired = Paired();
        if (!paired.TryGetValue(device, out var desk)) return Results.Conflict();
        var local = LocalAddresses(localAddress);
        lock (gate)
        {
            if (!power.TryGetValue(device, out var entry) || entry.Pairing != desk.PairingId || entry.Order.Id != id ||
                View(entry) is not { Status: "scheduled", SecondsLeft: 0 } due || due.ServiceManaged != serviceManaged)
                return Results.Conflict();
            var block = address is null ? PowerBlockReason.UnverifiedHost : PowerBlock(desk, paired.Values, local, address);
            if (block != PowerBlockReason.None)
            {
                power[device] = entry with { Order = due with { Status = BlockStatus(block) } };
                return Results.Conflict();
            }
            power[device] = entry with { Order = due with { Status = "committed" } };
            return Results.Ok(due.Action);
        }
    }

    public IResult ReportPower(string device, PowerReceipt receipt)
    {
        if (!Enum.IsDefined(receipt.BlockReason) || receipt.WindowsError is <= 0 ||
            receipt.WindowsError is not null && (receipt.Success || receipt.BlockReason != PowerBlockReason.None) ||
            receipt.Success && receipt.BlockReason != PowerBlockReason.None)
            return Results.BadRequest();
        var pairing = pairings.PairingId(device);
        lock (gate)
        {
            if (!power.TryGetValue(device, out var entry) || entry.Pairing != pairing ||
                entry.Order.Id != receipt.Id || entry.Order.Status != "committed") return Results.Conflict();
            power[device] = entry with
            {
                Order = entry.Order with
                {
                    Status = receipt.BlockReason != PowerBlockReason.None ? BlockStatus(receipt.BlockReason) :
                        receipt.Success ? "submitted" : "failed",
                    WindowsError = receipt.WindowsError
                }
            };
            return Results.NoContent();
        }
    }
}
