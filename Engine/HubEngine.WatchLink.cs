using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine.Alarms;

namespace LFHub.Engine;

/// <summary>
/// Fork: a watch that joined the hub as a device of its own, with its alarms off, gets the alarm
/// pushes of the phone that names it in the <c>lfWatchDevice</c> client setting, so it keeps working
/// with the phone away. One device alerts, as iOS does for an iPhone app: the phone gets each alarm
/// first, and iOS shows it there or on the watch. The watch gets its own copy only when the phone
/// does not confirm the push within <see cref="WatchHoldFor"/>, or when a repeating alarm the phone
/// has rings unanswered for <see cref="WatchEscalateAfter"/>. The copy is a plain notification with
/// the watch's default sound, critical for an alarm the phone sounds as a critical alert, with the
/// watch's own Snooze and Acknowledge actions. An alarm handled on either one is handled on both.
/// </summary>
public sealed partial class HubEngine
{
    /// The client setting in which a phone names its watch's device id.
    internal const string WatchDeviceKey = "lfWatchDevice";

    /// The client setting in which a phone lists the ids of the alarms it sounds as critical alerts.
    internal const string CriticalAlarmsKey = "lfCriticalAlarms";

    /// <summary>
    /// How long the phone has to confirm an alarm push (its delivery receipt) before the watch gets
    /// the alarm: the phone is off, offline or out of reach.
    /// </summary>
    internal static readonly TimeSpan WatchHoldFor = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long a repeating alarm the phone confirmed may ring unanswered before the watch alerts
    /// too: the phone may be where no one hears it.
    /// </summary>
    internal static readonly TimeSpan WatchEscalateAfter = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Fork: how long an alarm the watch took first, the phone locked, may ring unanswered there before
    /// the phone rings too: the watch may be where no one feels it.
    /// </summary>
    internal static readonly TimeSpan PhoneEscalateAfter = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Fork: an alarm push the watch took first, the phone locked, that the phone may still need: until
    /// <see cref="CheckAt"/> the watch may confirm it, or say it is locked (<see cref="Locked"/>), and once
    /// <see cref="Confirmed"/>, the alarm may still go unanswered.
    /// </summary>
    private sealed record PhoneHold(Guid PatientId, ActiveAlarm Alarm, string ReceiptHash, DateTime CheckAt,
        bool Confirmed, bool Locked);

    private readonly ConcurrentDictionary<(Guid Phone, Guid Alarm), PhoneHold> _phoneHolds = new();

    /// Fork: the firing of each phone alarm that went to the watch first.
    private readonly ConcurrentDictionary<(Guid Phone, Guid Alarm), DateTime> _watchFirst = new();

    /// Fork: the firing of each such alarm the phone got too: its later pushes go to the phone, as before.
    private readonly ConcurrentDictionary<(Guid Phone, Guid Alarm), DateTime> _phoneJoined = new();

    /// How long a watch invite works: the watch joins with it at once.
    internal static readonly TimeSpan WatchInviteLifetime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// An alarm push to the phone that its watch may still need: until <see cref="CheckAt"/> the
    /// phone may confirm it, and once <see cref="Confirmed"/>, a repeating alarm may still go unanswered.
    /// </summary>
    private sealed record WatchHold(ActiveAlarm Alarm, string ReceiptHash, DateTime CheckAt, bool Confirmed);

    private readonly ConcurrentDictionary<(Guid Phone, Guid Alarm), WatchHold> _watchHolds = new();

    /// The firing (its time) of each phone alarm the watch has: its later pushes go to the watch at once.
    private readonly ConcurrentDictionary<(Guid Phone, Guid Alarm), DateTime> _watchJoined = new();

    private sealed record WatchInvite(Guid PatientId, Guid PhoneId, DateTime ExpiresAt);

    /// Watch invites by code, in memory only: a restart drops them, and the watch asks again.
    private readonly ConcurrentDictionary<string, WatchInvite> _watchInvites = new(StringComparer.Ordinal);

    /// The watch's notification category for an alarm with Snooze and Acknowledge.
    internal const string WatchCategory = "lfhub-watch";

    /// The watch's notification category for an alarm with Acknowledge alone ("lfhub-ack" on the phone).
    internal const string WatchAcknowledgeCategory = "lfhub-watch-ack";

