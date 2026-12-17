using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: after a push-to-start Apple accepted, the hub waits for the app to report the new
/// activity instead of starting another every half hour, which stacked activities on the lock
/// screen. It sends one more only once the old activity's token is gone.
/// </summary>
public class LiveActivityRenewalTests
{
    private static async Task<(EngineHarness H, FakeStore.Row Device)> RenewalDueAsync()
    {
        var h = new EngineHarness();
        var device = h.AddDevice(r =>
        {
            r.Settings = new JsonObject { ["liveActivity"] = true };
            r.LaToken = "activity-token";
            r.LaPushToStartToken = "start-token";
            r.LaRenewBy = EngineHarness.Start.AddMinutes(-1);
        });
        h.Readings(120, 125);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        return (h, device);
    }

    private static int Starts(EngineHarness h) => h.Apns.LiveActivities.Count(p => p.Token == "start-token");

    [Fact]
    public async Task AcceptedStart_IsNotRepeatedWhileTheOldActivityLives()
    {
        var (h, device) = await RenewalDueAsync();
        Assert.Equal(1, Starts(h));

        await h.TicksAsync(TimeSpan.FromHours(3));
        Assert.Equal(1, Starts(h));
        Assert.Equal("activity-token", h.Apns.LiveActivities[^1].Token);
        Assert.Equal(EngineHarness.Start.AddMinutes(-1), device.LaRenewBy);
    }

    [Fact]
    public async Task OldActivityGone_GetsOneMoreStartAtOnce_AndNoMore()
    {
        var (h, device) = await RenewalDueAsync();
        await h.TicksAsync(TimeSpan.FromMinutes(10));
        Assert.Equal(1, Starts(h));

        device.LaToken = null; // Apple's 8-hour limit: the update got 410 and the hub forgot the token.
        await h.TicksAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, Starts(h));

        await h.TicksAsync(TimeSpan.FromHours(3));
        Assert.Equal(2, Starts(h));
    }

    [Fact]
    public async Task FailedExtraStart_IsTriedAgainEveryHalfHour()
    {
        var (h, device) = await RenewalDueAsync();
        await h.TicksAsync(TimeSpan.FromMinutes(10));
        device.LaToken = null;
        h.Apns.Result = new PushResult(false, "500 InternalServerError", false, 500);
        await h.TicksAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, Starts(h));

        h.Apns.Result = new PushResult(true, "200", false, 200);
        await h.TicksAsync(TimeSpan.FromMinutes(29));
        Assert.Equal(2, Starts(h));
        await h.TicksAsync(TimeSpan.FromMinutes(1.5));
        Assert.Equal(3, Starts(h));

        await h.TicksAsync(TimeSpan.FromHours(3));
        Assert.Equal(3, Starts(h));
    }

    [Fact]
    public async Task ReportedActivity_EndsTheWait_AndTheNextRenewalStartsAgain()
    {
        var (h, device) = await RenewalDueAsync();
        await h.TicksAsync(TimeSpan.FromHours(1));
        Assert.Equal(1, Starts(h));

        h.Store.ReportLiveActivity(device.Id, "new-activity-token", null, h.Now.AddHours(7.5));
        await h.TicksAsync(TimeSpan.FromHours(7));
        Assert.Equal(1, Starts(h));
        Assert.Equal("new-activity-token", h.Apns.LiveActivities[^1].Token);

        await h.TicksAsync(TimeSpan.FromMinutes(31));
        Assert.Equal(2, Starts(h));
    }
}
