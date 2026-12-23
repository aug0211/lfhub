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
/// Fork: LoopFollow on a Mac on the hub: GET /v1/devices/macs, POST and DELETE /v1/devices/{id}/claim,
/// and Pager from and to a claimed Mac, on a test server over the real store (see PostgresFixture) and
/// fake APNs. The database is shared by this class's tests, so a page to everyone also goes to the
/// people of the tests before; each test checks its own devices' pushes.
/// </summary>
public sealed class MacClaimApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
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

    /// A device named <paramref name="name"/> that takes pushes at <c>Token</c>: a phone, or a Mac.
    private async Task<(Guid Id, string Key, string Token)> PersonAsync(string name, bool mac = false)
    {
        var response = await _client.PostAsJsonAsync("/v1/claim",
            new { setupToken = SetupToken, patientName = "Test patient", deviceName = name }, Ct);
        response.EnsureSuccessStatusCode();
        var claim = await response.Content.ReadFromJsonAsync<JsonObject>(Ct);
        var key = claim!["deviceKey"]!.GetValue<string>();
        var token = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var apns = await SendAsync(HttpMethod.Put, "/v1/device/apns", key, new
        {
            token,
            environment = "sandbox",
            bundleId = "org.example.app",
            teamId = "TEAM000000",
            keyId = "KEY0000000",
            key = P8,
        });
        apns.EnsureSuccessStatusCode();
        if (mac)
        {
            (await SendAsync(HttpMethod.Put, "/v1/device/clientsettings", key,
                new { lfPlatform = "mac", timeZone = "America/New_York" })).EnsureSuccessStatusCode();
        }
        return (claim["deviceId"]!.GetValue<Guid>(), key, token);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string key, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request, Ct);
    }

    /// Pages, or with <paramref name="about"/>, replies; the page's id.
    private async Task<Guid> PageAsync(string key, string to, string? text = null, Guid? about = null)
    {
        var response = await SendAsync(HttpMethod.Post, "/v1/pager/page", key, new { to, text, about });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return _apns.Pages[^1].Page.PageId;
    }

    private Task<HttpResponseMessage> DoneAsync(string key, Guid id) =>
        SendAsync(HttpMethod.Post, $"/v1/pager/done/{id}", key);

    private Task<HttpResponseMessage> CancelAsync(string key, Guid id) =>
        SendAsync(HttpMethod.Post, $"/v1/pager/cancel/{id}", key);

    private static async Task<JsonObject> BodyAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!;
    }

    private async Task<JsonObject> MessagesAsync(string key) =>
        await BodyAsync(await SendAsync(HttpMethod.Get, "/v1/pager/messages", key));

    private Task<HttpResponseMessage> ClaimAsync(string key, Guid mac) =>
        SendAsync(HttpMethod.Post, $"/v1/devices/{mac}/claim", key);

    private Task<HttpResponseMessage> ReleaseAsync(string key, Guid mac) =>
        SendAsync(HttpMethod.Delete, $"/v1/devices/{mac}/claim", key);

    private async Task<JsonNode> MacAsync(string key, Guid mac) =>
        (await BodyAsync(await SendAsync(HttpMethod.Get, "/v1/devices/macs", key)))["macs"]!.AsArray()
        .Single(m => m!["id"]!.GetValue<Guid>() == mac)!;

    [Fact]
    public async Task Mac_PagesNoOne_UntilAPhoneClaimsIt_ThenPagesAsThatPerson()
    {
        var dad = await PersonAsync("Dad’s iPhone 17 Pro");
        var userDevice = await PersonAsync("User's iPhone");
        var mac = await PersonAsync("Dad’s MacBook Pro", mac: true);

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, "/v1/pager/page", mac.Key,
            new { to = userDevice.Id.ToString(), text = "take 1 tab" })).StatusCode);
        Assert.Empty(_apns.Pages);
        Assert.Null((await MacAsync(dad.Key, mac.Id))["claimedBy"]);

        var claimed = await BodyAsync(await ClaimAsync(dad.Key, mac.Id));
        Assert.Equal(dad.Id, claimed["claimedBy"]!.GetValue<Guid>());
        Assert.Equal("Dad", claimed["claimedByName"]!.GetValue<string>());
        Assert.Equal(dad.Id, (await MacAsync(userDevice.Key, mac.Id))["claimedBy"]!.GetValue<Guid>());

        await PageAsync(mac.Key, userDevice.Id.ToString(), "take 1 tab");
        var (token, page, _) = _apns.Pages[^1];
        Assert.Equal(userDevice.Token, token);
        Assert.Equal(dad.Id, page.FromId);
        Assert.Equal("Dad", page.FromName);
    }

    private static readonly string[] CardSlots = ["delta", "timeSinceReading", "iob", "cob"];

    [Fact]
    public async Task ClaimedMac_TakesTheCardOfTheIPhoneThatClaimedIt()
    {
        var dad = await PersonAsync("Dad’s iPhone 16");
        var mac = await PersonAsync("Dad’s Mac mini", mac: true);
        (await SendAsync(HttpMethod.Put, "/v1/device/clientsettings", dad.Key, new
        {
            timeZone = "America/New_York",
            laCard = new
            {
                slots = CardSlots,
                cardColor = true,
                graph = true,
                clock24h = false,
                dynamicBGColor = false,
            },
            lfMealReminder = new
            {
                id = "meal-1",
                dueAt = (double)_time.GetUtcNow().AddMinutes(15).ToUnixTimeSeconds(),
                carbs = 30.0,
                bolus = 0.0,
            },
        })).EnsureSuccessStatusCode();

        // Unclaimed, the Mac has no card to take.
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, "/v1/device/card", mac.Key)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await ClaimAsync(dad.Key, mac.Id)).StatusCode);
        var card = await BodyAsync(await SendAsync(HttpMethod.Get, "/v1/device/card", mac.Key));
        Assert.True(card["cardColor"]!.GetValue<bool>());
        Assert.Equal("timeSinceReading", card["slots"]![1]!.GetValue<string>());
        // With the meal reminder the phone set, which every device counts down.
        Assert.Equal("meal-1", card["meal"]!["id"]!.GetValue<string>());

        // A phone gets its own; one without a card, none.
        Assert.True((await BodyAsync(await SendAsync(HttpMethod.Get, "/v1/device/card", dad.Key)))["graph"]!.GetValue<bool>());
        var other = await PersonAsync("User's iPhone");
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, "/v1/device/card", other.Key)).StatusCode);
    }

    [Fact]
    public async Task ClaimedMac_ShowsItsPersonsPages_AndIsNoPersonOfItsOwn()
    {
        var dad = await PersonAsync("Dad’s iPhone");
        var userDevice = await PersonAsync("User's iPhone");
        var mac = await PersonAsync("Dad’s MacBook Air", mac: true);
        Assert.Equal(HttpStatusCode.OK, (await ClaimAsync(dad.Key, mac.Id)).StatusCode);

        var id = await PageAsync(userDevice.Key, "all", "dinner");
        Assert.Contains(_apns.Pages, p => p.Token == dad.Token && p.Page.PageId == id);
        Assert.Contains(_apns.Pages, p => p.Token == mac.Token && p.Page.PageId == id);

        var people = (await BodyAsync(await SendAsync(HttpMethod.Get, "/v1/pager/people", userDevice.Key)))["people"]!.AsArray();
        Assert.DoesNotContain(people, p => p!["id"]!.GetValue<Guid>() == mac.Id);
        var fromMac = (await BodyAsync(await SendAsync(HttpMethod.Get, "/v1/pager/people", mac.Key)))["people"]!.AsArray();
        Assert.True(fromMac.Single(p => p!["id"]!.GetValue<Guid>() == dad.Id)!["me"]!.GetValue<bool>());
        Assert.Equal(dad.Id, (await MessagesAsync(mac.Key))["me"]!.GetValue<Guid>());

        // Done on the Mac is Dad's; his phone's alert reads as done, the Mac dismissed its own.
        Assert.Equal(HttpStatusCode.OK, (await DoneAsync(mac.Key, id)).StatusCode);
        var (_, done, _) = Assert.Single(_apns.Pages, p => p.Token == userDevice.Token && p.Page.Kind == PageKind.Done);
        Assert.Equal("Dad", done.FromName);
        Assert.DoesNotContain(_apns.Pages, p => p.Token == mac.Token && p.Page.Kind == PageKind.Update);
    }

    [Fact]
    public async Task Claim_IsRefused_FromAMac_ForAPhone_AndForAMacAnotherClaimed()
    {
        var dad = await PersonAsync("Dad’s iPhone");
        var cara = await PersonAsync("Cara's iPhone");
        var mac = await PersonAsync("Dad’s iMac", mac: true);

        Assert.Equal(HttpStatusCode.Forbidden, (await ClaimAsync(mac.Key, mac.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ClaimAsync(dad.Key, cara.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ClaimAsync(dad.Key, Guid.NewGuid())).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await ClaimAsync(dad.Key, mac.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ClaimAsync(cara.Key, mac.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ClaimAsync(dad.Key, mac.Id)).StatusCode);
        Assert.Equal(dad.Id, (await MacAsync(cara.Key, mac.Id))["claimedBy"]!.GetValue<Guid>());
    }

    [Fact]
    public async Task Release_LetsAnotherPersonClaimTheMac()
    {
        var dad = await PersonAsync("Dad’s iPhone");
        var cara = await PersonAsync("Cara's iPhone");
        var mac = await PersonAsync("Family iMac", mac: true);

        Assert.Equal(HttpStatusCode.OK, (await ClaimAsync(dad.Key, mac.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ReleaseAsync(dad.Key, mac.Id)).StatusCode);
        Assert.Null((await MacAsync(cara.Key, mac.Id))["claimedBy"]);

        var claimed = await BodyAsync(await ClaimAsync(cara.Key, mac.Id));
        Assert.Equal("Cara", claimed["claimedByName"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NoContent, (await ReleaseAsync(mac.Key, mac.Id)).StatusCode);
        Assert.Null((await MacAsync(dad.Key, mac.Id))["claimedBy"]);
    }

    [Fact]
    public async Task Mac_AsAUserOfItsOwn_PagesAndIsPagedApartFromWhoClaimedIt()
    {
        var dad = await PersonAsync("Dad’s iPhone");
        var mac = await PersonAsync("Dad’s MacBook Pro", mac: true);
        Assert.Equal(HttpStatusCode.OK, (await ClaimAsync(dad.Key, mac.Id)).StatusCode);

        var own = await BodyAsync(await SendAsync(HttpMethod.Post, $"/v1/devices/{mac.Id}/claim?ownUser=true", mac.Key));
        Assert.Equal(mac.Id, own["claimedBy"]!.GetValue<Guid>());
        Assert.Equal("Test", own["claimedByName"]!.GetValue<string>());
        var people = (await BodyAsync(await SendAsync(HttpMethod.Get, "/v1/pager/people", dad.Key)))["people"]!.AsArray();
        Assert.Equal("Test", people.Single(p => p!["id"]!.GetValue<Guid>() == mac.Id)!["name"]!.GetValue<string>());

        await PageAsync(dad.Key, mac.Id.ToString(), "ping");
        Assert.Single(_apns.Pages, p => p.Token == mac.Token);
        Assert.DoesNotContain(_apns.Pages, p => p.Token == dad.Token);

        await PageAsync(mac.Key, dad.Id.ToString(), "pong");
        var (_, pong, _) = Assert.Single(_apns.Pages, p => p.Token == dad.Token);
        Assert.Equal(mac.Id, pong.FromId);
        Assert.Equal("Test", pong.FromName);

        Assert.Equal(HttpStatusCode.NoContent, (await ReleaseAsync(mac.Key, mac.Id)).StatusCode);
        Assert.Null((await MacAsync(dad.Key, mac.Id))["claimedBy"]);
    }
}
