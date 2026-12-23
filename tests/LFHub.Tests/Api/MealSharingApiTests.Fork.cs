using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LFHub.Api;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine;
using LFHub.Tests.Db;
using LFHub.Tests.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LFHub.Tests.Api;

/// <summary>
/// Fork: meal reminders shared between a patient's devices, on a test server over the real store (see
/// PostgresFixture): a device's meal token reports its reminders (PUT /v1/device/meals) and is no
/// device key, and GET /v1/meals lists every device's reminders without those the caller hid. The
/// database is shared by this class's tests, so each test looks for its own reminder's id. The
/// engine side is in MealSharingTests.
/// </summary>
public sealed class MealSharingApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string SetupToken = "setup-token-for-tests";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
    private WebApplication? _app;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _ = db.DataSource;
        var store = db.Store;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHubJson();
        builder.Services.AddSingleton<TimeProvider>(_time);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<IHubStore>(store);
        builder.Services.AddSingleton(new HubLogBuffer());
        builder.Services.AddSingleton<IApnsClient>(new FakeApns());
        builder.Services.AddSingleton<HubEngine>();
        _app = builder.Build();
        HubApi.Map(_app, SetupToken, "status-key-for-tests", false);
        await _app.StartAsync(Ct);
        _client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }

    private async Task<(Guid Id, string Key)> DeviceAsync(string name)
    {
        var response = await _client.PostAsJsonAsync("/v1/claim",
            new { setupToken = SetupToken, patientName = "Test patient", deviceName = name }, Ct);
        response.EnsureSuccessStatusCode();
        var claim = await response.Content.ReadFromJsonAsync<JsonObject>(Ct);
        return (claim!["deviceId"]!.GetValue<Guid>(), claim["deviceKey"]!.GetValue<string>());
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? key, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request, Ct);
    }

    private async Task<string> TokenAsync(string path, string key)
    {
        var response = await SendAsync(HttpMethod.Get, path, key);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!["token"]!.GetValue<string>();
    }

    private Task<string> MealTokenAsync(string key) => TokenAsync("/v1/device/mealtoken", key);

    /// PUT /v1/device/meals with the token in its header.
    private async Task<HttpStatusCode> ReportAsync(string? token, JsonObject lists)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/v1/device/meals");
        if (token is not null) request.Headers.Add(HubApi.MealTokenHeader, token);
        request.Content = JsonContent.Create(lists);
        return (await _client.SendAsync(request, Ct)).StatusCode;
    }

    /// A device's three lists: the reminders it set, and the ids it hid and rings its alarm for.
    private JsonObject Lists(string? set = null, string? hidden = null, string? alarm = null)
    {
        var dueAt = (double)_time.GetUtcNow().AddMinutes(15).ToUnixTimeSeconds();
        var meals = new JsonArray();
        if (set is not null)
            meals.Add((JsonNode)new JsonObject { ["id"] = set, ["dueAt"] = dueAt, ["carbs"] = 30.0, ["bolus"] = 2.5 });
        var hiddenIds = new JsonArray();
        if (hidden is not null) hiddenIds.Add((JsonNode)JsonValue.Create(hidden)!);
        var alarmIds = new JsonArray();
        if (alarm is not null) alarmIds.Add((JsonNode)JsonValue.Create(alarm)!);
        return new JsonObject { ["lfMealsSet"] = meals, ["lfMealsHidden"] = hiddenIds, ["lfMealAlarms"] = alarmIds };
    }

    /// GET /v1/meals for the device: the reminder with this id, or null.
    private async Task<JsonNode?> MealAsync(string key, string id)
    {
        var response = await SendAsync(HttpMethod.Get, "/v1/meals", key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!;
        return body["meals"]!.AsArray().FirstOrDefault(m => m!["id"]!.GetValue<string>() == id);
    }

    private static string NewMealId() => Guid.NewGuid().ToString().ToUpperInvariant() + ".mr15";

    [Fact]
    public async Task MealToken_ReportsTheDevicesReminders_ForEveryDeviceToSee()
    {
        var dad = await DeviceAsync("Dad’s iPhone");
        var mom = await DeviceAsync("Mom’s iPhone");
        (await SendAsync(HttpMethod.Put, "/v1/device/clientsettings", dad.Key, new
        {
            timeZone = "America/New_York",
            laCard = new { cardColor = true, graph = true },
        })).EnsureSuccessStatusCode();

        var token = await MealTokenAsync(dad.Key);
        Assert.StartsWith(dad.Id + ".", token, StringComparison.Ordinal);
        Assert.Equal(token, await MealTokenAsync(dad.Key));

        var id = NewMealId();
        Assert.Null(await MealAsync(mom.Key, id));
        Assert.Equal(HttpStatusCode.NoContent, await ReportAsync(token, Lists(set: id)));

        var meal = (await MealAsync(mom.Key, id))!;
        Assert.Equal("Dad", meal["by"]!.GetValue<string>());
        Assert.Equal(30.0, meal["carbs"]!.GetValue<double>());
        Assert.Equal(2.5, meal["bolus"]!.GetValue<double>());
        Assert.Equal((double)_time.GetUtcNow().AddMinutes(15).ToUnixTimeSeconds(), meal["dueAt"]!.GetValue<double>());
        Assert.NotNull(await MealAsync(dad.Key, id));

        // The report took the place of the three lists alone: the phone's other client settings stand.
        var card = await SendAsync(HttpMethod.Get, "/v1/device/card", dad.Key);
        Assert.Equal(HttpStatusCode.OK, card.StatusCode);
        Assert.True((await card.Content.ReadFromJsonAsync<JsonObject>(Ct))!["graph"]!.GetValue<bool>());

        // The device no longer lists it: Trio reported a failure after all.
        Assert.Equal(HttpStatusCode.NoContent, await ReportAsync(token, Lists()));
        Assert.Null(await MealAsync(mom.Key, id));
    }

    [Fact]
    public async Task Meals_LeaveOutWhatTheCallerHid()
    {
        var dad = await DeviceAsync("Dad’s iPhone");
        var mom = await DeviceAsync("Mom’s iPhone");
        var gran = await DeviceAsync("Gran’s iPhone");
        var id = NewMealId();
        Assert.Equal(HttpStatusCode.NoContent, await ReportAsync(await MealTokenAsync(dad.Key), Lists(set: id)));
        Assert.Equal(HttpStatusCode.NoContent, await ReportAsync(await MealTokenAsync(mom.Key), Lists(hidden: id)));

        Assert.Null(await MealAsync(mom.Key, id));
        Assert.NotNull(await MealAsync(gran.Key, id));
        Assert.NotNull(await MealAsync(dad.Key, id));
    }

    [Fact]
    public async Task MealToken_IsNoDeviceKey_AndReportsOnlyItsOwnDevice()
    {
        var dad = await DeviceAsync("Dad’s iPhone");
        var mom = await DeviceAsync("Mom’s iPhone");
        var token = await MealTokenAsync(dad.Key);
        var lists = Lists(set: NewMealId());
        var hmac = token[token.IndexOf('.', StringComparison.Ordinal)..];

        Assert.Equal(HttpStatusCode.Unauthorized, await ReportAsync(null, lists));
        Assert.Equal(HttpStatusCode.Unauthorized, await ReportAsync("", lists));
        Assert.Equal(HttpStatusCode.Unauthorized, await ReportAsync(token[..^1] + (token[^1] == '0' ? '1' : '0'), lists));
        Assert.Equal(HttpStatusCode.Unauthorized, await ReportAsync(mom.Id + hmac, lists));
        Assert.Equal(HttpStatusCode.Unauthorized, await ReportAsync(dad.Key, lists));
        // The device's widget token reads its widget and reports nothing.
        Assert.Equal(HttpStatusCode.Unauthorized,
            await ReportAsync(await TokenAsync("/v1/device/widgettoken", dad.Key), lists));

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/v1/me", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/v1/meals", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/v1/meals", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(HttpMethod.Get, "/v1/device/mealtoken", null)).StatusCode);
    }

    [Fact]
    public async Task Report_ThatIsNotThreeLists_IsRefused()
    {
        var dad = await DeviceAsync("Dad’s iPhone");
        var token = await MealTokenAsync(dad.Key);
        var id = NewMealId();

        Assert.Equal(HttpStatusCode.BadRequest, await ReportAsync(token, new JsonObject()));
        Assert.Equal(HttpStatusCode.BadRequest, await ReportAsync(token, new JsonObject
        {
            ["lfMealsSet"] = new JsonArray((JsonNode)new JsonObject { ["id"] = id }),
            ["lfMealsHidden"] = new JsonArray(),
            ["lfMealAlarms"] = new JsonArray(),
        }));
        Assert.Null(await MealAsync(dad.Key, id));
    }
}
