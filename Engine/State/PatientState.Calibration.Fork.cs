using LFHub.Engine.Alarms;

namespace LFHub.Engine.State;

public sealed partial class PatientState
{
    /// <summary>
    /// Fork: the Calibration Opportunity alarm's input (AlarmData.Calibration): the last 3 hours of
    /// readings, the latest loop, carbs, the presets running now, the sensor's start and the latest
    /// finger stick. Null without treatments, whose carbs and presets the check needs. Called under the lock.
    /// </summary>
    private CalibrationInputs? BuildCalibrationInputs(ClientSettings settings, DateTime nowUtc, List<Reading> bg, string? overrideName)
    {
        if (!settings.DownloadTreatments || _treatments.CalibrationTreatments(nowUtc) is not { } treatments) return null;
        var now = Swift.Unix(nowUtc);

        var presets = new List<(string Kind, string Name)>();
        if (overrideName is { } name) presets.Add(("Override", name));
        if (treatments.TempTargetReason is { } reason) presets.Add(("Temp target", reason));

        var lastFingerStick = treatments.LastBgCheck;
        foreach (var (_, date) in _manualEntries)
        {
            var at = Swift.FromUnix(date);
            if (at <= nowUtc.AddMinutes(1) && (lastFingerStick is null || at > lastFingerStick)) lastFingerStick = at;
        }

        return new CalibrationInputs
        {
            Readings = bg.Where(r => r.Date >= now - 3 * 3600 && r.Date <= now + 60)
                .Select(r => new CalibrationReading(Swift.FromUnix(r.Date), r.Sgv))
                .ToList(),
            LatestDirection = bg.Count > 0 ? bg[^1].Direction : null,
            Loop = _status.CalibrationLoop,
            Carbs = treatments.Carbs,
            Presets = presets,
            ExerciseTreatment = treatments.ExerciseTreatment,
            SensorStart = _treatments.SageInsertTime > 0 ? Swift.FromUnix(_treatments.SageInsertTime) : null,
            ProfileIsf = _profile?.IsfMgdl(nowUtc, settings.TimeZone),
            LastFingerStick = lastFingerStick,
        };
    }
}
