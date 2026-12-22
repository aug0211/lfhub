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

    /// <summary>Fork: how long devices share a check while no data comes in: less than the hub's 30-second tick.</summary>
    private static readonly TimeSpan CalibrationCheckLife = TimeSpan.FromSeconds(20);

    /// <summary>Fork: the latest check, and what it was made from.</summary>
    private CalibrationCheck? _calibrationCheck;
    private (Bg?, NsProfile?, CalibrationLoop?, DateTime, DateTime?) _calibrationCheckOf;

    /// <summary>
    /// Fork: the Calibration Opportunity check for a device (AlarmData.Calibration). It is the same one
    /// for all the patient's devices until data comes in or its time is up, so it is made once however
    /// many ask. Null without treatments, whose carbs and presets the check needs. Called under the lock.
    /// </summary>
    private CalibrationCheck? CalibrationCheckFor(ClientSettings settings, DateTime nowUtc)
    {
        if (!settings.DownloadTreatments) return null;
        var of = (_bg, _profile, _status.CalibrationLoop, _treatments.ProcessedAt, _lastCalibration);
        if (_calibrationCheck is { } made && _calibrationCheckOf == of && nowUtc >= made.At && nowUtc - made.At < CalibrationCheckLife)
            return made;
        if (_treatments.CalibrationTreatments(nowUtc) is not { } treatments) return null;

        var now = Swift.Unix(nowUtc);
        var bg = _bg?.Window(1) ?? [];
        _calibrationCheckOf = of;
        return _calibrationCheck = new CalibrationCheck(new CalibrationInputs
        {
            Readings = bg.Where(r => r.Date >= now - 3 * 3600 && r.Date <= now + 60)
                .Select(r => new CalibrationReading(Swift.FromUnix(r.Date), r.RawSgv ?? r.Sgv)) // the sensor's own reading, which a calibration corrects
                .ToList(),
            LatestDirection = bg.Count > 0 ? bg[^1].Direction : null,
            Loop = _status.CalibrationLoop,
            Carbs = treatments.Carbs,
            Presets = treatments.Presets,
            ExerciseTreatment = treatments.ExerciseTreatment,
            SensorStart = _treatments.SageInsertTime > 0 ? Swift.FromUnix(_treatments.SageInsertTime) : null,
            ProfileIsf = _profile?.IsfMgdl(nowUtc, settings.TimeZone), // only tells mmol/L from mg/dL, so any device's zone does
            LastCalibration = _lastCalibration,
        }, nowUtc);
    }
}
