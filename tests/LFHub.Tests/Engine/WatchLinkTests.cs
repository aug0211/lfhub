using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine;
using LFHub.Engine.Alarms;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: a phone's alarm pushes go to the watch it names in lfWatchDevice when the phone does not
/// confirm them in time, or when a repeating alarm rings unanswered, and an alarm handled on either
/// one is handled on both.
/// </summary>
public class WatchLinkTests
{
    private const string PhoneToken = "device-token";
    private const string WatchToken = "watch-token";

    private static readonly ApnsConfig WatchApns =
        new(WatchToken, "sandbox", "org.example.app.watchkitapp", "TEAM000000", "KEY0000000", "unused");

    private static Alarm Low(Action<Alarm>? edit = null)
    {
        var a = Alarm.Create(AlarmType.Low);
        edit?.Invoke(a);
        return a;
    }

    private static (EngineHarness H, FakeStore.Row Phone, FakeStore.Row Watch) Linked(Alarm alarm)
    {
        var h = new EngineHarness();
        var watch = h.AddDevice(r => r.Apns = WatchApns);
        var phone = h.AlarmDevice([alarm],
            edit: r => r.ClientSettings = new JsonObject { ["lfWatchDevice"] = watch.Id.ToString() });
        return (h, phone, watch);
    }

    /// A phone with alarms on and the watch it names; the alarm has fired on a low reading.
    private static async Task<(EngineHarness H, FakeStore.Row Phone, FakeStore.Row Watch)> FiredAsync(Alarm alarm)
    {
        var (h, phone, watch) = Linked(alarm);
        await StartLowAsync(h);
        return (h, phone, watch);
    }

    private static async Task StartLowAsync(EngineHarness h)
    {
        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
    }

    /// The phone's time to confirm the push runs out, and the hub checks again (its kick).
    private static async Task HoldRunsOutAsync(EngineHarness h)
    {
        h.Advance(HubEngine.WatchHoldFor);
        await CheckAsync(h);
    }

    /// The check a kick runs: no fetch, alarms on their minute.
    private static Task CheckAsync(EngineHarness h) =>
        h.Engine.EvaluateAsync(h.Patient.Id, false, false, CancellationToken.None);

    /// <summary>
    /// POST /v1/device/alarm/{id}/handled from the device: the store's write, the engine's note of
    /// it, then the fork's step with the device as read before the write.
    /// </summary>
    private static Task HandledAsync(EngineHarness h, FakeStore.Row row, Guid alarmId, bool snooze = false,
        DateTime? at = null)
    {
        var device = row.ToDevice();
        h.Handled(row.Id, alarmId);
        return h.Engine.LinkedAlarmHandledAsync(device, alarmId, snooze, at, CancellationToken.None);
    }

    [Fact]
    public async Task UnconfirmedAlarm_GoesToTheWatchAsAPlainNotification()
    {
        var (h, phone, _) = await FiredAsync(Low());
        Assert.Equal([PhoneToken], h.Apns.AlarmTokens);
        h.Advance(HubEngine.WatchHoldFor - TimeSpan.FromSeconds(1));
        await CheckAsync(h);
        Assert.Equal([PhoneToken], h.Apns.AlarmTokens);

        h.Advance(TimeSpan.FromSeconds(1));
        await CheckAsync(h);
        Assert.Equal([PhoneToken, WatchToken], h.Apns.AlarmTokens);
        var (toPhone, toWatch) = (h.Apns.Alarms[0], h.Apns.Alarms[1]);
        Assert.Equal((toPhone.AlarmId, toPhone.Title, toPhone.Subtitle, toPhone.Body, toPhone.Symbol),
            (toWatch.AlarmId, toWatch.Title, toWatch.Subtitle, toWatch.Body, toWatch.Symbol));
        Assert.Equal(("default", "lfhub-watch", false, false, false),
            (toWatch.Sound, toWatch.Category, toWatch.Ring, toWatch.RingOnce, toWatch.Critical));
        Assert.NotEqual(toPhone.Receipt, toWatch.Receipt);

        // The watch's receipt counts as the phone's delivery.
        Assert.True(h.Store.Receipt(toWatch.Receipt));
        Assert.Equal(h.Now, phone.ActiveAlarm!.DeliveredAt);
    }

    [Fact]
    public async Task RepeatsOfAFiringTheWatchHas_GoToTheWatchAtOnce()
    {
        var (h, _, _) = await FiredAsync(Low());
        await HoldRunsOutAsync(h);
        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Equal([PhoneToken, WatchToken, PhoneToken, WatchToken], h.Apns.AlarmTokens);
    }

