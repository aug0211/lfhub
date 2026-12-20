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
/// Fork: POST /v1/readings/deleted on a test server over the real store (see PostgresFixture): the
/// device key is required, the reading's time must be a number within the last two days, and a patient
/// the hub does not follow drops nothing (409). The engine side is in DeletedReadingsTests.
/// </summary>
public sealed class DeletedReadingsApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string SetupToken = "setup-token-for-tests";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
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

    private async Task<string> KeyAsync()
    {
        var response = await _client.PostAsJsonAsync("/v1/claim",
            new { setupToken = SetupToken, patientName = "Test patient", deviceName = "Dad's iPhone" }, Ct);
        response.EnsureSuccessStatusCode();
        var claim = await response.Content.ReadFromJsonAsync<JsonObject>(Ct);
        return claim!["deviceKey"]!.GetValue<string>();
    }

    private async Task<HttpResponseMessage> DeletedAsync(string? key, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/readings/deleted");
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request, Ct);
    }

    private static async Task<string?> DetailAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))?["detail"]?.GetValue<string>();

    private long Now => _time.GetUtcNow().ToUnixTimeSeconds();

    [Fact]
    public async Task WithoutAKey_IsUnauthorized()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await DeletedAsync(null, new { at = Now - 300 })).StatusCode);
    }

    [Fact]
    public async Task ATimeThatIsMissingInTheFutureOrTooOld_IsRefused()
    {
        var key = await KeyAsync();
        foreach (var body in new object[] { new { }, new { at = Now + 3600 }, new { at = Now - 3 * 24 * 3600 } })
        {
            var response = await DeletedAsync(key, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("at: the reading's time in Unix seconds, within the last two days", await DetailAsync(response));
        }
    }

    [Fact]
    public async Task APatientTheHubDoesNotFollow_DropsNothing()
    {
        var key = await KeyAsync();
        var response = await DeletedAsync(key, new { at = Now - 300 });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("LF Hub is not following the patient's data now", await DetailAsync(response));
    }
}
