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
/// Fork: POST /v1/pager/voice, a page with a voice clip, and GET /v1/pager/voice/{id}, the clip for
/// the holder of the token its page carried, on a test server over the real store (see
/// PostgresFixture) and fake APNs.
/// </summary>
public sealed class PagerVoiceApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string SetupToken = "setup-token-for-tests";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero));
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

    private async Task<(Guid Id, string Key)> DeviceAsync(string name)
    {
        var response = await _client.PostAsJsonAsync("/v1/claim",
            new { setupToken = SetupToken, patientName = "Test patient", deviceName = name }, Ct);
        response.EnsureSuccessStatusCode();
        var claim = await response.Content.ReadFromJsonAsync<JsonObject>(Ct);
        return (claim!["deviceId"]!.GetValue<Guid>(), claim["deviceKey"]!.GetValue<string>());
    }

    private async Task RegisterApnsAsync(string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/v1/device/apns");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = JsonContent.Create(new
        {
            token = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
            environment = "sandbox",
            bundleId = "org.example.app",
            teamId = "TEAM000000",
            keyId = "KEY0000000",
            key = P8,
        });
        (await _client.SendAsync(request, Ct)).EnsureSuccessStatusCode();
    }

    /// The sender's phone, and a person's phone that takes pushes.
    private async Task<(string SenderKey, Guid PersonId)> FamilyAsync()
    {
        var (_, senderKey) = await DeviceAsync("Sender");
        var (personId, personKey) = await DeviceAsync("Person");
        await RegisterApnsAsync(personKey);
        return (senderKey, personId);
    }

    /// An M4A file of <paramref name="length"/> bytes: the size of its first box, "ftyp", the brand, then audio.
    private static byte[] Clip(int length = 64)
    {
        var clip = new byte[length];
        "\0\0\0\u0018ftypM4A "u8.CopyTo(clip);
        for (var i = 12; i < length; i++) clip[i] = (byte)i;
        return clip;
    }

    private async Task<HttpResponseMessage> VoiceAsync(string? key, string query, byte[] body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/pager/voice?{query}");
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mp4");
        return await _client.SendAsync(request, Ct);
    }

    private async Task<HttpResponseMessage> FetchAsync(string id, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/pager/voice/{id}");
        if (token is not null) request.Headers.Add(HubApi.VoiceClipTokenHeader, token);
        return await _client.SendAsync(request, Ct);
    }

    private async Task<HttpResponseMessage> ChatVoiceAsync(string? key, Guid id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/pager/messages/{id}/voice");
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return await _client.SendAsync(request, Ct);
    }

    private PageVoice LastVoice()
    {
        var voice = _apns.Pages[^1].Page.Voice;
        Assert.NotNull(voice);
        return voice;
    }

    [Fact]
    public async Task VoicePage_ReachesThePerson_AndItsClipComesWithItsToken()
    {
        var (senderKey, personId) = await FamilyAsync();
        var clip = Clip(1000);
        var response = await VoiceAsync(senderKey, $"to={personId}&ms=7400", clip);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var outcome = await response.Content.ReadFromJsonAsync<JsonObject>(Ct);
        Assert.Equal(1, outcome!["reached"]!.GetValue<int>());
        Assert.Equal(1, outcome["people"]!.GetValue<int>());

        var (_, page, _) = Assert.Single(_apns.Pages);
        Assert.False(page.ToAll);
        var voice = LastVoice();
        Assert.Equal(7400, voice.Ms);

        var fetched = await FetchAsync(voice.Id.ToString(), voice.Token);
        Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);
        Assert.Equal("audio/mp4", fetched.Content.Headers.ContentType?.MediaType);
        Assert.True(fetched.Headers.CacheControl?.NoStore);
        Assert.Equal(clip, await fetched.Content.ReadAsByteArrayAsync(Ct));
        // Uppercase, as the push names it, and again: a page to everyone has several people to fetch it.
        Assert.Equal(HttpStatusCode.OK, (await FetchAsync(voice.Id.ToString().ToUpperInvariant(), voice.Token)).StatusCode);
    }

    [Fact]
    public async Task ChatVoice_PlaysForTheSenderAndThePerson_ForADay_AndForNoOneElse()
    {
        var (_, senderKey) = await DeviceAsync("Sender");
        var (personId, personKey) = await DeviceAsync("Person");
        var (_, otherKey) = await DeviceAsync("Other");
        await RegisterApnsAsync(personKey);
        var clip = Clip(2000);
        Assert.Equal(HttpStatusCode.OK, (await VoiceAsync(senderKey, $"to={personId}&ms=4000", clip)).StatusCode);
        var pageId = _apns.Pages[^1].Page.PageId;

        foreach (var key in new[] { senderKey, personKey })
        {
            var response = await ChatVoiceAsync(key, pageId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("audio/mp4", response.Content.Headers.ContentType?.MediaType);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(clip, await response.Content.ReadAsByteArrayAsync(Ct));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await ChatVoiceAsync(null, pageId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ChatVoiceAsync(otherKey, pageId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ChatVoiceAsync(personKey, Guid.NewGuid())).StatusCode);

        // Long after the alert's clip is gone from memory, the chat's still plays, until its day is over.
        var voice = LastVoice();
        _time.Advance(TimeSpan.FromHours(23));
        Assert.Equal(HttpStatusCode.NotFound, (await FetchAsync(voice.Id.ToString(), voice.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ChatVoiceAsync(personKey, pageId)).StatusCode);
        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(HttpStatusCode.NotFound, (await ChatVoiceAsync(personKey, pageId)).StatusCode);
    }

    [Fact]
    public async Task ChatVoice_IsNotFound_ForAPageWithoutOne()
    {
        var (senderKey, personId) = await FamilyAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/pager/page");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", senderKey);
        request.Content = JsonContent.Create(new { to = personId.ToString(), text = "take 1 tab" });
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(request, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ChatVoiceAsync(senderKey, _apns.Pages[^1].Page.PageId)).StatusCode);
    }

    [Fact]
    public async Task Clip_IsNotFound_WithAWrongOrMissingToken_OrOnceThePageExpires()
    {
        var (senderKey, personId) = await FamilyAsync();
        Assert.Equal(HttpStatusCode.OK, (await VoiceAsync(senderKey, $"to={personId}&ms=3000", Clip())).StatusCode);
        var voice = LastVoice();
        var id = voice.Id.ToString();

        var wrong = voice.Token[..^1] + (voice.Token[^1] == 'A' ? "B" : "A");
        Assert.Equal(HttpStatusCode.NotFound, (await FetchAsync(id, wrong)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await FetchAsync(id, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await FetchAsync(id, "")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await FetchAsync(Guid.NewGuid().ToString(), voice.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await FetchAsync("not-a-clip", voice.Token)).StatusCode);

        _time.Advance(PageVoice.Lifetime - TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await FetchAsync(id, voice.Token)).StatusCode);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.NotFound, (await FetchAsync(id, voice.Token)).StatusCode);
    }

    [Fact]
    public async Task VoicePage_RefusesABodyThatIsNotAnMp4ClipOfAtMost240KB()
    {
        var (senderKey, personId) = await FamilyAsync();
        var notMp4 = Clip();
        notMp4[4] = (byte)'x';
        Assert.Equal(HttpStatusCode.BadRequest, (await VoiceAsync(senderKey, $"to={personId}&ms=1000", notMp4)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await VoiceAsync(senderKey, $"to={personId}&ms=1000", [])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await VoiceAsync(senderKey, $"to={personId}&ms=1000", Clip(HubApi.MaxVoiceClipBytes + 1))).StatusCode);
        Assert.Empty(_apns.Pages);

        Assert.Equal(HttpStatusCode.OK,
            (await VoiceAsync(senderKey, $"to={personId}&ms=1000", Clip(HubApi.MaxVoiceClipBytes))).StatusCode);
        Assert.Single(_apns.Pages);
    }

    [Fact]
    public async Task VoicePage_TakesWhomToPageAsAPageDoes()
    {
        var (senderKey, personId) = await FamilyAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await VoiceAsync(null, $"to={personId}", Clip())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await VoiceAsync(senderKey, "to=someone", Clip())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await VoiceAsync(senderKey, "ms=1000", Clip())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await VoiceAsync(senderKey, $"to={Guid.NewGuid()}", Clip())).StatusCode);
        Assert.Empty(_apns.Pages);

        // The database is shared by this class's tests, so everyone may be more people than this test's.
        Assert.Equal(HttpStatusCode.OK, (await VoiceAsync(senderKey, "to=ALL&ms=2000", Clip())).StatusCode);
        Assert.NotEmpty(_apns.Pages);
        Assert.All(_apns.Pages, p => Assert.True(p.Page.ToAll));
        Assert.Single(_apns.Pages.Select(p => p.Page.Voice).Distinct());
        Assert.Equal(2000, LastVoice().Ms);
    }

    [Theory]
    [InlineData("&ms=7400", 7400)]
    [InlineData("&ms=999999", 60000)]
    [InlineData("&ms=-5", 0)]
    [InlineData("&ms=abc", 0)]
    [InlineData("", 0)]
    public async Task VoicePage_TakesTheClipsLength_ClampedTo60Seconds(string query, int ms)
    {
        var (senderKey, personId) = await FamilyAsync();
        Assert.Equal(HttpStatusCode.OK, (await VoiceAsync(senderKey, $"to={personId}{query}", Clip())).StatusCode);
        Assert.Equal(ms, LastVoice().Ms);
    }

    [Fact]
    public async Task PagesAndVoicePages_ShareTheirLimit()
    {
        var (senderKey, personId) = await FamilyAsync();
        for (var i = 0; i < 6; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/pager/page");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", senderKey);
            request.Content = JsonContent.Create(new { to = personId.ToString() });
            Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(request, Ct)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await VoiceAsync(senderKey, $"to={personId}", Clip())).StatusCode);
    }

    private async Task<HttpResponseMessage> PageAsync(string key, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/pager/page");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request, Ct);
    }

    /// Fork: a page's message arrives with its words single-spaced.
    [Fact]
    public async Task Page_CarriesItsMessage()
    {
        var (senderKey, personId) = await FamilyAsync();
        var response = await PageAsync(senderKey, new { to = personId, text = "  take   1\ntab " });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("take 1 tab", Assert.Single(_apns.Pages).Page.Text);
    }

    /// Fork: a page without a message is as before.
    [Fact]
    public async Task Page_WithoutAMessage_CarriesNone()
    {
        var (senderKey, personId) = await FamilyAsync();
        var response = await PageAsync(senderKey, new { to = personId });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(Assert.Single(_apns.Pages).Page.Text);
    }

    /// Fork: a message longer than 100 characters is refused, and nothing is sent.
    [Fact]
    public async Task Page_RefusesAMessageLongerThan100Characters()
    {
        var (senderKey, personId) = await FamilyAsync();
        var response = await PageAsync(senderKey, new { to = personId, text = new string('a', 101) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_apns.Pages);
    }

    /// Fork: a voice page takes its message from ?text=.
    [Fact]
    public async Task VoicePage_CarriesItsMessage()
    {
        var (senderKey, personId) = await FamilyAsync();
        var response = await VoiceAsync(senderKey, $"to={personId}&ms=2000&text={Uri.EscapeDataString("call me")}", Clip());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = Assert.Single(_apns.Pages).Page;
        Assert.Equal("call me", page.Text);
        Assert.NotNull(page.Voice);
    }

    /// Fork: the presses a page brings, for the log, change nothing about it.
    [Fact]
    public async Task PageAndVoicePage_WithTheirPresses_GoAsBefore()
    {
        var (senderKey, personId) = await FamilyAsync();
        Assert.Equal(HttpStatusCode.OK,
            (await PageAsync(senderKey, new { to = personId, presses = "120x,95x,430p@-41" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await VoiceAsync(senderKey, $"to={personId}&ms=2000&presses={Uri.EscapeDataString("2300v@-18")}", Clip()))
            .StatusCode);
        Assert.Equal(2, _apns.Pages.Count);
    }

    /// Fork: the presses the log keeps: their own characters only, at most 400 of them.
    [Theory]
    [InlineData("120x,430p@-41,2300v@-18,1800c", "120x,430p@-41,2300v@-18,1800c")]
    [InlineData("120x\n,99p; DROP TABLE", "120x,99p")]
    [InlineData("<>{}", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Presses_KeepTheirOwnCharacters(string? raw, string? kept) =>
        Assert.Equal(kept, HubApi.PagerPresses(raw));

    [Fact]
    public void Presses_KeepAtMost400Characters() =>
        Assert.Equal(HubApi.MaxPagerPresses, HubApi.PagerPresses(new string('1', 1000))!.Length);
}
