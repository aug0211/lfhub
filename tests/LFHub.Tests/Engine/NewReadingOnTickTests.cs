using LFHub.Engine.Alarms;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: a newer reading the 30-second tick fetches, such as a Dexcom Share reading, which no
/// socket announces, is new data: alarms are checked on that tick, not on their next minute.
/// Ticks that fetch nothing newer keep alarms on their minute, as AlarmDeliveryTests shows.
/// </summary>
public class NewReadingOnTickTests
{
    [Fact]
    public async Task ReadingTheTickFinds_IsCheckedOnThatTick()
    {
        var h = new EngineHarness();
        var low = Alarm.Create(AlarmType.Low);
        var device = h.AlarmDevice([low]);
        h.Readings(95, 90);
        await h.ReconcileAsync();
        await h.NewDataAsync();

        // Alarms are checked on the minute; the reading is fetched 270 s after the last one,
        // on the tick 30 s after the check at 240 s.
        await h.TicksAsync(TimeSpan.FromMinutes(4));
        Assert.Empty(h.Apns.Alarms);
        h.Advance(TimeSpan.FromSeconds(20));
        h.Reading(70);
        h.Advance(TimeSpan.FromSeconds(10));
        await h.TickAsync();

        Assert.Equal(low.Id, Assert.Single(h.Apns.Alarms).AlarmId);
        Assert.Equal(h.Now, device.ActiveAlarm?.FiredAt);
    }
}
