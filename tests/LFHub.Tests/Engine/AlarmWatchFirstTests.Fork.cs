using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine;
using LFHub.Engine.Alarms;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: an alarm goes to the phone while it is unlocked, in use; to the watch it names first while it
/// is locked, as its app says. The phone then gets the alarm too once the watch says it is locked, off
/// the wrist, does not confirm it within <see cref="HubEngine.WatchHoldFor"/>, or the alarm rings
/// unanswered on the watch for <see cref="HubEngine.PhoneEscalateAfter"/>. A phone that never said
/// whether it is locked gets its alarms first, as before.
/// </summary>
public class AlarmWatchFirstTests
{
    private const string PhoneToken = "device-token";
    private const string WatchToken = "watch-token";

    private static readonly ApnsConfig WatchApns =
        new(WatchToken, "sandbox", "org.example.app.watchkitapp", "TEAM000000", "KEY0000000", "unused");

    /// A phone with a Low alarm and the watch it names; <paramref name="unlocked"/> what the phone said, if anything.
    private static async Task<(EngineHarness H, FakeStore.Row Phone, FakeStore.Row Watch, Alarm Low)> FiredAsync(
        bool? unlocked)
    {
        var low = Alarm.Create(AlarmType.Low);
        var h = new EngineHarness();
        var watch = h.AddDevice(r => r.Apns = WatchApns);
        var phone = h.AlarmDevice([low],
            edit: r => r.ClientSettings = new JsonObject { ["lfWatchDevice"] = watch.Id.ToString() });
        if (unlocked is { } said) h.Engine.NotePhoneUnlocked(phone.Id, said);
        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        return (h, phone, watch, low);
    }

    /// The check a kick runs: no fetch, alarms on their minute.
    private static Task CheckAsync(EngineHarness h) =>
        h.Engine.EvaluateAsync(h.Patient.Id, false, false, CancellationToken.None);

    [Fact]
    public async Task PhoneUnlocked_TheAlarmGoesToThePhone()
    {
        var (h, _, _, _) = await FiredAsync(unlocked: true);
        Assert.Equal([PhoneToken], h.Apns.AlarmTokens);
    }

    [Fact]
    public async Task PhoneNeverSaid_TheAlarmGoesToThePhone_AsBefore()
    {
        var (h, _, _, _) = await FiredAsync(unlocked: null);
        Assert.Equal([PhoneToken], h.Apns.AlarmTokens);
    }

    [Fact]
    public async Task PhoneLocked_WatchConfirms_ThePhoneRingsOnlyOnceAMinuteGoesUnanswered()
    {
        var (h, _, _, _) = await FiredAsync(unlocked: false);
        Assert.Equal([WatchToken], h.Apns.AlarmTokens);
        Assert.True(h.Store.Receipt(h.Apns.Alarms[0].Receipt));

        h.Advance(HubEngine.WatchHoldFor);
        await CheckAsync(h);
        Assert.Equal([WatchToken], h.Apns.AlarmTokens);

        h.Advance(HubEngine.PhoneEscalateAfter - HubEngine.WatchHoldFor - TimeSpan.FromSeconds(1));
        await CheckAsync(h);
        Assert.DoesNotContain(PhoneToken, h.Apns.AlarmTokens);

        h.Advance(TimeSpan.FromSeconds(1));
        await CheckAsync(h);
        Assert.Equal(WatchToken, h.Apns.AlarmTokens[0]);
        Assert.Contains(PhoneToken, h.Apns.AlarmTokens);
        Assert.Contains("rings unanswered on the watch", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PhoneLocked_WatchSaysItIsLocked_ThePhoneGetsTheAlarmAtOnce()
    {
        var (h, _, _, _) = await FiredAsync(unlocked: false);
        Assert.True(h.Engine.AlarmOnLockedWatch(h.Apns.Alarms[0].Receipt));
        await CheckAsync(h);
        Assert.Equal([WatchToken, PhoneToken], h.Apns.AlarmTokens);
        Assert.Contains("the watch is locked", h.Logs.Logger.Text, StringComparison.Ordinal);
        Assert.False(h.Engine.AlarmOnLockedWatch("0123456789abcdef0123456789abcdef"));
    }

    [Fact]
    public async Task PhoneLocked_WatchSaysNothing_ThePhoneGetsTheAlarmAfterTheHold()
    {
        var (h, _, _, _) = await FiredAsync(unlocked: false);
        h.Advance(HubEngine.WatchHoldFor - TimeSpan.FromSeconds(1));
        await CheckAsync(h);
        Assert.Equal([WatchToken], h.Apns.AlarmTokens);

        h.Advance(TimeSpan.FromSeconds(1));
        await CheckAsync(h);
        Assert.Equal([WatchToken, PhoneToken], h.Apns.AlarmTokens);
        Assert.Contains("the watch did not confirm it", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandledOnTheWatch_BeforeThePhoneGotIt_SendsThePhoneNothing()
    {
        var (h, _, watch, low) = await FiredAsync(unlocked: false);
        Assert.True(h.Store.Receipt(h.Apns.Alarms[0].Receipt));
        var device = watch.ToDevice();
        h.Handled(watch.Id, low.Id);
        await h.Engine.LinkedAlarmHandledAsync(device, low.Id, false, null, CancellationToken.None);

        h.Advance(HubEngine.PhoneEscalateAfter);
        await CheckAsync(h);
        Assert.DoesNotContain(PhoneToken, h.Apns.AlarmTokens);
        Assert.DoesNotContain(PhoneToken, h.Apns.StopTokens);
    }
}
