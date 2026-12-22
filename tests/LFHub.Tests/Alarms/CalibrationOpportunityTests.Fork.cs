using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LFHub.Engine;
using LFHub.Engine.Alarms;
using LFHub.Engine.State;
using static LFHub.Tests.Alarms.AlarmTestKit;

namespace LFHub.Tests.Alarms;

/// <summary>
/// Fork: the Calibration Opportunity alarm fires once glucose has been steady for a while with
/// nothing in the way, at most once in its waiting time, and not soon after a calibration.
/// </summary>
public class CalibrationOpportunityTests
{
    /// Readings every 5 minutes for 90 minutes, the newest a minute before `now`.
    private static List<CalibrationReading> Readings(DateTime now, Func<double, double> mgdlMinutesAgo)
    {
        var readings = new List<CalibrationReading>();
        for (var ago = 90; ago >= 0; ago -= 5)
            readings.Add(new CalibrationReading(now.AddMinutes(-1 - ago), mgdlMinutesAgo(ago + 1)));
        return readings;
    }

    private static CalibrationLoop Loop(DateTime now, double activity = 0.003, double[]? forecast = null) =>
        new(now.AddMinutes(-2), activity, 100, "UAM", forecast ?? [110, 110, 110, 110, 110, 110, 110, 110]);

    private static CalibrationInputs Steady(DateTime now) => new()
    {
        Readings = Readings(now, _ => 110),
        LatestDirection = "Flat",
        Loop = Loop(now),
        Carbs = [],
        Presets = [],
        SensorStart = now.AddDays(-3),
        ProfileIsf = 100,
    };

    private static IReadOnlyList<string> Blockers(CalibrationInputs inputs, int steadyMinutes = 20) =>
        CalibrationOpportunity.Evaluate(inputs, T0, steadyMinutes).Blockers;

    /// The patient's check, as AlarmData hands it to each device's alarm.
    private static CalibrationCheck Check(CalibrationInputs inputs, DateTime at) => new(inputs, at);

    private static CalibrationCheck Good(DateTime at) => Check(Steady(at), at);

    [Fact]
    public void SteadyGlucose_IsAnOpportunity()
    {
        var result = CalibrationOpportunity.Evaluate(Steady(T0), T0, 20);
        Assert.True(result.IsOpportunity);
        Assert.Equal(110.0, result.Glucose);
    }

    [Fact]
    public void MovingGlucose_IsNot()
    {
        var steady = Steady(T0);
        Assert.Contains("glucose changing", Blockers(steady with { Readings = Readings(T0, ago => 150 - ago * 1.4) }));
        Assert.Contains("trend arrow not flat", Blockers(steady with { LatestDirection = "FortyFiveUp" }));
        // Steady for 10 minutes after a rise is not yet 20 minutes steady.
        Assert.Contains("glucose changing", Blockers(steady with { Readings = Readings(T0, ago => ago <= 11 ? 150 : 150 - (ago - 11) * 1.5) }));
        var jumpy = Readings(T0, _ => 110);
        jumpy[^3] = jumpy[^3] with { Mgdl = 122 };
        Assert.Contains("readings unstable", Blockers(steady with { Readings = jumpy }));
        var gappy = Readings(T0, _ => 110);
        gappy.RemoveRange(gappy.Count - 6, 3);
        Assert.Contains("readings missing", Blockers(steady with { Readings = gappy }));
        Assert.Contains("no recent CGM reading", Blockers(steady with { Readings = Readings(T0.AddMinutes(-15), _ => 110) }));
        Assert.Contains("CGM outside 70-250 mg/dL", Blockers(steady with { Readings = Readings(T0, _ => 62) }));
    }

