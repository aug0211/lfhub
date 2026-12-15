using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine.Alarms;

namespace LFHub.Engine;

/// <summary>
/// Fork: a watch that joined the hub as a device of its own, with its alarms off, gets the alarm
/// pushes of the phone that names it in the <c>lfWatchDevice</c> client setting. They come as plain
/// notifications with the watch's default sound and its own Snooze and Acknowledge actions, with no
/// system alarm. An alarm handled on either one is handled on both, so the watch keeps working with
/// the phone away.
/// </summary>
public sealed partial class HubEngine
{
    /// The client setting in which a phone names its watch's device id.
    internal const string WatchDeviceKey = "lfWatchDevice";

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
        category == "lfhub-ack" ? WatchAcknowledgeCategory : WatchCategory;

    /// <summary>
    /// Fork: the alarm push the phone was just sent, to the phone's watch as a plain notification.
    /// Its delivery receipt counts for the phone's firing, so an alarm whose sound does not repeat
    /// is not sent again once either one has it. A failure here never holds back the phone's alarm.
    /// </summary>
    private async Task MirrorAlarmAsync(Device phone, ActiveAlarm alarm, CancellationToken ct)
    {
        try
        {
            if (await LinkedWatchAsync(phone) is not { Apns: { } apns } watch) return;
            var receipt = await NewReceiptAsync(phone.Id, alarm.AlarmId, alarm.FiredAt);
            var result = await _apns.SendAlarmAsync(apns, alarm.AlarmId, alarm.Title, alarm.Subtitle, alarm.Body,
                "default", alarm.Symbol, WatchCategoryFor(alarm.Category), watch.CriticalAlerts, false, false,
                receipt, ct);
            await TrackPushAsync(watch.Id, result, PushKind.Alarm);
            NoteWatchToken(watch, apns, result);
            if (result.Delivered)
            {
                _watchAlarms[(watch.Id, alarm.AlarmId)] = alarm;
                _log.LogInformation("Alarm {Alarm} of {Device} delivered to its watch {Watch}", alarm.AlarmId,
                    phone.Id, watch.Id);
            }
            else
            {
                _log.LogWarning("Alarm {Alarm} of {Device} to its watch {Watch} failed: {Status}", alarm.AlarmId,
                    phone.Id, watch.Id, result.Status);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("Alarm {Alarm} of {Device} to its watch failed: {Message}", alarm.AlarmId, phone.Id,
                ex.Message);
        }
    }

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
    public async Task LinkedAlarmHandledAsync(Device device, Guid alarmId, bool snooze, DateTime? at,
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
                await HandledOnWatchAsync(phone, device, alarmId, snooze, at, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Alarm {Alarm} handled on {Device}: handling it on the linked device failed: {Message}",
                alarmId, device.Id, ex.Message);
        }
    }

    private async Task HandledOnWatchAsync(Device phone, Device watch, Guid alarmId, bool snooze, DateTime? at,
        CancellationToken ct)
    {
        var now = UtcNow;
        DateTime? until = null;
        if (snooze && SnoozeLength(phone, alarmId) is { } length)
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

    /// The snooze the phone's own Snooze gives the alarm: its snooze duration, in LoopFollow's unit for its type.
    private TimeSpan? SnoozeLength(Device phone, Guid alarmId)
    {
        if (AlarmExport(phone)?.Alarms.FirstOrDefault(a => a.Id == alarmId) is not { SnoozeDuration: > 0 } alarm
            || SnoozeUnit(alarm.Type) is not { } unit) return null;
        return unit * alarm.SnoozeDuration;
    }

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
