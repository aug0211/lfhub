using System.Text.Json.Nodes;
using LFHub.Db;

namespace LFHub.Engine;

/// <summary>
/// Fork: an alarm the phone sounds as a critical alert goes to the phone as one, with iOS's
/// critical alert sound, so it sounds through the silent switch and Focus even when the app's
/// notification service extension does not get to it. The phone lists those alarms in the
/// <see cref="CriticalAlarmsKey"/> client setting and says in <see cref="CriticalAllowedKey"/>
/// whether iOS lets LoopFollow deliver critical alerts.
/// </summary>
public sealed partial class HubEngine
{
    /// The client setting in which a phone says whether iOS lets LoopFollow deliver critical alerts.
    internal const string CriticalAllowedKey = "lfCriticalAllowed";

    /// <summary>
    /// The phone sounds this alarm as a critical alert: the alarm plays its sound (it is not
    /// muted), the phone allows critical alerts, and it lists the alarm. Each push of an alarm the
    /// phone lists is logged, with why it is not a critical alert when it is not one.
    /// </summary>
    private bool CriticalForPhone(Device phone, ActiveAlarm alarm)
    {
        if (!CriticalOnPhone(phone, alarm.AlarmId)) return false;
        string? notCritical = (alarm.Ring, CriticalAllowed(phone)) switch
        {
            (false, _) => "its sound is off now",
            (_, null) => "the phone has not said whether it allows critical alerts",
            (_, false) => "the phone does not allow critical alerts",
            _ => null,
        };
        if (notCritical is null)
            _log.LogInformation("Alarm {Alarm} to {Device} goes as a critical alert", alarm.AlarmId, phone.Id);
        else
            _log.LogInformation("Alarm {Alarm} to {Device} goes as time sensitive: {Reason}", alarm.AlarmId,
                phone.Id, notCritical);
        return notCritical is null;
    }

    /// <summary>
    /// Fork: the alarm went to the phone as a critical alert, as <see cref="CriticalForPhone"/> decides,
    /// without its log: the phone rang no system alarm for it.
    /// </summary>
    private static bool RangAsCriticalAlert(Device phone, ActiveAlarm alarm) =>
        alarm.Ring && CriticalOnPhone(phone, alarm.AlarmId) && CriticalAllowed(phone) == true;

    /// Whether the phone says iOS lets LoopFollow deliver critical alerts; null while it has not said.
    private static bool? CriticalAllowed(Device phone) =>
        phone.ClientSettings[CriticalAllowedKey] is JsonValue value && value.TryGetValue<bool>(out var allowed)
            ? allowed
            : null;
}
