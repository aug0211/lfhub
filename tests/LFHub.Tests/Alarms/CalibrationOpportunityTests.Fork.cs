using LFHub.Engine;
using LFHub.Engine.Alarms;
using static LFHub.Tests.Alarms.AlarmTestKit;

namespace LFHub.Tests.Alarms;

/// <summary>
/// Fork: the Calibration Opportunity alarm fires once glucose has been steady for a while with
/// nothing in the way, at most once in its quiet hours, and not soon after a finger stick.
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
        CalibrationOpportunity.Evaluate(inputs, T0, steadyMinutes, TimeSpan.FromHours(12)).Blockers;

    [Fact]
    public void SteadyGlucose_IsAnOpportunity()
    {
        var result = CalibrationOpportunity.Evaluate(Steady(T0), T0, 20, TimeSpan.FromHours(12));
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
        Assert.Contains("exercise", Blockers(steady with { Presets = [("Override", "Soccer practice")] }));
        Assert.Contains("exercise", Blockers(steady with { ExerciseTreatment = true }));
        Assert.Empty(Blockers(steady with { Presets = [("Temp target", "Sick day")] }));
        Assert.Contains("new sensor", Blockers(steady with { SensorStart = T0.AddHours(-9) }));
        Assert.Contains("finger stick taken recently", Blockers(steady with { LastFingerStick = T0.AddHours(-2) }));
        Assert.Empty(Blockers(steady with { LastFingerStick = T0.AddHours(-13) }));
    }

    [Fact]
    public void Alarm_FiresOnceInItsQuietHours_TitledAndWithTheValue()
    {
        var alarm = A(AlarmType.CalibrationOpportunity);
        var first = Eval([alarm], Data(T0, with: d => d with { Calibration = Steady(T0) }), T0);
        Assert.True(Fires(first, alarm));
        Assert.Equal("Good time to calibrate", first.Fire!.Title);
        Assert.Equal("Glucose has been steady at 110 mg/dL for 20 minutes and should stay steady. Take a finger stick and calibrate now.",
            first.Fire!.Body);

        var later = T0.AddHours(2);
        var again = Eval([alarm], Data(later, with: d => d with { Calibration = Steady(later) }), later, first.State.Handled().Checked(later));
        Assert.Null(again.Fire);

        var nextDay = T0.AddHours(24);
        var tomorrow = Eval([alarm], Data(nextDay, with: d => d with { Calibration = Steady(nextDay) }), nextDay,
            first.State.Handled().Checked(nextDay));
        Assert.True(Fires(tomorrow, alarm));
    }

    [Fact]
    public void Alarm_IsQuietByNightAndWithoutItsData()
    {
        var alarm = A(AlarmType.CalibrationOpportunity);
        Assert.Equal(ActiveOption.Day, alarm.ActiveOption);
        Assert.Equal(PlaySoundOption.Never, alarm.PlaySoundOption);
        var night = T0.Date.AddHours(23);
        Assert.Null(Eval([alarm], Data(night, with: d => d with { Calibration = Steady(night) }), night).Fire);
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
