using System.Collections.Concurrent;
using LFHub.Api;
using LFHub.Db;
using LFHub.Engine.Alarms;

namespace LFHub.Engine;

public sealed partial class HubEngine
{
    /// <summary>Fork: per device, the moment its next snooze ends, with a check of its alarms set for then.</summary>
    private readonly ConcurrentDictionary<Guid, DateTime> _snoozeWakes = new();

    /// <summary>
    /// Fork: the alarms are checked the moment one of their snoozes, or Snooze All, ends, rather than on
    /// the next minute's check: a reading that came in under the snooze, still out of range, alerts as
    /// soon as the snooze is over. Set by each check for a snooze that ends before the next one.
    /// </summary>
    private void WakeAtSnoozeEnd(Device device, IReadOnlyList<Alarm> alarms, AlarmConfiguration config, DateTime now)
    {
        DateTime? next = null;
        foreach (var alarm in alarms)
        {
            if (alarm.IsEnabled && alarm.SnoozedUntil is { } until && until > now && (next is null || until < next))
                next = until;
        }
        if (config.SnoozeUntil is { } all && all > now && (next is null || all < next)) next = all;
        if (next is not { } end || end > now + AlarmCheckInterval) return;
        if (_snoozeWakes.TryGetValue(device.Id, out var set) && set == end) return;
        _snoozeWakes[device.Id] = end;
        var patient = device.PatientId;
        var id = device.Id;
        _ = Task.Run(async () =>
        {
            await Task.Delay(end - now + SnoozeWakeSlack, _time);
            _snoozeWakes.TryRemove(new KeyValuePair<Guid, DateTime>(id, end));
            Kick(patient, immediate: true);
        });
    }

    /// <summary>Fork: past the snooze's end, so the check finds it over.</summary>
    private static readonly TimeSpan SnoozeWakeSlack = TimeSpan.FromMilliseconds(500);

    /// <summary>Fork: the check set for the end of the device's next snooze; null for none.</summary>
    internal DateTime? SnoozeWake(Guid deviceId) => _snoozeWakes.TryGetValue(deviceId, out var end) ? end : null;

    /// <summary>
    /// Fork: the notification category of an alarm's push. An app that reports QuickSnooze has one of its
    /// own for each alarm, "lfhub-alarm-" and the alarm's id, with its two snoozes and Acknowledge;
    /// otherwise LoopFollow's shared one, <paramref name="shared"/>.
    /// </summary>
    internal static string AlarmCategory(Device device, Guid alarmId, string shared) =>
        device.HasFeature(HubInfo.QuickSnooze) ? AlarmCategoryPrefix + alarmId.ToString().ToUpperInvariant() : shared;

    /// <summary>Fork: the start of an alarm's own category, which the watch's begins with "lfhub-watch-alarm-".</summary>
    internal const string AlarmCategoryPrefix = "lfhub-alarm-";

    internal const string WatchAlarmCategoryPrefix = "lfhub-watch-alarm-";
}
