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
/// Fork: the patient's users: GET /v1/users and PUT /v1/users/{id}/name, and the name on Pager, on a
/// test server over the real store (see PostgresFixture) and fake APNs. The database is shared by this
/// class's tests, so each test checks its own users and devices.
/// </summary>
public sealed class UsersApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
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

    /// A member phone named <paramref name="name"/>, joined with an invite from <paramref name="adminKey"/>.
    private async Task<(Guid Id, string Key, string Token)> MemberAsync(string adminKey, string name)
    {
        var code = (await BodyAsync(await SendAsync(HttpMethod.Post, "/v1/invites", adminKey)))["code"]!
            .GetValue<string>();
        var response = await _client.PostAsJsonAsync("/v1/join", new { code, deviceName = name }, Ct);
        var join = await BodyAsync(response);
        Assert.Equal(Roles.Member, join["role"]!.GetValue<string>());
        var key = join["deviceKey"]!.GetValue<string>();
        return (join["deviceId"]!.GetValue<Guid>(), key, await PushesAsync(key));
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

    private async Task<JsonObject> UsersAsync(string key) =>
        await BodyAsync(await SendAsync(HttpMethod.Get, "/v1/users", key));

    private static JsonNode User(JsonObject users, Guid id) =>
        users["users"]!.AsArray().Single(u => u!["id"]!.GetValue<Guid>() == id)!;

    private static List<(Guid Id, string Kind)> Devices(JsonNode user) =>
        user["devices"]!.AsArray()
            .Select(d => (d!["id"]!.GetValue<Guid>(), d["kind"]!.GetValue<string>()))
            .ToList();

    private Task<HttpResponseMessage> RenameAsync(string key, Guid user, string? name) =>
        SendAsync(HttpMethod.Put, $"/v1/users/{user}/name", key, new { name });

    /// The start of a JPEG, which is all the hub checks.
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private async Task<HttpResponseMessage> PhotoAsync(HttpMethod method, string key, Guid user, byte[]? photo = null)
    {
        using var request = new HttpRequestMessage(method, $"/v1/users/{user}/photo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (photo is not null)
        {
            request.Content = new ByteArrayContent(photo);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        }
        return await _client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task Users_HaveTheirPhoneWatchAndMacs_AndOthersHaveNoUser()
    {
        var dad = await AdminAsync("Dad’s iPhone 17 Pro");
        var watch = await AdminAsync("Dad’s Apple Watch Ultra");
        var mac = await AdminAsync("Dad’s MacBook Pro", mac: true);
        var spare = await AdminAsync("Spare iMac", mac: true);
        (await SendAsync(HttpMethod.Put, "/v1/device/clientsettings", dad.Key,
            new { lfWatchDevice = watch.Id.ToString() })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/v1/devices/{mac.Id}/claim", dad.Key))
            .StatusCode);

        var users = await UsersAsync(dad.Key);
        Assert.Equal(dad.Id, users["me"]!.GetValue<Guid>());
        var user = User(users, dad.Id);
        Assert.Equal("Dad", user["name"]!.GetValue<string>());
        Assert.True(user["me"]!.GetValue<bool>());
        Assert.Equal(new (Guid, string)[] { (dad.Id, "phone"), (watch.Id, "watch"), (mac.Id, "mac") }, Devices(user));
        Assert.DoesNotContain(users["users"]!.AsArray(), u => u!["id"]!.GetValue<Guid>() == watch.Id
            || u["id"]!.GetValue<Guid>() == mac.Id);
        Assert.Contains(users["others"]!.AsArray(), d => d!["id"]!.GetValue<Guid>() == spare.Id
            && d["kind"]!.GetValue<string>() == "mac");

        // From the watch and the Mac, the user is Dad too.
        Assert.Equal(dad.Id, (await UsersAsync(watch.Key))["me"]!.GetValue<Guid>());
        Assert.Equal(dad.Id, (await UsersAsync(mac.Key))["me"]!.GetValue<Guid>());
        Assert.Null((await UsersAsync(spare.Key))["me"]);
    }

    [Fact]
    public async Task UserName_ShowsOnPages_People_Done_AndClaimedMacs()
    {
        var dad = await AdminAsync("Dad’s iPhone");
        var userDevice = await AdminAsync("User's iPhone Air");
        var mac = await AdminAsync("Dad’s iMac", mac: true);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/v1/devices/{mac.Id}/claim", dad.Key))
            .StatusCode);

        var renamed = await BodyAsync(await RenameAsync(dad.Key, dad.Id, "  Papa  "));
        Assert.Equal("Papa", renamed["name"]!.GetValue<string>());
        Assert.Equal("Papa", User(await UsersAsync(userDevice.Key), dad.Id)["name"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/v1/pager/page", mac.Key,
            new { to = userDevice.Id.ToString(), text = "take 1 tab" })).StatusCode);
        var page = Assert.Single(_apns.Pages, p => p.Token == userDevice.Token).Page;
        Assert.Equal("Papa", page.FromName);

        var people = (await BodyAsync(await SendAsync(HttpMethod.Get, "/v1/pager/people", userDevice.Key)))["people"]!
            .AsArray();
        Assert.Equal("Papa", people.Single(p => p!["id"]!.GetValue<Guid>() == dad.Id)!["name"]!.GetValue<string>());
        var macs = (await BodyAsync(await SendAsync(HttpMethod.Get, "/v1/devices/macs", userDevice.Key)))["macs"]!.AsArray();
        Assert.Equal("Papa", macs.Single(m => m!["id"]!.GetValue<Guid>() == mac.Id)!["claimedByName"]!
            .GetValue<string>());

        Assert.Equal(HttpStatusCode.OK, (await RenameAsync(userDevice.Key, userDevice.Id, "Username")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/v1/pager/done/{page.PageId}", userDevice.Key))
            .StatusCode);
        var done = Assert.Single(_apns.Pages, p => p.Token == dad.Token && p.Page.Kind == PageKind.Done).Page;
        Assert.Equal("Username", done.FromName);

        // Empty goes back to the name from the phone.
        Assert.Equal("Dad", (await BodyAsync(await RenameAsync(dad.Key, dad.Id, " ")))["name"]!.GetValue<string>());
    }

    private async Task<HttpResponseMessage> RenameDeviceAsync(string key, Guid deviceId, string? name) =>
        await SendAsync(HttpMethod.Put, $"/v1/devices/{deviceId}/name", key, new { name });

    [Fact]
    public async Task DeviceRename_IsAnAdmins_OrTheDevicesOwn_AndNamesItsUser()
    {
        var admin = await AdminAsync("Mom’s iPhone 15 Pro");
        var member = await MemberAsync(admin.Key, "User’s iPhone Air");
        var other = await MemberAsync(admin.Key, "Grandma’s iPhone");

        Assert.Equal(HttpStatusCode.Forbidden, (await RenameDeviceAsync(member.Key, other.Id, "Nana’s iPhone")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await RenameDeviceAsync(member.Key, member.Id, "User’s Phone")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await RenameDeviceAsync(admin.Key, other.Id, "  Nana’s iPhone 16  ")).StatusCode);
        Assert.Equal("Nana’s iPhone 16", (await db.Store.DeviceAsync(other.Id))!.Name);
        // A user without a name of their own goes by their phone's.
        Assert.Equal("Nana", User(await UsersAsync(member.Key), other.Id)["name"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.BadRequest, (await RenameDeviceAsync(admin.Key, other.Id, "  ")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await RenameDeviceAsync(admin.Key, Guid.NewGuid(), "Someone")).StatusCode);
        Assert.Equal("Nana’s iPhone 16", (await db.Store.DeviceAsync(other.Id))!.Name);
    }

    [Fact]
    public async Task Rename_IsTheUsersOwn_OrAnAdmins()
    {
        var admin = await AdminAsync("Mom’s iPhone 15 Pro");
        var member = await MemberAsync(admin.Key, "User’s iPhone Air");
        var other = await MemberAsync(admin.Key, "Grandma’s iPhone");

        Assert.Equal(HttpStatusCode.OK, (await RenameAsync(member.Key, member.Id, "User")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await RenameAsync(member.Key, other.Id, "Nana")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await RenameAsync(member.Key, admin.Id, "Mama")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RenameAsync(admin.Key, other.Id, "Nana")).StatusCode);
        Assert.Equal("Nana", User(await UsersAsync(member.Key), other.Id)["name"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NotFound, (await RenameAsync(admin.Key, Guid.NewGuid(), "Someone")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await RenameAsync(admin.Key, admin.Id, new string('x', HubEngine.UserNameLimit + 1))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await RenameAsync(admin.Key, admin.Id, "Mom\nDad")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RenameAsync(admin.Key, admin.Id, "👩‍⚕️ Mom")).StatusCode);
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("   ", true, null)]
    [InlineData(" Dad ", true, "Dad")]
    [InlineData("12345678901234567890", true, "12345678901234567890")]
    [InlineData("123456789012345678901", false, null)]
    [InlineData("tab\there", false, null)]
    public void TryCleanUserName_TrimsAndLimits(string? raw, bool ok, string? name)
    {
        Assert.Equal(ok, HubEngine.TryCleanUserName(raw, out var clean));
        if (ok) Assert.Equal(name, clean);
    }

    [Fact]
    public async Task Photo_IsTheUsersOwnOrAnAdmins_AndEveryoneSeesIt_WithTheirSenderName()
    {
        var admin = await AdminAsync("Mom’s iPhone");
        var member = await MemberAsync(admin.Key, "User’s iPhone Air");
        var other = await MemberAsync(admin.Key, "Grandma’s iPhone");
        (await SendAsync(HttpMethod.Put, "/v1/device/clientsettings", member.Key, new { lfSenderName = " User " }))
            .EnsureSuccessStatusCode();
        Assert.Null(User(await UsersAsync(admin.Key), member.Id)["photo"]);

        Assert.Equal(HttpStatusCode.NoContent, (await PhotoAsync(HttpMethod.Put, member.Key, member.Id, Jpeg)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PhotoAsync(HttpMethod.Put, member.Key, other.Id, Jpeg)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PhotoAsync(HttpMethod.Put, admin.Key, other.Id, Jpeg)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PhotoAsync(HttpMethod.Put, member.Key, member.Id, Png)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await PhotoAsync(HttpMethod.Put, admin.Key, Guid.NewGuid(), Jpeg)).StatusCode);

        var seen = User(await UsersAsync(other.Key), member.Id);
        Assert.NotNull(seen["photo"]);
        Assert.Equal("User", seen["senderName"]!.GetValue<string>());
        var photo = await PhotoAsync(HttpMethod.Get, other.Key, member.Id);
        Assert.Equal(HttpStatusCode.OK, photo.StatusCode);
        Assert.Equal(Jpeg, await photo.Content.ReadAsByteArrayAsync(Ct));

        Assert.Equal(HttpStatusCode.NoContent, (await PhotoAsync(HttpMethod.Delete, member.Key, member.Id)).StatusCode);
        Assert.Null(User(await UsersAsync(admin.Key), member.Id)["photo"]);
        Assert.Equal(HttpStatusCode.NotFound, (await PhotoAsync(HttpMethod.Get, other.Key, member.Id)).StatusCode);
    }
}
