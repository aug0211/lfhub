using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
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
/// Fork: Pager's receipts: the token each page's push carries, POST /v1/pager/receipt/{token},
/// POST /v1/pager/read, and the receipts in GET /v1/pager/messages, on a test server over the real
/// store (see PostgresFixture) and fake APNs. The database is shared by this class's tests, so each
/// test checks its own people and pages.
/// </summary>
public sealed class PagerReceiptsApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string SetupToken = "setup-token-for-tests";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeApns _apns = new();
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
        builder.Services.AddSingleton<IApnsClient>(_apns);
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

    private static readonly string P8 = ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKeyPem();

    /// An admin device named <paramref name="name"/> that takes pushes at <c>Token</c>: a phone, or a Mac.
    private async Task<(Guid Id, string Key, string Token)> AdminAsync(string name, bool mac = false)
    {
        var response = await _client.PostAsJsonAsync("/v1/claim",
            new { setupToken = SetupToken, patientName = "Test patient", deviceName = name }, Ct);
        response.EnsureSuccessStatusCode();
        var claim = await response.Content.ReadFromJsonAsync<JsonObject>(Ct);
        var key = claim!["deviceKey"]!.GetValue<string>();
        var token = await PushesAsync(key);
        if (mac)
        {
            (await SendAsync(HttpMethod.Put, "/v1/device/clientsettings", key,
                new { lfPlatform = "mac", timeZone = "America/New_York" })).EnsureSuccessStatusCode();
        }
        return (claim["deviceId"]!.GetValue<Guid>(), key, token);
    }

    private async Task<string> PushesAsync(string key)
    {
        var token = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        (await SendAsync(HttpMethod.Put, "/v1/device/apns", key, new
        {
            token,
            environment = "sandbox",
            bundleId = "org.example.app",
            teamId = "TEAM000000",
            keyId = "KEY0000000",
            key = P8,
        })).EnsureSuccessStatusCode();
        return token;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string key, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request, Ct);
    }

    private static async Task<JsonObject> BodyAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!;
    }

    /// Pages, or with <paramref name="about"/>, replies; the page's id.
    private async Task<Guid> PageAsync(string key, Guid to, string text, Guid? about = null)
    {
        var response = await SendAsync(HttpMethod.Post, "/v1/pager/page", key, new { to = to.ToString(), text, about });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return _apns.Pages[^1].Page.PageId;
    }

    /// The receipts of page <paramref name="id"/>, as its sender's conversation shows them.
    private async Task<JsonArray> ReceiptsAsync(string key, Guid id) =>
        (await BodyAsync(await SendAsync(HttpMethod.Get, "/v1/pager/messages", key)))["messages"]!.AsArray()
        .Single(m => m!["id"]!.GetValue<Guid>() == id)!["receipts"]!.AsArray();

    private Task<HttpResponseMessage> DeliveredAsync(string token) =>
        _client.PostAsync($"/v1/pager/receipt/{token}", null, Ct);

    private Task<HttpResponseMessage> ReadAsync(string key, params Guid[] ids) =>
        SendAsync(HttpMethod.Post, "/v1/pager/read", key, new { ids });

    [Fact]
    public async Task Page_CarriesAReceipt_ThatShowsItsSenderItWasDelivered()
    {
        var dad = await AdminAsync("Dad’s iPhone 17 Pro");
        var userDevice = await AdminAsync("User’s iPhone Air");

        var id = await PageAsync(dad.Key, userDevice.Id, "take 1 tab");
        var push = Assert.Single(_apns.Pages, p => p.Token == userDevice.Token).Page;
        Assert.False(string.IsNullOrEmpty(push.Receipt));

        var before = Assert.Single(await ReceiptsAsync(dad.Key, id))!;
        Assert.Equal(userDevice.Id, before["person"]!.GetValue<Guid>());
        Assert.Equal("User", before["name"]!.GetValue<string>());
        Assert.Null(before["deliveredAt"]);
        Assert.Null(before["readAt"]);

        Assert.Equal(HttpStatusCode.NoContent, (await DeliveredAsync(push.Receipt!)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await DeliveredAsync(push.Receipt!)).StatusCode);
        var after = Assert.Single(await ReceiptsAsync(dad.Key, id))!;
        Assert.NotNull(after["deliveredAt"]);
        Assert.Null(after["readAt"]);

        Assert.Equal(HttpStatusCode.NotFound, (await DeliveredAsync(new string('a', 32))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await DeliveredAsync("not-a-receipt")).StatusCode);
    }

    [Fact]
    public async Task Read_ByThePersonPaged_ShowsItsSenderItWasRead_AndNoOneElseCanMarkIt()
    {
        var dad = await AdminAsync("Dad’s iPhone");
        var mom = await AdminAsync("Mom’s iPhone");
        var userDevice = await AdminAsync("User’s iPhone");

        var id = await PageAsync(dad.Key, userDevice.Id, "dinner");
        Assert.Equal(HttpStatusCode.NoContent, (await ReadAsync(mom.Key, id)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ReadAsync(dad.Key, id)).StatusCode);
        Assert.Null(Assert.Single(await ReceiptsAsync(dad.Key, id))!["readAt"]);

        Assert.Equal(HttpStatusCode.NoContent, (await ReadAsync(userDevice.Key, id, Guid.NewGuid())).StatusCode);
        var read = Assert.Single(await ReceiptsAsync(dad.Key, id))!;
        Assert.NotNull(read["readAt"]);
        Assert.NotNull(read["deliveredAt"]);

        Assert.Equal(HttpStatusCode.BadRequest, (await ReadAsync(userDevice.Key)).StatusCode);
    }

    [Fact]
    public async Task Done_AndAReply_ReadThePage()
    {
        var dad = await AdminAsync("Dad’s iPhone");
        var mom = await AdminAsync("Mom’s iPhone");
        var userDevice = await AdminAsync("User’s iPhone");

        var toUser = await PageAsync(dad.Key, userDevice.Id, "take 1 tab");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/v1/pager/done/{toUser}", userDevice.Key)).StatusCode);
        Assert.NotNull(Assert.Single(await ReceiptsAsync(dad.Key, toUser))!["readAt"]);

        var toMom = await PageAsync(dad.Key, mom.Id, "call me");
        var reply = await PageAsync(mom.Key, dad.Id, "on it", about: toMom);
        Assert.NotNull(Assert.Single(await ReceiptsAsync(dad.Key, toMom))!["readAt"]);

        // The reply has a receipt of its own, for the person it went to.
        var replyReceipt = Assert.Single(await ReceiptsAsync(mom.Key, reply))!;
        Assert.Equal(dad.Id, replyReceipt["person"]!.GetValue<Guid>());
        Assert.Null(replyReceipt["readAt"]);
    }
}