    [Fact]
    public void InsulinCarbsForecastAndExercise_Block()
    {
        var steady = Steady(T0);
        Assert.Contains("insulin acting strongly", Blockers(steady with { Loop = Loop(T0, activity: 0.012) }));
        Assert.Empty(Blockers(steady with { Loop = Loop(T0, activity: 0.005) }));
        // An ISF uploaded in mmol/L counts as the profile's mg/dL.
        Assert.Contains("insulin acting strongly", Blockers(steady with { Loop = Loop(T0, activity: 0.012) with { Isf = 5.5 } }));
        Assert.Contains("no recent loop", Blockers(steady with { Loop = Loop(T0) with { At = T0.AddMinutes(-16) } }));
        Assert.Contains("Trio expects glucose to move",
            Blockers(steady with { Loop = Loop(T0, forecast: [110, 108, 106, 103, 100, 97, 94, 92]) }));
        Assert.Contains("carbs eaten recently", Blockers(steady with { Carbs = [new CarbSample(6, T0.AddMinutes(-12))] }));
        Assert.Contains("carbs eaten recently", Blockers(steady with { Carbs = [new CarbSample(30, T0.AddMinutes(-60))] }));
        Assert.Empty(Blockers(steady with { Carbs = [new CarbSample(10, T0.AddMinutes(-60)), new CarbSample(60, T0.AddMinutes(-100))] }));
        Assert.Contains("exercise", Blockers(steady with { Presets = [new("Override", "Soccer practice", T0.AddHours(-3))] }));
        Assert.Contains("exercise", Blockers(steady with { ExerciseTreatment = true }));
        Assert.Contains("new sensor", Blockers(steady with { SensorStart = T0.AddHours(-9) }));
        // A recent calibration is no part of the check: each device waits its own At Most Every after one.
        Assert.Empty(Blockers(steady with { LastCalibration = T0.AddMinutes(-5) }));
    }

    /// Less insulin after sugar ("Post Low") moves glucose all its short time; a need on for hours has settled.
    [Theory]
    [InlineData("Override", "🍭 Post Low", 15, true)]
    [InlineData("Override", "🍭 Post Low", 50, true)]
    [InlineData("Override", "Stuck High", 116, true)]
    [InlineData("Override", "Stuck High", 121, false)]
    [InlineData("Override", "Low Need", 220, false)]
    [InlineData("Temp target", "Sick day", 10, true)]
    [InlineData("Temp target", "Sick day", 125, false)]
    public void OverridesAndTempTargets_BlockForTheirFirstTwoHours(string kind, string name, int minutes, bool blocks)
    {
        var blockers = Blockers(Steady(T0) with { Presets = [new(kind, name, T0.AddMinutes(-minutes))] });
        string[] expected = blocks ? [kind.ToLowerInvariant() + " in its first 2 hours"] : [];
        Assert.Equal(expected, blockers);
    }

    [Fact]
    public void Alarm_IsTitledAndHasTheValue()
    {
        var alarm = A(AlarmType.CalibrationOpportunity);
        var first = Eval([alarm], Data(T0, with: d => d with { Calibration = Good(T0) }), T0);
        Assert.True(Fires(first, alarm));
        Assert.Equal("Good time to calibrate", first.Fire!.Title);
        Assert.Equal("Glucose has been steady at 110 mg/dL for 20 minutes and should stay steady. Take a finger stick and calibrate now.",
            first.Fire!.Body);
    }

