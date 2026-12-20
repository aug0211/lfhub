using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: a page to a person with a watch goes to their phone, which they carry, with a receipt token of
/// the phone's own, and iOS shows it there or on the watch. When the phone does not post it within
/// <see cref="HubEngine.PhoneReceiptWait"/>, the watch gets the page too, unless it is done, canceled or
/// read by then; and while the phone is away, the person's next pages go to both at once. A ❓ nudge
/// goes to both at once. A Mac's copy is quiet and never counts as delivered. An update or cancel never
/// adds an alert where the page's is gone, and an alert merely shown is not a read.
/// </summary>
public class PagerWatchFallbackTests
{
    private const string WatchToken = "watch-token";
    private const string PhoneToken = "phone-token";

    private static readonly ApnsConfig WatchApns =
        new(WatchToken, "sandbox", "org.example.app.watchkitapp", "TEAM000000", "KEY0000000", "unused");

    private static readonly ApnsConfig PhoneApns =
        new(PhoneToken, "sandbox", "org.example.app", "TEAM000000", "KEY0000000", "unused");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// The sender's phone, and a person whose phone, at its own token, names a watch.
    private static (EngineHarness H, FakeStore.Row Sender, FakeStore.Row Watch, FakeStore.Row Person) Family()
    {
        var h = new EngineHarness();
        var sender = h.AddDevice();
        var watch = h.AddDevice(r => r.Apns = WatchApns);
        var person = h.AddDevice(r =>
        {
            r.Apns = PhoneApns;
            r.ClientSettings = new JsonObject { ["lfWatchDevice"] = watch.Id.ToString() };
        });
        return (h, sender, watch, person);
    }

    private static List<(string Token, PagePush Page)> Sent(EngineHarness h)
    {
        lock (h.Apns.Pages) return h.Apns.Pages.Select(p => (p.Token, p.Page)).ToList();
    }

    /// Lets the wait for the phone run out, and the watch's copy, if any, go.
    private static async Task WaitOutAsync(EngineHarness h)
    {
        h.Advance(HubEngine.PhoneReceiptWait);
        await h.Engine.WatchWaitsAsync();
    }

