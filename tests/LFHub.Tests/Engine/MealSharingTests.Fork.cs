using System.Text.Json.Nodes;
using LFHub.Engine;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: a meal reminder set on one device shows on all of the patient's devices
/// (HubEngine.MealSharing.Fork.cs): the bundle's "meals" part lists it with who set it, every
/// device's Live Activity counts it down, a device that hid it no longer shows it while the others
/// do, and a device that rings its own alarm for it is told when it is withdrawn before it is due.
/// </summary>
public class MealSharingTests
{
    private const string MealId = "0A1B2C3D-0000-4000-8000-000000000000.mr15";
    private const string OtherId = "9F8E7D6C-0000-4000-8000-000000000000.mr30";

    /// The first reminder's id alone, as a device lists it hidden or with its alarm on.
    private static readonly string[] JustMeal = [MealId];

    /// The other reminder's id alone.
    private static readonly string[] JustOther = [OtherId];

    private static long Unix(DateTime t) => (long)(t - DateTime.UnixEpoch).TotalSeconds;

    private static JsonObject Meal(DateTime dueAt, string id = MealId) => new()
    {
        ["id"] = id,
        ["dueAt"] = Unix(dueAt),
        ["carbs"] = 30,
        ["bolus"] = 2.5,
    };

    private static JsonArray Ids(IEnumerable<string>? ids) =>
        new((ids ?? Array.Empty<string>()).Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());

    /// The client settings of a device whose app shares meal reminders.
    private static JsonObject Lists(IEnumerable<JsonObject> set, IEnumerable<string>? hidden = null,
        IEnumerable<string>? alarms = null)
    {
        return new JsonObject
        {
            [HubEngine.MealsSetKey] = new JsonArray(set.Select(m => (JsonNode?)m).ToArray()),
            [HubEngine.MealsHiddenKey] = Ids(hidden),
            [HubEngine.MealAlarmsKey] = Ids(alarms),
        };
    }

    /// A phone of the user <paramref name="name"/>, with a Live Activity, whose pushes go to that name.
    private static FakeStore.Row Phone(EngineHarness h, string name, JsonObject? clientSettings = null) =>
        h.AddDevice(r =>
        {
            r.Settings = new JsonObject { ["liveActivity"] = true, [HubEngine.UserNameKey] = name };
            r.ClientSettings = clientSettings ?? Lists([]);
            r.Apns = r.Apns! with { Token = name };
            r.LaToken = name;
            r.LaPushToStartToken = name + "-start";
            r.LaRenewBy = EngineHarness.Start.AddHours(7);
        });

    private static async Task StartAsync(EngineHarness h)
    {
        h.Readings(120, 125);
        await h.ReconcileAsync();
        await h.NewDataAsync();
    }

    /// The meal in the newest Live Activity push to the user's phone.
    private static JsonNode? MealOn(EngineHarness h, string name) =>
        h.Apns.LiveActivities.Last(p => p.Token == name).Aps["content-state"]!["meal"];

    private static string? MealIdOn(EngineHarness h, string name) => MealOn(h, name)?["id"]!.GetValue<string>();

    /// The bundle's "meals" part.
    private static JsonArray Shared(EngineHarness h) =>
        h.Engine.BundleChanges(h.Patient.Id, 0, null)!["parts"]!["meals"]!["data"]!["meals"]!.AsArray();

