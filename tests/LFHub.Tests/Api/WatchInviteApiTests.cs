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
/// Fork: a phone of any role invites its watch, which joins as a member at POST /v1/join/watch and
/// may push with its iPhone app's APN key, on a test server over the real store (see PostgresFixture).
/// </summary>
public sealed class WatchInviteApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string SetupToken = "setup-token-for-tests";

    private static readonly string P8 = ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKeyPem();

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

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? key, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request, Ct);
    }

    private static async Task<JsonObject> JsonAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!;
    }

    private static (Guid Id, string Key) Device(JsonObject claim) =>
        (claim["deviceId"]!.GetValue<Guid>(), claim["deviceKey"]!.GetValue<string>());

    /// An admin phone, claimed with the setup token.
    private async Task<(Guid Id, string Key)> AdminAsync() =>
        Device(await JsonAsync(await _client.PostAsJsonAsync("/v1/claim",
            new { setupToken = SetupToken, patientName = "Test patient", deviceName = "Admin phone" }, Ct)));

    /// A member phone, joined with the admin's invite.
    private async Task<(Guid Id, string Key)> MemberAsync(string adminKey)
    {
        var code = (await JsonAsync(await SendAsync(HttpMethod.Post, "/v1/invites", adminKey)))["code"]!.GetValue<string>();
        var join = await JsonAsync(await _client.PostAsJsonAsync("/v1/join", new { code, deviceName = "Member phone" }, Ct));
        Assert.Equal(Roles.Member, join["role"]!.GetValue<string>());
        return Device(join);
    }

    private async Task<string> WatchInviteAsync(string phoneKey) =>
        (await JsonAsync(await SendAsync(HttpMethod.Post, "/v1/device/watch-invite", phoneKey)))["code"]!.GetValue<string>();

    private Task<HttpResponseMessage> JoinWatchAsync(object body) => _client.PostAsJsonAsync("/v1/join/watch", body, Ct);

    private static string PushToken() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// PUT /v1/device/apns, without a key unless one is given.
    private async Task<HttpStatusCode> RegisterAsync(string deviceKey, string bundleId, string teamId = "TEAM000000",
        string? keyId = null, string? p8 = null) =>
        (await SendAsync(HttpMethod.Put, "/v1/device/apns", deviceKey, new
        {
            token = PushToken(),
            environment = "sandbox",
            bundleId,
            teamId,
            keyId,
            key = p8,
        })).StatusCode;

    [Fact]
    public async Task MemberPhone_InvitesItsWatch_WhichJoinsOnceAsAMember()
    {
        var (_, adminKey) = await AdminAsync();
        var (_, memberKey) = await MemberAsync(adminKey);
        var invite = await JsonAsync(await SendAsync(HttpMethod.Post, "/v1/device/watch-invite", memberKey));
        Assert.Equal(_time.GetUtcNow().UtcDateTime + HubEngine.WatchInviteLifetime,
            invite["expiresAt"]!.GetValue<DateTime>());
        var code = invite["code"]!.GetValue<string>();

        var join = await JsonAsync(await JoinWatchAsync(new { code, deviceName = "Apple Watch" }));
        Assert.Equal(Roles.Member, join["role"]!.GetValue<string>());
        var watch = await db.Store.DeviceAsync(Device(join).Id);
        Assert.Equal(("Apple Watch", Roles.Member), (watch!.Name, watch.Role));

        Assert.Equal(HttpStatusCode.Forbidden, (await JoinWatchAsync(new { code })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await SendAsync(HttpMethod.Post, "/v1/device/watch-invite", null)).StatusCode);
    }

    [Fact]
    public async Task WatchInvite_JoinsANewDevice_AtTheWatchJoinOnly()
    {
        var (adminId, adminKey) = await AdminAsync();
        var code = await WatchInviteAsync(adminKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.PostAsJsonAsync("/v1/join", new { code }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await JoinWatchAsync(new { code, replace = adminId })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await JoinWatchAsync(new { code, copyFrom = adminId })).StatusCode);

        // Neither used it up.
        var (watchId, _) = Device(await JsonAsync(await JoinWatchAsync(new { code })));
        Assert.NotEqual(adminId, watchId);
        Assert.Equal(Roles.Admin, (await db.Store.DeviceAsync(adminId))!.Role);
    }

    [Fact]
    public async Task WatchInvite_ExpiresAfterTenMinutes_AndANewerOneReplacesIt()
    {
        var (_, adminKey) = await AdminAsync();
        var expired = await WatchInviteAsync(adminKey);
        _time.Advance(HubEngine.WatchInviteLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Forbidden, (await JoinWatchAsync(new { code = expired })).StatusCode);

        var older = await WatchInviteAsync(adminKey);
        var newer = await WatchInviteAsync(adminKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await JoinWatchAsync(new { code = older })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await JoinWatchAsync(new { code = newer })).StatusCode);
    }

    [Fact]
    public async Task Watch_PushesWithItsIPhoneAppsKey_AndFollowsANewOne()
    {
        var app = $"org.example.watch{Guid.NewGuid():N}";
        var (_, adminKey) = await AdminAsync();
        var (_, memberKey) = await MemberAsync(adminKey);
        var (watchId, watchKey) = Device(await JsonAsync(await JoinWatchAsync(new { code = await WatchInviteAsync(memberKey) })));

        // No device has a key of its own for the app yet.
        Assert.Equal(HttpStatusCode.BadRequest, await RegisterAsync(watchKey, $"{app}.watchkitapp"));

        Assert.Equal(HttpStatusCode.NoContent, await RegisterAsync(adminKey, app, keyId: "KEY0000000", p8: P8));
        Assert.Equal(HttpStatusCode.BadRequest, await RegisterAsync(watchKey, $"{app}.watchkitapp", teamId: "OTHER00000"));
        Assert.Equal(HttpStatusCode.BadRequest, await RegisterAsync(watchKey, $"{app}x.watchkitapp"));
        Assert.Equal(HttpStatusCode.NoContent, await RegisterAsync(watchKey, $"{app}.watchkitapp"));
        var me = await JsonAsync(await SendAsync(HttpMethod.Get, "/v1/me", watchKey));
        Assert.True(me["device"]!["apnsKeyShared"]!.GetValue<bool>());
        var shared = (await db.Store.DeviceAsync(watchId))!.Apns!;
        Assert.Equal(($"{app}.watchkitapp", "KEY0000000", P8), (shared.BundleId, shared.KeyId, shared.Key));

        // A new key on the iPhone app reaches the watch.
        var newKey = ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKeyPem();
        Assert.Equal(HttpStatusCode.NoContent, await RegisterAsync(adminKey, app, keyId: "KEY0000001", p8: newKey));
        shared = (await db.Store.DeviceAsync(watchId))!.Apns!;
        Assert.Equal(("KEY0000001", newKey), (shared.KeyId, shared.Key));
    }
}
