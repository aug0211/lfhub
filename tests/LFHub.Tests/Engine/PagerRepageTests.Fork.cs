using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: a page still unread <see cref="HubEngine.RepageAfter"/> after it went goes again, once, to each
/// person who has not read it, on their phone and their watch at once. Not once it is done or canceled,
/// nor to a person who read or reacted to it; a page to everyone goes again only to those who have not.
/// </summary>
public class PagerRepageTests
{
    private const string WatchToken = "watch-token";
    private const string PhoneToken = "phone-token";
    private const string OtherToken = "other-token";

    private static readonly ApnsConfig WatchApns =
        new(WatchToken, "sandbox", "org.example.app.watchkitapp", "TEAM000000", "KEY0000000", "unused");

    private static readonly ApnsConfig PhoneApns =
        new(PhoneToken, "sandbox", "org.example.app", "TEAM000000", "KEY0000000", "unused");

    private static readonly ApnsConfig OtherApns =
        new(OtherToken, "sandbox", "org.example.app", "TEAM000000", "KEY0000000", "unused");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// The sender's phone, and a person whose phone, at its own token, names a watch.
    private static (EngineHarness H, FakeStore.Row Sender, FakeStore.Row Person) Family()
    {
        var h = new EngineHarness(repageUnread: true);
        var sender = h.AddDevice();
        var watch = h.AddDevice(r => r.Apns = WatchApns);
        var person = h.AddDevice(r =>
        {
            r.Apns = PhoneApns;
            r.ClientSettings = new JsonObject { ["lfWatchDevice"] = watch.Id.ToString() };
        });
        return (h, sender, person);
    }

    private static List<(string Token, PagePush Page)> Sent(EngineHarness h)
    {
        lock (h.Apns.Pages) return h.Apns.Pages.Select(p => (p.Token, p.Page)).ToList();
    }

    /// Pages the person, and has their phone say it got the page, so its watch gets no copy for that.
    private static async Task<PagePush> PageAsync(EngineHarness h, FakeStore.Row sender, FakeStore.Row person)
    {
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        var page = Assert.Single(Sent(h)).Page;
        Assert.True(await h.Engine.PageDeliveredAsync(page.Receipt!));
        return page;
    }

    /// Lets the minute run out, and the page go again, if it does.
    private static async Task WaitOutAsync(EngineHarness h)
    {
        h.Advance(HubEngine.RepageAfter);
        await h.Engine.WatchWaitsAsync();
        await h.Engine.RepagesAsync();
    }

    [Fact]
    public async Task AnUnreadPage_GoesAgainAfterAMinute_ToThePhoneAndTheWatchAtOnce()
    {
        var (h, sender, person) = Family();
        var page = await PageAsync(h, sender, person);

        h.Advance(HubEngine.RepageAfter - TimeSpan.FromSeconds(1));
        await h.Engine.WatchWaitsAsync();
        Assert.Single(Sent(h));

        h.Advance(TimeSpan.FromSeconds(1));
        await h.Engine.RepagesAsync();
        var again = Sent(h).Skip(1).ToList();
        Assert.Equal([PhoneToken, WatchToken], again.Select(s => s.Token));
        Assert.All(again, s =>
        {
            Assert.Equal(page.PageId, s.Page.PageId);
            Assert.Equal(PageKind.Page, s.Page.Kind);
            Assert.Equal("take 1 tab", s.Page.Text);
            Assert.True(s.Page.Loud);
        });
        Assert.Contains("paged again on the phone and the watch", h.Logs.Logger.Text, StringComparison.Ordinal);

        // Once only.
        h.Advance(TimeSpan.FromMinutes(10));
        await h.Engine.RepagesAsync();
        Assert.Equal(3, Sent(h).Count);
    }