    [Fact]
    public async Task ReminderSetOnOneDevice_CountsDownOnEveryDevicesLiveActivity()
    {
        var h = new EngineHarness();
        var dueAt = EngineHarness.Start.AddMinutes(15);
        Phone(h, "Dad", Lists([Meal(dueAt)]));
        Phone(h, "Mom");
        await StartAsync(h);

        Assert.Equal(MealId, MealIdOn(h, "Dad"));
        var meal = MealOn(h, "Mom")!;
        Assert.Equal(MealId, meal["id"]!.GetValue<string>());
        Assert.Equal(Unix(dueAt), meal["dueAt"]!.GetValue<double>());
        Assert.Equal(30.0, meal["carbs"]!.GetValue<double>());
        Assert.Equal(2.5, meal["bolus"]!.GetValue<double>());
        Assert.Contains("shows on the patient's devices", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bundle_ListsTheRemindersWithWhoSetEach_AndMovesOnlyWhenTheyChange()
    {
        var h = new EngineHarness();
        var dad = Phone(h, "Dad", Lists([Meal(EngineHarness.Start.AddMinutes(15))]));
        Phone(h, "Mom");
        await StartAsync(h);

        var meal = Assert.Single(Shared(h))!;
        Assert.Equal(MealId, meal["id"]!.GetValue<string>());
        Assert.Equal("Dad", meal["by"]!.GetValue<string>());
        Assert.Equal(30.0, meal["carbs"]!.GetValue<double>());

        // A pass with the same reminders leaves the part as it was: no open app is woken for it.
        var seen = h.Engine.BundleChanges(h.Patient.Id, 0, null)!;
        var version = seen["version"]!.GetValue<long>();
        var epoch = seen["epoch"]!.GetValue<string>();
        await h.FromAppAsync();
        Assert.Null(h.Engine.BundleChanges(h.Patient.Id, version, epoch)!["parts"]!["meals"]);

        dad.ClientSettings = Lists([Meal(EngineHarness.Start.AddMinutes(15)), Meal(EngineHarness.Start.AddMinutes(30), OtherId)]);
        await h.FromAppAsync();
        Assert.NotNull(h.Engine.BundleChanges(h.Patient.Id, version, epoch)!["parts"]!["meals"]);
        Assert.Equal(2, Shared(h).Count);
    }

    [Fact]
    public async Task ReminderHiddenOnADevice_LeavesThatDevice_AndStaysOnTheOthers()
    {
        var h = new EngineHarness();
        var dad = Phone(h, "Dad", Lists([Meal(EngineHarness.Start.AddMinutes(15))]));
        var mom = Phone(h, "Mom");
        await StartAsync(h);

        mom.ClientSettings = Lists([], hidden: JustMeal);
        await h.FromAppAsync();
        Assert.Null(MealOn(h, "Mom"));
        Assert.Equal(MealId, MealIdOn(h, "Dad"));
        Assert.Single(Shared(h));

        // Hidden on the device that set it, it stays on the others: nobody ends it for them.
        mom.ClientSettings = Lists([]);
        dad.ClientSettings = Lists([Meal(EngineHarness.Start.AddMinutes(15))], hidden: JustMeal);
        await h.FromAppAsync();
        Assert.Null(MealOn(h, "Dad"));
        Assert.Equal(MealId, MealIdOn(h, "Mom"));
        Assert.Single(Shared(h));
        Assert.Empty(h.Apns.MealsEnded);
    }

    [Fact]
    public async Task TwoReminders_TheSoonestCountsDown_AndOneThatIsDueDoesNotHideTheNext()
    {
        var h = new EngineHarness();
        Phone(h, "Dad", Lists([Meal(EngineHarness.Start.AddMinutes(30))]));
        Phone(h, "Mom", Lists([Meal(EngineHarness.Start.AddMinutes(2), OtherId)]));
        await StartAsync(h);

        Assert.Equal(OtherId, MealIdOn(h, "Dad"));
        Assert.Equal(OtherId, MealIdOn(h, "Mom"));
        Assert.Equal(OtherId, Shared(h)[0]!["id"]!.GetValue<string>());
        Assert.Equal(MealId, Shared(h)[1]!["id"]!.GetValue<string>());

        await h.TicksAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(MealId, MealIdOn(h, "Dad"));
        Assert.Equal(MealId, MealIdOn(h, "Mom"));
    }

    [Fact]
    public async Task Reminder_LeavesEveryDeviceTenMinutesAfterItIsDue_AndTellsNoOne()
    {
        var h = new EngineHarness();
        Phone(h, "Dad", Lists([Meal(EngineHarness.Start.AddMinutes(2))]));
        Phone(h, "Mom", Lists([], alarms: JustMeal));
        await StartAsync(h);

        await h.TicksAsync(TimeSpan.FromMinutes(11.5));
        Assert.Single(Shared(h));
        Assert.Equal(MealId, MealIdOn(h, "Mom"));

        await h.TicksAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(Shared(h));
        Assert.Null(MealOn(h, "Mom"));
        Assert.Null(MealOn(h, "Dad"));
        Assert.Empty(h.Apns.MealsEnded);
    }

    [Fact]
    public async Task ReminderWithdrawnBeforeItIsDue_TakesTheAlarmOffTheDevicesThatTurnedItOn()
    {
        var h = new EngineHarness();
        var dad = Phone(h, "Dad", Lists([Meal(EngineHarness.Start.AddMinutes(15))]));
        Phone(h, "Mom", Lists([], alarms: JustMeal));
        Phone(h, "Gran");
        await StartAsync(h);
        Assert.Empty(h.Apns.MealsEnded);

        // Trio reported a failure after all, or Dad's phone set a newer reminder: it no longer lists it.
        dad.ClientSettings = Lists([]);
        await h.FromAppAsync();
        var push = Assert.Single(h.Apns.MealsEnded);
        Assert.Equal("Mom", push.Token);
        Assert.Equal(MealId, push.MealId);
        Assert.Equal("Dad", push.By);
        Assert.Equal(EngineHarness.Start.AddMinutes(15), push.DueAt);
        Assert.Empty(Shared(h));
        Assert.Null(MealOn(h, "Gran"));
        // It goes out after every device's own pushes of the pass, so it never holds an alarm back.
        Assert.Equal("mealended", h.Apns.Sent[^1]);
        Assert.Equal("liveactivity", h.Apns.Sent[^2]);

        await h.FromAppAsync();
        Assert.Single(h.Apns.MealsEnded);
    }

    [Fact]
    public async Task DeviceThatTurnsItsAlarmOnJustAfterTheWithdrawal_IsStillTold()
    {
        var h = new EngineHarness();
        var dad = Phone(h, "Dad", Lists([Meal(EngineHarness.Start.AddMinutes(15))]));
        var mom = Phone(h, "Mom");
        await StartAsync(h);

        dad.ClientSettings = Lists([]);
        await h.FromAppAsync();
        Assert.Empty(h.Apns.MealsEnded);

        // Mom's list, with the alarm she turned on a moment before, reaches the hub only now.
        mom.ClientSettings = Lists([], alarms: JustMeal);
        await h.FromAppAsync();
        Assert.Equal("Mom", Assert.Single(h.Apns.MealsEnded).Token);

        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Single(h.Apns.MealsEnded);
    }

    [Fact]
    public async Task WithdrawalPushThatFails_IsTriedAgainHalfAMinuteOn()
    {
        var h = new EngineHarness();
        var dad = Phone(h, "Dad", Lists([Meal(EngineHarness.Start.AddMinutes(15))]));
        Phone(h, "Mom", Lists([], alarms: JustMeal));
        await StartAsync(h);

        dad.ClientSettings = Lists([]);
        h.Apns.Result = new LFHub.Apns.PushResult(false, "503 ServiceUnavailable", false, 503);
        await h.FromAppAsync();
        Assert.Single(h.Apns.MealsEnded);
        Assert.Contains("to take its alarm off failed", h.Logs.Logger.Text, StringComparison.Ordinal);

        // Not on the passes that follow at once, as each open app uploads its lists.
        h.Apns.Result = new LFHub.Apns.PushResult(true, "200", false, 200);
        await h.FromAppAsync();
        await h.FromAppAsync();
        Assert.Single(h.Apns.MealsEnded);

        await h.TicksAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, h.Apns.MealsEnded.Count);
        await h.TicksAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, h.Apns.MealsEnded.Count);
    }

