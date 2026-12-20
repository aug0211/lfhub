using System.Text.Json.Nodes;
using LFHub.Engine;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: the meal reminder the phone lists in its client settings rides in each Live Activity
/// push to that phone, until 10 minutes after it is due, and a meal that appears, changes, falls
/// due or ends is pushed on the next pass.
/// </summary>
public class MealReminderLiveActivityTests
{
    private static long Unix(DateTime t) => (long)(t - DateTime.UnixEpoch).TotalSeconds;

    private static JsonObject Meal(DateTime dueAt, string id = "0A1B2C3D-0000-4000-8000-000000000000.mr15") => new()
    {
        ["id"] = id,
        ["dueAt"] = Unix(dueAt),
        ["carbs"] = 2,
        ["bolus"] = 0.55,
    };

    private static async Task<(EngineHarness H, FakeStore.Row Device)> ActivityAsync(JsonNode? meal,
        Action<FakeStore.Row>? edit = null)
    {
        var h = new EngineHarness();
        var device = h.AddDevice(r =>
        {
            r.Settings = new JsonObject { ["liveActivity"] = true };
            if (meal is not null) r.ClientSettings = new JsonObject { [HubEngine.MealReminderKey] = meal };
            r.LaToken = "activity-token";
            r.LaPushToStartToken = "start-token";
            r.LaRenewBy = EngineHarness.Start.AddHours(7);
            edit?.Invoke(r);
        });
        h.Readings(120, 125);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        return (h, device);
    }

    private static JsonNode? MealIn(FakeApns.LiveActivityPush push) => push.Aps["content-state"]!["meal"];

