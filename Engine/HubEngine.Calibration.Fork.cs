using System.Collections.Concurrent;
using LFHub.Engine.Alarms;

namespace LFHub.Engine;

public sealed partial class HubEngine
{
    /// <summary>Fork: what each device's Calibration Opportunity alarm last made of its check, as logged.</summary>
    private readonly ConcurrentDictionary<(Guid Device, Guid Alarm), string> _calibrationStatus = new();

    /// <summary>
    /// Fork: logs what each Calibration Opportunity alarm switched on made of the check just done, when
    /// that changed: what is in the way, that it alerted, or what held an alert back.
    /// </summary>
    private void LogCalibration(Guid device, IReadOnlyList<Alarm> alarms, AlarmConfiguration config, AlarmData data,
        AlarmState state, DateTime now, TimeZoneInfo timeZone)
    {
        foreach (var alarm in alarms)
        {
            if (alarm.Type != AlarmType.CalibrationOpportunity || !alarm.IsEnabled) continue;
            var status = CalibrationOpportunityCondition.Status(alarm, data, config, state, now, timeZone);
            if (_calibrationStatus.TryGetValue((device, alarm.Id), out var logged) && logged == status) continue;
            _calibrationStatus[(device, alarm.Id)] = status;
            _log.LogInformation("Calibration opportunity on {Device}: {Status}", device, status);
        }
    }
}
