using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LFHub.Api;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine;
using LFHub.Engine.Alarms;
using LFHub.Tests.Db;
using LFHub.Tests.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LFHub.Tests.Api;

/// <summary>
/// Fork: POST /v1/device/alarm/{id}/handled from a watch that its phone names, on a test server over
/// the real store (see PostgresFixture).
/// </summary>
public sealed class WatchLinkApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string SetupToken = "setup-token-for-tests";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero));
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

    private async Task<HttpStatusCode> SendAsync(HttpMethod method, string path, string key, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body is string raw) request.Content = new StringContent(raw, Encoding.UTF8, "application/json");
        else if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await _client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    [Fact]
    public async Task HandledOnTheWatch_SnoozeIsKeptForThePhoneThatNamesIt()
    {
        var (phoneId, phoneKey) = await DeviceAsync("Test phone");
        var (watchId, watchKey) = await DeviceAsync("Test watch");
        var low = Alarm.Create(AlarmType.Low);
        low.SnoozeDuration = 20;
        var high = Alarm.Create(AlarmType.High);
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Put, "/v1/device/alarms", phoneKey,
            AlarmSettingsJson.Serialize([low, high], new AlarmConfiguration(), "test")));
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Put, "/v1/device/clientsettings", phoneKey,
            new { lfWatchDevice = watchId.ToString() }));

        var tapped = _time.GetUtcNow().AddSeconds(-30);
        var at = tapped.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Post,
            $"/v1/device/alarm/{low.Id}/handled?action=snooze&at={at}", watchKey));
        // Acknowledge keeps no snooze.
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Post,
            $"/v1/device/alarm/{high.Id}/handled?at={at}", watchKey));

        var phone = await db.Store.DeviceAsync(phoneId);
        var snoozes = JsonSerializer.Deserialize<AlarmState>(phone!.AlarmStateJson!)!.WatchSnoozes!;
        var (id, until) = Assert.Single(snoozes);
        Assert.Equal(low.Id, id);
        Assert.Equal(tapped.UtcDateTime.AddMinutes(20), until);
    }

    [Fact]
    public async Task HandledOnTheWatch_SecondSnooze_TakesItsLength()
    {
        var (phoneId, phoneKey) = await DeviceAsync("Test phone");
        var (watchId, watchKey) = await DeviceAsync("Test watch");
        var low = Alarm.Create(AlarmType.Low);
        low.SnoozeDuration = 15;
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Put, "/v1/device/alarms", phoneKey,
            AlarmSettingsJson.Serialize([low], new AlarmConfiguration(), "test")));
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Put, "/v1/device/clientsettings", phoneKey,
            new { lfWatchDevice = watchId.ToString() }));

        var tapped = _time.GetUtcNow().AddSeconds(-10);
        var at = tapped.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Post,
            $"/v1/device/alarm/{low.Id}/handled?action=snooze&units=30&at={at}", watchKey));

        var phone = await db.Store.DeviceAsync(phoneId);
        var (_, until) = Assert.Single(JsonSerializer.Deserialize<AlarmState>(phone!.AlarmStateJson!)!.WatchSnoozes!);
        Assert.Equal(tapped.UtcDateTime.AddMinutes(30), until);
    }

    [Fact]
    public async Task HandledOnAPhone_KeepsNoSnoozeForItsWatch()
    {
        var (phoneId, phoneKey) = await DeviceAsync("Test phone");
        var (watchId, _) = await DeviceAsync("Test watch");
        var low = Alarm.Create(AlarmType.Low);
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Put, "/v1/device/alarms", phoneKey,
            AlarmSettingsJson.Serialize([low], new AlarmConfiguration(), "test")));
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Put, "/v1/device/clientsettings", phoneKey,
            new { lfWatchDevice = watchId.ToString() }));

        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Post,
            $"/v1/device/alarm/{low.Id}/handled?action=snooze", phoneKey));
        Assert.Null((await db.Store.DeviceAsync(phoneId))!.AlarmStateJson);
        Assert.Null((await db.Store.DeviceAsync(watchId))!.AlarmStateJson);
    }
}