    [Fact]
    public async Task WithdrawalPushThatKeepsFailing_IsGivenUpAfterFiveTries()
    {
        var h = new EngineHarness();
        var dad = Phone(h, "Dad", Lists([Meal(EngineHarness.Start.AddMinutes(30))]));
        Phone(h, "Mom", Lists([], alarms: JustMeal));
        await StartAsync(h);

        dad.ClientSettings = Lists([]);
        h.Apns.Result = new LFHub.Apns.PushResult(false, "503 ServiceUnavailable", false, 503);
        await h.TicksAsync(TimeSpan.FromMinutes(10));
        Assert.Equal(5, h.Apns.MealsEnded.Count);
    }

    [Fact]
    public async Task DeviceThatListsTheAlarmOnceTheReminderWouldHaveRung_IsNotTold()
    {
        var h = new EngineHarness();
        var dad = Phone(h, "Dad", Lists([Meal(EngineHarness.Start.AddMinutes(2))]));
        var mom = Phone(h, "Mom");
        await StartAsync(h);

        dad.ClientSettings = Lists([]);
        await h.FromAppAsync();
        await h.TicksAsync(TimeSpan.FromMinutes(3));

        mom.ClientSettings = Lists([], alarms: JustMeal);
        await h.FromAppAsync();
        Assert.Empty(h.Apns.MealsEnded);
    }

    [Fact]
    public async Task DeviceOnAnOlderVersionThatListsAnotherReminder_TakesNoAlarmOff()
    {
        var h = new EngineHarness();
        var dad = Phone(h, "Dad", new JsonObject { [HubEngine.MealReminderKey] = Meal(EngineHarness.Start.AddMinutes(15)) });
        Phone(h, "Mom", Lists([], alarms: JustMeal));
        await StartAsync(h);

        // Dad's version lists only the reminder its own card shows: a sooner one, from his watch,
        // takes the first one's place there while both count down.
        dad.ClientSettings = new JsonObject { [HubEngine.MealReminderKey] = Meal(EngineHarness.Start.AddMinutes(5), OtherId) };
        await h.FromAppAsync();
        Assert.Empty(h.Apns.MealsEnded);
        Assert.Contains("not taken for withdrawn", h.Logs.Logger.Text, StringComparison.Ordinal);

        // Dropped altogether, a reminder of that version is withdrawn.
        Phone(h, "Gran", Lists([], alarms: JustOther));
        await h.FromAppAsync();
        dad.ClientSettings = new JsonObject();
        await h.FromAppAsync();
        Assert.Equal("Gran", Assert.Single(h.Apns.MealsEnded).Token);
    }

