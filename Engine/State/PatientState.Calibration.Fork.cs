using LFHub.Engine.Alarms;

namespace LFHub.Engine.State;

public sealed partial class PatientState
{
    /// <summary>
    /// Fork: the client setting in which a phone lists, in Unix seconds, when its newest calibration
    /// that may have applied (sent, queued, accepted or of unknown outcome) was measured.
    /// </summary>
    internal const string LastCalibrationKey = "lfLastCalibration";

    /// <summary>Fork: the newest calibration any of the patient's phones listed.</summary>
    private DateTime? _lastCalibration;

    /// <summary>Fork: takes the calibration a phone lists, keeping the newest of all its phones'.</summary>
    public void NoteCalibration(System.Text.Json.Nodes.JsonObject clientSettings)
    {
        if (Swift.Dbl(clientSettings[LastCalibrationKey]) is not (> 0 and < 4_102_444_800 and var seconds)) return;
        var at = Swift.FromUnix(seconds);
        lock (_lock)
            if (_lastCalibration is null || at > _lastCalibration) _lastCalibration = at;
    }

    /// <summary>
    /// Fork: the Calibration Opportunity alarm's input (AlarmData.Calibration): the last 3 hours of
    /// readings, the latest loop, carbs, the presets running now, the sensor's start and the latest
    /// calibration. Null without treatments, whose carbs and presets the check needs. Called under the lock.
    /// </summary>
    private CalibrationInputs? BuildCalibrationInputs(ClientSettings settings, DateTime nowUtc, List<Reading> bg, string? overrideName)
    {
        if (!settings.DownloadTreatments || _treatments.CalibrationTreatments(nowUtc) is not { } treatments) return null;
        var now = Swift.Unix(nowUtc);

        var presets = new List<(string Kind, string Name)>();
        if (overrideName is { } name) presets.Add(("Override", name));
        if (treatments.TempTargetReason is { } reason) presets.Add(("Temp target", reason));

        return new CalibrationInputs
        {
            Readings = bg.Where(r => r.Date >= now - 3 * 3600 && r.Date <= now + 60)
                .Select(r => new CalibrationReading(Swift.FromUnix(r.Date), r.RawSgv ?? r.Sgv)) // the sensor's own reading, which a calibration corrects
                .ToList(),
            LatestDirection = bg.Count > 0 ? bg[^1].Direction : null,
            Loop = _status.CalibrationLoop,
            Carbs = treatments.Carbs,
            Presets = presets,
            ExerciseTreatment = treatments.ExerciseTreatment,
            SensorStart = _treatments.SageInsertTime > 0 ? Swift.FromUnix(_treatments.SageInsertTime) : null,
            ProfileIsf = _profile?.IsfMgdl(nowUtc, settings.TimeZone),
            LastCalibration = _lastCalibration,
        };
    }
}
