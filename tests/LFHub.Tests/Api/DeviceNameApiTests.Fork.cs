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
/// Fork: PUT /v1/device/name, the name a device gives itself, on a test server over the real
/// store (see PostgresFixture).
/// </summary>
public sealed class DeviceNameApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string SetupToken = "setup-token-for-tests";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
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

    private async Task<HttpResponseMessage> RenameAsync(string? key, string? name)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/v1/device/name");
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = JsonContent.Create(new { name });
        return await _client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task HealthChecks_AnswerHead_AsUptimeMonitorsAsk()
    {
        using var healthz = new HttpRequestMessage(HttpMethod.Head, "/healthz");
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(healthz, Ct)).StatusCode);
        // The engine does not tick on this test server: HEAD answers as GET does, not 405.
        using var livez = new HttpRequestMessage(HttpMethod.Head, "/livez");
        Assert.Equal((await _client.GetAsync("/livez", Ct)).StatusCode, (await _client.SendAsync(livez, Ct)).StatusCode);
    }

    [Fact]
    public async Task ADevice_RenamesItself_Trimmed()
    {
        var (id, key) = await DeviceAsync("Apple Watch");
        var response = await RenameAsync(key, "  Dad's Apple Watch Ultra 3  ");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("Dad's Apple Watch Ultra 3", (await db.Store.DeviceAsync(id))!.Name);
    }

    [Fact]
    public async Task ALongName_IsCutTo64Characters()
    {
        var (id, key) = await DeviceAsync("Apple Watch");
        Assert.Equal(HttpStatusCode.NoContent, (await RenameAsync(key, new string('a', 80))).StatusCode);
        Assert.Equal(new string('a', 64), (await db.Store.DeviceAsync(id))!.Name);
    }

    [Fact]
    public async Task AnEmptyName_IsRefused_AndTheNameStays()
    {
        var (id, key) = await DeviceAsync("Apple Watch");
        Assert.Equal(HttpStatusCode.BadRequest, (await RenameAsync(key, "   ")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RenameAsync(key, null)).StatusCode);
        Assert.Equal("Apple Watch", (await db.Store.DeviceAsync(id))!.Name);
    }

    [Fact]
    public async Task WithoutAKey_NothingIsRenamed()
    {
        var (id, _) = await DeviceAsync("Apple Watch");
        Assert.Equal(HttpStatusCode.Unauthorized, (await RenameAsync(null, "Someone else")).StatusCode);
        Assert.Equal("Apple Watch", (await db.Store.DeviceAsync(id))!.Name);
    }
}
