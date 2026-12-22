using System.Collections.Concurrent;
using System.Globalization;
using LFHub.Engine.State;

namespace LFHub.Engine.Alarms;

/// <summary>Fork: a CGM reading for the calibration check, mg/dL.</summary>
public sealed record CalibrationReading(DateTime At, double Mgdl);

/// <summary>
/// Fork: the latest loop for the calibration check: when Trio decided, its insulin activity (U per
/// minute), its ISF as uploaded, and the forecast it uses (UAM, else COB, else IOB), mg/dL every 5
/// minutes from <see cref="At"/>.
/// </summary>
public sealed record CalibrationLoop(DateTime At, double? Activity, double? Isf, string? ForecastName, IReadOnlyList<double> Forecast);

/// <summary>Fork: an override or temp target running now ("Override" or "Temp target"), and when it began.</summary>
public sealed record CalibrationPreset(string Kind, string Name, DateTime Start);

/// <summary>Fork: what the calibration-opportunity alarm reads, times in UTC.</summary>
public sealed record CalibrationInputs
{
    /// <summary>CGM readings, oldest first; finger sticks are not among them.</summary>
    public required IReadOnlyList<CalibrationReading> Readings { get; init; }
    /// <summary>The latest reading's Nightscout direction.</summary>
    public string? LatestDirection { get; init; }
    public CalibrationLoop? Loop { get; init; }
    /// <summary>Carbs eaten, without fat/protein equivalents.</summary>
    public required IReadOnlyList<CarbSample> Carbs { get; init; }
    public required IReadOnlyList<CalibrationPreset> Presets { get; init; }
    /// <summary>A Nightscout "Exercise" treatment is running now, other than an override Trio uploaded as one.</summary>
    public bool ExerciseTreatment { get; init; }
    public DateTime? SensorStart { get; init; }
    /// <summary>The profile's ISF now, mg/dL per U.</summary>
    public double? ProfileIsf { get; init; }
    /// <summary>
    /// When the latest calibration sent from LoopFollow was measured, from any of the patient's phones.
    /// A finger stick taken only to check does not count. No part of the check: each device waits its
    /// own At Most Every after it.
    /// </summary>
    public DateTime? LastCalibration { get; init; }
}

/// <summary>
/// Fork: one check of whether now is a good time to calibrate, shared by all of a patient's devices.
/// It runs once for each Steady For the devices ask about, whatever their number; when each of them
/// alerts is its own matter (<see cref="CalibrationOpportunityCondition"/>).
/// </summary>
public sealed class CalibrationCheck(CalibrationInputs inputs, DateTime at)
{
    private readonly ConcurrentDictionary<int, CalibrationOpportunity.Result> _results = new();

    public CalibrationInputs Inputs { get; } = inputs;
    public DateTime At { get; } = at;

    public CalibrationOpportunity.Result SteadyFor(int minutes) =>
        _results.GetOrAdd(minutes, m => CalibrationOpportunity.Evaluate(Inputs, At, m));
}

/// <summary>
/// Fork: whether now is a good time to take a finger stick and calibrate the CGM: glucose steady for a
/// while and expected to stay steady, with nothing in the way. The same checks and fixed thresholds as
/// LoopFollow's warnings before a calibration is sent (CGMCalibrationCheck.swift), held for
/// <c>steadyMinutes</c>, and with a loop to read insulin and the forecast from.
/// </summary>
public static class CalibrationOpportunity
{
    public const double MaxRate = 1.0; // mg/dL per minute, over 15 minutes
    public const double Jump = 10; // mg/dL between readings 5 minutes apart
    public const double Reversal = 5; // mg/dL
    public const int MaxReversals = 2;
    public const double InsulinImpact = 1.0; // mg/dL per minute
    public static readonly TimeSpan LoopMaxAge = TimeSpan.FromMinutes(15);
    public const double ForecastChange = 15; // mg/dL in 30 minutes
    public const double Low = 70;
    public const double High = 250;
    public static readonly TimeSpan NewSensor = TimeSpan.FromHours(24);
    /// <summary>
    /// How long an override or temp target must have run. A short one ("Post Low": less insulin after
    /// sugar) moves glucose for all of its time; one on for hours ("Low Need") has settled.
    /// </summary>
    public static readonly TimeSpan NewPreset = TimeSpan.FromHours(2);
    public static readonly TimeSpan ReadingMaxAge = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(10);
    public const double MmolToMgdl = 18.0182;

    public sealed record Result(bool IsOpportunity, double? Glucose, IReadOnlyList<string> Blockers);

