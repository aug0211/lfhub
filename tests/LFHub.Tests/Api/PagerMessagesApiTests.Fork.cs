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
/// Fork: Pager's pages and replies as the hub keeps them: GET /v1/pager/messages, POST
/// /v1/pager/done/{id}, and replies (POST /v1/pager/page with "about"), on a test server over the real
/// store (see PostgresFixture) and fake APNs. The database is shared by this class's tests, so a page
/// to everyone also goes to the people of the tests before; each test checks its own people's pushes.
/// </summary>
public sealed class PagerMessagesApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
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

    /// A person: a phone named <paramref name="name"/> that takes pushes at <c>Token</c>.
    private async Task<(Guid Id, string Key, string Token)> PersonAsync(string name)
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

    private static JsonNode? Message(JsonObject conversation, Guid id) =>
        conversation["messages"]!.AsArray().FirstOrDefault(m => m!["id"]!.GetValue<Guid>() == id);

    [Fact]
    public async Task Page_IsInTheConversationsOfItsSenderAndItsPerson_AndNoOneElses()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var other = await PersonAsync("Grandma");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");

        var mine = await MessagesAsync(sender.Key);
        Assert.Equal(sender.Id, mine["me"]!.GetValue<Guid>());
        var message = Message(mine, id);
        Assert.NotNull(message);
        Assert.Equal(sender.Id, message["from"]!.GetValue<Guid>());
        Assert.Equal("Dad", message["fromName"]!.GetValue<string>());
        Assert.Equal(person.Id, message["to"]!.GetValue<Guid>());
        Assert.Equal("take 1 tab", message["text"]!.GetValue<string>());
        Assert.False(message["reply"]!.GetValue<bool>());
        Assert.Null(message["doneBy"]);
        Assert.Equal(_time.GetUtcNow().ToUnixTimeSeconds(), message["at"]!.GetValue<long>());

        Assert.NotNull(Message(await MessagesAsync(person.Key), id));
        Assert.Null(Message(await MessagesAsync(other.Key), id));
    }

    [Fact]
    public async Task Done_TellsTheSenderAsLoudlyAsAPage_Once()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");
        _time.Advance(TimeSpan.FromMinutes(2));

        var done = await BodyAsync(await DoneAsync(person.Key, id));
        Assert.False(done["already"]!.GetValue<bool>());
        Assert.Equal(person.Id, done["doneBy"]!.GetValue<Guid>());
        Assert.Equal("User", done["doneByName"]!.GetValue<string>());
        Assert.Equal(_time.GetUtcNow().ToUnixTimeSeconds(), done["doneAt"]!.GetValue<long>());

        var (_, alert, _) = Assert.Single(_apns.Pages, p => p.Token == sender.Token);
        Assert.Equal(PageKind.Done, alert.Kind);
        Assert.Equal(person.Id, alert.FromId);
        Assert.Equal("User", alert.FromName);
        Assert.Equal(id, alert.About);
        Assert.Equal("take 1 tab", alert.Text);
        // The person marked it on the phone that got the page, which dismisses its alert itself.
        Assert.DoesNotContain(_apns.Pages, p => p.Token == person.Token && p.Page.Kind == PageKind.Update);

        var message = Message(await MessagesAsync(sender.Key), id);
        Assert.NotNull(message);
        Assert.Equal(person.Id, message["doneBy"]!.GetValue<Guid>());
        Assert.Equal("User", message["doneByName"]!.GetValue<string>());

        var again = await BodyAsync(await DoneAsync(person.Key, id));
        Assert.True(again["already"]!.GetValue<bool>());
        Assert.Single(_apns.Pages, p => p.Token == sender.Token);
    }

    [Fact]
    public async Task Done_OnAPageToEveryone_IsTheFirstPersons_AndTheOthersAlertsReadAsDone()
    {
        var sender = await PersonAsync("Mom");
        var first = await PersonAsync("Dad");
        var second = await PersonAsync("User");
        var id = await PageAsync(sender.Key, "all", "Who can get User?");

        Assert.Equal(HttpStatusCode.OK, (await DoneAsync(first.Key, id)).StatusCode);
        Assert.Single(_apns.Pages, p => p.Token == sender.Token && p.Page.Kind == PageKind.Done);
        var (_, update, critical) =
            Assert.Single(_apns.Pages, p => p.Token == second.Token && p.Page.Kind == PageKind.Update);
        Assert.False(critical);
        Assert.Equal(id, update.PageId);
        Assert.Equal(sender.Id, update.FromId);
        Assert.Equal("Mom", update.FromName);
        Assert.True(update.ToAll);
        Assert.Equal("Who can get User?", update.Text);
        Assert.Equal(first.Id, update.DoneBy);
        Assert.Equal("Dad", update.DoneByName);
        Assert.DoesNotContain(_apns.Pages, p => p.Token == first.Token && p.Page.Kind == PageKind.Update);

        var late = await BodyAsync(await DoneAsync(second.Key, id));
        Assert.True(late["already"]!.GetValue<bool>());
        Assert.Equal(first.Id, late["doneBy"]!.GetValue<Guid>());
        // Its sender may close it too, but it is done already.
        Assert.True((await BodyAsync(await DoneAsync(sender.Key, id)))["already"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Reply_AnswersItsPage_GoesToOnePerson_AndIsNeverDone()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");

        var replyId = await PageAsync(person.Key, sender.Id.ToString(), "On it", id);
        var (_, reply, _) = Assert.Single(_apns.Pages, p => p.Token == sender.Token);
        Assert.Equal(PageKind.Reply, reply.Kind);
        Assert.Equal(id, reply.About);
        Assert.Equal("On it", reply.Text);
        // A reply to the reply answers the page too.
        var back = await PageAsync(sender.Key, person.Id.ToString(), "Thanks", replyId);
        Assert.Equal(id, _apns.Pages[^1].Page.About);

        var conversation = await MessagesAsync(person.Key);
        Assert.True(Message(conversation, replyId)!["reply"]!.GetValue<bool>());
        Assert.Equal(id, Message(conversation, replyId)!["about"]!.GetValue<Guid>());
        Assert.Equal(id, Message(conversation, back)!["about"]!.GetValue<Guid>());
        Assert.Equal(HttpStatusCode.NotFound, (await DoneAsync(sender.Key, replyId)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/v1/pager/page", person.Key,
            new { to = "all", text = "On it", about = id })).StatusCode);
    }

    [Fact]
    public async Task Reply_ToEveryone_OnlyAnswersAPageToEveryone()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var id = await PageAsync(sender.Key, "all", "dinner");

        // A nudge on a page to everyone goes to everyone, as a reply to it.
        var nudge = await PageAsync(sender.Key, "all", "❗️ dinner", id);
        var (_, reply, _) = Assert.Single(_apns.Pages, p => p.Token == person.Token && p.Page.PageId == nudge);
        Assert.Equal(PageKind.Reply, reply.Kind);
        Assert.Equal(id, reply.About);
        Assert.Null(Message(await MessagesAsync(person.Key), nudge)!["to"]);

        // One on a page between two people does not.
        var direct = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/v1/pager/page", sender.Key,
            new { to = "all", text = "❗️ take 1 tab", about = direct })).StatusCode);
    }

    [Fact]
    public async Task Changes_WaitsForAChange_ThenAnswersWithIt()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var before = (await BodyAsync(await SendAsync(HttpMethod.Get, "/v1/pager/changes", person.Key)))["change"]!
            .GetValue<long>();

        var waiting = SendAsync(HttpMethod.Get, $"/v1/pager/changes?since={before}&wait=20", person.Key);
        await Task.Delay(200, Ct);
        Assert.False(waiting.IsCompleted);
        await PageAsync(sender.Key, person.Id.ToString(), "dinner");

        var answer = await BodyAsync(await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(answer["change"]!.GetValue<long>() > before);
    }

    [Fact]
    public async Task Messages_SinceAChange_WaitForTheNext_ThenAnswerWithThem()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var before = (await MessagesAsync(person.Key))["change"]!.GetValue<long>();

        Assert.Equal(HttpStatusCode.NotModified,
            (await SendAsync(HttpMethod.Get, $"/v1/pager/messages?since={before}&wait=1", person.Key)).StatusCode);
        var waiting = SendAsync(HttpMethod.Get, $"/v1/pager/messages?since={before}&wait=20", person.Key);
        await Task.Delay(200, Ct);
        Assert.False(waiting.IsCompleted);
        var id = await PageAsync(sender.Key, person.Id.ToString(), "dinner");

        var answer = await BodyAsync(await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.True(answer["change"]!.GetValue<long>() > before);
        Assert.NotNull(Message(answer, id));
    }

    private Task<HttpResponseMessage> ReactAsync(string key, Guid id, string? emoji) =>
        SendAsync(HttpMethod.Post, $"/v1/pager/react/{id}", key, new { emoji });

    [Fact]
    public async Task Tapback_ShowsOnTheMessage_TellsItsSender_AndComesOff()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");

        Assert.Equal(HttpStatusCode.NoContent, (await ReactAsync(person.Key, id, "\u2753\uFE0F")).StatusCode);
        var reaction = Assert.Single(Message(await MessagesAsync(sender.Key), id)!["reactions"]!.AsArray());
        Assert.Equal("❓", reaction!["emoji"]!.GetValue<string>());
        Assert.Equal(person.Id, reaction["person"]!.GetValue<Guid>());
        var (_, push, _) = Assert.Single(_apns.Pages, p => p.Page.Kind == PageKind.Reaction);
        Assert.Single(_apns.Pages, p => p.Token == sender.Token && p.Page.Kind == PageKind.Reaction);
        Assert.Equal("❓", push.Emoji);
        Assert.True(push.Loud);
        Assert.Equal(id, push.About);
        Assert.Equal(OpenPageRole.Sender, push.OnOpenPage);

        Assert.Equal(HttpStatusCode.NoContent, (await ReactAsync(person.Key, id, null)).StatusCode);
        Assert.Empty(Message(await MessagesAsync(sender.Key), id)!["reactions"]!.AsArray());
        Assert.Single(_apns.Pages, p => p.Page.Kind == PageKind.Reaction);
    }

    /// Fork: 👍 or 👎 from the person a page went to answers it: it is done, by them, and its sender gets
    /// a Done with the answer. From its sender it is only a tapback.
    [Fact]
    public async Task Answer_FromThePersonItWentTo_IsDoneWithIt()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "feel low?");
        Assert.Equal(HttpStatusCode.NoContent, (await ReactAsync(person.Key, id, "👍")).StatusCode);
        var (_, done, _) = Assert.Single(_apns.Pages, p => p.Token == sender.Token && p.Page.Kind == PageKind.Done);
        Assert.Equal("👍", done.Emoji);
        Assert.Equal(id, done.About);
        Assert.Equal(person.Id, Message(await MessagesAsync(sender.Key), id)!["doneBy"]!.GetValue<Guid>());

        var other = await PageAsync(sender.Key, person.Id.ToString(), "Running hard?");
        Assert.Equal(HttpStatusCode.NoContent, (await ReactAsync(sender.Key, other, "👎")).StatusCode);
        Assert.Null(Message(await MessagesAsync(sender.Key), other)!["doneBy"]);
        Assert.Single(_apns.Pages, p => p.Token == person.Token && p.Page.Kind == PageKind.Reaction);
    }

    [Fact]
    public async Task Tapback_OnOnesOwn_TellsWhomItWentTo()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");

        Assert.Equal(HttpStatusCode.NoContent, (await ReactAsync(sender.Key, id, "❓")).StatusCode);
        var (_, nudge, _) = Assert.Single(_apns.Pages, p => p.Token == person.Token && p.Page.Kind == PageKind.Reaction);
        Assert.Equal(OpenPageRole.Recipient, nudge.OnOpenPage);
        Assert.DoesNotContain(_apns.Pages, p => p.Token == sender.Token && p.Page.Kind == PageKind.Reaction);
    }

    [Fact]
    public async Task Tapback_IsRefused_ForAnotherEmoji_OrAMessageNotSeen()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var other = await PersonAsync("Grandma");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");

        Assert.Equal(HttpStatusCode.BadRequest, (await ReactAsync(person.Key, id, "🍕")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ReactAsync(person.Key, id, "❤️")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ReactAsync(other.Key, id, "❓")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ReactAsync(person.Key, Guid.NewGuid(), "❓")).StatusCode);
        Assert.DoesNotContain(_apns.Pages, p => p.Page.Kind == PageKind.Reaction);
    }

    /// Fork: the sender closes their own open page with Done, as from the ✅ Done on a reply's alert:
    /// the people it went to get its update in place of its alert, and no one gets a Done.
    [Fact]
    public async Task Done_BySender_ClosesItsOwnPage()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");

        var done = await BodyAsync(await DoneAsync(sender.Key, id));
        Assert.False(done["already"]!.GetValue<bool>());
        Assert.Equal(sender.Id, done["doneBy"]!.GetValue<Guid>());
        var (_, update, _) = Assert.Single(_apns.Pages, p => p.Token == person.Token && p.Page.Kind == PageKind.Update);
        Assert.Equal(id, update.PageId);
        Assert.Equal(sender.Id, update.DoneBy);
        Assert.DoesNotContain(_apns.Pages, p => p.Page.Kind == PageKind.Done);
        Assert.True((await BodyAsync(await DoneAsync(sender.Key, id)))["already"]!.GetValue<bool>());
    }

    /// Fork: a reply about a page still open says who gets it, as the page has them, for its alert's
    /// buttons: its sender can close it, the person it went to can mark it done; once done, neither.
    [Fact]
    public async Task Reply_AboutAnOpenPage_SaysWhoGetsIt()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");

        var question = await PageAsync(person.Key, sender.Id.ToString(), "which one?", id);
        Assert.Equal(OpenPageRole.Sender, Assert.Single(_apns.Pages, p => p.Page.PageId == question).Page.OnOpenPage);
        var answer = await PageAsync(sender.Key, person.Id.ToString(), "the blue one", question);
        Assert.Equal(OpenPageRole.Recipient, Assert.Single(_apns.Pages, p => p.Page.PageId == answer).Page.OnOpenPage);

        Assert.Equal(HttpStatusCode.OK, (await DoneAsync(person.Key, id)).StatusCode);
        var late = await PageAsync(person.Key, sender.Id.ToString(), "took it", id);
        Assert.Equal(OpenPageRole.None, Assert.Single(_apns.Pages, p => p.Page.PageId == late).Page.OnOpenPage);
    }

    [Fact]
    public async Task Reply_ToAPageThatIsGone_StillGoes()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var replyId = await PageAsync(person.Key, sender.Id.ToString(), "On it", Guid.NewGuid());

        var (_, reply, _) = Assert.Single(_apns.Pages, p => p.Token == sender.Token);
        Assert.Equal(PageKind.Reply, reply.Kind);
        Assert.Null(reply.About);
        Assert.True(Message(await MessagesAsync(sender.Key), replyId)!["reply"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Done_IsRefused_ForAnotherPersonsPage_AndForAPageUnknownOrADayOld()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var other = await PersonAsync("Grandma");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");

        Assert.Equal(HttpStatusCode.Forbidden, (await DoneAsync(other.Key, id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await DoneAsync(person.Key, Guid.NewGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await SendAsync(HttpMethod.Post, "/v1/pager/done/not-a-page", person.Key)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsync($"/v1/pager/done/{id}", null, Ct)).StatusCode);
        Assert.DoesNotContain(_apns.Pages, p => p.Page.Kind is PageKind.Done or PageKind.Update && p.Page.About == id);

        _time.Advance(HubEngine.MessageLifetime);
        Assert.Equal(HttpStatusCode.NotFound, (await DoneAsync(person.Key, id)).StatusCode);
        Assert.Null(Message(await MessagesAsync(sender.Key), id));
    }

    [Fact]
    public async Task Cancel_UpdatesThePersonsAlert_InThePagesPlace()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");
        _time.Advance(TimeSpan.FromMinutes(1));

        var canceled = await BodyAsync(await CancelAsync(sender.Key, id));
        Assert.True(canceled["canceled"]!.GetValue<bool>());
        Assert.False(canceled["already"]!.GetValue<bool>());
        Assert.Equal(_time.GetUtcNow().ToUnixTimeSeconds(), canceled["canceledAt"]!.GetValue<long>());

        var (_, cancel, _) = Assert.Single(_apns.Pages, p => p.Token == person.Token && p.Page.Kind == PageKind.Cancel);
        Assert.Equal(id, cancel.PageId);
        Assert.Equal(sender.Id, cancel.FromId);
        Assert.Equal("take 1 tab", cancel.Text);
        Assert.DoesNotContain(_apns.Pages, p => p.Token == sender.Token);

        var message = Message(await MessagesAsync(person.Key), id);
        Assert.NotNull(message);
        Assert.Equal(_time.GetUtcNow().ToUnixTimeSeconds(), message["canceledAt"]!.GetValue<long>());

        // Canceled, it can be neither done nor canceled again.
        var done = await BodyAsync(await DoneAsync(person.Key, id));
        Assert.True(done["canceled"]!.GetValue<bool>());
        Assert.DoesNotContain(_apns.Pages, p => p.Page.Kind == PageKind.Done && p.Page.About == id);
        var again = await BodyAsync(await CancelAsync(sender.Key, id));
        Assert.True(again["already"]!.GetValue<bool>());
        Assert.Single(_apns.Pages, p => p.Token == person.Token && p.Page.Kind == PageKind.Cancel);
    }

    [Fact]
    public async Task Cancel_IsTheSendersAlone_AndNotOnceThePageIsDone()
    {
        var sender = await PersonAsync("Dad");
        var person = await PersonAsync("User");
        var other = await PersonAsync("Grandma");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");

        Assert.Equal(HttpStatusCode.Forbidden, (await CancelAsync(person.Key, id)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await CancelAsync(other.Key, id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await CancelAsync(sender.Key, Guid.NewGuid())).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await DoneAsync(person.Key, id)).StatusCode);
        var late = await BodyAsync(await CancelAsync(sender.Key, id));
        Assert.False(late["canceled"]!.GetValue<bool>());
        Assert.Equal("User", late["doneByName"]!.GetValue<string>());
        Assert.DoesNotContain(_apns.Pages, p => p.Page.Kind == PageKind.Cancel);
    }

    [Fact]
    public async Task Cancel_OfAPageToEveryone_ReachesEveryoneItWentTo()
    {
        var sender = await PersonAsync("Mom");
        var first = await PersonAsync("Dad");
        var second = await PersonAsync("User");
        var id = await PageAsync(sender.Key, "all", "Who can get User?");

        Assert.True((await BodyAsync(await CancelAsync(sender.Key, id)))["canceled"]!.GetValue<bool>());
        Assert.Single(_apns.Pages, p => p.Token == first.Token && p.Page.Kind == PageKind.Cancel);
        var (_, cancel, _) = Assert.Single(_apns.Pages, p => p.Token == second.Token && p.Page.Kind == PageKind.Cancel);
        Assert.True(cancel.ToAll);
        Assert.DoesNotContain(_apns.Pages, p => p.Token == sender.Token);
    }

    [Fact]
    public async Task PagesAndDones_NameEachPersonByTheirPhonesNameBeforeThePossessive()
    {
        var sender = await PersonAsync("Dad’s iPhone 17 Pro");
        var person = await PersonAsync("User's iPhone");
        var id = await PageAsync(sender.Key, person.Id.ToString(), "take 1 tab");
        Assert.Equal("Dad", _apns.Pages[^1].Page.FromName);
        Assert.Equal("Dad", Message(await MessagesAsync(person.Key), id)!["fromName"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.OK, (await DoneAsync(person.Key, id)).StatusCode);
        var (_, done, _) = Assert.Single(_apns.Pages, p => p.Token == sender.Token && p.Page.Kind == PageKind.Done);
        Assert.Equal("User", done.FromName);
    }
}
