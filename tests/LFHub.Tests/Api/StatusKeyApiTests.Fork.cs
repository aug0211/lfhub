using System.Net;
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
/// Fork: GET and HEAD /status with LFHUB_STATUS_REQUIRES_KEY "true", on a test server over the real
/// store (see PostgresFixture): only the holder of the status key gets an answer.
/// </summary>
public sealed class StatusKeyApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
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
        builder.Configuration["LFHUB_STATUS_REQUIRES_KEY"] = "true";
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

    [Fact]
    public async Task Status_AnswersOnlyTheKeysHolder()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/status", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/status?key=wrong&fresh=1", Ct)).StatusCode);
        using var head = new HttpRequestMessage(HttpMethod.Head, "/status?fresh=1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(head, Ct)).StatusCode);

        Assert.NotEqual(HttpStatusCode.Unauthorized,
            (await _client.GetAsync("/status?key=status-key-for-tests", Ct)).StatusCode);
        // Liveness answers anyone still.
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/healthz", Ct)).StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/livez", Ct)).StatusCode);
    }
}