    /// <summary>
    /// A good time when every check is clear: a recent reading within 70-250 mg/dL; at every reading of
    /// the last <paramref name="steadyMinutes"/>, the CGM changed no faster than 1 mg/dL per minute over
    /// 15 minutes; a flat trend arrow; no change of 10 mg/dL between readings 5 minutes apart and fewer
    /// than two reversals of 5 mg/dL, over those minutes and the 30 before; a loop at most 15 minutes
    /// old, with insulin pulling glucose down at under 1 mg/dL per minute and its forecast moving less
    /// than 15 mg/dL in 30 minutes; no carbs in 45 minutes, nor 15 g or more in 90; no exercise; no
    /// override or temp target in its first 2 hours; and a sensor past its first 24 hours.
    /// </summary>
    public static Result Evaluate(CalibrationInputs inputs, DateTime now, int steadyMinutes)
    {
        var blockers = new List<string>();
        var readings = inputs.Readings.Where(r => r.At <= now.AddMinutes(1)).ToList();
        if (readings.Count == 0 || now - readings[^1].At > ReadingMaxAge)
            return new Result(false, null, ["no recent CGM reading"]);
        var latest = readings[^1];
        var steady = TimeSpan.FromMinutes(Math.Max(steadyMinutes, 5));

        if (latest.Mgdl < Low || latest.Mgdl > High) blockers.Add("CGM outside 70-250 mg/dL");

        // Steady at every reading of the stretch: each one's change over 15 minutes.
        var stretch = readings.Where(r => r.At >= latest.At - steady).ToList();
        foreach (var reading in stretch)
        {
            var target = reading.At.AddMinutes(-15);
            var earlier = readings
                .Where(r => r.At >= reading.At.AddMinutes(-20) && r.At <= reading.At.AddMinutes(-10))
                .OrderBy(r => Math.Abs((r.At - target).TotalSeconds))
                .FirstOrDefault();
            if (earlier is null)
            {
                blockers.Add("readings missing");
                break;
            }
            var rate = (reading.Mgdl - earlier.Mgdl) / (reading.At - earlier.At).TotalMinutes;
            if (Math.Abs(rate) > MaxRate)
            {
                blockers.Add("glucose changing");
                break;
            }
        }
        if (Arrow(inputs.LatestDirection) is not null) blockers.Add("trend arrow not flat");

        // Stable over the stretch and the 30 minutes before it, with no gap.
        var window = readings.Where(r => r.At >= latest.At - steady - TimeSpan.FromMinutes(30)).ToList();
        var biggest = 0.0;
        for (var i = 1; i < window.Count; i++)
        {
            var span = window[i].At - window[i - 1].At;
            if (span > MaxGap) blockers.Add("readings missing");
            if (span <= TimeSpan.FromMinutes(7.5)) biggest = Math.Max(biggest, Math.Abs(window[i].Mgdl - window[i - 1].Mgdl));
        }
        if (window.Count == 0 || window[0].At > latest.At - steady - TimeSpan.FromMinutes(25)) blockers.Add("readings missing");
        if (biggest >= Jump || Reversals(window.Select(r => r.Mgdl).ToList(), Reversal) >= MaxReversals)
            blockers.Add("readings unstable");

        // Insulin and the forecast, from a loop recent enough to trust.
        if (inputs.Loop is not { } loop || now - loop.At > LoopMaxAge)
        {
            blockers.Add("no recent loop");
        }
        else
        {
            if (loop.Activity is not { } activity || IsfMgdl(loop.Isf, inputs.ProfileIsf) is not { } isf)
                blockers.Add("no insulin activity");
            else if (activity * isf >= InsulinImpact)
                blockers.Add("insulin acting strongly");
            if (loop.Forecast.Count <= 6)
                blockers.Add("no forecast");
            else if (Math.Abs(loop.Forecast[6] - loop.Forecast[0]) >= ForecastChange)
                blockers.Add("Trio expects glucose to move");
        }

        // Fast carbs, by how recently they were eaten.
        foreach (var carb in inputs.Carbs.Where(c => c.Date <= now.AddMinutes(1)))
        {
            var age = now - carb.Date;
            if (age <= TimeSpan.FromMinutes(45) || (age <= TimeSpan.FromMinutes(90) && carb.Grams >= 15))
            {
                blockers.Add("carbs eaten recently");
                break;
            }
        }

        if (inputs.ExerciseTreatment || inputs.Presets.Any(p => IsExercise(p.Name))) blockers.Add("exercise");
        foreach (var preset in inputs.Presets.Where(p => !IsExercise(p.Name) && now - p.Start < NewPreset))
            blockers.Add($"{preset.Kind.ToLowerInvariant()} in its first 2 hours");

        if (inputs.SensorStart is { } start && now >= start && now - start < NewSensor) blockers.Add("new sensor");

        var distinct = blockers.Distinct().ToList();
        return new Result(distinct.Count == 0, latest.Mgdl, distinct);
    }

