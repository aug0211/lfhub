using System.Collections.Concurrent;
using LFHub.Db;
using LFHub.Engine.Alarms;

namespace LFHub.Engine;

public sealed partial class HubEngine
{
    /// <summary>Fork: the calibration check's latest result as logged, by patient and Steady For.</summary>
    private readonly ConcurrentDictionary<(Guid Patient, int Steady), string> _calibrationLogged = new();
    /// <summary>Fork: what the latest good time came to on each device, as logged; null at any other time.</summary>
    private readonly ConcurrentDictionary<(Guid Device, Guid Alarm), string?> _calibrationDelivered = new();

    /// <summary>
    /// Fork: logs the patient's calibration check when its result changed, once for all the devices, and
    /// for each device with the alarm on what a good time came to: an alert, or what held it back.
    /// </summary>
    private void LogCalibration(Device device, IReadOnlyList<Alarm> alarms, AlarmConfiguration config, AlarmData data,
        AlarmState state, DateTime now, TimeZoneInfo timeZone)
    {
        foreach (var alarm in alarms)
        {
            if (alarm.Type != AlarmType.CalibrationOpportunity || !alarm.IsEnabled) continue;
            string? delivered = null;
            if (data.Calibration is { } check)
            {
                var steady = CalibrationOpportunityCondition.SteadyMinutes(alarm);
                var result = check.SteadyFor(steady);
                var text = result.IsOpportunity ? "good time" : "not now: " + string.Join(", ", result.Blockers);
                if (!_calibrationLogged.TryGetValue((device.PatientId, steady), out var logged) || logged != text)
                {
                    _calibrationLogged[(device.PatientId, steady)] = text;
                    _log.LogInformation("Calibration check for patient {Patient}, steady {Steady} min: {Result}", device.PatientId, steady, text);
                }
                if (result.IsOpportunity)
                    delivered = CalibrationOpportunityCondition.Delivery(alarm, check, config, state, now, timeZone);
            }
            else
            {
                delivered = "not checked, no treatments";
            }

            var before = _calibrationDelivered.GetValueOrDefault((device.Id, alarm.Id));
            _calibrationDelivered[(device.Id, alarm.Id)] = delivered;
            if (delivered is not null && delivered != before)
                _log.LogInformation("Calibration opportunity on {Device}: {Delivery}", device.Id, delivered);
        }
    }
}