    [Fact]
    public async Task ReminderWithdrawnOnceItIsDue_TellsNoOne()
    {
        var h = new EngineHarness();
        var dad = Phone(h, "Dad", Lists([Meal(EngineHarness.Start.AddMinutes(2))]));
        Phone(h, "Mom", Lists([], alarms: JustMeal));
        await StartAsync(h);

        await h.TicksAsync(TimeSpan.FromMinutes(3));
        dad.ClientSettings = Lists([]);
        await h.FromAppAsync();
        Assert.Empty(Shared(h));
        Assert.Empty(h.Apns.MealsEnded);
    }

    [Fact]
    public async Task DeviceOnAVersionThatListsNone_SharesTheReminderItCountsDown_AndShowsTheOthers()
    {
        var h = new EngineHarness();
        Phone(h, "Dad", new JsonObject { [HubEngine.MealReminderKey] = Meal(EngineHarness.Start.AddMinutes(15)) });
        Phone(h, "Mom", new JsonObject());
        var gran = Phone(h, "Gran");
        await StartAsync(h);

        Assert.Equal("Dad", Assert.Single(Shared(h))!["by"]!.GetValue<string>());
        Assert.Equal(MealId, MealIdOn(h, "Dad"));
        Assert.Equal(MealId, MealIdOn(h, "Mom"));
        Assert.Equal(MealId, MealIdOn(h, "Gran"));

        // Its own comes first for the phone that lists one; the others count down the soonest.
        gran.ClientSettings = Lists([Meal(EngineHarness.Start.AddMinutes(5), OtherId)]);
        await h.FromAppAsync();
        Assert.Equal(MealId, MealIdOn(h, "Dad"));
        Assert.Equal(OtherId, MealIdOn(h, "Mom"));
        Assert.Equal(OtherId, MealIdOn(h, "Gran"));
    }

    [Fact]
    public async Task Watch_IsNoSource_ItsSettingsAreACopyOfItsPhones()
    {
        var h = new EngineHarness();
        var stale = new JsonObject { [HubEngine.MealReminderKey] = Meal(EngineHarness.Start.AddMinutes(15)) };
        var named = h.AddDevice(r => r.ClientSettings = (JsonObject)stale.DeepClone());
        h.AddDevice(r =>
        {
            r.ClientSettings = (JsonObject)stale.DeepClone();
            r.Apns = r.Apns! with { BundleId = "org.example.app.watchkitapp" };
        });
        var settings = Lists([]);
        settings[HubEngine.WatchDeviceKey] = named.Id.ToString();
        Phone(h, "Dad", settings);
        await StartAsync(h);

        Assert.Empty(Shared(h));
        Assert.Null(MealOn(h, "Dad"));
    }

    [Fact]
    public void Watch_LeavesOutWhatItsPhoneHid()
    {
        var h = new EngineHarness();
        var watch = h.AddDevice();
        var settings = Lists([], hidden: JustMeal);
        settings[HubEngine.WatchDeviceKey] = watch.Id.ToString();
        var dad = Phone(h, "Dad", settings);
        var mom = Phone(h, "Mom", Lists([Meal(EngineHarness.Start.AddMinutes(15)), Meal(EngineHarness.Start.AddMinutes(30), OtherId)]));
        var devices = h.Store.Devices.Values.Select(r => r.ToDevice()).ToList();

        LFHub.Db.Device Named(FakeStore.Row row) => devices.Single(d => d.Id == row.Id);
        List<string> Ids(FakeStore.Row row) =>
            HubEngine.MealsFor(Named(row), devices, EngineHarness.Start).Select(m => m.Id).ToList();

        Assert.Equal(OtherId, Assert.Single(Ids(watch)));
        Assert.Equal(OtherId, Assert.Single(Ids(dad)));
        Assert.Equal(2, Ids(mom).Count);
    }

