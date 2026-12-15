using LFHub.Apns;
using LFHub.Engine.Alarms;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: with <c>LFHUB_ALERT_PER_READING</c>, a repeating BG alarm alerts once per new
/// reading that still meets it, with that reading's BG, and not in between.
/// </summary>
public class AlertPerReadingTests
{
    /// A device with a Low alarm (below 80), a low reading that fires it, and the phone's receipt.
    private static async Task<(EngineHarness H, Alarm Alarm)> FiredLowAsync(bool alertPerReading = true,
        Action<Alarm>? edit = null)
    {
        var h = new EngineHarness(alertPerReading: alertPerReading);
        var low = Alarm.Create(AlarmType.Low);
        edit?.Invoke(low);
        h.AlarmDevice([low]);
        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.True(h.Store.Receipt(h.Apns.Alarms[0].Receipt));
        return (h, low);
    }

    [Fact]
    public async Task RepeatingLow_DoesNotAlertAgainForTheSameReading()
    {
        var (h, _) = await FiredLowAsync();
        Assert.Equal("70 → -20", Assert.Single(h.Apns.Alarms).Subtitle);
        await h.TicksAsync(TimeSpan.FromMinutes(3));
        await h.FromAppAsync();
        Assert.Single(h.Apns.Alarms);
        Assert.Empty(h.Apns.Stops);
    }

    [Fact]
    public async Task RepeatingLow_AlertsOnceForANewReadingThatIsStillLow()
    {
        var (h, low) = await FiredLowAsync();
        h.NextReading(68);
        await h.NewDataAsync();
        Assert.Equal(2, h.Apns.Alarms.Count);
        Assert.Equal(low.Id, h.Apns.Alarms[1].AlarmId);
        Assert.Equal("68 → -2", h.Apns.Alarms[1].Subtitle);
        Assert.Empty(h.Apns.Stops);

        Assert.True(h.Store.Receipt(h.Apns.Alarms[1].Receipt));
        await h.TicksAsync(TimeSpan.FromMinutes(3));
        await h.FromAppAsync();
        Assert.Equal(2, h.Apns.Alarms.Count);
    }

    [Fact]
    public async Task RepeatingLow_StopsWhenANewReadingClearsIt()
    {
        var (h, low) = await FiredLowAsync();
        h.NextReading(95);
        await h.NewDataAsync();
        Assert.Single(h.Apns.Alarms);
        var stop = Assert.Single(h.Apns.Stops);
        Assert.Equal((low.Id, AlarmStopReason.Cleared), (stop.AlarmId, stop.Reason));
    }

    [Fact]
    public async Task NonRepeatingLow_AlertsOnlyOnceAsBefore()
    {
        var (h, _) = await FiredLowAsync(edit: a => a.RepeatSoundOption = RepeatSoundOption.Never);
        h.NextReading(68);
        await h.NewDataAsync();
        Assert.Single(h.Apns.Alarms);
    }

    [Fact]
    public async Task WithoutTheSetting_TheAlarmRepeatsEveryMinute()
    {
        var (h, _) = await FiredLowAsync(alertPerReading: false);
        await h.TicksAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(3, h.Apns.Alarms.Count);
    }
}
