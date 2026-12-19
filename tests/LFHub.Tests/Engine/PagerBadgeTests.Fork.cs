using System.Text.Json.Nodes;
using LFHub.Engine;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: a phone whose app badge shows unread pages (lfBadge "pager") gets its person's unread pages
/// and replies as its badge, in place of BG: at each check, and at once when Pager changes once the
/// hub knows the patient has such a badge.
/// </summary>
public class PagerBadgeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject ShowsPages => new() { [HubEngine.BadgeShowsKey] = HubEngine.PagerBadgeShows };

    private static JsonObject BadgeOn => new() { ["badge"] = true };

    [Fact]
    public async Task ABadgeThatShowsPages_CountsTheUnreadOnes_NotBG()
    {
        var h = new EngineHarness();
        var dad = h.AddDevice(r =>
        {
            r.Settings = BadgeOn;
            r.ClientSettings = ShowsPages;
        });
        var mom = h.AddDevice();
        h.Readings(120, 125);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.Equal([0], h.Apns.Badges);

        // A page, and then a reply, each counts at once.
        await h.Engine.PageAsync(mom.ToDevice(), dad.Id, null, "take 1 tab", Ct);
        await h.Engine.PagerBadgesSentAsync();
        var page = h.Store.PagerMessages[^1].Id;
        await h.Engine.PageAsync(mom.ToDevice(), dad.Id, null, "now", Ct);
        await h.Engine.PagerBadgesSentAsync();
        Assert.Equal([0, 1, 2], h.Apns.Badges);
        Assert.Equal(2, dad.LastBadge);

        // Read, they go.
        await h.Engine.PagerReadAsync(dad.ToDevice(), [page]);
        await h.Engine.PagerBadgesSentAsync();
        Assert.Equal(1, dad.LastBadge);
        await h.Engine.PagerReadAsync(dad.ToDevice(), [h.Store.PagerMessages[^1].Id]);
        await h.Engine.PagerBadgesSentAsync();
        Assert.Equal([0, 1, 2, 1, 0], h.Apns.Badges);
    }

    [Fact]
    public async Task OnesOwnPages_AndCanceledOnes_DoNotCount()
    {
        var h = new EngineHarness();
        var dad = h.AddDevice(r =>
        {
            r.Settings = BadgeOn;
            r.ClientSettings = ShowsPages;
        });
        var mom = h.AddDevice();
        h.Readings(120, 125);
        await h.ReconcileAsync();
        await h.NewDataAsync();

        await h.Engine.PageAsync(dad.ToDevice(), mom.Id, null, "on my way", Ct);
        await h.Engine.PageAsync(mom.ToDevice(), dad.Id, null, "pick up milk", Ct);
        await h.Engine.PagerBadgesSentAsync();
        Assert.Equal(1, dad.LastBadge);

        var milk = h.Store.PagerMessages[^1].Id;
        await h.Engine.PageCancelAsync(mom.ToDevice(), milk, Ct);
        await h.Engine.PagerBadgesSentAsync();
        Assert.Equal(0, dad.LastBadge);
    }

    [Fact]
    public async Task ABadgeThatShowsBG_IsUnchanged_AndAPageSendsItNoBadge()
    {
        var h = new EngineHarness();
        var dad = h.AddDevice(r => r.Settings = BadgeOn);
        var mom = h.AddDevice();
        h.Readings(120, 125);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.Equal([125], h.Apns.Badges);

        await h.Engine.PageAsync(mom.ToDevice(), dad.Id, null, "take 1 tab", Ct);
        await h.Engine.PagerBadgesSentAsync();
        Assert.Equal([125], h.Apns.Badges);
    }

    [Fact]
    public async Task SwitchingToPages_TheNextCheckSendsTheCount_AndBackToBG()
    {
        var h = new EngineHarness();
        var dad = h.AddDevice(r => r.Settings = BadgeOn);
        var mom = h.AddDevice();
        h.Readings(120, 125);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        await h.Engine.PageAsync(mom.ToDevice(), dad.Id, null, "take 1 tab", Ct);
        Assert.Equal([125], h.Apns.Badges);

        dad.ClientSettings = ShowsPages;
        await h.TicksAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([125, 1], h.Apns.Badges);

        dad.ClientSettings = new JsonObject();
        await h.TicksAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([125, 1, 125], h.Apns.Badges);
    }
}