    /// <summary>
    /// The earliest a snooze from the watch begins: the watch sends the time it was tapped, and one
    /// that took longer than this to reach the hub begins this long before it arrived.
    /// </summary>
    private static readonly TimeSpan WatchSnoozeLag = TimeSpan.FromMinutes(15);

    /// The phone's own alarm upload carries a snooze from the watch once its end is within this of the watch's.
    private static readonly TimeSpan WatchSnoozeMatch = TimeSpan.FromMinutes(1);

    /// The push each watch last got for each alarm, until it is replaced by a stop or handled on the watch.
    private readonly ConcurrentDictionary<(Guid Watch, Guid Alarm), ActiveAlarm> _watchAlarms = new();

    /// Watches whose push token APNs called gone, with that token; skipped until the watch registers another.
    private readonly ConcurrentDictionary<Guid, string> _watchTokenGone = new();

    /// <summary>
    /// Fork: how long a watch's left-over registration must have gone unused before it is removed, so
    /// one the watch still signs in with is never cut off.
    /// </summary>
    internal static readonly TimeSpan StaleWatchIdle = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Fork: the registrations the watch <paramref name="phone"/> links left behind, as when it joined the
    /// hub again: watch app devices of the patient with its name, older than it, that no phone links and
    /// that have gone unused for <see cref="StaleWatchIdle"/>. Their keys go with them. Never the last of
    /// the patient's admin devices.
    /// </summary>
    internal static List<Guid> StaleWatchesOf(Device phone, IReadOnlyList<Device> devices, DateTime now)
    {
        if (NamedWatch(phone) is not { } linkedId || devices.FirstOrDefault(d => d.Id == linkedId) is not { } linked)
            return [];
        var named = devices.Select(NamedWatch).OfType<Guid>().ToHashSet();
        var name = linked.Name.Trim();
        var stale = devices.Where(d => d.Id != linked.Id && d.PatientId == phone.PatientId && IsWatchApp(d)
                && !named.Contains(d.Id)
                && string.Equals(d.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)
                && d.CreatedAt < linked.CreatedAt
                && now - (d.LastSeenAt ?? d.CreatedAt) >= StaleWatchIdle)
            .Select(d => d.Id).ToHashSet();
        if (!devices.Any(d => d.IsAdmin && !stale.Contains(d.Id)))
            stale.RemoveWhere(id => devices.First(d => d.Id == id).IsAdmin);
        return [.. stale];
    }

    /// The watch the phone names in its client settings, by device id.
    private static Guid? NamedWatch(Device phone) =>
        phone.ClientSettings[WatchDeviceKey] is JsonValue value && value.TryGetValue<string>(out var text)
        && Guid.TryParse(text, out var id) && id != phone.Id ? id : null;

    /// <summary>
    /// The phone's watch: a device of the same patient, registered for APNs, whose push token APNs
    /// has not called gone. Null when the phone names none.
    /// </summary>
    private async Task<Device?> LinkedWatchAsync(Device phone)
    {
        if (NamedWatch(phone) is not { } id
            || await _store.DeviceAsync(id) is not { Apns: { } apns } watch
            || watch.PatientId != phone.PatientId) return null;
        if (!_watchTokenGone.TryGetValue(watch.Id, out var gone)) return watch;
        if (gone == TokenKey(apns)) return null;
        _watchTokenGone.TryRemove(watch.Id, out _);
        return watch;
    }

    /// The phones that name <paramref name="watch"/> as their watch.
    private async Task<List<Device>> LinkedPhonesAsync(Device watch) =>
        (await _store.DevicesForPatientAsync(watch.PatientId)).Where(d => NamedWatch(d) == watch.Id).ToList();

    private static string TokenKey(ApnsConfig apns) => $"{apns.Environment}:{apns.Token}";

    private void NoteWatchToken(Device watch, ApnsConfig apns, PushResult result)
    {
        if (result.TokenGone && _watchTokenGone.TryAdd(watch.Id, TokenKey(apns)))
            _log.LogWarning("The push token of the watch {Watch} is gone ({Status}); its alarms wait for it to register again",
                watch.Id, result.Status);
    }

    private static string WatchCategoryFor(string category) =>
        category.StartsWith(AlarmCategoryPrefix, StringComparison.Ordinal)
            ? WatchAlarmCategoryPrefix + category[AlarmCategoryPrefix.Length..]
            : category == "lfhub-ack" ? WatchAcknowledgeCategory : WatchCategory;