    [Fact]
    public async Task ConfirmedAlarm_StaysOnThePhone()
    {
        var (h, _, _) = await FiredAsync(Low(a => a.RepeatSoundOption = RepeatSoundOption.Never));
        Assert.True(h.Store.Receipt(h.Apns.Alarms[0].Receipt));
        await HoldRunsOutAsync(h);
        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Equal([PhoneToken], h.Apns.AlarmTokens);
    }

    [Fact]
    public async Task ConfirmedRepeatingAlarm_RingingUnanswered_GoesToTheWatchWithItsRepeatAMinuteOn()
    {
        var (h, _, _) = await FiredAsync(Low());
        var firedAt = h.Now;
        Assert.True(h.Store.Receipt(h.Apns.Alarms[0].Receipt));
        await HoldRunsOutAsync(h);
        Assert.Equal([PhoneToken], h.Apns.AlarmTokens);

        // The repeat a minute on goes to the phone, and to the watch directly too.
        h.Advance(firedAt + HubEngine.WatchEscalateAfter - h.Now);
        await CheckAsync(h);
        Assert.Equal([PhoneToken, PhoneToken, WatchToken], h.Apns.AlarmTokens);
        Assert.Contains(h.Logs.Logger.Lines, l => l.Contains("it rings unanswered on the phone", StringComparison.Ordinal));

        // Its repeats go to both at once.
        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Equal([PhoneToken, PhoneToken, WatchToken, PhoneToken, WatchToken], h.Apns.AlarmTokens);
    }

    [Fact]
    public async Task ConfirmedRepeatingAlarm_AnsweredWithinAMinute_StaysOnThePhone()
    {
        var low = Low();
        var (h, phone, _) = await FiredAsync(low);
        Assert.True(h.Store.Receipt(h.Apns.Alarms[0].Receipt));
        await HoldRunsOutAsync(h);
        h.Advance(TimeSpan.FromSeconds(5));
        await HandledAsync(h, phone, low.Id);
        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Equal([PhoneToken], h.Apns.AlarmTokens);
        Assert.Empty(h.Apns.Stops);
    }

    [Fact]
    public async Task AnsweredBeforeTheHoldRunsOut_StaysOnThePhone()
    {
        var low = Low();
        var (h, phone, _) = await FiredAsync(low);
        h.Advance(TimeSpan.FromSeconds(5));
        await HandledAsync(h, phone, low.Id);
        await HoldRunsOutAsync(h);
        Assert.Equal([PhoneToken], h.Apns.AlarmTokens);
    }

