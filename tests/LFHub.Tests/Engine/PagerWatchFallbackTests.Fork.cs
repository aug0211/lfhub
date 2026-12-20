using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: a page to a person with a watch goes to the watch, unless their phone is in use, with a receipt
/// token of the watch's own; a watch off the wrist, locked, says so, and the phone gets it at once.
/// When the watch does not post it within <see cref="HubEngine.WatchReceiptWait"/>, the phone gets the
/// page too, unless it is done, canceled or read by then; and while the watch is away, the person's
/// next pages go to both at once.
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

    /// Lets the wait for the watch run out, and the phone's copy, if any, go.
    private static async Task WaitOutAsync(EngineHarness h)
    {
        h.Advance(HubEngine.WatchReceiptWait);
        await h.Engine.WatchWaitsAsync();
    }

    [Fact]
    public async Task WatchSaysItGotThePage_ThePhoneStaysQuiet_AndThePersonsReceiptIsDelivered()
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);

        var (token, page) = Assert.Single(Sent(h));
        Assert.Equal(WatchToken, token);
        Assert.NotNull(page.Receipt);
        Assert.Null(Assert.Single(h.Store.PagerReceipts).Receipt.DeliveredAt);

        Assert.True(await h.Engine.PageDeliveredAsync(page.Receipt));
        Assert.NotNull(Assert.Single(h.Store.PagerReceipts).Receipt.DeliveredAt);
        Assert.Contains("reached the watch", h.Logs.Logger.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(page.Receipt, h.Logs.Logger.Text, StringComparison.Ordinal);

        await WaitOutAsync(h);
        Assert.Single(Sent(h));
    }

    [Fact]
    public async Task WatchSaysNothing_ThePhoneGetsThePageAfterTheWait_WithThePersonsOwnReceipt()
    {
        var (h, sender, _, person) = Family();
        var outcome = await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        Assert.Equal((true, 1, 1), (outcome.Known, outcome.Reached, outcome.People));

        h.Advance(HubEngine.WatchReceiptWait - TimeSpan.FromSeconds(1));
        Assert.Single(Sent(h));

        h.Advance(TimeSpan.FromSeconds(1));
        await h.Engine.WatchWaitsAsync();
        var sent = Sent(h);
        Assert.Equal([WatchToken, PhoneToken], sent.Select(s => s.Token));
        var (toWatch, toPhone) = (sent[0].Page, sent[1].Page);
        Assert.Equal(toWatch.PageId, toPhone.PageId);
        Assert.Equal("take 1 tab", toPhone.Text);
        Assert.NotNull(toPhone.Receipt);
        Assert.NotEqual(toWatch.Receipt, toPhone.Receipt);
        Assert.Contains("did not reach the watch", h.Logs.Logger.Text, StringComparison.Ordinal);

        // The phone's receipt is the person's own; the watch's, coming late, still counts.
        Assert.True(await h.Engine.PageDeliveredAsync(toPhone.Receipt));
        Assert.NotNull(Assert.Single(h.Store.PagerReceipts).Receipt.DeliveredAt);
        Assert.True(await h.Engine.PageDeliveredAsync(toWatch.Receipt!));
    }

    [Fact]
    public async Task WhileTheWatchIsAway_PagesGoToBothAtOnce_UntilTheWatchPostsAReceipt()
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "one", Ct);
        await WaitOutAsync(h);
        Assert.Equal(2, Sent(h).Count);

        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "two", Ct);
        var sent = Sent(h);
        Assert.Equal([WatchToken, PhoneToken], sent.Skip(2).Select(s => s.Token));
        Assert.Contains("missed the last one", h.Logs.Logger.Text, StringComparison.Ordinal);

        // The watch is back: it posts its receipt for the second page.
        Assert.True(await h.Engine.PageDeliveredAsync(sent[2].Page.Receipt!));
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "three", Ct);
        Assert.Equal(WatchToken, Assert.Single(Sent(h).Skip(4)).Token);
    }

    [Fact]
    public async Task PageCanceledDuringTheWait_ThePhoneDoesNotGetIt()
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        var id = Assert.Single(Sent(h)).Page.PageId;
        Assert.Equal(HubEngine.CancelOutcome.Canceled, (await h.Engine.PageCancelAsync(sender.ToDevice(), id, Ct)).Outcome);
        // The cancel goes where the page went: the watch.
        var cancel = Assert.Single(Sent(h).Skip(1));
        Assert.Equal((WatchToken, PageKind.Cancel), (cancel.Token, cancel.Page.Kind));

        await WaitOutAsync(h);
        Assert.Equal(2, Sent(h).Count);
        Assert.Contains("the phone does not get it", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PageReadElsewhereDuringTheWait_ThePhoneDoesNotGetIt()
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        var id = Assert.Single(Sent(h)).Page.PageId;
        await h.Engine.PagerReadAsync(person.ToDevice(), [id]);

        await WaitOutAsync(h);
        Assert.Single(Sent(h));
    }

    [Fact]
    public async Task AfterThePhoneGotIt_ThePagesCancelReachesTheWatchAndThePhone()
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
    public async Task DoneOnTheWatch_AfterThePhoneGotIt_ReplacesThePhonesAlert()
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
    public async Task UpdateWithoutAPhoneCopy_GoesToTheWatchOnly()
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        var page = Assert.Single(Sent(h)).Page;
        Assert.True(await h.Engine.PageDeliveredAsync(page.Receipt!));

        Assert.Equal(HubEngine.DoneOutcome.Done, (await h.Engine.PageDoneAsync(person.ToDevice(), page.PageId, Ct)).Outcome);
        var update = Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Update);
        Assert.Equal(WatchToken, update.Token);
        Assert.DoesNotContain(Sent(h), s => s.Token == PhoneToken);
    }

    [Fact]
    public async Task ANudge_GoesToTheWatch_ThenThePhoneWhenTheWatchSaysNothing()
    {
        var (h, sender, _, person) = Family();
        var senderPhone = sender.ToDevice();
        await h.Engine.PageAsync(senderPhone, person.Id, null, "take 1 tab", Ct);
        var page = Assert.Single(Sent(h)).Page;
        Assert.True(await h.Engine.PageDeliveredAsync(page.Receipt!));

        Assert.Equal(HubEngine.ReactOutcome.Reacted, await h.Engine.ReactAsync(senderPhone, page.PageId, "❓", Ct));
        var nudge = Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Reaction);
        Assert.Equal(WatchToken, nudge.Token);
        Assert.NotNull(nudge.Page.Receipt);

        await WaitOutAsync(h);
        Assert.Equal([WatchToken, PhoneToken],
            Sent(h).Where(s => s.Page.Kind == PageKind.Reaction).Select(s => s.Token));
    }

    [Fact]
    public async Task AQuietTapback_HasNoWait()
    {
        var (h, sender, _, person) = Family();
        var senderPhone = sender.ToDevice();
        await h.Engine.PageAsync(senderPhone, person.Id, null, "take 1 tab", Ct);
        var page = Assert.Single(Sent(h)).Page;
        Assert.True(await h.Engine.PageDeliveredAsync(page.Receipt!));

        Assert.Equal(HubEngine.ReactOutcome.Reacted, await h.Engine.ReactAsync(senderPhone, page.PageId, "👍", Ct));
        var tapback = Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Reaction);
        Assert.Equal(WatchToken, tapback.Token);
        Assert.Null(tapback.Page.Receipt);
        await WaitOutAsync(h);
        Assert.DoesNotContain(Sent(h), s => s.Token == PhoneToken);
    }

    /// Fork: a watch off the wrist is locked, and says so: no one saw the page, and the phone gets it
    /// at once, without the wait. The watch is not away: the next page goes to it first again.
    [Fact]
    public async Task WatchSaysItIsLocked_ThePhoneGetsThePageAtOnce()
    {
        var (h, sender, _, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        var toWatch = Assert.Single(Sent(h)).Page;

        Assert.True(await h.Engine.PageDeliveredAsync(toWatch.Receipt!, locked: true));
        await h.Engine.WatchWaitsAsync();
        Assert.Equal([WatchToken, PhoneToken], Sent(h).Select(s => s.Token));
        Assert.Null(Assert.Single(h.Store.PagerReceipts).Receipt.DeliveredAt);
        Assert.Contains("locked", h.Logs.Logger.Text, StringComparison.Ordinal);

        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "two", Ct);
        Assert.Equal(WatchToken, Assert.Single(Sent(h).Skip(2)).Token);
    }

    /// Fork: a phone that says it is unlocked is in use: its person's pages go to it, not the watch,
    /// until it says it locked.
    [Fact]
    public async Task PhoneSaysItIsUnlocked_PagesGoToThePhone_UntilItLocks()
    {
        var (h, sender, _, person) = Family();
        h.Engine.NotePhoneUnlocked(person.Id, true);
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "one", Ct);
        Assert.Equal(PhoneToken, Assert.Single(Sent(h)).Token);
        await WaitOutAsync(h);
        Assert.Single(Sent(h));

        h.Engine.NotePhoneUnlocked(person.Id, false);
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "two", Ct);
        Assert.Equal(WatchToken, Assert.Single(Sent(h).Skip(1)).Token);
    }

    /// Fork: a phone's word that it is unlocked holds for HubEngine.UnlockedFor; one that says nothing
    /// more after that counts as locked.
    [Fact]
    public async Task PhoneUnlockedLongAgo_CountsAsLocked()
    {
        var (h, sender, _, person) = Family();
        h.Engine.NotePhoneUnlocked(person.Id, true);
        h.Advance(HubEngine.UnlockedFor);
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "one", Ct);
        Assert.Equal(WatchToken, Assert.Single(Sent(h)).Token);
    }
}
