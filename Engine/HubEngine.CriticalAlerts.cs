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
    /// muted), the phone allows critical alerts, and it lists the alarm.
    /// </summary>
    private static bool CriticalForPhone(Device phone, ActiveAlarm alarm) =>
        alarm.Ring && PhoneAllowsCritical(phone) && CriticalOnPhone(phone, alarm.AlarmId);

    private static bool PhoneAllowsCritical(Device phone) =>
        phone.ClientSettings[CriticalAllowedKey] is JsonValue value && value.TryGetValue<bool>(out var allowed)
        && allowed;
}
