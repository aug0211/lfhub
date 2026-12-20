using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: a page goes as a critical alert to a device that allows those: an iPhone that says so in
/// lfCriticalAllowed, as for its alarms, or a watch that says so in its hub settings, and so does a ❓
/// nudge. A page's updates never do, nor does a Mac's copy, which is quiet.
/// </summary>
public class PagerCriticalTests
{
    private static readonly ApnsConfig WatchApns =
        new("watch-token", "sandbox", "org.example.app.watchkitapp", "TEAM000000", "KEY0000000", "unused");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (string Token, PagePush Page, bool Critical) Only(EngineHarness h)
    {
        lock (h.Apns.Pages) return Assert.Single(h.Apns.Pages);
    }

    [Fact]
    public async Task PhoneThatAllowsCriticalAlerts_GetsThePageAsOne()
    {
        var h = new EngineHarness();
        var sender = h.AddDevice();
        var person = h.AddDevice(r => r.ClientSettings = new JsonObject { ["lfCriticalAllowed"] = true });

        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        Assert.True(Only(h).Critical);
        Assert.Contains("goes as a critical alert", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "the device does not allow critical alerts")]
    [InlineData(null, "the device has not said whether it allows critical alerts")]
    public async Task PhoneThatDoesNotAllowThem_GetsThePageTimeSensitive(bool? allowed, string reason)
    {
        var h = new EngineHarness();
        var sender = h.AddDevice();
        var person = h.AddDevice(r =>
        {
            if (allowed is { } value) r.ClientSettings = new JsonObject { ["lfCriticalAllowed"] = value };
        });

        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        Assert.False(Only(h).Critical);
        Assert.Contains($"goes as time sensitive: {reason}", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WatchThatSaysItTakesCriticalAlerts_GetsThePageAsOne()
    {
        var h = new EngineHarness();
        var sender = h.AddDevice();
        var watch = h.AddDevice(r =>
        {
            r.Apns = WatchApns;
            r.Settings = new JsonObject { ["criticalAlerts"] = true };
        });
        var person = h.AddDevice(r => r.ClientSettings = new JsonObject { ["lfWatchDevice"] = watch.Id.ToString() });

        // The phone first; the watch once the phone has not said it got the page.
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        h.Advance(HubEngine.PhoneReceiptWait);
        await h.Engine.WatchWaitsAsync();
        lock (h.Apns.Pages)
        {
            var (_, _, critical) = Assert.Single(h.Apns.Pages, p => p.Token == "watch-token");
            Assert.True(critical);
        }
    }

    [Fact]
    public async Task AQuestionNudge_IsCritical()
    {
        var h = new EngineHarness();
        var sender = h.AddDevice(r => r.ClientSettings = new JsonObject { ["lfCriticalAllowed"] = true });
        var person = h.AddDevice(r => r.ClientSettings = new JsonObject { ["lfCriticalAllowed"] = true });
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, null, "take 1 tab", Ct);
        var id = Only(h).Page.PageId;

        await h.Engine.ReactAsync(person.ToDevice(), id, "❓", Ct);
        lock (h.Apns.Pages)
        {
            var tapback = Assert.Single(h.Apns.Pages, p => p.Page.Kind == PageKind.Reaction);
            Assert.True(tapback.Critical);
            Assert.True(tapback.Page.Loud);
        }
    }
}
