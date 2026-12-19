using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Engine;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: how long a page stays open. A page from a preset is open for its window, then expires where it
/// went; an ask, as "I need help", is open until someone takes it. A newer page with words replaces the
/// open ones to the same person, so there is only one to act on; the tapbacks ✅ and ❓ mark a page done
/// and nudge, as loud as a page.
/// </summary>
public class PagerLifeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly HubEngine.PageLife FiveMinutes = new(TimeSpan.FromMinutes(5), false);

    private static List<(string Token, PagePush Page, bool Critical)> Sent(EngineHarness h)
    {
        lock (h.Apns.Pages) return h.Apns.Pages.ToList();
    }

    [Fact]
    public async Task APageWithAWindow_ExpiresWhereItWent_OnceItEnds()
    {
        var h = new EngineHarness();
        var sender = h.AddDevice();
        var person = h.AddDevice();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", null, FiveMinutes, Ct);
        var page = Assert.Single(Sent(h)).Page;
        Assert.Equal(h.Now + TimeSpan.FromMinutes(5), page.ExpiresAt);
        Assert.Equal(page.ExpiresAt, Assert.Single(h.Store.PagerMessages).ExpiresAt);

        h.Advance(TimeSpan.FromMinutes(4));
        await h.Engine.ExpirePagesAsync(h.Patient.Id, Ct);
        Assert.Single(Sent(h));

        h.Advance(TimeSpan.FromMinutes(2));
        await h.Engine.ExpirePagesAsync(h.Patient.Id, Ct);
        var expired = Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Cancel);
        Assert.Equal(PageEnd.Expired, expired.Page.Ended);
        Assert.Equal(page.PageId, expired.Page.PageId);
        Assert.NotNull(Assert.Single(h.Store.PagerMessages).ExpiredAt);

        var done = await h.Engine.PageDoneAsync(person.ToDevice(), page.PageId, Ct);
        Assert.Equal(HubEngine.DoneOutcome.Ended, done.Outcome);
        await h.Engine.ExpirePagesAsync(h.Patient.Id, Ct);
        Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Cancel);
    }

    [Fact]
    public async Task ANewerPage_ReplacesTheOpenOnesToThatPerson_WhoeverSentThem()
    {
        var h = new EngineHarness();
        var dad = h.AddDevice();
        var mom = h.AddDevice();
        var userDevice = h.AddDevice();
        await h.Engine.PageAsync(dad.ToDevice(), userDevice.Id, null, "take 1 tab", null, FiveMinutes, Ct);
        var first = Assert.Single(Sent(h)).Page.PageId;

        await h.Engine.PageAsync(mom.ToDevice(), userDevice.Id, null, "take 2 tabs", null, FiveMinutes, Ct);
        var replaced = Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Cancel);
        Assert.Equal(first, replaced.Page.PageId);
        Assert.Equal(PageEnd.Replaced, replaced.Page.Ended);
        Assert.Equal("take 2 tabs", replaced.Page.ReplacedBy);
        var newer = Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Page && s.Page.Text == "take 2 tabs").Page;
        Assert.Equal("take 1 tab", newer.Replaces);
        Assert.Equal(newer.PageId, h.Store.PagerMessages.Single(m => m.Id == first).ReplacedBy);
    }

    [Fact]
    public async Task APageWithNoWindow_AsAnOlderAppSends_ReplacesNothing()
    {
        var h = new EngineHarness();
        var sender = h.AddDevice();
        var person = h.AddDevice();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 2 tabs", Ct);

        Assert.DoesNotContain(Sent(h), s => s.Page.Kind == PageKind.Cancel);
        Assert.All(h.Store.PagerMessages, m => Assert.Null(m.ExpiresAt));
    }

    [Fact]
    public async Task APlainPage_ReplacesNothing()
    {
        var h = new EngineHarness();
        var sender = h.AddDevice();
        var person = h.AddDevice();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", null, FiveMinutes, Ct);
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, null, null, FiveMinutes, Ct);

        Assert.DoesNotContain(Sent(h), s => s.Page.Kind == PageKind.Cancel);
        Assert.All(h.Store.PagerMessages, m => Assert.Null(m.ReplacedBy));
    }

    [Fact]
    public async Task AnAsk_HasNoWindow_AndIsNeverReplaced_AndTakingItSaysWho()
    {
        var h = new EngineHarness();
        var dad = h.AddDevice();
        var userDevice = h.AddDevice();
        await h.Engine.PageAsync(userDevice.ToDevice(), null, null, "I need help", null, new HubEngine.PageLife(null, true), Ct);
        var ask = Assert.Single(Sent(h)).Page;
        Assert.True(ask.UntilTaken);
        Assert.Null(ask.ExpiresAt);

        await h.Engine.PageAsync(userDevice.ToDevice(), null, null, "eating now", null, FiveMinutes, Ct);
        Assert.DoesNotContain(Sent(h), s => s.Page.Kind == PageKind.Cancel);
        h.Advance(TimeSpan.FromHours(2));
        await h.Engine.ExpirePagesAsync(h.Patient.Id, Ct);
        Assert.Null(h.Store.PagerMessages.Single(m => m.Id == ask.PageId).ExpiredAt);

        var taken = await h.Engine.PageDoneAsync(dad.ToDevice(), ask.PageId, Ct);
        Assert.Equal(HubEngine.DoneOutcome.Done, taken.Outcome);
        var told = Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Done).Page;
        Assert.True(told.UntilTaken);
        Assert.Equal("Dad is on it", PageAlertText.Done("Dad", "I need help", false, told.UntilTaken).Title);
    }

    [Fact]
    public async Task APageToEveryone_ReplacesOnlyTheSendersOwn()
    {
        var h = new EngineHarness();
        var dad = h.AddDevice();
        var mom = h.AddDevice();
        h.AddDevice();
        await h.Engine.PageAsync(dad.ToDevice(), null, null, "dinner", null, FiveMinutes, Ct);
        await h.Engine.PageAsync(mom.ToDevice(), null, null, "home soon", null, FiveMinutes, Ct);
        Assert.DoesNotContain(Sent(h), s => s.Page.Kind == PageKind.Cancel);

        await h.Engine.PageAsync(dad.ToDevice(), null, null, "dinner is ready", null, FiveMinutes, Ct);
        Assert.All(Sent(h).Where(s => s.Page.Kind == PageKind.Cancel), s => Assert.Equal("dinner", s.Page.Text));
        Assert.Contains(Sent(h), s => s.Page.Kind == PageKind.Cancel);
    }

    [Fact]
    public async Task ACheckTapback_MarksAnOpenPageDone()
    {
        var h = new EngineHarness();
        var sender = h.AddDevice(r => r.ClientSettings = new JsonObject { ["lfCriticalAllowed"] = true });
        var person = h.AddDevice();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", null, FiveMinutes, Ct);
        var id = Assert.Single(Sent(h)).Page.PageId;

        Assert.Equal(HubEngine.ReactOutcome.Reacted, await h.Engine.ReactAsync(person.ToDevice(), id, "✅", Ct));
        Assert.Equal(person.Id, h.Store.PagerMessages.Single(m => m.Id == id).DoneBy);
        Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Done && s.Critical);
        Assert.DoesNotContain(Sent(h), s => s.Page.Kind == PageKind.Reaction);
    }

    [Fact]
    public async Task ACheckTapback_ByItsSender_EndsTheirOwn()
    {
        var h = new EngineHarness();
        h.AddDevice();
        var userDevice = h.AddDevice();
        await h.Engine.PageAsync(userDevice.ToDevice(), null, null, "I need help", null, new HubEngine.PageLife(null, true), Ct);
        var id = Assert.Single(Sent(h)).Page.PageId;

        await h.Engine.ReactAsync(userDevice.ToDevice(), id, "✅", Ct);
        Assert.Equal(userDevice.Id, h.Store.PagerMessages.Single(m => m.Id == id).DoneBy);
        var update = Assert.Single(Sent(h), s => s.Page.Kind == PageKind.Update).Page;
        Assert.False(update.UntilTaken);
    }

    [Fact]
    public void APageAlert_CarriesItsReadingAndWhatItReplaces_EachOnItsOwnLine()
    {
        var alert = PageAlertText.WithLines(PageAlertText.Build("Mom", "2 tabs", false, null), "BG 66 ↓ -2",
            "take 1 tab");
        Assert.Equal("Mom: 2 tabs", alert.Title);
        Assert.Equal("BG 66 ↓ -2\nReplaces “take 1 tab”", alert.Body);
        var expired = PageAlertText.Expired("Mom", "take 1 tab");
        Assert.Equal("⏱ Mom: take 1 tab", expired.Title);
        Assert.Equal("Expired. Don't act on it.", expired.Body);
    }
}
