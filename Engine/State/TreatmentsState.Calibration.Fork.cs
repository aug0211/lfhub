using System.Text.Json.Nodes;
using LFHub.Engine.Alarms;

namespace LFHub.Engine.State;

internal sealed partial class TreatmentsState
{
    /// <summary>Fork: the treatments the Calibration Opportunity alarm reads.</summary>
    /// <param name="Carbs">Carbs eaten, without fat/protein equivalents.</param>
    /// <param name="ExerciseTreatment">
    /// A Nightscout "Exercise" treatment is running. Trio uploads every override as one ("Post Low",
    /// "High FPU"), so an override of Trio's is not: the check goes by its name, as a preset.
    /// </param>
    /// <param name="Presets">The override and the temp target running now, with when each began.</param>
    public sealed record CalibrationView(IReadOnlyList<CarbSample> Carbs, bool ExerciseTreatment, IReadOnlyList<CalibrationPreset> Presets);

    /// <summary>Fork: the treatments of the last fetch that bear on calibrating now; null before any fetch.</summary>
    public CalibrationView? CalibrationTreatments(DateTime nowUtc)
    {
        if (_entries is null) return null;
        var now = Swift.Unix(nowUtc);
        var carbs = new List<CarbSample>();
        var overrides = new List<JsonObject>();
        var tempTargets = new List<JsonObject>();
        var exercise = false;
        foreach (var e in _entries)
        {
            if (Swift.TreatmentDate(e) is not { } at || at > now + 60) continue;
            switch (Swift.Str(e, "eventType"))
            {
                case "Meal Bolus" or "Carb Correction":
                    if (at >= now - 3 * 3600 && Swift.Dbl(e, "carbs") is > 0 and var grams && !IsFatProteinEquivalent(e))
                        carbs.Add(new CarbSample(grams, Swift.FromUnix(at)));
                    break;
                case "Temporary Override":
                    overrides.Add(e);
                    break;
                case "Exercise":
                    overrides.Add(e);
                    var minutes = Swift.Dbl(e, "duration") ?? 0;
                    if (Swift.Str(e, "enteredBy") is not ("Trio" or "iAPS") && now >= at && now < at + minutes * 60) exercise = true;
                    break;
                case "Temporary Target":
                    tempTargets.Add(e);
                    break;
            }
        }

        var presets = new List<CalibrationPreset>();
        if (Running(overrides, "Override", now) is { } running) presets.Add(running);
        if (Running(tempTargets, "Temp target", now) is { } target) presets.Add(target);
        carbs.Sort((l, r) => l.Date.CompareTo(r.Date));
        return new CalibrationView(carbs, exercise, presets);
    }

    /// <summary>
    /// Fork: the one of these overrides, or temp targets, running now. The latest to start replaced those
    /// before it, so it is that one until its duration is over (0 cancels) or none.
    /// </summary>
    private static CalibrationPreset? Running(List<JsonObject> entries, string kind, double now)
    {
        if (Deduplicated(entries).Where(e => Swift.TreatmentDate(e) <= now).MaxBy(e => Swift.TreatmentDate(e)) is not { } latest
            || Swift.TreatmentDate(latest) is not { } start) return null;
        var indefinite = Swift.Str(latest, "durationType") == "indefinite";
        if (!indefinite && now >= start + (Swift.Dbl(latest, "duration") ?? 5) * 60) return null;
        return new CalibrationPreset(kind, Swift.Str(latest, "notes") ?? Swift.Str(latest, "reason") ?? "", Swift.FromUnix(start));
    }

    /// <summary>
    /// Fork: a fat/protein equivalent, which Trio uploads as a Carb Correction with an fpuID and no fat
    /// or protein, dated over the hours after the meal; its slow effect shows in the trend and Trio's forecast.
    /// </summary>
    private static bool IsFatProteinEquivalent(JsonObject e) =>
        !string.IsNullOrWhiteSpace(Swift.Str(e, "fpuID")) && (Swift.Dbl(e, "fat") ?? 0) == 0 && (Swift.Dbl(e, "protein") ?? 0) == 0;
}
