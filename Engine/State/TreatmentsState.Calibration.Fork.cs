namespace LFHub.Engine.State;

internal sealed partial class TreatmentsState
{
    /// <summary>Fork: the treatments the Calibration Opportunity alarm reads.</summary>
    /// <param name="Carbs">Carbs eaten, without fat/protein equivalents.</param>
    /// <param name="ExerciseTreatment">A Nightscout "Exercise" treatment is running.</param>
    /// <param name="TempTargetReason">The running temp target's reason ("" without one); null with none running.</param>
    /// <param name="LastBgCheck">The latest BG Check treatment.</param>
    public sealed record CalibrationView(IReadOnlyList<CarbSample> Carbs, bool ExerciseTreatment, string? TempTargetReason, DateTime? LastBgCheck);

    /// <summary>Fork: the treatments of the last fetch that bear on calibrating now; null before any fetch.</summary>
    public CalibrationView? CalibrationTreatments(DateTime nowUtc)
    {
        if (_entries is null) return null;
        var now = Swift.Unix(nowUtc);
        var carbs = new List<CarbSample>();
        var tempTargets = new List<(double Start, double Duration, string? Reason)>();
        var exercise = false;
        double? lastBgCheck = null;
        foreach (var e in _entries)
        {
            if (Swift.TreatmentDate(e) is not { } at || at > now + 60 || at < now - 2 * 24 * 3600) continue;
            switch (Swift.Str(e, "eventType"))
            {
                case "Meal Bolus" or "Carb Correction":
                    if (at >= now - 3 * 3600 && Swift.Dbl(e, "carbs") is > 0 and var grams && !IsFatProteinEquivalent(e))
                        carbs.Add(new CarbSample(grams, Swift.FromUnix(at)));
                    break;
                case "Exercise":
                    var minutes = Swift.Dbl(e, "duration") ?? 0;
                    if (now >= at && now < at + minutes * 60) exercise = true;
                    break;
                case "Temporary Target":
                    tempTargets.Add((at, (Swift.Dbl(e, "duration") ?? 5) * 60, Swift.Str(e, "reason")));
                    break;
                case "BG Check":
                    if (lastBgCheck is null || at > lastBgCheck) lastBgCheck = at;
                    break;
            }
        }

        // The temp target running now: the latest to start, unless a later cancel (duration 0) ended it.
        string? reason = null;
        foreach (var (start, duration, why) in tempTargets.Where(t => t.Start <= now).OrderBy(t => t.Start))
            reason = duration > 0 && now < start + duration ? why ?? "" : null;

        carbs.Sort((l, r) => l.Date.CompareTo(r.Date));
        return new CalibrationView(carbs, exercise, reason, lastBgCheck is { } b ? Swift.FromUnix(b) : null);
    }

    /// <summary>
    /// Fork: a fat/protein equivalent, which Trio uploads as a Carb Correction with an fpuID and no fat
    /// or protein, dated over the hours after the meal; its slow effect shows in the trend and Trio's forecast.
    /// </summary>
    private static bool IsFatProteinEquivalent(System.Text.Json.Nodes.JsonObject e) =>
        !string.IsNullOrWhiteSpace(Swift.Str(e, "fpuID")) && (Swift.Dbl(e, "fat") ?? 0) == 0 && (Swift.Dbl(e, "protein") ?? 0) == 0;
}
