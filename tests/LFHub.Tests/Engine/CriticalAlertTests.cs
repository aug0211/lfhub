using System.Text.Json.Nodes;
using LFHub.Engine.Alarms;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: an alarm the phone lists in lfCriticalAlarms goes to the phone as a critical alert with
/// iOS's critical sound, while the phone says in lfCriticalAllowed that iOS allows critical alerts.
/// </summary>
public class CriticalAlertTests
{
    private static Alarm Low() => Alarm.Create(AlarmType.Low);

    private static JsonObject Critical(bool allowed, Guid listed) => new()
    {
        ["lfCriticalAllowed"] = allowed,
        ["lfCriticalAlarms"] = new JsonArray(listed.ToString()),
    };

    /// A phone with the alarm, the given client settings and a low reading that fires it.
    private static async Task<EngineHarness> FiredAsync(Alarm low, JsonObject clientSettings,
        AlarmConfiguration? config = null)
    {
        var h = new EngineHarness();
        h.AlarmDevice([low], config, edit: r => r.ClientSettings = clientSettings);
        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        return h;
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task ListedAlarm_IsCriticalWhileThePhoneAllowsIt(bool listed, bool allowed, bool critical)
    {
        var low = Low();
        var h = await FiredAsync(low, Critical(allowed, listed ? low.Id : Guid.NewGuid()));
        var push = Assert.Single(h.Apns.Alarms);
        Assert.Equal(critical, push.Critical);
        Assert.Equal(critical ? "default" : $"lfhub-{low.SoundFile.BuiltinName}.caf", push.Sound);
        Assert.True(push.Ring);
    }

    [Fact]
    public async Task NoCriticalSettings_IsTimeSensitiveAsBefore()
    {
        var low = Low();
        var h = await FiredAsync(low, new JsonObject());
        var push = Assert.Single(h.Apns.Alarms);
        Assert.False(push.Critical);
        Assert.Equal($"lfhub-{low.SoundFile.BuiltinName}.caf", push.Sound);
    }

    [Fact]
    public async Task MutedAlarm_IsNotCritical()
    {
        var low = Low();
        var h = await FiredAsync(low, Critical(true, low.Id),
            new AlarmConfiguration { MuteUntil = EngineHarness.Start.AddMinutes(30) });
        var push = Assert.Single(h.Apns.Alarms);
        Assert.False(push.Critical);
        Assert.Equal("default", push.Sound);
        Assert.False(push.Ring);
    }

    [Fact]
    public async Task Repeat_IsCriticalToo()
    {
        var low = Low();
        var h = await FiredAsync(low, Critical(true, low.Id));
        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(2, h.Apns.Alarms.Count);
        Assert.All(h.Apns.Alarms, p => Assert.True(p.Critical));
    }
}