    /// At Most Every as LoopFollow uploads it, in hours, is the only wait: the hub adds none of its own.
    [Theory]
    [InlineData("0.25", 14, false)]
    [InlineData("0.25", 16, true)]
    [InlineData("1", 59, false)]
    [InlineData("1", 61, true)]
    [InlineData("12", 11 * 60, false)]
    [InlineData("12", (12 * 60) + 1, true)]
    public void Alarm_WaitsWhatLoopFollowsAtMostEverySays(string hours, int minutesLater, bool alertsAgain)
    {
        using var uploaded = JsonDocument.Parse($$"""
            {"id":"00000000-0000-0000-0000-0000000000c1","type":"Calibration Opportunity",
            "name":"Calibration Opportunity","isEnabled":true,"threshold":{{hours}},"persistentMinutes":20,"snoozeDuration":0,
            "activeOption":"always","playSoundOption":"never","repeatSoundOption":"never","soundFile":"Ending_Reached"}
            """);
        var alarm = AlarmSettingsJson.ParseAlarm(uploaded.RootElement);
        var first = Eval([alarm], Data(T0, with: d => d with { Calibration = Good(T0) }), T0);
        Assert.True(Fires(first, alarm));

        var later = T0.AddMinutes(minutesLater);
        var again = Eval([alarm], Data(later, with: d => d with { Calibration = Good(later) }), later, first.State.Handled().Checked(later));
        Assert.Equal(alertsAgain, again.Fire is not null);

        // The same wait after a calibration.
        var calibrated = Eval([alarm], Data(later, with: d => d with { Calibration = Check(Steady(later) with { LastCalibration = T0 }, later) }), later);
        Assert.Equal(alertsAgain, calibrated.Fire is not null);
    }

    [Fact]
    public void Alarm_FollowsAChangedAtMostEveryAtTheNextCheck()
    {
        var alarm = A(AlarmType.CalibrationOpportunity, a => a.ActiveOption = ActiveOption.Always);
        Assert.Equal(12.0, alarm.Threshold);
        var first = Eval([alarm], Data(T0, with: d => d with { Calibration = Good(T0) }), T0);
        var later = T0.AddMinutes(20);
        AlarmEvaluation Later() => Eval([alarm], Data(later, with: d => d with { Calibration = Good(later) }), later,
            first.State.Handled().Checked(later));
        Assert.Null(Later().Fire);
        alarm.Threshold = 0.25;
        Assert.True(Fires(Later(), alarm));
    }

    [Fact]
    public void Delivery_SaysAlertedOrWhatHeldItBackOnThisDevice()
    {
        var alarm = A(AlarmType.CalibrationOpportunity);
        string Delivery(Alarm a, CalibrationCheck check, AlarmState? state = null, AlarmConfiguration? cfg = null) =>
            CalibrationOpportunityCondition.Delivery(a, check, cfg ?? Cfg(), state ?? new AlarmState(), check.At, Utc);

        var fired = Eval([alarm], Data(T0, with: d => d with { Calibration = Good(T0) }), T0).State;
        Assert.Equal("alerted", Delivery(alarm, Good(T0), fired));
        Assert.Equal("no alert, it alerted recently (At Most Every 12 h)", Delivery(alarm, Good(T0.AddMinutes(5)), fired));
        Assert.Equal("no alert, calibrated recently (At Most Every 15 min)",
            Delivery(A(AlarmType.CalibrationOpportunity, a => a.Threshold = 0.25), Check(Steady(T0) with { LastCalibration = T0.AddMinutes(-5) }, T0)));
        Assert.Equal("no alert, another alarm came first", Delivery(alarm, Good(T0)));
        Assert.Equal("no alert, the alarm is snoozed",
            Delivery(A(AlarmType.CalibrationOpportunity, a => a.SnoozedUntil = T0.AddMinutes(5)), Good(T0)));
        Assert.Equal("no alert, Snooze All is on", Delivery(alarm, Good(T0), cfg: new AlarmConfiguration { SnoozeUntil = T0.AddHours(1) }));
        Assert.Equal("no alert, the alarm is off at night", Delivery(alarm, Good(T0.Date.AddHours(23))));
        Assert.Equal("1 h 30 min", CalibrationOpportunityCondition.Length(TimeSpan.FromHours(1.5)));
    }