    [Fact]
    public async Task PhoneSaysItGotThePage_TheWatchStaysQuiet_AndThePersonsReceiptIsDelivered()
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);

        var (token, page) = Assert.Single(Sent(h));
        Assert.Equal(PhoneToken, token);
        Assert.NotNull(page.Receipt);
        Assert.Null(Assert.Single(h.Store.PagerReceipts).Receipt.DeliveredAt);

        Assert.True(await h.Engine.PageDeliveredAsync(page.Receipt));
        Assert.NotNull(Assert.Single(h.Store.PagerReceipts).Receipt.DeliveredAt);
        Assert.Contains("reached the phone", h.Logs.Logger.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(page.Receipt, h.Logs.Logger.Text, StringComparison.Ordinal);

        await WaitOutAsync(h);
        Assert.Single(Sent(h));
    }

    [Fact]
    public async Task PhoneSaysNothing_TheWatchGetsThePageAfterTheWait_WithThePersonsOwnReceipt()
    {
        var (h, sender, _, person) = Family();
        var outcome = await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        Assert.Equal((true, 1, 1), (outcome.Known, outcome.Reached, outcome.People));

        h.Advance(HubEngine.PhoneReceiptWait - TimeSpan.FromSeconds(1));
        Assert.Single(Sent(h));

        h.Advance(TimeSpan.FromSeconds(1));
        await h.Engine.WatchWaitsAsync();
        var sent = Sent(h);
        Assert.Equal([PhoneToken, WatchToken], sent.Select(s => s.Token));
        var (toPhone, toWatch) = (sent[0].Page, sent[1].Page);
        Assert.Equal(toPhone.PageId, toWatch.PageId);
        Assert.Equal("take 1 tab", toWatch.Text);
        Assert.NotNull(toWatch.Receipt);
        Assert.NotEqual(toPhone.Receipt, toWatch.Receipt);
        Assert.Contains("did not reach the phone", h.Logs.Logger.Text, StringComparison.Ordinal);

        // The watch's receipt is the person's own; the phone's, coming late, still counts.
        Assert.True(await h.Engine.PageDeliveredAsync(toWatch.Receipt));
        Assert.NotNull(Assert.Single(h.Store.PagerReceipts).Receipt.DeliveredAt);
        Assert.True(await h.Engine.PageDeliveredAsync(toPhone.Receipt!));
    }

    [Fact]
    public async Task WhileThePhoneIsAway_PagesGoToBothAtOnce_UntilThePhonePostsAReceipt()
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "one", Ct);
        await WaitOutAsync(h);
        Assert.Equal(2, Sent(h).Count);

        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "two", Ct);
        var sent = Sent(h);
        Assert.Equal([PhoneToken, WatchToken], sent.Skip(2).Select(s => s.Token));
        Assert.Contains("missed the last one", h.Logs.Logger.Text, StringComparison.Ordinal);

        // The phone is back: it posts its receipt for the second page.
        Assert.True(await h.Engine.PageDeliveredAsync(sent[2].Page.Receipt!));
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "three", Ct);
        Assert.Equal(PhoneToken, Assert.Single(Sent(h).Skip(4)).Token);
    }

    [Fact]
    public async Task PageCanceledDuringTheWait_TheWatchDoesNotGetIt()
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        var id = Assert.Single(Sent(h)).Page.PageId;
        Assert.Equal(HubEngine.CancelOutcome.Canceled, (await h.Engine.PageCancelAsync(sender.ToDevice(), id, Ct)).Outcome);
        // The cancel goes where the page went: the phone.
        var cancel = Assert.Single(Sent(h).Skip(1));
        Assert.Equal((PhoneToken, PageKind.Cancel), (cancel.Token, cancel.Page.Kind));

        await WaitOutAsync(h);
        Assert.Equal(2, Sent(h).Count);
        Assert.Contains("its watch does not get it", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PageReadElsewhereDuringTheWait_TheWatchDoesNotGetIt()
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        var id = Assert.Single(Sent(h)).Page.PageId;
        await h.Engine.PagerReadAsync(person.ToDevice(), [id]);

        await WaitOutAsync(h);
        Assert.Single(Sent(h));
    }

    [Fact]
    public async Task AfterTheWatchGotIt_ThePagesCancelReachesTheWatchAndThePhone()
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        await WaitOutAsync(h);
        var id = Sent(h)[0].Page.PageId;

        await h.Engine.PageCancelAsync(sender.ToDevice(), id, Ct);
        var cancels = Sent(h).Skip(2).ToList();
        Assert.Equal([WatchToken, PhoneToken], cancels.Select(c => c.Token));
        Assert.All(cancels, c => Assert.Equal(PageKind.Cancel, c.Page.Kind));
    }

    [Fact]
    public async Task DoneOnTheWatch_AfterTheWatchGotIt_ReplacesThePhonesAlert()
    {
        var (h, sender, watch, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        await WaitOutAsync(h);
        var id = Sent(h)[0].Page.PageId;

        Assert.Equal(HubEngine.DoneOutcome.Done, (await h.Engine.PageDoneAsync(watch.ToDevice(), id, Ct)).Outcome);
        var after = Sent(h).Skip(2).ToList();
        // The sender's Done, and the update in place of the phone's alert; none to the watch that marked it.
        Assert.Contains(after, s => s.Page.Kind == PageKind.Done);
        var update = Assert.Single(after, s => s.Page.Kind == PageKind.Update);
        Assert.Equal(PhoneToken, update.Token);
        Assert.DoesNotContain(after, s => s.Token == WatchToken);
    }

    [Fact]
    public async Task UpdateWithoutAWatchCopy_GoesToThePhoneOnly()
    {
        var (h, sender, watch, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        var page = Assert.Single(Sent(h)).Page;
        Assert.True(await h.Engine.PageDeliveredAsync(page.Receipt!));

        Assert.Equal(HubEngine.DoneOutcome.Done, (await h.Engine.PageDoneAsync(watch.ToDevice(), page.PageId, Ct)).Outcome);
        var update = Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Update);
        Assert.Equal(PhoneToken, update.Token);
        Assert.DoesNotContain(Sent(h), s => s.Token == WatchToken);
    }

    [Fact]
    public async Task ANudge_GoesToThePhoneAndTheWatchAtOnce()
    {
        var (h, sender, _, person) = Family();
        var senderPhone = sender.ToDevice();
        await h.Engine.PageAsync(senderPhone, person.Id, null, "take 1 tab", Ct);
        var page = Assert.Single(Sent(h)).Page;
        Assert.True(await h.Engine.PageDeliveredAsync(page.Receipt!));

        Assert.Equal(HubEngine.ReactOutcome.Reacted, await h.Engine.ReactAsync(senderPhone, page.PageId, "❓", Ct));
        var nudges = Sent(h).Where(s => s.Page.Kind == PageKind.Reaction).ToList();
        Assert.Equal([PhoneToken, WatchToken], nudges.Select(s => s.Token));
        Assert.Equal(nudges[0].Page, nudges[1].Page);

        await WaitOutAsync(h);
        Assert.Equal(2, Sent(h).Count(s => s.Page.Kind == PageKind.Reaction));
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("opened")]
    [InlineData("cleared")]
    public async Task ACancel_LeavesADeviceWhoseAlertIsGone(string how)
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        var page = Assert.Single(Sent(h)).Page;
        Assert.True(await h.Engine.PageDeliveredAsync(page.Receipt!));
        if (how == "cleared") h.Engine.PagerCleared(person.ToDevice(), [page.PageId]);
        else Assert.Equal(1, await h.Engine.PagerReadAsync(person.ToDevice(), [page.PageId], how));

        await h.Engine.PageCancelAsync(sender.ToDevice(), page.PageId, Ct);
        Assert.Single(Sent(h));
    }

    [Fact]
    public async Task ACancel_ReplacesTheAlertWhereItMayStillBe()
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        var page = Assert.Single(Sent(h)).Page;
        Assert.True(await h.Engine.PageDeliveredAsync(page.Receipt!));

        await h.Engine.PageCancelAsync(sender.ToDevice(), page.PageId, Ct);
        var cancel = Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Cancel);
        Assert.Equal(PhoneToken, cancel.Token);
    }

    [Fact]
    public async Task AnAlertShownOnTheWatch_IsNotARead()
    {
        var (h, sender, watch, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        var page = Assert.Single(Sent(h)).Page;

        Assert.Equal(0, await h.Engine.PagerReadAsync(watch.ToDevice(), [page.PageId], "alert"));
        Assert.Equal(1, await h.Engine.PagerReadAsync(person.ToDevice(), [page.PageId], "chat"));
    }

    [Fact]
    public async Task AMacsCopy_IsQuiet_WithNoReceipt()
    {
        var (h, sender, _, person) = Family();
        h.AddDevice(r =>
        {
            r.Apns = new ApnsConfig("mac-token", "sandbox", "org.example.app", "TEAM000000", "KEY0000000", "unused");
            r.ClientSettings = new JsonObject { ["lfPlatform"] = "mac", ["lfCriticalAllowed"] = true };
            r.Settings = new JsonObject { ["lfClaimedBy"] = person.Id.ToString() };
        });
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);

        lock (h.Apns.Pages)
        {
            var (_, toMac, critical) = Assert.Single(h.Apns.Pages, p => p.Token == "mac-token");
            Assert.True(toMac.Quiet);
            Assert.Null(toMac.Receipt);
            Assert.False(critical);
            var (_, toPhone, _) = Assert.Single(h.Apns.Pages, p => p.Token == PhoneToken);
            Assert.False(toPhone.Quiet);
            Assert.NotNull(toPhone.Receipt);
        }
    }

    [Fact]
    public async Task AQuietTapback_GoesToThePhone_WithNoWait()
    {
        var (h, sender, _, person) = Family();
        var senderPhone = sender.ToDevice();
        await h.Engine.PageAsync(senderPhone, person.Id, null, "take 1 tab", Ct);
        var page = Assert.Single(Sent(h)).Page;
        Assert.True(await h.Engine.PageDeliveredAsync(page.Receipt!));

        Assert.Equal(HubEngine.ReactOutcome.Reacted, await h.Engine.ReactAsync(senderPhone, page.PageId, "👍", Ct));
        var tapback = Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Reaction);
        Assert.Equal(PhoneToken, tapback.Token);
        Assert.Null(tapback.Page.Receipt);
        await WaitOutAsync(h);
        Assert.DoesNotContain(Sent(h), s => s.Token == WatchToken);
    }
}