    [Fact]
    public async Task ListedMeal_RidesInTheContentState()
    {
        var dueAt = EngineHarness.Start.AddMinutes(15);
        var (h, _) = await ActivityAsync(Meal(dueAt));

        var push = Assert.Single(h.Apns.LiveActivities);
        var meal = MealIn(push)!;
        Assert.Equal("0A1B2C3D-0000-4000-8000-000000000000.mr15", meal["id"]!.GetValue<string>());
        Assert.Equal(Unix(dueAt), meal["dueAt"]!.GetValue<double>());
        Assert.Equal(2.0, meal["carbs"]!.GetValue<double>());
        Assert.Equal(0.55, meal["bolus"]!.GetValue<double>());
        // The snapshot is as it was without the meal.
        Assert.Equal(125.0, push.Aps["content-state"]!["snapshot"]!["glucose"]!.GetValue<double>());
        Assert.Contains("meal 0A1B2C3D due at", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoMeal_LeavesTheContentStateAsItWas()
    {
        var (h, _) = await ActivityAsync(null);
        Assert.Null(MealIn(Assert.Single(h.Apns.LiveActivities)));
        Assert.DoesNotContain(": meal ", h.Logs.Logger.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("meal countdown", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MealListedOrDropped_IsPushedAtOnce()
    {
        var (h, device) = await ActivityAsync(null);
        Assert.Single(h.Apns.LiveActivities);

        device.ClientSettings = new JsonObject { [HubEngine.MealReminderKey] = Meal(h.Now.AddMinutes(30)) };
        await h.FromAppAsync();
        Assert.Equal(2, h.Apns.LiveActivities.Count);
        Assert.NotNull(MealIn(h.Apns.LiveActivities[^1]));

        // The same listing again pushes nothing.
        await h.FromAppAsync();
        Assert.Equal(2, h.Apns.LiveActivities.Count);

        device.ClientSettings = new JsonObject();
        await h.FromAppAsync();
        Assert.Equal(3, h.Apns.LiveActivities.Count);
        Assert.Null(MealIn(h.Apns.LiveActivities[^1]));
        Assert.Contains("no meal countdown", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangedMeal_IsPushedAtOnce()
    {
        var (h, device) = await ActivityAsync(Meal(EngineHarness.Start.AddMinutes(15)));
        var changed = Meal(EngineHarness.Start.AddMinutes(15));
        changed["carbs"] = 30;
        device.ClientSettings = new JsonObject { [HubEngine.MealReminderKey] = changed };
        await h.FromAppAsync();
        Assert.Equal(2, h.Apns.LiveActivities.Count);
        Assert.Equal(30.0, MealIn(h.Apns.LiveActivities[^1])!["carbs"]!.GetValue<double>());
    }

    [Fact]
    public async Task FallingDue_IsPushedOnTheNextTick()
    {
        var (h, _) = await ActivityAsync(Meal(EngineHarness.Start.AddMinutes(2)));
        await h.TicksAsync(TimeSpan.FromMinutes(1.5));
        Assert.Single(h.Apns.LiveActivities);

        await h.TicksAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, h.Apns.LiveActivities.Count);
        Assert.NotNull(MealIn(h.Apns.LiveActivities[^1]));
        Assert.Contains(h.Logs.Logger.Lines, l => l.Contains("UTC, due", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Meal_EndsTenMinutesAfterItIsDue()
    {
        var (h, _) = await ActivityAsync(Meal(EngineHarness.Start.AddMinutes(-9)));
        Assert.NotNull(MealIn(Assert.Single(h.Apns.LiveActivities)));

        await h.TicksAsync(TimeSpan.FromSeconds(30));
        Assert.Single(h.Apns.LiveActivities);

        await h.TicksAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, h.Apns.LiveActivities.Count);
        Assert.Null(MealIn(h.Apns.LiveActivities[^1]));
    }

    [Fact]
    public async Task MealPastItsEnd_IsLeftOut()
    {
        var (h, _) = await ActivityAsync(Meal(EngineHarness.Start.AddMinutes(-10)));
        Assert.Null(MealIn(Assert.Single(h.Apns.LiveActivities)));
    }

    [Theory]
    [InlineData("{\"dueAt\":1782908100,\"carbs\":2,\"bolus\":0.5}")]
    [InlineData("{\"id\":\"\",\"dueAt\":1782908100,\"carbs\":2,\"bolus\":0.5}")]
    [InlineData("{\"id\":\"a\",\"dueAt\":\"soon\",\"carbs\":2,\"bolus\":0.5}")]
    [InlineData("{\"id\":\"a\",\"dueAt\":1782908100,\"bolus\":0.5}")]
    [InlineData("{\"id\":\"a\",\"dueAt\":1782908100,\"carbs\":-1,\"bolus\":0.5}")]
    [InlineData("{\"id\":\"a\",\"dueAt\":1e300,\"carbs\":2,\"bolus\":0.5}")]
    [InlineData("\"soon\"")]
    public async Task MalformedListing_IsLeftOut(string listing)
    {
        var (h, _) = await ActivityAsync(JsonNode.Parse(listing));
        Assert.Null(MealIn(Assert.Single(h.Apns.LiveActivities)));
        Assert.Contains("does not parse", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenewalStart_CarriesTheMeal()
    {
        var (h, _) = await ActivityAsync(Meal(EngineHarness.Start.AddMinutes(15)),
            r => r.LaRenewBy = EngineHarness.Start.AddMinutes(-1));
        var push = Assert.Single(h.Apns.LiveActivities);
        Assert.Equal("start", push.Aps["event"]!.GetValue<string>());
        Assert.Equal(2.0, MealIn(push)!["carbs"]!.GetValue<double>());
    }

    [Fact]
    public async Task MealCountdown_IsLoggedOncePerChange()
    {
        var (h, _) = await ActivityAsync(Meal(EngineHarness.Start.AddMinutes(15)));
        await h.TicksAsync(TimeSpan.FromMinutes(3));
        Assert.Single(h.Logs.Logger.Lines, l => l.Contains("meal 0A1B2C3D", StringComparison.Ordinal));
    }
}
