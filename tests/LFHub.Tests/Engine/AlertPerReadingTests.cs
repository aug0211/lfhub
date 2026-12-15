using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Engine.Alarms;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: with <c>LFHUB_ALERT_PER_READING</c>, a repeating alarm of any type alerts once per
/// new reading that still meets it, with that reading's BG, and not in between.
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

    /// A device with a phone battery alarm (below 20%) that fires on the first check, and
    /// the phone's receipt. Unlike a BG alarm, its condition holds check after check.
    private static async Task<(EngineHarness H, Alarm Alarm)> FiredBatteryAsync()
    {
        var h = new EngineHarness(alertPerReading: true);
        var battery = Alarm.Create(AlarmType.Battery);
        battery.Threshold = 20;
        h.AlarmDevice([battery]);
        h.Nightscout.Route("/api/v1/devicestatus.json", _ => new JsonArray(new JsonObject
        {
            ["created_at"] = h.Now.ToString("O"),
            ["pump"] = new JsonObject { ["clock"] = h.Now.ToString("O") },
            ["uploader"] = new JsonObject { ["battery"] = 10 },
        }).ToJsonString());
        h.Readings(120, 120);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.True(h.Store.Receipt(Assert.Single(h.Apns.Alarms).Receipt));
        return (h, battery);
    }

    [Fact]
    public async Task RepeatingBatteryAlarm_AlertsOncePerReading()
    {
        var (h, battery) = await FiredBatteryAsync();
        await h.TicksAsync(TimeSpan.FromMinutes(3));
        Assert.Single(h.Apns.Alarms);

        h.NextReading(121);
        await h.NewDataAsync();
        Assert.Equal(2, h.Apns.Alarms.Count);
        Assert.Equal(battery.Id, h.Apns.Alarms[1].AlarmId);
        Assert.Empty(h.Apns.Stops);
    }

    [Fact]
    public async Task MissedReading_AlertsOnce()
    {
        var h = new EngineHarness(alertPerReading: true);
        var missed = Alarm.Create(AlarmType.MissedReading);
        h.AlarmDevice([missed]);
        h.Readings(120, 121);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        for (var i = 0; i < 60 && h.Apns.Alarms.Count == 0; i++)
        {
            h.Advance(TimeSpan.FromSeconds(30));
            await h.TickAsync();
        }
        Assert.True(h.Store.Receipt(Assert.Single(h.Apns.Alarms).Receipt));

        await h.TicksAsync(TimeSpan.FromMinutes(10));
        Assert.Equal(missed.Id, Assert.Single(h.Apns.Alarms).AlarmId);
    }

    [Fact]
    public async Task Temporary_AlertsOncePerNewReadingUntilHandled()
    {
        var h = new EngineHarness(alertPerReading: true);
        var temporary = Alarm.Create(AlarmType.Temporary);
        var device = h.AlarmDevice([temporary]);
        h.Readings(90, 60);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.True(h.Store.Receipt(Assert.Single(h.Apns.Alarms).Receipt));
        await h.TicksAsync(TimeSpan.FromMinutes(3));
        Assert.Single(h.Apns.Alarms);

        h.NextReading(58);
        await h.NewDataAsync();
        Assert.Equal(2, h.Apns.Alarms.Count);
        Assert.Equal(temporary.Id, h.Apns.Alarms[1].AlarmId);
        Assert.Equal("58 → -2", h.Apns.Alarms[1].Subtitle);
        Assert.True(h.Store.Receipt(h.Apns.Alarms[1].Receipt));
        await h.TicksAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(2, h.Apns.Alarms.Count);

        h.Handled(device.Id, temporary.Id);
        await h.FromAppAsync();
        h.NextReading(56);
        await h.NewDataAsync();
        Assert.Equal(2, h.Apns.Alarms.Count);
        Assert.Null(device.ActiveAlarm);
    }

    [Fact]
    public async Task WithoutTheSetting_TheAlarmRepeatsEveryMinute()
    {
        var (h, _) = await FiredLowAsync(alertPerReading: false);
        await h.TicksAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(3, h.Apns.Alarms.Count);
    }
}