    [Theory]
    [InlineData("Trio", "🍭 Post Low", false)] // Trio uploads every override as an Exercise treatment
    [InlineData("Trio", "⚽️ Soccer", false)] // the check goes by its name, as a preset
    [InlineData("Nightscout", "Swim meet", true)]
    public void ExerciseTreatments_CountUnlessTrioUploadedThemForAnOverride(string enteredBy, string notes, bool counts)
    {
        var treatments = new TreatmentsState();
        var at = T0.AddMinutes(-20).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        treatments.Apply(JsonNode.Parse($$"""
            [{"eventType":"Exercise","enteredBy":"{{enteredBy}}","notes":"{{notes}}","duration":60,"created_at":"{{at}}"}]
            """), T0, false);
        Assert.Equal(counts, treatments.CalibrationTreatments(T0)!.ExerciseTreatment);
    }

    [Fact]
    public void RunningPresets_CarryWhenTheyBegan()
    {
        static string At(int minutesAgo) =>
            T0.AddMinutes(-minutesAgo).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        static IReadOnlyList<CalibrationPreset> Presets(params string[] entries)
        {
            var treatments = new TreatmentsState();
            treatments.Apply(JsonNode.Parse("[" + string.Join(",", entries) + "]"), T0, false);
            return treatments.CalibrationTreatments(T0)!.Presets;
        }
        static string Override(string name, int minutesAgo, int duration) =>
            $$"""{"eventType":"Exercise","enteredBy":"Trio","notes":"{{name}}","duration":{{duration}},"created_at":"{{At(minutesAgo)}}"}""";
        static string Target(int minutesAgo, int duration) =>
            $$"""{"eventType":"Temporary Target","enteredBy":"Trio","reason":"Sick day","targetTop":130,"targetBottom":130,"duration":{{duration}},"created_at":"{{At(minutesAgo)}}"}""";

        Assert.Equal([new CalibrationPreset("Override", "Low Need", T0.AddMinutes(-200))], Presets(Override("Low Need", 200, 43200)));
        // The newest replaced the one before it, also once it is over.
        Assert.Equal([new CalibrationPreset("Override", "Post Low", T0.AddMinutes(-20))],
            Presets(Override("Post Low", 20, 50), Override("Low Need", 200, 43200)));
        Assert.Empty(Presets(Override("Post Low", 60, 50), Override("Low Need", 200, 43200)));
        Assert.Equal([new CalibrationPreset("Temp target", "Sick day", T0.AddMinutes(-30))], Presets(Target(30, 60)));
        Assert.Empty(Presets(Target(5, 0), Target(30, 60)));
    }

    [Fact]
    public void Alarm_IsQuietByNightAndWithoutItsData()
    {
        var alarm = A(AlarmType.CalibrationOpportunity);
        Assert.Equal(ActiveOption.Day, alarm.ActiveOption);
        Assert.Equal(PlaySoundOption.Never, alarm.PlaySoundOption);
        var night = T0.Date.AddHours(23);
        Assert.Null(Eval([alarm], Data(night, with: d => d with { Calibration = Good(night) }), night).Fire);
        Assert.Null(Eval([alarm], Data(T0), T0).Fire);
    }

    [Fact]
    public void Helpers_MatchTheAppsChecks()
    {
        Assert.True(CalibrationOpportunity.IsExercise("Exercise"));
        Assert.True(CalibrationOpportunity.IsExercise("🏃‍♂️ Run"));
        Assert.True(CalibrationOpportunity.IsExercise("Work out"));
        Assert.False(CalibrationOpportunity.IsExercise("Work"));
        Assert.False(CalibrationOpportunity.IsExercise("Sick day"));
        Assert.Equal(3, CalibrationOpportunity.Reversals([110, 116, 110, 116, 110], 5));
        Assert.Equal(0, CalibrationOpportunity.Reversals([110, 112, 111, 113, 112], 5));
        Assert.Equal(99.1001, CalibrationOpportunity.IsfMgdl(5.5, 100)!.Value, 3);
        Assert.Equal(95.0, CalibrationOpportunity.IsfMgdl(95, 100));
    }
}