    /// <summary>"Glucose has been steady at 112 mg/dL for 20 minutes and should stay steady. Take a finger stick and calibrate now."</summary>
    public static string Body(double mgdl, int steadyMinutes, bool mmol)
    {
        var value = mmol
            ? (mgdl / MmolToMgdl).ToString("0.0", CultureInfo.InvariantCulture) + " mmol/L"
            : Swift.RoundToInt(mgdl).ToString(CultureInfo.InvariantCulture) + " mg/dL";
        return $"Glucose has been steady at {value} for {steadyMinutes} minutes and should stay steady. "
            + "Take a finger stick and calibrate now.";
    }

    /// <summary>
    /// The loop's ISF in mg/dL per U: as uploaded, or read as mmol/L when that is far closer to the
    /// profile's ISF (an 18-fold difference, against dynamic ISF's two-fold at most).
    /// </summary>
    public static double? IsfMgdl(double? raw, double? profileIsf)
    {
        if (raw is not (> 0 and var value)) return null;
        var asMmol = value * MmolToMgdl;
        if (profileIsf is > 0 and var profile)
            return Math.Abs(Math.Log(value / profile)) <= Math.Abs(Math.Log(asMmol / profile)) ? value : asMmol;
        return value < 20 ? asMmol : value;
    }

    /// <summary>
    /// Direction changes of at least <paramref name="threshold"/>: each time glucose, having moved
    /// <paramref name="threshold"/> one way, moves <paramref name="threshold"/> back from its furthest point.
    /// </summary>
    public static int Reversals(IReadOnlyList<double> values, double threshold)
    {
        if (values.Count == 0) return 0;
        double low = values[0], high = values[0], extreme = values[0];
        var direction = 0;
        var count = 0;
        foreach (var value in values.Skip(1))
        {
            switch (direction)
            {
                case 0:
                    low = Math.Min(low, value);
                    high = Math.Max(high, value);
                    if (value - low >= threshold)
                    {
                        direction = 1;
                        extreme = value;
                    }
                    else if (high - value >= threshold)
                    {
                        direction = -1;
                        extreme = value;
                    }
                    break;
                case 1:
                    if (value > extreme) extreme = value;
                    else if (extreme - value >= threshold)
                    {
                        count++;
                        direction = -1;
                        extreme = value;
                    }
                    break;
                default:
                    if (value < extreme) extreme = value;
                    else if (value - extreme >= threshold)
                    {
                        count++;
                        direction = 1;
                        extreme = value;
                    }
                    break;
            }
        }
        return count;
    }

    /// <summary>The trend arrow when it is not flat.</summary>
    public static string? Arrow(string? direction) => direction switch
    {
        "DoubleUp" => "⇈",
        "SingleUp" => "↑",
        "FortyFiveUp" => "↗",
        "FortyFiveDown" => "↘",
        "SingleDown" => "↓",
        "DoubleDown" => "⇊",
        "RATE OUT OF RANGE" => "out of range",
        _ => null,
    };

    private static readonly HashSet<string> ExerciseWords =
    [
        "exercise", "exercising", "activity", "active", "sport", "sports", "workout", "training", "train",
        "practice", "run", "running", "jog", "jogging", "walk", "walking", "hike", "hiking", "bike", "biking", "cycling",
        "swim", "swimming", "gym", "pe", "recess", "play", "playing", "game", "soccer", "football", "basketball",
        "baseball", "softball", "hockey", "tennis", "dance", "dancing", "ski", "skiing", "skate", "skating", "lacrosse",
        "volleyball", "gymnastics", "karate", "martial", "climb", "climbing", "trampoline", "sledding",
    ];

    /// <summary>Sport emoji, by their first code point, so a skin tone or gender still matches.</summary>
    private static readonly HashSet<int> ExerciseSymbols =
    [
        0x1F3C3, 0x26BD, 0x1F3C0, 0x1F3C8, 0x26BE, 0x1F94E, 0x1F3BE, 0x1F3D0, 0x1F3CA, 0x1F6B4, 0x1F6B5, 0x1F3CB,
        0x26F9, 0x1F938, 0x1F3D2, 0x1F3D1, 0x1F94D, 0x26F7, 0x1F3C2, 0x1F9D7, 0x1F97E, 0x1F93E, 0x1F3D3, 0x1F3F8,
        0x1F94B, 0x1F6F9, 0x26F8, 0x1F4AA, 0x1F6B6,
    ];