    [Fact]
    public async Task MacsWidget_CountsDownTheSharedReminder_UntilTheMacHidesIt()
    {
        var h = new EngineHarness();
        Phone(h, "Dad", Lists([Meal(EngineHarness.Start.AddMinutes(15))]));
        var mac = h.AddDevice(r => r.ClientSettings = new JsonObject { ["lfPlatform"] = "mac" });
        await StartAsync(h);

        JsonNode? Widget()
        {
            var devices = h.Store.Devices.Values.Select(r => r.ToDevice()).ToList();
            return h.Engine.WidgetBody(devices.Single(d => d.Id == mac.Id), devices)!["meal"];
        }

        Assert.Equal(MealId, Widget()!["id"]!.GetValue<string>());

        var hidden = Lists([], hidden: JustMeal);
        hidden["lfPlatform"] = "mac";
        mac.ClientSettings = hidden;
        Assert.Null(Widget());
    }

    [Fact]
    public void ReminderListedFarAhead_OrByNoParsingEntry_OrWithAmountsNoMealHas_IsLeftOut()
    {
        var h = new EngineHarness();
        var dueAt = Unix(EngineHarness.Start.AddMinutes(15));
        var entries = new List<JsonObject>
        {
            Meal(EngineHarness.Start.AddHours(3)),
            new() { ["id"] = OtherId, ["dueAt"] = "soon", ["carbs"] = 2, ["bolus"] = 0 },
            new() { ["id"] = "huge carbs", ["dueAt"] = dueAt, ["carbs"] = 1e19, ["bolus"] = 0 },
            new() { ["id"] = "huge bolus", ["dueAt"] = dueAt, ["carbs"] = 30, ["bolus"] = 2001 },
        };
        Phone(h, "Dad", Lists(entries));
        var devices = h.Store.Devices.Values.Select(r => r.ToDevice()).ToList();
        Assert.Empty(HubEngine.SharedMeals(devices, EngineHarness.Start));
    }

    [Fact]
    public void Report_KeepsTheThreeListsAlone()
    {
        var reported = JsonNode.Parse(
            "{\"lfMealsSet\":[{\"id\":\"a\",\"dueAt\":1782908100,\"carbs\":2,\"bolus\":0.5,\"extra\":1}]," +
            "\"lfMealsHidden\":[\"b\"],\"lfMealAlarms\":[\"c\"],\"timeZone\":\"Europe/Oslo\"}")!.AsObject();
        var lists = HubEngine.CheckedMealLists(reported)!;

        Assert.Equal(3, lists.Count);
        var meal = Assert.Single(lists[HubEngine.MealsSetKey]!.AsArray())!;
        Assert.Equal("a", meal["id"]!.GetValue<string>());
        Assert.Null(meal["extra"]);
        Assert.Equal("b", Assert.Single(lists[HubEngine.MealsHiddenKey]!.AsArray())!.GetValue<string>());
        Assert.Equal("c", Assert.Single(lists[HubEngine.MealAlarmsKey]!.AsArray())!.GetValue<string>());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"lfMealsSet\":[],\"lfMealsHidden\":[]}")]
    [InlineData("{\"lfMealsSet\":{},\"lfMealsHidden\":[],\"lfMealAlarms\":[]}")]
    [InlineData("{\"lfMealsSet\":[{\"id\":\"a\"}],\"lfMealsHidden\":[],\"lfMealAlarms\":[]}")]
    [InlineData("{\"lfMealsSet\":[],\"lfMealsHidden\":[1],\"lfMealAlarms\":[]}")]
    [InlineData("{\"lfMealsSet\":[],\"lfMealsHidden\":[],\"lfMealAlarms\":[\"\"]}")]
    [InlineData("{\"lfMealsSet\":[],\"lfMealsHidden\":\"b\",\"lfMealAlarms\":[]}")]
    public void ReportThatIsNotThreeLists_IsRefused(string json) =>
        Assert.Null(HubEngine.CheckedMealLists(JsonNode.Parse(json)!.AsObject()));

    [Fact]
    public void MealToken_IsTheDevicesOwn_AndNoWidgetToken()
    {
        var id = Guid.NewGuid();
        var token = HubEngine.MealToken(id, "key hash");

        Assert.True(HubEngine.MealTokenMatches(token, id, "key hash"));
        Assert.False(HubEngine.MealTokenMatches(token, id, "another key hash"));
        Assert.False(HubEngine.MealTokenMatches(token, Guid.NewGuid(), "key hash"));
        Assert.False(HubEngine.MealTokenMatches(HubEngine.WidgetToken(id, "key hash"), id, "key hash"));
        Assert.False(HubEngine.WidgetTokenMatches(token, id, "key hash"));
        Assert.Equal(id, HubEngine.WidgetTokenDevice(token));
    }
}
