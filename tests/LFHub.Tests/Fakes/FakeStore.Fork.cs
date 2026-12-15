using System.Text.Json;
using LFHub.Engine.Alarms;

namespace LFHub.Tests.Fakes;

internal sealed partial class FakeStore
{
    /// Fork: POST /v1/device/alarm/{id}/handled on a device linked to the one that called it.
    public Task AlarmHandledAsync(Guid deviceId, Guid alarmId)
    {
        AlarmHandled(deviceId, alarmId);
        return Task.CompletedTask;
    }

    /// Fork: a snooze begun on the device's watch, as HubStore.WatchSnoozeAsync writes it.
    public Task WatchSnoozeAsync(Guid deviceId, Guid alarmId, DateTime until)
    {
        var row = Devices[deviceId];
        var state = row.AlarmState ?? new AlarmState();
        var snoozes = state.WatchSnoozes is { } earlier
            ? new Dictionary<Guid, DateTime>(earlier)
            : new Dictionary<Guid, DateTime>();
        snoozes[alarmId] = until;
        state.WatchSnoozes = snoozes;
        row.AlarmStateJson = JsonSerializer.Serialize(state);
        row.AlarmRev++;
        return Task.CompletedTask;
    }

    /// Fork: the receipt is kept and not used up yet, as HubStore.ReceiptOutstandingAsync reads it.
    public Task<bool> ReceiptOutstandingAsync(string tokenHash) => Task.FromResult(Receipts.ContainsKey(tokenHash));
}
