using LFHub.Engine;
using LFHub.Engine.Alarms;
using static LFHub.Tests.Alarms.AlarmTestKit;

namespace LFHub.Tests.Alarms;

/// <summary>
/// Fork: the rate alarms and an alarm's subtitle after Trio changed the Dexcom G6 sensor it loops from.
/// The step from one sensor to the other is no drop and no rise, however large it is (the same cases
/// as LoopFollow's SensorChangeAlarmTests).
/// </summary>
public class SensorChangeAlarmTests
{
    /// Readings at 5-minute spacing, the last <paramref name="ofNewSensor"/> of them from the sensor
    /// Trio changed to. Trio dates the change one second after the old sensor's last reading.
    private static AlarmData Readings(int[] bg, int? ofNewSensor) =>
        Data(T0, bg, d => ofNewSensor is { } n ? d with { SensorChangedAt = d.BgReadings[^(n + 1)].Date.AddSeconds(1) } : d);

    [Fact]
    public void AStepDownBetweenTwoSensors_IsNoFastDrop()
    {
        var alarm = A(AlarmType.FastDrop, a => { a.Delta = 15; a.MonitoringWindow = 1; });
        // The new sensor reads 40 lower than the old one did.
        Assert.Null(Eval([alarm], Readings([150, 151, 111], 1), T0).Fire);
        // The same step within one sensor is one.
        Assert.True(Fires(Eval([alarm], Readings([150, 151, 111], null), T0), alarm));
        // So is a drop of the new sensor's own, from its second reading on.
        Assert.True(Fires(Eval([alarm], Readings([150, 151, 111, 95], 2), T0), alarm));
    }

    [Fact]
    public void AWindowThatReachesBackAcrossTheChange_CannotMakeAFastDrop()
    {
        var alarm = A(AlarmType.FastDrop); // 15 per reading, three in a row
        Assert.Null(Eval([alarm], Readings([170, 150, 130, 110], 2), T0).Fire);
        Assert.True(Fires(Eval([alarm], Readings([170, 150, 130, 110], null), T0), alarm));
        // A change before all four readings: they are one sensor's.
        var allNew = Data(T0, [170, 150, 130, 110], d => d with { SensorChangedAt = d.BgReadings[0].Date.AddMinutes(-5) });
        Assert.True(Fires(Eval([alarm], allNew, T0), alarm));
    }

    [Fact]
    public void AStepUpBetweenTwoSensors_IsNoFastRise()
    {
        var alarm = A(AlarmType.FastRise, a => { a.Delta = 15; a.MonitoringWindow = 2; });
        Assert.Null(Eval([alarm], Readings([100, 120, 160], 1), T0).Fire);
        Assert.True(Fires(Eval([alarm], Readings([100, 120, 160], null), T0), alarm));
        Assert.True(Fires(Eval([alarm], Readings([80, 100, 120, 160], 3), T0), alarm));
    }

    [Fact]
    public void TheSubtitle_HasNoDeltaForTheFirstReadingOfAnotherSensor()
    {
        var high = A(AlarmType.High);
        var first = Eval([high], Readings([195, 230], 1), T0, text: new AlarmTextContext("Flat")).Fire!;
        Assert.StartsWith("230 ", first.Subtitle);
        Assert.EndsWith(" " + SensorChange.NoDeltaText, first.Subtitle);
        Assert.DoesNotContain("+35", first.Subtitle);

        var second = Eval([high], Readings([195, 230, 234], 2), T0, text: new AlarmTextContext("Flat")).Fire!;
        Assert.EndsWith(" +4", second.Subtitle);
        var same = Eval([high], Readings([195, 230], null), T0, text: new AlarmTextContext("Flat")).Fire!;
        Assert.EndsWith(" +35", same.Subtitle);
    }

    [Fact]
    public void OnlyTheStepFromTheOldSensorsLastReadingToTheNewOnesFirst_IsAcrossTheChange()
    {
        var change = T0;
        Assert.True(SensorChange.IsBetween(change.AddSeconds(-1), change.AddMinutes(5), change));
        Assert.True(SensorChange.IsBetween(change.AddMinutes(-5), change, change));
        Assert.False(SensorChange.IsBetween(change.AddMinutes(-10), change.AddMinutes(-5), change));
        Assert.False(SensorChange.IsBetween(change, change.AddMinutes(5), change));
        Assert.False(SensorChange.IsBetween(change.AddMinutes(-5), change.AddMinutes(5), null));
        Assert.True(SensorChange.IsBetween(1_799_999_999, 1_800_000_299, 1_800_000_000));
        Assert.False(SensorChange.IsBetween(1_800_000_000, 1_800_000_300, 1_800_000_000));
        Assert.False(SensorChange.IsBetween(1_799_999_999, 1_800_000_299, null));
    }
}
