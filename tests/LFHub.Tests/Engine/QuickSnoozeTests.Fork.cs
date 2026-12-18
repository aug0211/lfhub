using System.Text.Json.Nodes;
using LFHub.Engine;
using LFHub.Engine.Alarms;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: an alarm's own notification category, with its two snoozes, for an app that reports QuickSnooze;
/// and the check the moment a snooze ends.
/// </summary>
public class QuickSnoozeTests
{
    private static Alarm Low()
    {
        var low = Alarm.Create(AlarmType.Low);
        low.BelowBG = 80;
        return low;
    }

    [Fact]
    public async Task AnAppWithQuickSnooze_GetsTheAlarmsOwnCategory()
    {
        var h = new EngineHarness();
        var low = Low();
        h.AlarmDevice([low], edit: r => r.Settings["features"] = new JsonArray("receipts", "quickSnooze"));
        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        var push = Assert.Single(h.Apns.Alarms);
        Assert.Equal("lfhub-alarm-" + low.Id.ToString().ToUpperInvariant(), push.Category);
    }

    [Fact]
    public async Task AnAppWithoutIt_KeepsTheSharedCategory()
    {
        var h = new EngineHarness();
        var low = Low();
        h.AlarmDevice([low], edit: r => r.Settings["features"] = new JsonArray("receipts"));
        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.Equal("category", Assert.Single(h.Apns.Alarms).Category);
    }

    [Fact]
    public async Task AReadingUnderASnooze_AlertsTheMomentTheSnoozeEnds()
    {
        var h = new EngineHarness();
        var low = Low();
        var device = h.AlarmDevice([low]);
        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.Single(h.Apns.Alarms);

        var snoozed = low.Clone();
        snoozed.SnoozedUntil = h.Now.AddMinutes(5);
        h.Store.SetAlarms(device.Id, [snoozed], new AlarmConfiguration());
        await h.FromAppAsync();
        Assert.Null(h.Engine.SnoozeWake(device.Id));

        // The check within the minute before the snooze ends sets one for its end.
        await h.TicksAsync(TimeSpan.FromMinutes(4));
        Assert.Equal(snoozed.SnoozedUntil, h.Engine.SnoozeWake(device.Id));

        // A low reading just before the end stays quiet; the check at the end alerts.
        h.Advance(TimeSpan.FromSeconds(58));
        h.Reading(65);
        await h.NewDataAsync();
        Assert.Single(h.Apns.Alarms);
        h.Advance(TimeSpan.FromSeconds(3));
        await h.FromAppAsync();
        Assert.Equal(2, h.Apns.Alarms.Count);
    }
}
