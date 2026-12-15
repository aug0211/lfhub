using LFHub.Db;
using LFHub.Engine.Alarms;

namespace LFHub.Engine;

public sealed partial class HubEngine
{
    /// <summary>
    /// Fork: an alarm that alerts per reading and turned itself off when it fired (Temporary) is
    /// left out of the check, so the evaluator never alerts it again. It alerts again here, once
    /// for each new reading and with that reading's BG line, until it is snoozed or handled.
    /// Returns the alarm to send, or null.
    /// </summary>
    private static ActiveAlarm? RepeatForNewReading(ActiveAlarm? active, AlarmState state, AlarmData? data,
        bool mmol, string? direction, DateTime now)
    {
        if (active is not { DisabledWhenFired: true, PerReading: true, ConditionCleared: false }
            || state.CurrentAlarmId != active.AlarmId
            || data is not { BgReadings: [.., var latest] }
            || (state.CurrentAlarmReading is { } alerted && latest.Date <= alerted))
            return null;
        state.CurrentAlarmReading = latest.Date;
        return active with { LastPushAt = now, Subtitle = AlarmEvaluator.Subtitle(data, mmol, direction) };
    }
}
