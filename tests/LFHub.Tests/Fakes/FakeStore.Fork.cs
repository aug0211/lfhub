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
        PagerMessages.Add(message with
        {
            DoneBy = null,
            DoneByName = null,
            DoneAt = null,
            CanceledAt = null,
            ReplacedBy = null,
            ReplacedAt = null,
            ExpiredAt = null,
        });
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

    public Task<bool> PagerMessageReplacedAsync(Guid patientId, Guid id, Guid by, DateTime at)
    {
        var index = Open(patientId, id);
        if (index < 0 || PagerMessages[index].UntilTaken) return Task.FromResult(false);
        PagerMessages[index] = PagerMessages[index] with { ReplacedBy = by, ReplacedAt = at };
        return Task.FromResult(true);
    }

    public Task<bool> PagerMessageExpiredAsync(Guid patientId, Guid id, DateTime at)
    {
        var index = Open(patientId, id);
        if (index < 0 || !(PagerMessages[index].ExpiresAt <= at)) return Task.FromResult(false);
        PagerMessages[index] = PagerMessages[index] with { ExpiredAt = at };
        return Task.FromResult(true);
    }

    /// Fork: the voice clips kept with pages, by page.
    public Dictionary<Guid, byte[]> PagerVoices { get; } = [];

    public Task SetPagerVoiceAsync(Guid pageId, ReadOnlyMemory<byte> audio)
    {
        if (PagerMessages.Any(m => m.Id == pageId)) PagerVoices[pageId] = audio.ToArray();
        return Task.CompletedTask;
    }

    public Task<byte[]?> PagerVoiceAsync(Guid patientId, Guid pageId) =>
        Task.FromResult(PagerMessages.Any(m => m.Id == pageId && m.PatientId == patientId)
            && PagerVoices.TryGetValue(pageId, out var audio) ? audio : null);

    /// Fork: Pager's receipts, as lfhub.pager_receipts holds them, with each one's token hash.
    public List<(PagerReceipt Receipt, string TokenHash)> PagerReceipts { get; } = [];

    public Task AddPagerReceiptsAsync(Guid pageId, IReadOnlyList<PagerReceiptToken> receipts)
    {
        foreach (var receipt in receipts)
        {
            if (PagerReceipts.Any(r => r.Receipt.PageId == pageId && r.Receipt.PersonId == receipt.PersonId)) continue;
            PagerReceipts.Add((new PagerReceipt(pageId, receipt.PersonId, receipt.PersonName, null, null),
                receipt.TokenHash));
        }
        return Task.CompletedTask;
    }

    public Task<(bool Known, Guid? PatientId)> PagerDeliveredAsync(string tokenHash, DateTime at)
    {
        var index = PagerReceipts.FindIndex(r => r.TokenHash == tokenHash);
        if (index < 0) return Task.FromResult<(bool, Guid?)>((false, null));
        var (receipt, hash) = PagerReceipts[index];
        if (receipt.DeliveredAt is not null) return Task.FromResult<(bool, Guid?)>((true, null));
        PagerReceipts[index] = (receipt with { DeliveredAt = at }, hash);
        var patient = PagerMessages.FirstOrDefault(m => m.Id == receipt.PageId)?.PatientId;
        return Task.FromResult<(bool, Guid?)>((true, patient));
    }

    public Task<int> PagerReadAsync(Guid patientId, Guid personId, IReadOnlyCollection<Guid> pageIds, DateTime at)
    {
        var count = 0;
        for (var i = 0; i < PagerReceipts.Count; i++)
        {
            var (receipt, hash) = PagerReceipts[i];
            if (receipt.PersonId != personId || receipt.ReadAt is not null || !pageIds.Contains(receipt.PageId)
                || !PagerMessages.Any(m => m.Id == receipt.PageId && m.PatientId == patientId)) continue;
            PagerReceipts[i] = (receipt with { ReadAt = at, DeliveredAt = receipt.DeliveredAt ?? at }, hash);
            count++;
        }
        return Task.FromResult(count);
    }

    public Task<List<PagerReceipt>> PagerReceiptsAsync(Guid patientId, DateTime since) =>
        Task.FromResult(PagerReceipts.Select(r => r.Receipt)
            .Where(r => PagerMessages.Any(m => m.Id == r.PageId && m.PatientId == patientId && m.SentAt > since))
            .ToList());

    /// Fork: tapbacks, as lfhub.pager_reactions holds them.
    public List<PagerReaction> PagerReactions { get; } = [];

    public Task SetPagerReactionAsync(Guid pageId, Guid personId, string personName, string? emoji, DateTime at)
    {
        PagerReactions.RemoveAll(r => r.PageId == pageId && r.PersonId == personId);
        if (emoji is not null) PagerReactions.Add(new PagerReaction(pageId, personId, personName, emoji, at));
        return Task.CompletedTask;
    }

    public Task<List<PagerReaction>> PagerReactionsAsync(Guid patientId, DateTime since) =>
        Task.FromResult(PagerReactions
            .Where(r => PagerMessages.Any(m => m.Id == r.PageId && m.PatientId == patientId && m.SentAt > since))
            .ToList());

    /// Fork: users' photos, as lfhub.user_photos holds them, by their phone's id.
    public Dictionary<Guid, (byte[] Photo, DateTime At)> UserPhotos { get; } = new();

    public Task SetUserPhotoAsync(Guid personId, byte[] photo, DateTime at)
    {
        UserPhotos[personId] = (photo, at);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteUserPhotoAsync(Guid personId) => Task.FromResult(UserPhotos.Remove(personId));

    public Task<(byte[] Photo, DateTime At)?> UserPhotoAsync(Guid personId) =>
        Task.FromResult<(byte[], DateTime)?>(UserPhotos.TryGetValue(personId, out var photo) ? photo : null);

    public Task<Dictionary<Guid, DateTime>> UserPhotoTimesAsync(Guid patientId) =>
        Task.FromResult(UserPhotos.ToDictionary(p => p.Key, p => p.Value.At));

    /// Fork: where the patient's page <paramref name="id"/> is, while it is neither done nor canceled; -1 otherwise.
    private int Open(Guid patientId, Guid id) => PagerMessages.FindIndex(m =>
        m.PatientId == patientId && m.Id == id && !m.Reply && m.DoneBy is null && m.CanceledAt is null
        && m.ReplacedBy is null && m.ExpiredAt is null);
}