    /// <summary>
    /// Fork: the alarm push the phone was just sent (<paramref name="receipt"/> its receipt token,
    /// <paramref name="toPhone"/> how it went). The watch gets it at once when the push failed or the
    /// watch has this firing already, and then the rest of the firing's pushes too; otherwise it
    /// waits for <see cref="WatchHoldsAsync"/>. A failure here never holds back the phone's alarm.
    /// </summary>
    private async Task MirrorAlarmAsync(Device phone, ActiveAlarm alarm, string receipt, PushResult toPhone,
        CancellationToken ct)
    {
        try
        {
            if (await LinkedWatchAsync(phone) is not { } watch) return;
            var key = (phone.Id, alarm.AlarmId);
            if (!toPhone.Delivered)
            {
                _watchJoined[key] = alarm.FiredAt;
                await AlarmToWatchAsync(phone, watch, alarm, "the phone's push failed", ct);
                return;
            }
            if (_watchJoined.TryGetValue(key, out var firing) && firing == alarm.FiredAt)
            {
                await AlarmToWatchAsync(phone, watch, alarm, "the watch has this alarm", ct);
                return;
            }
            _watchHolds[key] = new WatchHold(alarm, AlarmReceipts.Hash(receipt), UtcNow + WatchHoldFor, false);
            KickLater(phone.PatientId, WatchHoldFor);
            if (alarm.Repeat) KickLater(phone.PatientId, alarm.FiredAt + WatchEscalateAfter - UtcNow);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Alarm {Alarm} of {Device} to its watch failed: {Message}", alarm.AlarmId, phone.Id,
                ex.Message);
        }
    }

    /// <summary>
    /// Fork: the alarm pushes the phone <paramref name="listed"/> has not confirmed in time, or a
    /// repeating one it confirmed but no one answered, go to its watch. Runs with each check of the
    /// patient; a hold is dropped once its firing is no longer the phone's sounding alarm (handled,
    /// cleared, rung out or replaced), or once the phone confirmed an alarm that does not repeat.
    /// </summary>
    private async Task WatchHoldsAsync(Device listed, CancellationToken ct)
    {
        await PhoneHoldsAsync(listed, ct); // Fork: the watch first, the phone locked
        foreach (var (key, hold) in _watchHolds)
        {
            if (key.Phone != listed.Id) continue;
            if (await _store.DeviceAsync(listed.Id) is not { ActiveAlarm: { } active } phone
                || active.AlarmId != hold.Alarm.AlarmId || active.FiredAt != hold.Alarm.FiredAt)
            {
                _watchHolds.TryRemove(KeyValuePair.Create(key, hold));
                continue;
            }
            var now = UtcNow;
            if (now < hold.CheckAt) continue;
            var current = hold;
            if (!current.Confirmed)
            {
                // A receipt kept unused, or one that went missing with no delivery recorded: unconfirmed.
                if (await _store.ReceiptOutstandingAsync(current.ReceiptHash) || active.DeliveredAt is null)
                {
                    await JoinWatchAsync(phone, current, "the phone did not confirm it", ct);
                    continue;
                }
                if (!current.Alarm.Repeat)
                {
                    _watchHolds.TryRemove(KeyValuePair.Create(key, current));
                    continue;
                }
                current = current with { Confirmed = true, CheckAt = current.Alarm.FiredAt + WatchEscalateAfter };
                if (!_watchHolds.TryUpdate(key, current, hold) || now < current.CheckAt) continue;
            }
            await JoinWatchAsync(phone, current, "it rings unanswered on the phone", ct);
        }
    }

    /// The held alarm goes to the watch, and so do the rest of its firing's pushes.
    private async Task JoinWatchAsync(Device phone, WatchHold hold, string why, CancellationToken ct)
    {
        var key = (phone.Id, hold.Alarm.AlarmId);
        _watchHolds.TryRemove(KeyValuePair.Create(key, hold));
        if (await LinkedWatchAsync(phone) is not { } watch) return;
        _watchJoined[key] = hold.Alarm.FiredAt;
        await AlarmToWatchAsync(phone, watch, hold.Alarm, why, ct);
    }

    /// <summary>
    /// The phone's alarm to its watch as a plain notification. Its delivery receipt counts for the
    /// phone's firing, so an alarm whose sound does not repeat is not sent again once either one has it.
    /// </summary>
    private async Task<(string? Receipt, PushResult? Result)> AlarmToWatchAsync(Device phone, Device watch,
        ActiveAlarm alarm, string why, CancellationToken ct)
    {
        if (watch.Apns is not { } apns) return (null, null);
        var receipt = await NewReceiptAsync(phone.Id, alarm.AlarmId, alarm.FiredAt);
        var critical = watch.CriticalAlerts && CriticalOnPhone(phone, alarm.AlarmId);
        var result = await _apns.SendAlarmAsync(apns, alarm.AlarmId, alarm.Title, alarm.Subtitle, alarm.Body,
            "default", alarm.Symbol, WatchCategoryFor(alarm.Category), critical, false, false, receipt, ct);
        await TrackPushAsync(watch.Id, result, PushKind.Alarm);
        NoteWatchToken(watch, apns, result);
        if (result.Delivered)
        {
            _watchAlarms[(watch.Id, alarm.AlarmId)] = alarm;
            _log.LogInformation("Alarm {Alarm} of {Device} delivered to its watch {Watch} as {Level}: {Why}",
                alarm.AlarmId, phone.Id, watch.Id, critical ? "a critical alert" : "time sensitive", why);
            return (receipt, result);
        }
        _log.LogWarning("Alarm {Alarm} of {Device} to its watch {Watch} failed: {Status}", alarm.AlarmId,
            phone.Id, watch.Id, result.Status);
        return (null, result);
    }

    /// <summary>
    /// Fork: while the phone is locked, as its app says (<see cref="PhoneKnownLocked"/>), an alarm push
    /// goes to the watch it names first, where the person wears it. The phone gets it too once the watch
    /// says it is locked, off the wrist, does not confirm it within <see cref="WatchHoldFor"/>, or the alarm
    /// rings unanswered on it for <see cref="PhoneEscalateAfter"/> (<see cref="PhoneHoldsAsync"/>); from
    /// then on the firing's pushes go to the phone, and its watch, as before. True when the watch took
    /// this push in the phone's place; false sends it to the phone. A phone that never said whether it
    /// is locked gets its alarms first, as before.
    /// </summary>
    private async Task<bool> AlarmToWatchFirstAsync(Device phone, ActiveAlarm alarm, CancellationToken ct)
    {
        try
        {
            if (!PhoneKnownLocked(phone.Id) || await LinkedWatchAsync(phone) is not { Apns: not null } watch)
                return false;
            var key = (phone.Id, alarm.AlarmId);
            if (_phoneJoined.TryGetValue(key, out var joined) && joined == alarm.FiredAt) return false;
            var (receipt, result) = await AlarmToWatchAsync(phone, watch, alarm, "the phone is locked: the watch first", ct);
            if (receipt is null || result is null) return false;
            _watchFirst[key] = alarm.FiredAt;
            var hold = new PhoneHold(phone.PatientId, alarm, AlarmReceipts.Hash(receipt), UtcNow + WatchHoldFor, false, false);
            // A repeat keeps the hold the watch confirmed, so the minute runs from the firing.
            _phoneHolds.AddOrUpdate(key, hold,
                (_, old) => old.Alarm.FiredAt == alarm.FiredAt && old.Confirmed ? old : hold);
            KickLater(phone.PatientId, WatchHoldFor);
            KickLater(phone.PatientId, alarm.FiredAt + PhoneEscalateAfter - UtcNow);
            if (!await _store.RecordAlarmPushAsync(phone.Id, alarm.AlarmId, alarm.FiredAt, UtcNow, result.Status))
                _log.LogInformation("Alarm {Alarm} on {Device} was handled while its push was sent", alarm.AlarmId,
                    phone.Id);
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Alarm {Alarm} of {Device} to its watch first failed: {Message}; the phone gets it",
                alarm.AlarmId, phone.Id, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Fork: a watch that got an alarm push while locked, off the wrist, says so (POST
    /// /v1/receipt/{token}/locked): the phone gets the alarm at once. False for a token no hold has.
    /// </summary>
    public bool AlarmOnLockedWatch(string token)
    {
        var hash = AlarmReceipts.Hash(token);
        foreach (var (key, hold) in _phoneHolds)
        {
            if (hold.ReceiptHash != hash) continue;
            if (!hold.Confirmed && _phoneHolds.TryUpdate(key, hold with { Locked = true }, hold))
            {
                _log.LogInformation("Alarm {Alarm} reached the watch of {Device} locked: the phone gets it",
                    key.Alarm, key.Phone);
                Kick(hold.PatientId);
            }
            return true;
        }
        return false;
    }

    /// <summary>
    /// Fork: the alarm pushes the watch took first that it did not confirm in time, or said it got
    /// locked, or that no one answered there for <see cref="PhoneEscalateAfter"/>, go to the phone. Runs
    /// with each check of the patient; a hold is dropped once its firing is no longer the phone's
    /// sounding alarm (handled, cleared, rung out or replaced).
    /// </summary>
    private async Task PhoneHoldsAsync(Device listed, CancellationToken ct)
    {
        foreach (var (key, hold) in _phoneHolds)
        {
            if (key.Phone != listed.Id) continue;
            if (await _store.DeviceAsync(listed.Id) is not { ActiveAlarm: { } active } phone
                || active.AlarmId != hold.Alarm.AlarmId || active.FiredAt != hold.Alarm.FiredAt)
            {
                _phoneHolds.TryRemove(KeyValuePair.Create(key, hold));
                continue;
            }
            var now = UtcNow;
            if (hold.Locked)
            {
                await JoinPhoneAsync(phone, active, hold, "the watch is locked", ct);
                continue;
            }
            if (now < hold.CheckAt) continue;
            var current = hold;
            if (!current.Confirmed)
            {
                // A receipt kept unused, or one that went missing with no delivery recorded: unconfirmed.
                if (await _store.ReceiptOutstandingAsync(current.ReceiptHash) || active.DeliveredAt is null)
                {
                    await JoinPhoneAsync(phone, active, current, "the watch did not confirm it", ct);
                    continue;
                }
                current = current with { Confirmed = true, CheckAt = current.Alarm.FiredAt + PhoneEscalateAfter };
                if (!_phoneHolds.TryUpdate(key, current, hold) || now < current.CheckAt) continue;
            }
            await JoinPhoneAsync(phone, active, current, "it rings unanswered on the watch", ct);
        }
    }

    /// <summary>
    /// Fork: the held alarm goes to the phone, as the phone's own alarm, and so do the rest of its
    /// firing's pushes. One unanswered on the watch keeps going to the watch too.
    /// </summary>
    private async Task JoinPhoneAsync(Device phone, ActiveAlarm active, PhoneHold hold, string why, CancellationToken ct)
    {
        var key = (phone.Id, hold.Alarm.AlarmId);
        _phoneHolds.TryRemove(KeyValuePair.Create(key, hold));
        _phoneJoined[key] = hold.Alarm.FiredAt;
        if (hold.Confirmed) _watchJoined[key] = hold.Alarm.FiredAt;
        _log.LogInformation("Alarm {Alarm} of {Device} goes to the phone: {Why}", hold.Alarm.AlarmId, phone.Id, why);
        await DeliverAlarmAsync(phone, active, ct);
    }

    /// <summary>
    /// Fork: the alarm's firing went to the watch alone, the phone locked: the phone has no alert or
    /// system alarm of it.
    /// </summary>
    private bool WentToWatchOnly(Device phone, ActiveAlarm alarm)
    {
        var key = (phone.Id, alarm.AlarmId);
        return _watchFirst.TryGetValue(key, out var first) && first == alarm.FiredAt
            && !(_phoneJoined.TryGetValue(key, out var joined) && joined == alarm.FiredAt);
    }

    /// The phone lists the alarm in <see cref="CriticalAlarmsKey"/>: it sounds as a critical alert there.
    private static bool CriticalOnPhone(Device phone, Guid alarmId) =>
        phone.ClientSettings[CriticalAlarmsKey] is JsonArray ids && ids.Any(node =>
            node is JsonValue value && value.TryGetValue<string>(out var text)
            && Guid.TryParse(text, out var id) && id == alarmId);

    /// Checks the patient again after <paramref name="delay"/>, so a hold is decided on time.
    private void KickLater(Guid patientId, TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            Kick(patientId);
            return;
        }
        _ = Task.Delay(delay, _time).ContinueWith(_ => Kick(patientId), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>
    /// Fork: keeps <paramref name="code"/> as the one-use invite with which the phone's watch joins as
    /// a member device, for a phone of any role; the phone's earlier one stops working. Returns when
    /// it expires.
    /// </summary>
    public DateTime NewWatchInvite(Device phone, string code)
    {
        var now = UtcNow;
        foreach (var (held, invite) in _watchInvites)
        {
            if (invite.PhoneId == phone.Id || invite.ExpiresAt <= now)
                _watchInvites.TryRemove(KeyValuePair.Create(held, invite));
        }
        var expiresAt = now + WatchInviteLifetime;
        _watchInvites[code] = new WatchInvite(phone.PatientId, phone.Id, expiresAt);
        return expiresAt;
    }

    /// Fork: uses up a watch invite. The patient and the phone it is for; null for one that is unknown, used or expired.
    public (Guid PatientId, Guid PhoneId)? TakeWatchInvite(string code) =>
        _watchInvites.TryRemove(code, out var invite) && invite.ExpiresAt > UtcNow
            ? (invite.PatientId, invite.PhoneId)
            : null;

    /// <summary>
    /// Fork: the phone's alarm was silenced or its condition cleared, so the watch's notification of
    /// it is replaced the same way, once. One that rang out on the phone, or gave way to another
    /// alarm, stays on the watch as it came.
    /// </summary>
    private async Task MirrorStopAsync(Device phone, ActiveAlarm alarm, AlarmStopReason reason, CancellationToken ct)
    {
        if (reason == AlarmStopReason.RingDone) return;
        try
        {
            if (await LinkedWatchAsync(phone) is { } watch)
                await StopOnWatchAsync(watch, alarm.AlarmId, reason, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Alarm {Alarm} stop to the watch of {Device} failed: {Message}", alarm.AlarmId, phone.Id,
                ex.Message);
        }
    }

    /// Replaces the watch's notification of the alarm with the stop push, when the watch has one from the hub.
    private async Task StopOnWatchAsync(Device watch, Guid alarmId, AlarmStopReason reason, CancellationToken ct)
    {
        if (watch.Apns is not { } apns || !_watchAlarms.TryRemove((watch.Id, alarmId), out var sent)) return;
        var result = await _apns.SendAlarmStopAsync(apns, alarmId, sent.Title, sent.Subtitle, sent.Body, reason, ct);
        await TrackPushAsync(watch.Id, result, PushKind.Device);
        NoteWatchToken(watch, apns, result);
        if (result.Delivered) return;
        _watchAlarms.TryAdd((watch.Id, alarmId), sent);
        _log.LogWarning("Alarm {Alarm} stop to the watch {Watch} failed: {Status}", alarmId, watch.Id, result.Status);
    }

    /// <summary>
    /// Fork: the rest of POST /v1/device/alarm/{id}/handled. From a phone, its watch's notification
    /// of the alarm is replaced. From a watch, the alarm is handled on each phone that names it, as
    /// the phone's own Snooze or Acknowledge handles it: the phone's system alarm stops, and with
    /// <paramref name="snooze"/> the alarm's snooze begins when it was tapped (<paramref name="at"/>)
    /// and holds until the phone's own alarm upload carries it. <paramref name="device"/> is as it
    /// was read before the call handled the alarm on it. A failure is logged and goes no further.
    /// </summary>
    public Task LinkedAlarmHandledAsync(Device device, Guid alarmId, bool snooze, DateTime? at,
        CancellationToken ct) =>
        LinkedAlarmHandledAsync(device, alarmId, snooze, at, null, ct);

    /// <summary>
    /// Fork: as the overload without <paramref name="units"/>, with the snooze the watch's button gives:
    /// <paramref name="units"/> of the alarm's snooze unit, as its second snooze does; null for its default.
    /// </summary>
    public async Task LinkedAlarmHandledAsync(Device device, Guid alarmId, bool snooze, DateTime? at, int? units,
        CancellationToken ct)
    {
        try
        {
            if (NamedWatch(device) is not null)
            {
                if (await LinkedWatchAsync(device) is { } watch)
                    await StopOnWatchAsync(watch, alarmId, AlarmStopReason.Silenced, ct);
                return;
            }
            // Handled on the watch: the watch took its notification away itself.
            _watchAlarms.TryRemove((device.Id, alarmId), out _);
            foreach (var phone in await LinkedPhonesAsync(device))
                await HandledOnWatchAsync(phone, device, alarmId, snooze, at, units, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Alarm {Alarm} handled on {Device}: handling it on the linked device failed: {Message}",
                alarmId, device.Id, ex.Message);
        }
    }

    private async Task HandledOnWatchAsync(Device phone, Device watch, Guid alarmId, bool snooze, DateTime? at,
        int? units, CancellationToken ct)
    {
        var now = UtcNow;
        DateTime? until = null;
        if (snooze && SnoozeLength(phone, alarmId, units) is { } length)
        {
            var start = now;
            if (at is { } tapped && tapped < now)
                start = tapped < now - WatchSnoozeLag ? now - WatchSnoozeLag : tapped;
            until = start + length;
            await _store.WatchSnoozeAsync(phone.Id, alarmId, until.Value);
        }
        await _store.AlarmHandledAsync(phone.Id, alarmId);
        AlarmHandled(phone.Id, alarmId);
        if (until is { } end)
            _log.LogInformation("Alarm {Alarm} of {Device} snoozed on its watch {Watch} until {Until:u}", alarmId,
                phone.Id, watch.Id, end);
        else
            _log.LogInformation("Alarm {Alarm} of {Device} acknowledged on its watch {Watch}", alarmId, phone.Id,
                watch.Id);
        if (phone.ActiveAlarm is { Ring: true } ringing && ringing.AlarmId == alarmId && phone.Apns is not null)
            await StopRingingAsync(phone, ringing, AlarmStopReason.Silenced, ct);
    }

    /// The snooze the phone's own Snooze gives the alarm: its snooze duration, in LoopFollow's unit for its
    /// type; or <paramref name="units"/> of that unit, for the watch's second snooze, at most a month.
    private TimeSpan? SnoozeLength(Device phone, Guid alarmId, int? units = null)
    {
        if (AlarmExport(phone)?.Alarms.FirstOrDefault(a => a.Id == alarmId) is not { } alarm
            || SnoozeUnit(alarm.Type) is not { } unit) return null;
        var count = units is > 0 ? units.Value : alarm.SnoozeDuration;
        if (count <= 0) return null;
        var length = unit * count;
        return length > MaxWatchSnooze ? MaxWatchSnooze : length;
    }

    /// The longest snooze the watch's buttons give.
    private static readonly TimeSpan MaxWatchSnooze = TimeSpan.FromDays(31);

    /// LoopFollow's snooze unit for each alarm type (AlarmType+Snooze.swift); none for Temporary.
    private static TimeSpan? SnoozeUnit(AlarmType type) => type switch
    {
        AlarmType.Temporary => null,
        AlarmType.BuildExpire or AlarmType.DbSize => TimeSpan.FromDays(1),
        AlarmType.Battery or AlarmType.BatteryDrop or AlarmType.SensorChange or AlarmType.PumpChange
            or AlarmType.Cob or AlarmType.Iob or AlarmType.Pump or AlarmType.PumpBattery => TimeSpan.FromHours(1),
        _ => TimeSpan.FromMinutes(1),
    };

    /// <summary>
    /// Fork: the snoozes begun on the watch (<see cref="AlarmState.WatchSnoozes"/>), on this check's
    /// copies of the alarms. One is dropped once it is over, once its alarm is gone, or once the
    /// phone's own upload (<paramref name="uploaded"/>) carries it.
    /// </summary>
    private static void ApplyWatchSnoozes(List<Alarm> alarms, IReadOnlyList<Alarm> uploaded, AlarmState state,
        DateTime now)
    {
        if (state.WatchSnoozes is not { Count: > 0 } snoozes) return;
        Dictionary<Guid, DateTime>? kept = null;
        foreach (var (id, until) in snoozes)
        {
            if (until <= now || alarms.Find(a => a.Id == id) is not { } alarm) continue;
            if (uploaded.FirstOrDefault(a => a.Id == id)?.SnoozedUntil is { } own && own >= until - WatchSnoozeMatch)
                continue;
            if (alarm.SnoozedUntil is not { } current || current < until) alarm.SnoozedUntil = until;
            kept ??= new Dictionary<Guid, DateTime>();
            kept[id] = until;
        }
        state.WatchSnoozes = kept;
    }
}