    [Fact]
    public async Task FailedPhonePush_GoesToTheWatchAtOnce_AndSoDoesTheRestOfTheFiring()
    {
        var (h, _, _) = Linked(Low());
        var ok = new PushResult(true, "200", false, 200);
        h.Apns.OnAlarm = () => h.Apns.Result = h.Apns.AlarmTokens[^1] == PhoneToken
            ? new PushResult(false, "503 ServiceUnavailable", false, 503)
            : ok;
        await StartLowAsync(h);
        Assert.Equal([PhoneToken, WatchToken], h.Apns.AlarmTokens);

        h.Apns.OnAlarm = null;
        h.Apns.Result = ok;
        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Equal([PhoneToken, WatchToken, PhoneToken, WatchToken], h.Apns.AlarmTokens);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task CriticalOnThePhone_IsCriticalOnTheWatchThatAllowsIt(bool listed, bool allowed, bool critical)
    {
        var low = Low();
        var h = new EngineHarness();
        var watch = h.AddDevice(r =>
        {
            r.Apns = WatchApns;
            r.Settings = new JsonObject { ["criticalAlerts"] = allowed };
        });
        h.AlarmDevice([low], edit: r => r.ClientSettings = new JsonObject
        {
            ["lfWatchDevice"] = watch.Id.ToString(),
            ["lfCriticalAlarms"] = listed ? new JsonArray(low.Id.ToString()) : new JsonArray(Guid.NewGuid().ToString()),
        });
        await StartLowAsync(h);
        await HoldRunsOutAsync(h);
        Assert.Equal([PhoneToken, WatchToken], h.Apns.AlarmTokens);
        Assert.Equal((false, critical), (h.Apns.Alarms[0].Critical, h.Apns.Alarms[1].Critical));
        Assert.Contains(h.Logs.Logger.Lines, l => l.Contains(
            $"delivered to its watch {watch.Id} as {(critical ? "a critical alert" : "time sensitive")}:",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task AcknowledgeOnlyAlarm_GetsTheWatchAcknowledgeCategory()
    {
        var (h, _, _) = await FiredAsync(Low(a => a.SnoozeDuration = 0));
        await HoldRunsOutAsync(h);
        Assert.Equal(("lfhub-ack", "lfhub-watch-ack"), (h.Apns.Alarms[0].Category, h.Apns.Alarms[1].Category));
    }

    [Theory]
    [InlineData("another patient's")]
    [InlineData("the phone itself")]
    [InlineData("unregistered")]
    [InlineData("unknown")]
    public async Task NamedDevice_ThatCannotBeItsWatch_GetsNothing(string named)
    {
        var h = new EngineHarness();
        var stranger = h.Store.AddDevice(Guid.NewGuid(), r => r.Apns = WatchApns);
        var unregistered = h.AddDevice(r => r.Apns = null);
        h.AlarmDevice([Low()], edit: r => r.ClientSettings = new JsonObject
        {
            ["lfWatchDevice"] = named switch
            {
                "another patient's" => stranger.Id.ToString(),
                "the phone itself" => r.Id.ToString(),
                "unregistered" => unregistered.Id.ToString(),
                _ => Guid.NewGuid().ToString(),
            },
        });
        await StartLowAsync(h);
        await HoldRunsOutAsync(h);
        Assert.Equal([PhoneToken], h.Apns.AlarmTokens);
    }

    [Fact]
    public async Task SilencedFromTheApp_StopsTheWatchNotificationOnce()
    {
        var low = Low();
        var (h, phone, _) = await FiredAsync(low);
        await HoldRunsOutAsync(h);
        var snoozed = low.Clone();
        snoozed.SnoozedUntil = h.Now.AddMinutes(10);
        h.Store.SetAlarms(phone.Id, [snoozed], new AlarmConfiguration());
        await h.FromAppAsync();
        Assert.Equal([PhoneToken, WatchToken], h.Apns.StopTokens);
        Assert.All(h.Apns.Stops, s => Assert.Equal((low.Id, AlarmStopReason.Silenced), (s.AlarmId, s.Reason)));

        // The phone's handled call that follows sends the watch nothing more.
        await HandledAsync(h, phone, low.Id);
        Assert.Equal(2, h.Apns.Stops.Count);
    }

    [Fact]
    public async Task ConditionClearing_StopsTheWatchNotificationAsCleared()
    {
        var (h, _, _) = await FiredAsync(Low());
        await HoldRunsOutAsync(h);
        h.NextReading(95);
        await h.NewDataAsync();
        Assert.Equal([PhoneToken, WatchToken], h.Apns.StopTokens);
        Assert.All(h.Apns.Stops, s => Assert.Equal(AlarmStopReason.Cleared, s.Reason));
    }

    [Fact]
    public async Task RingingOut_LeavesTheWatchNotification()
    {
        var (h, _, _) = await FiredAsync(Low(a => a.RepeatSoundOption = RepeatSoundOption.Never));
        await HoldRunsOutAsync(h);
        Assert.Equal([PhoneToken, WatchToken], h.Apns.AlarmTokens);
        Assert.True(h.Store.Receipt(h.Apns.Alarms[1].Receipt));
        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(AlarmStopReason.RingDone, Assert.Single(h.Apns.Stops).Reason);
        Assert.Equal([PhoneToken], h.Apns.StopTokens);
    }

    [Fact]
    public async Task HandledOnThePhone_StopsTheWatchNotificationOnce()
    {
        var low = Low();
        var (h, phone, _) = await FiredAsync(low);
        await HoldRunsOutAsync(h);
        await HandledAsync(h, phone, low.Id);
        var stop = Assert.Single(h.Apns.Stops);
        Assert.Equal([WatchToken], h.Apns.StopTokens);
        Assert.Equal((low.Id, AlarmStopReason.Silenced), (stop.AlarmId, stop.Reason));
        Assert.Equal((h.Apns.Alarms[1].Title, h.Apns.Alarms[1].Subtitle), (stop.Title, stop.Subtitle));

        await HandledAsync(h, phone, low.Id);
        await h.FromAppAsync();
        Assert.Single(h.Apns.Stops);
    }

    [Fact]
    public async Task AcknowledgedOnTheWatch_IsHandledOnThePhone()
    {
        var low = Low();
        var (h, phone, watch) = await FiredAsync(low);
        await HoldRunsOutAsync(h);
        await HandledAsync(h, watch, low.Id);
        Assert.Null(phone.ActiveAlarm);
        Assert.Null(phone.AlarmState!.CurrentAlarmId);
        Assert.Null(phone.AlarmState!.WatchSnoozes);

        // The phone's system alarm stops; the watch, which took its notification away itself, gets no stop.
        var stop = Assert.Single(h.Apns.Stops);
        Assert.Equal([PhoneToken], h.Apns.StopTokens);
        Assert.Equal((low.Id, AlarmStopReason.Silenced), (stop.AlarmId, stop.Reason));

        // Nothing alerts again within the grace the phone's own handled call gets.
        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(2, h.Apns.Alarms.Count);
    }

    [Fact]
    public async Task SnoozedOnTheWatch_HoldsThroughPhoneUploadsAndARestartUntilItEnds()
    {
        var low = Low(a => a.SnoozeDuration = 20);
        var (h, phone, watch) = await FiredAsync(low);
        await HoldRunsOutAsync(h);
        var tapped = h.Now;
        h.Advance(TimeSpan.FromSeconds(20));
        await HandledAsync(h, watch, low.Id, snooze: true, at: tapped);
        var until = tapped.AddMinutes(20);
        Assert.Equal(until, phone.AlarmState!.WatchSnoozes![low.Id]);
        Assert.Null(phone.ActiveAlarm);
        Assert.Single(h.Apns.Stops);

        // Readings that still meet it, an upload from the phone without the snooze, and a restart.
        h.NextReading(68);
        await h.NewDataAsync();
        h.Store.SetAlarms(phone.Id, [low], new AlarmConfiguration());
        await h.FromAppAsync();
        h.Restart();
        await h.ReconcileAsync();
        h.NextReading(66);
        await h.NewDataAsync();
        h.NextReading(65);
        await h.NewDataAsync();
        Assert.Equal(2, h.Apns.Alarms.Count);
        Assert.Equal(until, phone.AlarmState!.WatchSnoozes![low.Id]);

        // Once it is over, the next reading that meets it alerts again, on the watch too when unconfirmed.
        h.NextReading(64);
        await h.NewDataAsync();
        await HoldRunsOutAsync(h);
        Assert.Equal([PhoneToken, WatchToken, PhoneToken, WatchToken], h.Apns.AlarmTokens);
        Assert.Null(phone.AlarmState!.WatchSnoozes);
    }

    [Fact]
    public async Task SnoozeFromTheWatch_TooLateToArrive_BeginsAtMostFifteenMinutesBack()
    {
        var low = Low(a => a.SnoozeDuration = 30);
        var (h, phone, watch) = await FiredAsync(low);
        var tapped = h.Now;
        h.Advance(TimeSpan.FromMinutes(20));
        await HandledAsync(h, watch, low.Id, snooze: true, at: tapped);
        Assert.Equal(h.Now.AddMinutes(15), phone.AlarmState!.WatchSnoozes![low.Id]);
    }

    [Fact]
    public async Task PhoneUploadCarryingTheSnooze_DropsTheWatchCopy()
    {
        var low = Low(a => a.SnoozeDuration = 20);
        var (h, phone, watch) = await FiredAsync(low);
        await HoldRunsOutAsync(h);
        var tapped = h.Now;
        await HandledAsync(h, watch, low.Id, snooze: true, at: tapped);

        // The phone hears of it from the watch and uploads its alarms with the same snooze.
        var snoozed = low.Clone();
        snoozed.SnoozedUntil = tapped.AddMinutes(20);
        h.Store.SetAlarms(phone.Id, [snoozed], new AlarmConfiguration());
        await h.FromAppAsync();
        Assert.Null(phone.AlarmState!.WatchSnoozes);

        h.NextReading(68);
        await h.NewDataAsync();
        Assert.Equal(2, h.Apns.Alarms.Count);
    }

    [Fact]
    public async Task GoneWatchToken_IsSkippedUntilTheWatchRegistersAnother()
    {
        var (h, _, watch) = Linked(Low());
        // The phone's push fails too, so the watch gets the alarm at once.
        h.Apns.Result = new PushResult(false, "410 Unregistered", true, 410);
        await StartLowAsync(h);
        Assert.Equal([PhoneToken, WatchToken], h.Apns.AlarmTokens);

        h.Apns.Result = new PushResult(true, "200", false, 200);
        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Equal([PhoneToken, WatchToken, PhoneToken], h.Apns.AlarmTokens);

        watch.Apns = WatchApns with { Token = "new-watch-token" };
        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Equal([PhoneToken, WatchToken, PhoneToken, PhoneToken, "new-watch-token"], h.Apns.AlarmTokens);
    }
}
