using System.Text.Json;
using Classroom.Client;

namespace Classroom.Server;

internal sealed class ScreenNoticeStore(School school, Room room, StationPairings pairings)
{
    private sealed record Delivery(string Device, string Binding, ScreenNoticeStage Stage = ScreenNoticeStage.Waiting,
        DateTimeOffset? DisplayedAt = null);
    private sealed record Batch(ScreenNotice Notice, DateTimeOffset SentAt, Delivery[] Deliveries);

    private readonly object gate = new();
    private readonly string path = Path.ChangeExtension(school.Data, ".notices.json");
    private Batch[]? batches;

    public IResult Send(ScreenNoticeRequest request)
    {
        var title = request.Title?.Trim();
        var message = request.Message?.Trim();
        if (!Enum.IsDefined(request.Kind) || title?.Length > ScreenNoticePresentation.MaxTitle ||
            title?.Any(char.IsControl) == true || message is not { Length: > 0 and <= ScreenNoticePresentation.MaxMessage } ||
            message.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')))
            return Results.BadRequest();

        var devices = request.All ? room.Desks().Select(desk => desk.Id).ToArray() : request.Devices;
        if (devices is not { Length: > 0 } || devices.Length > school.Devices.Length ||
            devices.Distinct(StringComparer.Ordinal).Count() != devices.Length ||
            devices.Any(id => !school.Devices.Any(device => device.Id == id)))
            return Results.BadRequest();

        var deliveries = devices.Select(id => pairings.Credential(id) is { } binding
            ? new Delivery(id, binding) : new Delivery(id, "", ScreenNoticeStage.Cancelled)).ToArray();
        if (deliveries.All(item => item.Stage == ScreenNoticeStage.Cancelled)) return Results.Conflict();
        var notice = new ScreenNotice(Guid.NewGuid(), request.Kind, string.IsNullOrEmpty(title) ? request.Kind.Label() : title, message);
        var now = DateTimeOffset.UtcNow;
        var batch = new Batch(notice, now, deliveries);
        lock (gate)
        {
            var current = Current();
            var active = current.Where(item => item.Deliveries.Any(target => Active(Effective(item, target, now)))).ToArray();
            if (active.Length >= 40)
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            Save([batch, .. active, .. current.Except(active).OrderByDescending(item => item.SentAt).Take(59)]);
            return Results.Ok(Status(batch, now));
        }
    }

    public ScreenNoticeBatch[] Recent()
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            return Current().Select(batch => Status(batch, now)).ToArray();
        }
    }

    public ScreenNotice? Next(string device, string binding)
    {
        lock (gate)
        {
            Batch[] current;
            try { current = Current(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
            var now = DateTimeOffset.UtcNow;
            return current.Select(batch => (Batch: batch, Target: batch.Deliveries.FirstOrDefault(item =>
                    item.Device == device && item.Binding == binding && Active(Effective(batch, item, now)))))
                .Where(item => item.Target is not null)
                .OrderByDescending(item => item.Batch.Notice.Kind == ScreenNoticeKind.Urgent)
                .ThenByDescending(item => item.Target!.Stage == ScreenNoticeStage.Displayed)
                .ThenBy(item => item.Batch.SentAt).FirstOrDefault().Batch?.Notice;
        }
    }

    public IResult Report(string device, string binding, ScreenNoticeReceipt[] receipts)
    {
        if (receipts.Length is 0 or > 40 || receipts.Any(item => item is null || item.Stage is
            not (ScreenNoticeStage.Displayed or ScreenNoticeStage.Acknowledged or ScreenNoticeStage.Dismissed or ScreenNoticeStage.Finished)))
            return Results.BadRequest();
        lock (gate)
        {
            var next = Current().ToArray();
            bool changed = false;
            var now = DateTimeOffset.UtcNow;
            foreach (var receipt in receipts)
            {
                var index = Array.FindIndex(next, batch => batch.Notice.Id == receipt.Id);
                if (index < 0) continue;
                var batch = next[index];
                var prior = batch.Deliveries.FirstOrDefault(item => item.Device == device && item.Binding == binding);
                if (prior is null || !Active(prior.Stage) || prior.Stage == receipt.Stage ||
                    !CanReport(batch.Notice.Kind, receipt.Stage))
                    continue;
                next[index] = batch with { Deliveries = batch.Deliveries.Select(item => item == prior
                    ? item with { Stage = receipt.Stage, DisplayedAt = item.DisplayedAt ?? now } : item).ToArray() };
                changed = true;
            }
            if (changed) Save(next);
        }
        return Results.NoContent();
    }

    public IResult Cancel(Guid id)
    {
        lock (gate)
        {
            var next = Current().ToArray();
            var index = Array.FindIndex(next, batch => batch.Notice.Id == id);
            if (index < 0) return Results.NotFound();
            var batch = next[index];
            var now = DateTimeOffset.UtcNow;
            var deliveries = batch.Deliveries.Select(item => Active(Effective(batch, item, now))
                ? item with { Stage = ScreenNoticeStage.Cancelled } : item).ToArray();
            if (!deliveries.SequenceEqual(batch.Deliveries))
            {
                next[index] = batch with { Deliveries = deliveries };
                Save(next);
            }
        }
        return Results.NoContent();
    }

    private Batch[] Current() => batches ??= File.Exists(path)
        ? JsonSerializer.Deserialize<Batch[]>(File.ReadAllText(path), Config.Json) ?? [] : [];

    private void Save(Batch[] next)
    {
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(next, Config.Json));
            File.Move(temporary, path, overwrite: true);
            batches = next;
        }
        finally { File.Delete(temporary); }
    }

    private ScreenNoticeBatch Status(Batch batch, DateTimeOffset now) => new(batch.Notice, batch.SentAt,
        batch.Deliveries.Select(item => new ScreenNoticeTarget(item.Device, Effective(batch, item, now), item.DisplayedAt)).ToArray());

    private static bool Active(ScreenNoticeStage stage) => stage is ScreenNoticeStage.Waiting or ScreenNoticeStage.Displayed;

    private ScreenNoticeStage Effective(Batch batch, Delivery item, DateTimeOffset now)
    {
        if (!Active(item.Stage)) return item.Stage;
        if (pairings.Credential(item.Device) != item.Binding) return ScreenNoticeStage.Cancelled;
        if (batch.Notice.Kind.Seconds() is not { } seconds) return item.Stage;
        if (item.DisplayedAt is { } shown)
            return now >= shown.AddSeconds(seconds + 4) ? ScreenNoticeStage.Finished : item.Stage;
        return now >= batch.SentAt.AddMinutes(5) ? ScreenNoticeStage.Expired : item.Stage;
    }

    private static bool CanReport(ScreenNoticeKind kind, ScreenNoticeStage stage) => stage switch
    {
        ScreenNoticeStage.Acknowledged => kind is ScreenNoticeKind.Task or ScreenNoticeKind.Urgent,
        ScreenNoticeStage.Dismissed => kind == ScreenNoticeKind.Warning,
        ScreenNoticeStage.Finished => kind.Seconds() is not null,
        _ => stage == ScreenNoticeStage.Displayed
    };
}