    /// <summary>
    /// An override or temp target named for exercise or activity ("Exercise", "Soccer", "🏃 Run"):
    /// Nightscout does not say what a preset is for, so its name decides.
    /// </summary>
    public static bool IsExercise(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        for (var i = 0; i < name.Length; i++)
        {
            int codePoint = name[i];
            if (char.IsHighSurrogate(name[i]) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1]))
            {
                codePoint = char.ConvertToUtf32(name[i], name[i + 1]);
                i++;
            }
            if (ExerciseSymbols.Contains(codePoint)) return true;
        }
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var c in name.ToLowerInvariant())
        {
            if (char.IsLetter(c))
            {
                current.Append(c);
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0) words.Add(current.ToString());
        if (words.Any(ExerciseWords.Contains)) return true;
        for (var i = 0; i + 1 < words.Count; i++)
            if (words[i] == "work" && words[i + 1] == "out") return true;
        return words.Any(w => w.StartsWith("exercis", StringComparison.Ordinal));
    }
}

/// <summary>
/// Fork: Calibration Opportunity: fires once glucose has been steady for the alarm's
/// <c>PersistentMinutes</c> (20 by default) with nothing in the way, by the patient's shared
/// <see cref="CalibrationCheck"/>. What follows is each device's own: at most one alert every
/// <c>Threshold</c> hours, and none within that long of a calibration from any phone. That is the
/// device's At Most Every in LoopFollow, read at each check; the hub adds no wait of its own.
/// </summary>
internal sealed class CalibrationOpportunityCondition : IAlarmCondition
{
    public const string FiredTitle = "Good time to calibrate";
    public const int DefaultSteadyMinutes = 20;
    /// <summary>What At Most Every shows for an alarm without a value; LoopFollow always uploads one.</summary>
    public const double DefaultQuietHours = 12;

    public AlarmType Type => AlarmType.CalibrationOpportunity;

    public static int SteadyMinutes(Alarm alarm) => alarm.PersistentMinutes is > 0 and var m ? m : DefaultSteadyMinutes;

    public static TimeSpan Quiet(Alarm alarm) => TimeSpan.FromHours(alarm.Threshold is > 0 and var h ? h : DefaultQuietHours);

    public bool Evaluate(Alarm alarm, AlarmData data, DateTime now, AlarmState state, out string? title)
    {
        title = null;
        if (data.Calibration is not { } check || Waiting(alarm, check, now, state) is not null) return false;
        if (!check.SteadyFor(SteadyMinutes(alarm)).IsOpportunity) return false;
        state.LastCalibrationOpportunityNotified = now;
        title = FiredTitle;
        return true;
    }

    /// <summary>What the device's At Most Every is waiting after, an alert or a calibration; null when it is not.</summary>
    private static string? Waiting(Alarm alarm, CalibrationCheck check, DateTime now, AlarmState state)
    {
        var quiet = Quiet(alarm);
        if (state.LastCalibrationOpportunityNotified is { } last && now - last < quiet) return "it alerted recently";
        return check.Inputs.LastCalibration is { } calibrated && now - calibrated < quiet ? "calibrated recently" : null;
    }

    /// <summary>
    /// What a good time came to on this device, for the log: an alert, or what held it back.
    /// <paramref name="state"/> is the state after the check.
    /// </summary>
    public static string Delivery(Alarm alarm, CalibrationCheck check, AlarmConfiguration config, AlarmState state,
        DateTime now, TimeZoneInfo timeZone)
    {
        if (state.LastCalibrationOpportunityNotified == now) return "alerted";
        if (Waiting(alarm, check, now, state) is { } waiting) return $"no alert, {waiting} (At Most Every {Length(Quiet(alarm))})";
        var isNight = config.IsNight(TimeZoneInfo.ConvertTimeFromUtc(now, timeZone).TimeOfDay);
        return "no alert, " + (config.SnoozeUntil is { } all && all > now ? "Snooze All is on"
            : alarm.SnoozedUntil is { } until && until > now ? "the alarm is snoozed"
            : alarm.ActiveOption == ActiveOption.Day && isNight ? "the alarm is off at night"
            : alarm.ActiveOption == ActiveOption.Night && !isNight ? "the alarm is off by day"
            : "another alarm came first");
    }

    /// <summary>"15 min", "1 h 30 min", "12 h", as LoopFollow's setting shows it.</summary>
    internal static string Length(TimeSpan wait)
    {
        var minutes = (int)Math.Round(wait.TotalMinutes);
        if (minutes < 60) return $"{minutes} min";
        return minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60} h {minutes % 60} min";
    }

    /// <summary>The alert's text: the steady value and what to do.</summary>
    public static string? Body(Alarm alarm, AlarmData data, bool mmol) =>
        data.Calibration?.Inputs.Readings is { Count: > 0 } readings
            ? CalibrationOpportunity.Body(readings[^1].Mgdl, SteadyMinutes(alarm), mmol)
            : null;
}
