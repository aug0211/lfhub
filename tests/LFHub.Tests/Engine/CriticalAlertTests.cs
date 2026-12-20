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

    /// The log lines saying how a push of an alarm the phone lists goes.
    private static List<string> GoesAs(EngineHarness h) =>
        [.. h.Logs.Logger.Lines.Where(l => l.Contains(" goes as ", StringComparison.Ordinal))];

    [Theory]
    [InlineData(true, true, true, "goes as a critical alert")]
    [InlineData(true, false, false, "goes as time sensitive: the phone does not allow critical alerts")]
    [InlineData(false, true, false, null)]
    public async Task ListedAlarm_IsCriticalWhileThePhoneAllowsIt(bool listed, bool allowed, bool critical,
        string? logged)
    {
        var low = Low();
        var h = await FiredAsync(low, Critical(allowed, listed ? low.Id : Guid.NewGuid()));
        var push = Assert.Single(h.Apns.Alarms);
        Assert.Equal(critical, push.Critical);
        Assert.Equal(critical ? "default" : $"lfhub-{low.SoundFile.BuiltinName}.caf", push.Sound);
        Assert.True(push.Ring);
        if (logged is null)
            Assert.Empty(GoesAs(h));
        else
            Assert.EndsWith(logged, Assert.Single(GoesAs(h)), StringComparison.Ordinal);
    }

    /// Fork: a critical alert rings no system alarm, so silencing it from the app sends the phone no
    /// stop, which would only show the alarm again, with no buttons, where its alert was just answered.
    [Fact]
    public async Task SilencedCriticalAlert_SendsThePhoneNoStop()
    {
        var low = Low();
        var h = new EngineHarness();
        var phone = h.AlarmDevice([low], edit: r => r.ClientSettings = Critical(true, low.Id));
        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.True(Assert.Single(h.Apns.Alarms).Critical);

        var snoozed = low.Clone();
        snoozed.SnoozedUntil = h.Now.AddMinutes(10);
        h.Store.SetAlarms(phone.Id, [snoozed], new AlarmConfiguration());
        await h.FromAppAsync();
        Assert.Empty(h.Apns.Stops);
        Assert.Contains("no system alarm to stop", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListedAlarm_BeforeThePhoneSaysItAllowsCritical_IsTimeSensitive()
    {
        var low = Low();
        var h = await FiredAsync(low, new JsonObject { ["lfCriticalAlarms"] = new JsonArray(low.Id.ToString()) });
        Assert.False(Assert.Single(h.Apns.Alarms).Critical);
        Assert.EndsWith("goes as time sensitive: the phone has not said whether it allows critical alerts",
            Assert.Single(GoesAs(h)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoCriticalSettings_IsTimeSensitiveAsBefore()
    {
        var low = Low();
        var h = await FiredAsync(low, new JsonObject());
        var push = Assert.Single(h.Apns.Alarms);
        Assert.False(push.Critical);
        Assert.Equal($"lfhub-{low.SoundFile.BuiltinName}.caf", push.Sound);
        Assert.Empty(GoesAs(h));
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
        Assert.EndsWith("goes as time sensitive: its sound is off now", Assert.Single(GoesAs(h)),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repeat_IsCriticalToo()
    {
        var low = Low();
        var h = await FiredAsync(low, Critical(true, low.Id));
        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(2, h.Apns.Alarms.Count);
        Assert.All(h.Apns.Alarms, p => Assert.True(p.Critical));
        Assert.Equal(2, GoesAs(h).Count(l => l.EndsWith("goes as a critical alert", StringComparison.Ordinal)));
    }
}
