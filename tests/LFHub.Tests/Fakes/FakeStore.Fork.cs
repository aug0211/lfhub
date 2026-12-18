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

    /// Fork: a receipt used up and its alarm marked delivered, as HubStore.RedeemReceiptAsync writes it.
    public Task<(Guid DeviceId, Guid AlarmId, bool Recorded)?> RedeemReceiptAsync(string tokenHash, DateTime at)
    {
        if (!Receipts.Remove(tokenHash, out var receipt) || receipt.ExpiresAt <= at)
            return Task.FromResult<(Guid DeviceId, Guid AlarmId, bool Recorded)?>(null);
        var row = Devices[receipt.DeviceId];
        var recorded = false;
        if (row.ActiveAlarm is { DeliveredAt: null } active && active.AlarmId == receipt.AlarmId &&
            active.FiredAt == receipt.FiredAt)
        {
            row.ActiveAlarmJson = JsonSerializer.Serialize(active with { DeliveredAt = at }, Web);
            recorded = true;
        }
        return Task.FromResult<(Guid DeviceId, Guid AlarmId, bool Recorded)?>((receipt.DeviceId, receipt.AlarmId, recorded));
    }

    /// Fork: Pager's pages and replies, as lfhub.pager_messages holds them.
    public List<PagerMessage> PagerMessages { get; } = [];

    public Task AddPagerMessageAsync(PagerMessage message, DateTime keepSince)
    {
        PagerMessages.RemoveAll(m => m.PatientId == message.PatientId && m.SentAt < keepSince);
        PagerMessages.Add(message with { DoneBy = null, DoneByName = null, DoneAt = null, CanceledAt = null });
        return Task.CompletedTask;
    }

    public Task<List<PagerMessage>> PagerMessagesAsync(Guid patientId, DateTime since) =>
        Task.FromResult(PagerMessages.Where(m => m.PatientId == patientId && m.SentAt > since)
            .OrderBy(m => m.SentAt).ThenBy(m => m.Id).ToList());

    public Task<PagerMessage?> PagerMessageAsync(Guid patientId, Guid id) =>
        Task.FromResult(PagerMessages.FirstOrDefault(m => m.PatientId == patientId && m.Id == id));

    public Task<bool> PagerMessageDoneAsync(Guid patientId, Guid id, Guid by, string byName, DateTime at)
    {
        var index = Open(patientId, id);
        if (index < 0) return Task.FromResult(false);
        PagerMessages[index] = PagerMessages[index] with { DoneBy = by, DoneByName = byName, DoneAt = at };
        return Task.FromResult(true);
    }

    public Task<bool> PagerMessageCancelAsync(Guid patientId, Guid id, DateTime at)
    {
        var index = Open(patientId, id);
        if (index < 0) return Task.FromResult(false);
        PagerMessages[index] = PagerMessages[index] with { CanceledAt = at };
        return Task.FromResult(true);
    }

    /// Fork: where the patient's page <paramref name="id"/> is, while it is neither done nor canceled; -1 otherwise.
    private int Open(Guid patientId, Guid id) => PagerMessages.FindIndex(m =>
        m.PatientId == patientId && m.Id == id && !m.Reply && m.DoneBy is null && m.CanceledAt is null);
}
