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
/// Fork: a BG widget reads GET /v1/widget with its device's widget token (GET /v1/device/widgettoken),
/// which reads nothing else, on a test server over the real store (see PostgresFixture). The engine
/// does not run here, so the hub has no snapshot and a good token gets 404.
/// </summary>
public sealed class WidgetApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string SetupToken = "setup-token-for-tests";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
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

    private async Task<string> WidgetTokenAsync(string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/device/widgettoken");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var response = await _client.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!["token"]!.GetValue<string>();
    }

    private async Task<HttpStatusCode> WidgetAsync(string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/widget");
        if (token is not null) request.Headers.Add(HubApi.WidgetTokenHeader, token);
        return (await _client.SendAsync(request, Ct)).StatusCode;
    }

    [Fact]
    public async Task WidgetToken_ReadsTheWidget_AndOnlyItsOwn()
    {
        var (id, key) = await DeviceAsync("Mac");
        var token = await WidgetTokenAsync(key);
        Assert.StartsWith(id + ".", token, StringComparison.Ordinal);
        Assert.Equal(token, await WidgetTokenAsync(key));

        // A good token: the hub has no snapshot while its engine is not running.
        Assert.Equal(HttpStatusCode.NotFound, await WidgetAsync(token));

        Assert.Equal(HttpStatusCode.Unauthorized, await WidgetAsync(null));
        Assert.Equal(HttpStatusCode.Unauthorized, await WidgetAsync(""));
        Assert.Equal(HttpStatusCode.Unauthorized, await WidgetAsync(token[..^1] + (token[^1] == '0' ? '1' : '0')));
        Assert.Equal(HttpStatusCode.Unauthorized, await WidgetAsync(Guid.NewGuid() + token[token.IndexOf('.', StringComparison.Ordinal)..]));

        // Another device's token does not read as this one's.
        var (_, otherKey) = await DeviceAsync("Other Mac");
        var other = await WidgetTokenAsync(otherKey);
        Assert.NotEqual(token, other);
        Assert.Equal(HttpStatusCode.Unauthorized, await WidgetAsync(id + other[other.IndexOf('.', StringComparison.Ordinal)..]));
    }

    [Fact]
    public async Task WidgetToken_IsNoDeviceKey()
    {
        var (_, key) = await DeviceAsync("Mac");
        var token = await WidgetTokenAsync(key);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(request, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/v1/device/widgettoken", Ct)).StatusCode);
    }

    [Fact]
    public async Task WidgetReport_TakesADevicesReport()
    {
        var (_, key) = await DeviceAsync("Mac");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/device/widgetreport");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = JsonContent.Create(new { timelines = 3, fetch = "ok" });
        Assert.Equal(HttpStatusCode.NoContent, (await _client.SendAsync(request, Ct)).StatusCode);

        using var anonymous = new HttpRequestMessage(HttpMethod.Post, "/v1/device/widgetreport");
        anonymous.Content = JsonContent.Create(new { timelines = 3 });
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(anonymous, Ct)).StatusCode);
    }

    [Fact]
    public void WidgetToken_ChangesWithTheKey()
    {
        var id = Guid.NewGuid();
        var a = HubEngine.WidgetToken(id, HubStore.KeyHashOf("key-a"));
        Assert.Equal(a, HubEngine.WidgetToken(id, HubStore.KeyHashOf("key-a")));
        Assert.NotEqual(a, HubEngine.WidgetToken(id, HubStore.KeyHashOf("key-b")));
        Assert.True(HubEngine.WidgetTokenMatches(a, id, HubStore.KeyHashOf("key-a")));
        Assert.False(HubEngine.WidgetTokenMatches(a, id, HubStore.KeyHashOf("key-b")));
        Assert.Equal(id, HubEngine.WidgetTokenDevice(a));
        Assert.Null(HubEngine.WidgetTokenDevice("not-a-token"));
    }
}
