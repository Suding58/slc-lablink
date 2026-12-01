using System.Net;
using Classroom.Client;

namespace Classroom.WebFirewall;

internal sealed class PowerService
{
    private readonly RuntimeJournal journal = new("Student", "power-service");
    private PowerReceipt? receipt;

    public async Task Poll(ClassroomApi api, CancellationToken stop)
    {
        try
        {
            await Flush(api, stop);
            var dispatch = await api.Get<PowerServiceDispatch>("api/station/workflow/power/service", stop);
            if (dispatch.Order is not { ServiceManaged: true, SecondsLeft: 0 } order ||
                order.Action is not (DeviceAction.Shutdown or DeviceAction.Restart)) return;
            var confirmed = await api.Post<DeviceAction>($"api/station/workflow/power/service/{order.Id:D}/claim", new { }, stop);
            if (stop.IsCancellationRequested) return;
            var block = PowerBlockReason.None;
            int? error = confirmed == order.Action ? WindowsPower.Request(confirmed, api.Origin, out block) : null;
            receipt = new(order.Id, error == 0, error is > 0 && block == PowerBlockReason.None ? error : null, block);
            if (!receipt.Success) journal.Write("power_request_failed", reason: block != PowerBlockReason.None ? block.ToString() :
                error is { } code ? $"Windows error {code}" : "Unexpected device action");
            await Flush(api, stop);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or
            System.Text.Json.JsonException) { }
    }

    private async Task Flush(ClassroomApi api, CancellationToken stop)
    {
        if (receipt is null) return;
        try
        {
            await api.Post("api/station/workflow/power/report", receipt, stop);
            receipt = null;
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
        { receipt = null; }
    }
}