    [Fact]
    public async Task APageReadWithinTheMinute_DoesNotGoAgain()
    {
        var (h, sender, person) = Family();
        var page = await PageAsync(h, sender, person);
        await h.Engine.PagerReadAsync(person.ToDevice(), [page.PageId]);

        await WaitOutAsync(h);
        Assert.Single(Sent(h));
        Assert.Contains("everyone it went to read it", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APageOnlyShownOnAnAlert_IsStillUnread_AndGoesAgain()
    {
        var (h, sender, person) = Family();
        var page = await PageAsync(h, sender, person);
        await h.Engine.PagerReadAsync(person.ToDevice(), [page.PageId], "alert");

        await WaitOutAsync(h);
        Assert.Equal(3, Sent(h).Count);
    }

    [Fact]
    public async Task APageDoneOrCanceledWithinTheMinute_DoesNotGoAgain()
    {
        var (h, sender, person) = Family();
        var done = await PageAsync(h, sender, person);
        Assert.Equal(HubEngine.DoneOutcome.Done, (await h.Engine.PageDoneAsync(person.ToDevice(), done.PageId, Ct)).Outcome);
        await WaitOutAsync(h);
        Assert.DoesNotContain(Sent(h), s => s.Page.PageId == done.PageId && s.Page is { Kind: PageKind.Page, Loud: true });

        var (h2, sender2, person2) = Family();
        var canceled = await PageAsync(h2, sender2, person2);
        Assert.Equal(HubEngine.CancelOutcome.Canceled,
            (await h2.Engine.PageCancelAsync(sender2.ToDevice(), canceled.PageId, Ct)).Outcome);
        await WaitOutAsync(h2);
        Assert.DoesNotContain(Sent(h2), s => s.Page is { Kind: PageKind.Page, Loud: true });
        Assert.Contains("is not paged again", h2.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APageToEveryone_GoesAgainOnlyToThoseWhoHaveNotReadIt()
    {
        var h = new EngineHarness(repageUnread: true);
        var mom = h.AddDevice();
        var dad = h.AddDevice(r => r.Apns = PhoneApns);
        h.AddDevice(r => r.Apns = OtherApns);
        await h.Engine.PageAsync(mom.ToDevice(), null, null, "dinner", Ct);
        var first = Sent(h);
        Assert.Equal(2, first.Count);
        var id = first[0].Page.PageId;
        await h.Engine.PagerReadAsync(dad.ToDevice(), [id]);

        await WaitOutAsync(h);
        var again = Assert.Single(Sent(h).Skip(2));
        Assert.Equal((OtherToken, id, true), (again.Token, again.Page.PageId, again.Page.Loud));
    }

    [Fact]
    public async Task APersonWhoReactedToAnAsk_IsNotPagedAgain_TheOthersAre()
    {
        var h = new EngineHarness(repageUnread: true);
        var userDevice = h.AddDevice();
        var dad = h.AddDevice(r => r.Apns = PhoneApns);
        h.AddDevice(r => r.Apns = OtherApns);
        await h.Engine.PageAsync(userDevice.ToDevice(), null, null, "I need help", null, new HubEngine.PageLife(null, true), Ct);
        var id = Sent(h)[0].Page.PageId;
        Assert.Equal(HubEngine.ReactOutcome.Reacted, await h.Engine.ReactAsync(dad.ToDevice(), id, "👍", Ct));
        var before = Sent(h).Count;

        await WaitOutAsync(h);
        var again = Assert.Single(Sent(h).Skip(before));
        Assert.Equal((OtherToken, id, PageKind.Page, true), (again.Token, again.Page.PageId, again.Page.Kind, again.Page.Loud));
    }

    [Fact]
    public async Task AReply_DoesNotGoAgain()
    {
        var (h, sender, person) = Family();
        var page = await PageAsync(h, sender, person);
        await h.Engine.PagerReadAsync(person.ToDevice(), [page.PageId]);
        await h.Engine.PageAsync(person.ToDevice(), sender.Id, null, "ok", page.PageId, null, Ct);
        var count = Sent(h).Count;

        await WaitOutAsync(h);
        Assert.Equal(count, Sent(h).Count);
    }
}
