using System.Text.Json;
using LFHub.Db;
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

    /// Fork: Pager's pages and replies, as lfhub.pager_messages holds them.
    public List<PagerMessage> PagerMessages { get; } = [];

    public Task AddPagerMessageAsync(PagerMessage message, DateTime keepSince)
    {
        PagerMessages.RemoveAll(m => m.PatientId == message.PatientId && m.SentAt < keepSince);
        PagerMessages.Add(message with { DoneBy = null, DoneByName = null, DoneAt = null });
        return Task.CompletedTask;
    }

    public Task<List<PagerMessage>> PagerMessagesAsync(Guid patientId, DateTime since) =>
        Task.FromResult(PagerMessages.Where(m => m.PatientId == patientId && m.SentAt > since)
            .OrderBy(m => m.SentAt).ThenBy(m => m.Id).ToList());

    public Task<PagerMessage?> PagerMessageAsync(Guid patientId, Guid id) =>
        Task.FromResult(PagerMessages.FirstOrDefault(m => m.PatientId == patientId && m.Id == id));

    public Task<bool> PagerMessageDoneAsync(Guid patientId, Guid id, Guid by, string byName, DateTime at)
    {
        var index = PagerMessages.FindIndex(m => m.PatientId == patientId && m.Id == id && !m.Reply && m.DoneBy is null);
        if (index < 0) return Task.FromResult(false);
        PagerMessages[index] = PagerMessages[index] with { DoneBy = by, DoneByName = byName, DoneAt = at };
        return Task.FromResult(true);
    }
}
