using System.Globalization;
using System.Text.Json.Nodes;
using LFHub.Db;
using LFHub.Engine;

namespace LFHub.Api;

/// <summary>Fork: GET /v1/device/widgettoken: the device's widget token.</summary>
public sealed record WidgetTokenResponse(string Token);

/// <summary>Fork: PUT /v1/device/name: the name a device gives itself.</summary>
public sealed record DeviceNameRequest(string? Name);

/// <summary>
/// Fork: POST /v1/pager/page: "all", or the id of the person to page, and a short message to go with
/// the page, if any (<see cref="LFHub.Apns.PageAlertText"/>). With <c>About</c>, the page it answers,
/// it is a reply, to one person. <c>Presses</c>: how long the device's Pager presses since its last page
/// lasted, for the log (<see cref="HubApi.PagerPresses"/>). <c>Window</c>: seconds the page is open
/// for, from its preset; <c>UntilTaken</c>: open until someone takes it instead, as "I need help".
/// </summary>
public sealed record PageRequest(string? To, string? Text = null, Guid? About = null, string? Presses = null,
    int? Window = null, bool? UntilTaken = null);

/// <summary>Fork: POST /v1/pager/done/{id}: who marked the page done, and when (Unix seconds).</summary>
/// <param name="Already">Someone had marked it done before this asked.</param>
/// <param name="Canceled">Its sender had canceled it, so it is not done.</param>
/// <param name="Ended">Why it is no longer open, when a newer page replaced it ("replaced") or its window ended ("expired").</param>
public sealed record PageDoneResponse(bool Already, Guid? DoneBy, string? DoneByName, long? DoneAt,
    bool Canceled = false, string? Ended = null);

/// <summary>
/// Fork: POST /v1/pager/cancel/{id}: whether the page is canceled, and when (Unix seconds); else who
/// had marked it done.
/// </summary>
/// <param name="Already">It was canceled before this asked.</param>
public sealed record PageCancelResponse(bool Canceled, bool Already, long? CanceledAt, string? DoneByName);

/// <summary>
/// Fork: a page or reply of the last day, in GET /v1/pager/messages. Times are Unix seconds.
/// </summary>
/// <param name="To">The person it went to; null for everyone.</param>
/// <param name="About">The page a reply answers.</param>
/// <param name="VoiceSeconds">The length of its voice message; null for none.</param>
/// <param name="CanceledAt">When its sender canceled it.</param>
/// <param name="Receipts">How it went for each person it went to.</param>
/// <param name="ExpiresAt">When its window ends; null for none.</param>
/// <param name="UntilTaken">An ask open until someone takes it.</param>
/// <param name="ReplacedBy">The newer page that replaced it.</param>
/// <param name="ExpiredAt">When the hub found its window over, with no one marking it done.</param>
public sealed record PagerMessageEntry(Guid Id, Guid From, string FromName, Guid? To, Guid? About, bool Reply,
    string? Text, int? VoiceSeconds, long At, Guid? DoneBy, string? DoneByName, long? DoneAt, long? CanceledAt,
    IEnumerable<PagerReceiptEntry>? Receipts = null, IEnumerable<PagerReactionEntry>? Reactions = null,
    long? ExpiresAt = null, bool UntilTaken = false, Guid? ReplacedBy = null, long? ReplacedAt = null,
    long? ExpiredAt = null);

/// <summary>Fork: a person's tapback on a page or reply, and when (Unix seconds).</summary>
public sealed record PagerReactionEntry(Guid Person, string Name, string Emoji, long At);

/// <summary>Fork: POST /v1/pager/react/{id}: a tapback, one of Messages' six; null takes the person's off.</summary>
public sealed record PagerReactRequest(string? Emoji);

/// <summary>
/// Fork: how a page or reply went for one person it went to: when one of their devices got it, and when
/// they read it. Unix seconds; null until then.
/// </summary>
public sealed record PagerReceiptEntry(Guid Person, string Name, long? DeliveredAt, long? ReadAt);

/// <summary>Fork: GET /v1/pager/changes: the patient's last change to Pager.</summary>
public sealed record PagerChangeResponse(long Change);

/// <summary>
/// Fork: POST /v1/pager/read: pages and replies to the device's person that they read, and how they read
/// them (HubEngine.ReadVia), for the log; no "via" from older apps. POST /v1/pager/cleared takes the
/// same body, without "via": the pages' alerts the person cleared there unopened.
/// </summary>
public sealed record PagerReadRequest(IReadOnlyList<Guid>? Ids, string? Via = null);

/// <summary>Fork: a Mac of the patient's, in GET /v1/devices/macs: the person who claimed it, if anyone.</summary>
/// <param name="ClaimedBy">The phone of the person who claimed it; null while no one has.</param>
/// <param name="ClaimedByName">Their name on Pager ("Dad").</param>
public sealed record MacEntry(Guid Id, Guid? ClaimedBy, string? ClaimedByName);

public sealed record MacListResponse(IEnumerable<MacEntry> Macs);

/// <summary>Fork: GET /v1/users: the patient's users, each with their devices, and the devices no user has.</summary>
public sealed record UsersResponse(Guid? Me, IEnumerable<UserEntry> Users, IEnumerable<UserDeviceEntry> Others);

/// <summary>Fork: a user, by their phone's id, and their devices: their phone, watch and Macs.</summary>
/// <param name="Photo">When they set their photo, Unix seconds, which GET /v1/users/{id}/photo gives; null for none.</param>
/// <param name="SenderName">The name their phone sends remote commands under; null for none.</param>
public sealed record UserEntry(Guid Id, string Name, bool Me, IEnumerable<UserDeviceEntry> Devices,
    long? Photo = null, string? SenderName = null);

/// <summary>Fork: a device of a user, or of no one: "phone", "watch" or "mac".</summary>
public sealed record UserDeviceEntry(Guid Id, string Kind);

/// <summary>Fork: PUT /v1/users/{id}/name: the user's name; empty goes back to the one from their phone.</summary>
public sealed record UserNameRequest(string? Name);

/// <summary>Fork: GET /v1/pager/messages: the person who asked, and their pages and replies of the last day.</summary>
/// <param name="Change">Pager's last change as these were read, for ?since= on the next request.</param>
public sealed record PagerMessagesResponse(Guid? Me, IEnumerable<PagerMessageEntry> Messages, long? Change = null);

/// <summary>Fork: how a page went: the people it reached of those it went to.</summary>
public sealed record PageResponse(int Reached, int People, DateTime At);

/// <summary>Fork: a person Pager can page: one of the patient's phones.</summary>
/// <param name="Me">The person who asked.</param>
/// <param name="HasWatch">Pages go to the person's watch.</param>
public sealed record PagerPersonEntry(Guid Id, string Name, bool Me, bool HasWatch);

public sealed record PagerPeopleResponse(IEnumerable<PagerPersonEntry> People);

/// <summary>Fork: POST /v1/readings/deleted: the time of the reading the phone deleted from Nightscout, Unix seconds.</summary>
public sealed record ReadingDeletedRequest(double? At);

public static partial class HubApi
{
    /// <summary>
    /// Fork: after a phone's client settings upload, the registrations the watch it links left behind
    /// (HubEngine.StaleWatchesOf) are removed, as an admin would remove them from Other Devices.
    /// </summary>
    private static async Task DropStaleWatchesAsync(HubStore store, HubEngine engine, Device device, DateTime now,
        ILogger log)
    {
        var devices = await store.DevicesForPatientAsync(device.PatientId);
        if (devices.FirstOrDefault(d => d.Id == device.Id) is not { } phone) return;
        var removed = 0;
        foreach (var id in HubEngine.StaleWatchesOf(phone, devices, now))
        {
            if (!await store.DeletePatientDeviceAsync(device.PatientId, id)) continue;
            log.LogInformation("Device {Device} removed: a left-over registration of the watch {Phone} links", id,
                device.Id);
            removed++;
        }
        if (removed > 0) engine.Reload();
    }

    /// <summary>
    /// Fork: the rest of POST /v1/device/alarm/{id}/handled, for a phone and its watch
    /// (<see cref="HubEngine.LinkedAlarmHandledAsync"/>). The watch adds <c>action=snooze</c> for its
    /// Snooze button, <c>units</c> for one of a length of its own, in the alarm's snooze unit, and
    /// <c>at</c>, the Unix time it was tapped.
    /// </summary>
    private static Task LinkedHandledAsync(HttpContext ctx, HubEngine engine, Device device, Guid alarmId)
    {
        var query = ctx.Request.Query;
        var snooze = string.Equals(query["action"].ToString(), "snooze", StringComparison.Ordinal);
        DateTime? at = null;
        if (long.TryParse(query["at"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds is > 0 and <= (long)MaxUnixSeconds)
            at = DateTime.UnixEpoch.AddSeconds(seconds);
        int? units = int.TryParse(query["units"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture,
            out var count) && count is > 0 and <= 100_000 ? count : null;
        return engine.LinkedAlarmHandledAsync(device, alarmId, snooze, at, units, CancellationToken.None);
    }

    /// <summary>
    /// Fork: PUT /v1/device/apns without a key: another device's key for the same team and app
    /// (<see cref="HubStore.SetSharedApnsAsync"/>), or for an app inside another, such as the watch app,
    /// the key of the app it is in (<see cref="HubStore.SetSharedAppApnsAsync"/>), or for the app on a
    /// Mac under its own bundle id ("maccatalyst." and the iPhone app's), the iPhone app's.
    /// </summary>
    private static async Task<bool> SharedApnsAsync(HubStore store, Guid deviceId, ApnsRequest req) =>
        await store.SetSharedApnsAsync(deviceId, req.Token.Trim(), req.Environment, req.BundleId.Trim(),
            req.TeamId.Trim())
        || await store.SetSharedAppApnsAsync(deviceId, req.Token.Trim(), req.Environment, req.BundleId.Trim(),
            req.TeamId.Trim());

    /// <summary>
    /// Fork: a phone of any role invites its own watch. The code joins one new device as a member at
    /// POST /v1/join/watch, within ten minutes, and cannot take over or copy a device, so it gives no
    /// more than a member has. It is kept in memory only (<see cref="HubEngine.NewWatchInvite"/>).
    /// </summary>
    private static void MapFork(RouteGroupBuilder v1, TimeProvider time, SlidingWindowLimiter<string> claims,
        SlidingWindowLimiter<string> allClaims)
    {
        // A few watch invites a minute per phone.
        var watchInvites = new SlidingWindowLimiter<Guid>(6, TimeSpan.FromMinutes(1), time);

        v1.MapPost("/device/watch-invite", async (HttpContext ctx, HubStore store, HubEngine engine,
            ILogger<HubEngine> log) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!watchInvites.TryTake(device.Id)) return TooManyRequests(ctx, "too many watch invites");
            var code = InviteCode();
            var expiresAt = engine.NewWatchInvite(device, code);
            log.LogInformation("Watch invite created by {Device}, valid until {Expires:u}", device.Id, expiresAt);
            return Results.Ok(new InviteResponse(code, expiresAt));
        });

        v1.MapPost("/join/watch", async (JoinRequest req, HttpContext ctx, HubStore store, HubEngine engine,
            ILogger<HubEngine> log) =>
        {
            if (!claims.TryTake(ClientAddress.Of(ctx)) || !allClaims.TryTake("claim"))
                return TooManyRequests(ctx, "too many claim attempts");
            if (req.Replace is not null || req.CopyFrom is not null)
                return Results.Problem("a watch invite joins a new device only", statusCode: 400);
            if (engine.TakeWatchInvite(req.Code ?? "") is not { } invite
                || await store.DeviceAsync(invite.PhoneId) is not { } phone || phone.PatientId != invite.PatientId)
            {
                log.LogWarning("Watch join refused: unknown, used or expired invite");
                return Results.Problem("unknown, used or expired invite", statusCode: 403);
            }
            log.LogInformation("A watch joins with the invite of {Device}", phone.Id);
            return await JoinAsync(store, engine, log, invite.PatientId, req.DeviceName, null, null, Roles.Member);
        });

        // A device names itself, as a watch does once it knows whose it is ("Dad's Apple Watch
        // Ultra 3"): one to 64 characters, trimmed, as at joining.
        v1.MapPut("/device/name", async (DeviceNameRequest req, HttpContext ctx, HubStore store, HubEngine engine,
            ILogger<HubEngine> log) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(req.Name))
                return Results.Problem("name: one to 64 characters", statusCode: 400);
            var name = Clean(req.Name, "Device");
            if (name != device.Name)
            {
                await store.RenameDeviceAsync(device.Id, name);
                log.LogInformation("Device {Device} renamed itself", device.Id);
                engine.PeopleChanged(device.PatientId);
            }
            return Results.NoContent();
        });

        MapPager(v1, time);
        MapReadings(v1, time);
    }

    /// Fork: how far ahead of the hub's clock a deleted reading's time may be, for a phone's clock that runs fast.
    private static readonly TimeSpan DeletedReadingSkew = TimeSpan.FromMinutes(1);

    /// Fork: how old a deleted reading may be: the readings the hub holds go back no further.
    private static readonly TimeSpan DeletedReadingMaxAge = TimeSpan.FromDays(2);

    /// <summary>
    /// Fork: POST /v1/readings/deleted: the phone deleted a bogus reading from Nightscout with its own
    /// Nightscout token. The hub checks with its own read that Nightscout no longer has it, then drops it
    /// from every source, Dexcom Share's copy too, and checks the patient at once
    /// (<c>HubEngine.ReadingDeletedAsync</c>). A device without Nightscout access cannot hide a real reading:
    /// while Nightscout still has one at that time, nothing is dropped.
    /// </summary>
    private static void MapReadings(RouteGroupBuilder v1, TimeProvider time)
    {
        var deletions = new SlidingWindowLimiter<Guid>(30, TimeSpan.FromMinutes(1), time);

        v1.MapPost("/readings/deleted", async (ReadingDeletedRequest req, HttpContext ctx, HubStore store,
            HubEngine engine, CancellationToken ct) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!deletions.TryTake(device.Id)) return TooManyRequests(ctx, "too many requests");
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            if (req.At is not { } at || !double.IsFinite(at) || at > now + DeletedReadingSkew.TotalSeconds
                || at < now - DeletedReadingMaxAge.TotalSeconds)
                return Results.Problem("at: the reading's time in Unix seconds, within the last two days",
                    statusCode: 400);
            return await engine.ReadingDeletedAsync(device, at, ct) switch
            {
                HubEngine.ReadingDeleteOutcome.Dropped => Results.NoContent(),
                HubEngine.ReadingDeleteOutcome.StillInNightscout =>
                    Results.Problem("Nightscout still has a reading at that time", statusCode: 409),
                HubEngine.ReadingDeleteOutcome.NoNightscout =>
                    Results.Problem("the patient has no Nightscout to delete readings from", statusCode: 409),
                HubEngine.ReadingDeleteOutcome.ReadingNotFollowed =>
                    Results.Problem("LF Hub is not following the patient's data now", statusCode: 409),
                _ => Results.Problem("Nightscout could not be read to check the reading is gone", statusCode: 502),
            };
        });
    }

    /// <summary>
    /// Fork: Pager, for any device of any role. GET /v1/pager/people lists the people a page can go
    /// to; POST /v1/pager/page pages one of them, or with "all", everyone but the sender
    /// (<c>HubEngine.PageAsync</c>). POST /v1/pager/voice does the same with a voice clip, which the
    /// people paged fetch at GET /v1/pager/voice/{id} with the token their page carries. POST
    /// /v1/pager/done/{id} marks a page done (<c>HubEngine.PageDoneAsync</c>), POST /v1/pager/cancel/{id}
    /// cancels one (<c>HubEngine.PageCancelAsync</c>); GET /v1/pager/messages
    /// lists the pages and replies of the last day that concern the device's person, and GET
    /// /v1/pager/messages/{id}/voice gives one's voice clip, for the chat to play.
    /// </summary>
    private static void MapPager(RouteGroupBuilder v1, TimeProvider time)
    {
        MapMacs(v1, time);
        MapUsers(v1, time);
        MapMeals(v1, time);

        // A page takes a deliberate press of Pager's button: a few a minute per device is plenty.
        // Pages with and without a voice clip count together.
        var pages = new SlidingWindowLimiter<Guid>(6, TimeSpan.FromMinutes(1), time);
        // Voice clip fetches, per caller and across the hub. The token is the credential, so these
        // take no device key: a family's devices fetch a few a minute.
        var clipFetches = new SlidingWindowLimiter<string>(60, TimeSpan.FromMinutes(1), time);
        var allClipFetches = new SlidingWindowLimiter<string>(600, TimeSpan.FromMinutes(1), time);
        // Marking pages done, and reading the conversations, which Pager does as it opens.
        var dones = new SlidingWindowLimiter<Guid>(20, TimeSpan.FromMinutes(1), time);
        var conversations = new SlidingWindowLimiter<Guid>(60, TimeSpan.FromMinutes(1), time);
        // Pages marked read, as alerts open and conversations show them.
        var reads = new SlidingWindowLimiter<Guid>(60, TimeSpan.FromMinutes(1), time);
        // Tapbacks, put on and taken off.
        var reactions = new SlidingWindowLimiter<Guid>(30, TimeSpan.FromMinutes(1), time);
        // Voice clips played in the chat, each fetched once and kept on the device.
        var chatClips = new SlidingWindowLimiter<Guid>(60, TimeSpan.FromMinutes(1), time);

        v1.MapGet("/pager/people", async (HttpContext ctx, HubStore store, HubEngine engine) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var people = await engine.PagerPeopleAsync(device);
            return Results.Ok(new PagerPeopleResponse(
                people.Select(p => new PagerPersonEntry(p.Id, p.Name, p.Me, p.HasWatch)).ToList()));
        });

        v1.MapPost("/pager/page", async (PageRequest req, HttpContext ctx, HubStore store, HubEngine engine,
            ILogger<HubEngine> log) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            LogPresses(log, device.Id, req.Presses);
            if (!pages.TryTake(device.Id)) return TooManyRequests(ctx, "too many pages");
            if (!TryPageTarget(req.To, out var to)) return BadPageTarget();
            if (!LFHub.Apns.PageAlertText.TryClean(req.Text, out var text)) return BadPageText();
            // A reply goes to one person; to everyone only when it answers a page to everyone, as a
            // nudge on it does, so a page between two people stays between them.
            if (req.About is { } about && to is null && !await AnswersEveryoneAsync(store, device.PatientId, about))
                return Results.Problem("to: a reply goes to one person, but for a page to everyone", statusCode: 400);
            var outcome = await engine.PageAsync(device, to, null, text, req.About, PageLifeOf(req.Window, req.UntilTaken),
                CancellationToken.None);
            if (outcome.Unclaimed) return UnclaimedMac();
            if (!outcome.Known) return Results.Problem("unknown person", statusCode: 404);
            return Results.Ok(new PageResponse(outcome.Reached, outcome.People, outcome.At));
        });

        // A page with a voice clip, in one request: ?to= as for /pager/page, ?ms= the clip's length,
        // ?text= a message, if any, ?presses= as for /pager/page, and the clip itself as the body.
        v1.MapPost("/pager/voice", async (HttpContext ctx, HubStore store, HubEngine engine,
            ILogger<HubEngine> log) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            LogPresses(log, device.Id, ctx.Request.Query["presses"].ToString());
            if (!pages.TryTake(device.Id)) return TooManyRequests(ctx, "too many pages");
            if (!TryPageTarget(ctx.Request.Query["to"].ToString(), out var to)) return BadPageTarget();
            if (!LFHub.Apns.PageAlertText.TryClean(ctx.Request.Query["text"].ToString(), out var text))
                return BadPageText();
            if (await ReadVoiceClipAsync(ctx.Request, ctx.RequestAborted) is not { } audio)
            {
                return Results.Problem(
                    $"the body: an AAC clip in an MP4 container, of at most {MaxVoiceClipBytes / 1024} KB",
                    statusCode: 400);
            }
            var clip = new HubEngine.VoiceClip(audio, VoiceClipMs(ctx.Request.Query["ms"].ToString()));
            var life = PageLifeOf(
                int.TryParse(ctx.Request.Query["window"].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out var window) ? window : null,
                ctx.Request.Query["untilTaken"].ToString() == "true");
            var outcome = await engine.PageAsync(device, to, clip, text, null, life, CancellationToken.None);
            if (outcome.Unclaimed) return UnclaimedMac();
            if (!outcome.Known) return Results.Problem("unknown person", statusCode: 404);
            return Results.Ok(new PageResponse(outcome.Reached, outcome.People, outcome.At));
        });

        v1.MapPost("/pager/done/{id}", async (string id, HttpContext ctx, HubStore store, HubEngine engine) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!dones.TryTake(device.Id)) return TooManyRequests(ctx, "too many pages marked done");
            if (!Guid.TryParse(id, out var pageId)) return Results.Problem("unknown page", statusCode: 404);
            var result = await engine.PageDoneAsync(device, pageId, CancellationToken.None);
            var page = result.Message;
            return result.Outcome switch
            {
                HubEngine.DoneOutcome.Unknown => Results.Problem("unknown page, or more than a day old",
                    statusCode: 404),
                HubEngine.DoneOutcome.NotYours => Results.Problem("not a page to you", statusCode: 403),
                HubEngine.DoneOutcome.Canceled => Results.Ok(new PageDoneResponse(false, null, null, null, true)),
                HubEngine.DoneOutcome.Ended => Results.Ok(new PageDoneResponse(false, null, null, null, false,
                    page?.ReplacedBy is not null ? "replaced" : "expired")),
                _ => Results.Ok(new PageDoneResponse(result.Outcome == HubEngine.DoneOutcome.AlreadyDone,
                    page?.DoneBy, page?.DoneByName, UnixSeconds(page?.DoneAt))),
            };
        });

        // A tapback on a page or reply the device's person can see, as in Messages; {"emoji": null}
        // takes theirs off.
        v1.MapPost("/pager/react/{id}", async (string id, PagerReactRequest req, HttpContext ctx, HubStore store,
            HubEngine engine) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!reactions.TryTake(device.Id)) return TooManyRequests(ctx, "too many tapbacks");
            if (!Guid.TryParse(id, out var pageId)) return Results.Problem("unknown message", statusCode: 404);
            string? emoji = null;
            if (req.Emoji is { } raw && (emoji = HubEngine.Tapback(raw)) is null)
                return Results.Problem("emoji: not a tapback", statusCode: 400);
            return await engine.ReactAsync(device, pageId, emoji, CancellationToken.None) switch
            {
                HubEngine.ReactOutcome.Unknown => Results.Problem("unknown message, or more than a day old",
                    statusCode: 404),
                HubEngine.ReactOutcome.NotYours => Results.Problem("not a message you can see", statusCode: 403),
                _ => Results.NoContent(),
            };
        });

        v1.MapPost("/pager/cancel/{id}", async (string id, HttpContext ctx, HubStore store, HubEngine engine) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!dones.TryTake(device.Id)) return TooManyRequests(ctx, "too many pages canceled");
            if (!Guid.TryParse(id, out var pageId)) return Results.Problem("unknown page", statusCode: 404);
            var result = await engine.PageCancelAsync(device, pageId, CancellationToken.None);
            var page = result.Message;
            return result.Outcome switch
            {
                HubEngine.CancelOutcome.Unknown => Results.Problem("unknown page, or more than a day old",
                    statusCode: 404),
                HubEngine.CancelOutcome.NotYours => Results.Problem("not a page you sent", statusCode: 403),
                HubEngine.CancelOutcome.AlreadyDone => Results.Ok(new PageCancelResponse(false, false, null,
                    page?.DoneByName)),
                _ => Results.Ok(new PageCancelResponse(true, result.Outcome == HubEngine.CancelOutcome.AlreadyCanceled,
                    UnixSeconds(page?.CanceledAt), null)),
            };
        });

        // With ?since= the change an earlier answer gave, and ?wait= seconds (at most 25), it holds the
        // request until Pager changes and answers 304 if it doesn't: an open chat on a device without
        // the live bundle, as the watch, follows Pager this way, in one request per change.
        v1.MapGet("/pager/messages", async (HttpContext ctx, HubStore store, HubEngine engine, long? since, int? wait,
            CancellationToken ct) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!conversations.TryTake(device.Id)) return TooManyRequests(ctx, "too many requests");
            if (since is { } known && wait is > 0 && !await WaitForPagerAsync(engine, device.PatientId, known, wait.Value, ct))
                return Results.StatusCode(304);
            // Read before the conversation, so a change while it is read shows on the next request.
            var change = engine.PagerChange(device.PatientId);
            var conversation = await engine.PagerConversationAsync(device);
            var receipts = (conversation.Receipts ?? []).ToLookup(r => r.PageId);
            var tapbacks = (conversation.Reactions ?? []).ToLookup(r => r.PageId);
            return Results.Ok(new PagerMessagesResponse(conversation.Me, conversation.Messages.Select(m =>
                new PagerMessageEntry(m.Id, m.FromId, m.FromName, m.To, m.About, m.Reply, m.Text,
                    m.VoiceMs is { } ms ? Math.Max(1, (int)Math.Round(ms / 1000.0, MidpointRounding.AwayFromZero)) : null,
                    UnixSeconds(m.SentAt) ?? 0, m.DoneBy, m.DoneByName, UnixSeconds(m.DoneAt),
                    UnixSeconds(m.CanceledAt),
                    receipts[m.Id].Select(r => new PagerReceiptEntry(r.PersonId, r.PersonName,
                        UnixSeconds(r.DeliveredAt), UnixSeconds(r.ReadAt))).ToList(),
                    tapbacks[m.Id].Select(r => new PagerReactionEntry(r.PersonId, r.PersonName, r.Emoji,
                        UnixSeconds(r.At) ?? 0)).ToList(),
                    UnixSeconds(m.ExpiresAt), m.UntilTaken, m.ReplacedBy, UnixSeconds(m.ReplacedAt),
                    UnixSeconds(m.ExpiredAt))).ToList(), change));
        });

        // Waits, up to `wait` seconds (at most 25), until Pager changes for the patient: a page, reply,
        // Done, cancel, delivery or read, or a user's name or photo; then answers with the change. An
        // open chat on a device without the live bundle, as the watch, follows Pager this way: it reads
        // the conversations again on each change, rather than every few seconds.
        v1.MapGet("/pager/changes", async (HttpContext ctx, HubStore store, HubEngine engine, long? since, int? wait,
            CancellationToken ct) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var patient = device.PatientId;
            if (since is { } known && wait is > 0) await WaitForPagerAsync(engine, patient, known, wait.Value, ct);
            return Results.Ok(new PagerChangeResponse(engine.PagerChange(patient)));
        });

        // The patient's bundle with only the parts that changed after ?since=, of the hub's copy ?epoch=
        // (another copy's, or none, gets every part, with "full" true): what /v1/patient/bundle gives,
        // so an open app's long poll takes a Pager change or a new reading without every other part
        // again. With ?wait= as well (at most 30 s) it holds the request until the bundle changes, and
        // answers 304 if it doesn't, as /v1/patient/bundle does.
        v1.MapGet("/patient/bundle/changes", async (HttpContext ctx, HubStore store, HubEngine engine, long? since,
            int? wait, string? epoch, CancellationToken ct) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var patient = device.PatientId;
            // An app long polls only while it is open on screen: its person's pages go to it then.
            if (wait is > 0) engine.NoteAppOpen(device.Id, true);
            if (since is { } known && known > 0 && epoch is not null && epoch == engine.BundleEpoch(patient)
                && known == engine.BundleVersion(patient))
            {
                if (wait is not > 0) return Results.StatusCode(304);
                var (versions, subscription) = engine.ListenForBundles(patient);
                using (subscription)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(Math.Min(wait.Value, 30)));
                    try
                    {
                        while (engine.BundleVersion(patient) == known)
                            await versions.ReadAsync(timeout.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // The app let the request go, as it does leaving the screen: no longer open.
                        if (ct.IsCancellationRequested) engine.NoteAppOpen(device.Id, false);
                        return Results.StatusCode(304);
                    }
                }
            }
            return engine.BundleChanges(patient, since ?? 0, epoch) is { } bundle
                ? Results.Text(bundle.ToJsonString(), "application/json")
                : Results.Problem("the patient is not followed yet", statusCode: 503);
        });

        // A page's delivery receipt: the device that showed it posts back the token its push carried.
        // The token is the credential, since a notification service extension cannot read the device
        // key; it is never logged.
        v1.MapPost("/pager/receipt/{token}", async (string token, HttpContext ctx, HubEngine engine) =>
        {
            if (!clipFetches.TryTake(ClientAddress.Of(ctx)) || !allClipFetches.TryTake("clip"))
                return TooManyRequests(ctx, "too many receipts");
            if (!AlarmReceipts.IsWellFormed(token) || !await engine.PageDeliveredAsync(token))
                return Results.Problem("unknown or expired receipt", statusCode: 404);
            return Results.NoContent();
        });

        // Pages and replies to the device's person that they read: opened their alerts, or saw them
        // in the conversation.
        v1.MapPost("/pager/read", async (PagerReadRequest req, HttpContext ctx, HubStore store, HubEngine engine) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!reads.TryTake(device.Id)) return TooManyRequests(ctx, "too many requests");
            if (req.Ids is not { Count: > 0 and <= MaxReadIds } ids)
                return Results.Problem($"ids: one to {MaxReadIds} pages", statusCode: 400);
            await engine.PagerReadAsync(device, ids.Distinct().ToList(), req.Via);
            return Results.NoContent();
        });

        // Fork: pages' alerts the person cleared from the device's Notification Center unopened: not
        // read, but their updates and cancels leave the device be, so none adds an alert there.
        v1.MapPost("/pager/cleared", async (PagerReadRequest req, HttpContext ctx, HubStore store, HubEngine engine) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!reads.TryTake(device.Id)) return TooManyRequests(ctx, "too many requests");
            if (req.Ids is not { Count: > 0 and <= MaxReadIds } ids)
                return Results.Problem($"ids: one to {MaxReadIds} pages", statusCode: 400);
            engine.PagerCleared(device, ids.Distinct().ToList());
            return Results.NoContent();
        });

        // A voice clip, for a person its page went to. The token the page carried, in the
        // X-LFHub-Clip header, is the credential, since the watch's notification service extension
        // cannot read the device key. The token is never logged.
        v1.MapGet("/pager/voice/{id}", (string id, HttpContext ctx, HubEngine engine) =>
        {
            if (!clipFetches.TryTake(ClientAddress.Of(ctx)) || !allClipFetches.TryTake("clip"))
                return TooManyRequests(ctx, "too many voice clip requests");
            if (!Guid.TryParse(id, out var clipId)
                || !engine.TryGetVoiceClip(clipId, ctx.Request.Headers[VoiceClipTokenHeader].ToString(), out var audio))
                return Results.Problem("unknown or expired voice clip", statusCode: 404);
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Bytes(audio, VoiceClipContentType);
        });

        // A message's voice clip, for the chat: to a device whose person's conversation shows the
        // message, for its day (HubEngine.PagerVoiceAsync).
        v1.MapGet("/pager/messages/{id}/voice", async (string id, HttpContext ctx, HubStore store, HubEngine engine) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!chatClips.TryTake(device.Id)) return TooManyRequests(ctx, "too many voice clip requests");
            if (!Guid.TryParse(id, out var pageId) || await engine.PagerVoiceAsync(device, pageId) is not { } audio)
                return Results.Problem("no voice message there", statusCode: 404);
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Bytes(audio, VoiceClipContentType);
        });
    }

    /// Fork: the header that carries a voice clip's token (<c>lfPage.voice.token</c>).
    internal const string VoiceClipTokenHeader = "X-LFHub-Clip";

    /// Fork: a voice clip as the watch records it: AAC in an MP4 (M4A) container.
    private const string VoiceClipContentType = "audio/mp4";

    /// <summary>
    /// Fork: the largest voice clip the hub takes, some 60 s of AAC at 32 kbps. It stays under
    /// <see cref="MaxBodyBytes"/> (256 KB), the cap on every request body, which a clip must fit within.
    /// </summary>
    internal const int MaxVoiceClipBytes = 240 * 1024;

    /// The most pages one POST /v1/pager/read marks read.
    internal const int MaxReadIds = 200;

    /// Fork: the longest a voice clip may say it plays, in milliseconds.
    internal const int MaxVoiceClipMs = 60_000;

    /// <summary>
    /// Fork: whom a page goes to: "all", in any case, for everyone (null), else a person's id. False
    /// for anything else.
    /// </summary>
    private static bool TryPageTarget(string? text, out Guid? to)
    {
        to = null;
        if (string.Equals(text?.Trim(), "all", StringComparison.OrdinalIgnoreCase)) return true;
        if (!Guid.TryParse(text, out var id)) return false;
        to = id;
        return true;
    }

    /// Fork: a time as Unix seconds; null for none.
    private static long? UnixSeconds(DateTime? at) =>
        at is { } time ? new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)).ToUnixTimeSeconds() : null;

    /// <summary>Fork: the client setting an iPhone keeps its Live Activity card's look in, for its Mac.</summary>
    internal const string CardSettingKey = HubEngine.CardSettingKey;

    /// <summary>Fork: the header a BG widget sends its widget token in.</summary>
    internal const string WidgetTokenHeader = "X-LFHub-Widget";

    /// <summary>Fork: the most of a BG widget report the log keeps.</summary>
    private const int WidgetReportLimit = 2000;

    /// <summary>Fork: the header a device's meal token goes in (HubEngine.MealToken).</summary>
    internal const string MealTokenHeader = "X-LFHub-Meal";

    /// <summary>
    /// Fork: meal reminders shared between the patient's devices (HubEngine.MealSharing.Fork.cs).
    /// GET /v1/meals lists them as the calling device shows them; the bundle's "meals" part gives an
    /// open app the same without asking. GET /v1/device/mealtoken gives a device its meal token, with
    /// which PUT /v1/device/meals reports the reminders the device set, hid and rings its alarm for:
    /// the app's notification service extension does, since it cannot read the device key.
    /// </summary>
    private static void MapMeals(RouteGroupBuilder v1, TimeProvider time)
    {
        // A device's lists change a few times for each reminder.
        var reports = new SlidingWindowLimiter<Guid>(30, TimeSpan.FromMinutes(1), time);

        v1.MapGet("/meals", async (HttpContext ctx, HubStore store) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var devices = await store.DevicesForPatientAsync(device.PatientId);
            var meals = HubEngine.MealsFor(device, devices, time.GetUtcNow().UtcDateTime);
            return Results.Content(HubEngine.MealsPart(meals).ToJsonString(), "application/json");
        });

        v1.MapGet("/device/mealtoken", async (HttpContext ctx, HubStore store) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var key = ctx.Request.Headers.Authorization.ToString()["Bearer ".Length..].Trim();
            return Results.Ok(new WidgetTokenResponse(HubEngine.MealToken(device.Id, HubStore.KeyHashOf(key))));
        });

        // The three lists as the device has them now, in place of those the hub holds for it. The
        // token is the credential; it is never logged.
        v1.MapPut("/device/meals", async (JsonObject lists, HttpContext ctx, HubStore store, HubEngine engine,
            ILogger<HubEngine> log) =>
        {
            var token = ctx.Request.Headers[MealTokenHeader].ToString();
            if (HubEngine.WidgetTokenDevice(token) is not { } id
                || await store.KeyHashAsync(id) is not { } keyHash
                || !HubEngine.MealTokenMatches(token, id, keyHash)
                || await store.DeviceAsync(id) is not { } device)
                return Results.Unauthorized();
            if (!reports.TryTake(device.Id)) return TooManyRequests(ctx, "too many meal reminder reports");
            if (HubEngine.CheckedMealLists(lists) is not { } reported)
                return Results.Problem("lfMealsSet, lfMealsHidden and lfMealAlarms: lists of meal reminders and of their ids",
                    statusCode: 400);
            var settings = (JsonObject)device.ClientSettings.DeepClone();
            foreach (var (name, list) in reported) settings[name] = list?.DeepClone();
            await store.SetClientSettingsAsync(device.Id, settings);
            log.LogInformation("Meal reminders reported by {Device}: {Set} set, {Hidden} hidden, {Alarms} with its alarm on",
                device.Id, MealCount(reported, HubEngine.MealsSetKey), MealCount(reported, HubEngine.MealsHiddenKey),
                MealCount(reported, HubEngine.MealAlarmsKey));
            engine.Kick(device.PatientId);
            return Results.NoContent();
        });
    }

    private static int MealCount(JsonObject lists, string name) => lists[name] is JsonArray list ? list.Count : 0;

    private static IResult UnclaimedMac() =>
        Results.Problem("claim this Mac from your iPhone first, under Settings → LF Hub", statusCode: 403);

    /// <summary>
    /// Fork: the patient's Macs and who claimed each (GET /v1/devices/macs), for any device; a phone
    /// claims a Mac for its person (POST /v1/devices/{id}/claim), and the claimer, an admin, or the Mac
    /// itself releases it (DELETE). See <c>HubEngine.MacClaims</c>.
    /// </summary>
    /// <summary>
    /// Fork: the patient's users (<c>HubEngine.Users</c>). GET /v1/users lists them, each with their
    /// devices, and the devices no user has; PUT /v1/users/{id}/name names one, from their own devices
    /// or an admin's. Pager shows the name everywhere.
    /// </summary>
    private static void MapUsers(RouteGroupBuilder v1, TimeProvider time)
    {
        var renames = new SlidingWindowLimiter<Guid>(20, TimeSpan.FromMinutes(1), time);

        v1.MapGet("/users", async (HttpContext ctx, HubStore store) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var photos = await store.UserPhotoTimesAsync(device.PatientId);
            var users = HubEngine.Users(device, await store.DevicesForPatientAsync(device.PatientId), photos);
            return Results.Ok(new UsersResponse(users.Me, users.Users.Select(UserEntryOf).ToList(),
                users.Others.Select(UserDeviceEntryOf).ToList()));
        });

        // An admin renames any of the patient's devices, and a device itself, as PUT /v1/device/name:
        // one to 64 characters, trimmed. Everyone's open apps read the users and devices again at once,
        // and a user without a name of their own goes by their phone's.
        v1.MapPut("/devices/{deviceId:guid}/name", async (Guid deviceId, DeviceNameRequest req, HttpContext ctx,
            HubStore store, HubEngine engine, ILogger<HubEngine> log) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!renames.TryTake(device.Id)) return TooManyRequests(ctx, "too many renames");
            if (deviceId != device.Id && !device.IsAdmin)
                return Results.Problem("only an admin renames another device", statusCode: 403);
            if (string.IsNullOrWhiteSpace(req.Name))
                return Results.Problem("name: one to 64 characters", statusCode: 400);
            var devices = await store.DevicesForPatientAsync(device.PatientId);
            if (devices.FirstOrDefault(d => d.Id == deviceId) is not { } renamed)
                return Results.Problem("unknown device", statusCode: 404);
            var name = Clean(req.Name, "Device");
            if (name != renamed.Name)
            {
                await store.RenameDeviceAsync(deviceId, name);
                log.LogInformation("Device {Device} renamed by {By}", deviceId, device.Id);
                engine.PeopleChanged(device.PatientId);
            }
            return Results.NoContent();
        });

        v1.MapPut("/users/{userId:guid}/name", async (Guid userId, UserNameRequest req, HttpContext ctx,
            HubStore store, HubEngine engine, ILogger<HubEngine> log) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!renames.TryTake(device.Id)) return TooManyRequests(ctx, "too many renames");
            if (!HubEngine.TryCleanUserName(req.Name, out var name))
            {
                return Results.Problem($"name: at most {HubEngine.UserNameLimit} characters, on one line",
                    statusCode: 400);
            }
            var devices = await store.DevicesForPatientAsync(device.PatientId);
            var check = HubEngine.CheckRename(device, userId, devices);
            if (check == HubEngine.RenameCheck.Unknown) return Results.Problem("unknown user", statusCode: 404);
            if (check == HubEngine.RenameCheck.NotYours)
                return Results.Problem("only the user, or an admin, renames a user", statusCode: 403);
            await store.MergeSettingsAsync(userId,
                new System.Text.Json.Nodes.JsonObject { [HubEngine.UserNameKey] = name });
            log.LogInformation("User {User} renamed by {Device}", userId, device.Id);
            engine.PeopleChanged(device.PatientId);
            var photos = await store.UserPhotoTimesAsync(device.PatientId);
            var renamed = HubEngine.Users(device, await store.DevicesForPatientAsync(device.PatientId), photos)
                .Users.First(u => u.Id == userId);
            return Results.Ok(UserEntryOf(renamed));
        });

        // A user's photo: a small JPEG, which their own devices or an admin's set or remove, and any
        // of the patient's devices read.
        v1.MapPut("/users/{userId:guid}/photo", async (Guid userId, HttpContext ctx, HubStore store,
            HubEngine engine, ILogger<HubEngine> log) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!renames.TryTake(device.Id)) return TooManyRequests(ctx, "too many changes");
            var check = HubEngine.CheckRename(device, userId, await store.DevicesForPatientAsync(device.PatientId));
            if (PhotoProblem(check) is { } problem) return problem;
            if (await ReadPhotoAsync(ctx.Request, ctx.RequestAborted) is not { } photo)
                return Results.Problem($"the body: a JPEG of at most {HubEngine.MaxPhotoBytes / 1024} KB", statusCode: 400);
            await store.SetUserPhotoAsync(userId, photo, time.GetUtcNow().UtcDateTime);
            log.LogInformation("User {User} photo set by {Device}, {Bytes} bytes", userId, device.Id, photo.Length);
            engine.PeopleChanged(device.PatientId);
            return Results.NoContent();
        });

        v1.MapDelete("/users/{userId:guid}/photo", async (Guid userId, HttpContext ctx, HubStore store,
            HubEngine engine, ILogger<HubEngine> log) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!renames.TryTake(device.Id)) return TooManyRequests(ctx, "too many changes");
            var check = HubEngine.CheckRename(device, userId, await store.DevicesForPatientAsync(device.PatientId));
            if (PhotoProblem(check) is { } problem) return problem;
            if (await store.DeleteUserPhotoAsync(userId))
            {
                log.LogInformation("User {User} photo removed by {Device}", userId, device.Id);
                engine.PeopleChanged(device.PatientId);
            }
            return Results.NoContent();
        });

        v1.MapGet("/users/{userId:guid}/photo", async (Guid userId, HttpContext ctx, HubStore store) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var devices = await store.DevicesForPatientAsync(device.PatientId);
            if (!devices.Any(d => d.Id == userId) || await store.UserPhotoAsync(userId) is not { } photo)
                return Results.Problem("no photo", statusCode: 404);
            ctx.Response.Headers.CacheControl = "private, no-cache";
            return Results.Bytes(photo.Photo, "image/jpeg");
        });
    }

    private static UserEntry UserEntryOf(HubEngine.User user) =>
        new(user.Id, user.Name, user.Me, user.Devices.Select(UserDeviceEntryOf).ToList(), UnixSeconds(user.PhotoAt),
            user.SenderName);

    /// <summary>
    /// Fork: with the setting LFHUB_STATUS_REQUIRES_KEY "true", GET and HEAD /status answer only the
    /// holder of LFHUB_STATUS_KEY, and 401 anyone else, so a monitor that should no longer check the hub
    /// learns nothing from it, and its owner sees it fail. Unset, /status answers everyone, as upstream;
    /// /livez and /healthz answer everyone either way.
    /// </summary>
    private static bool StatusRefused(HttpContext ctx, string? statusKey) =>
        string.Equals(ctx.RequestServices.GetService<IConfiguration>()?["LFHUB_STATUS_REQUIRES_KEY"], "true",
            StringComparison.OrdinalIgnoreCase)
        && (statusKey is null || !FixedEquals(ctx.Request.Query["key"], statusKey));

    /// Fork: waits up to <paramref name="wait"/> seconds (at most 25) while Pager's last change for the
    /// patient is still <paramref name="since"/>; whether it changed.
    private static async Task<bool> WaitForPagerAsync(HubEngine engine, Guid patientId, long since, int wait,
        CancellationToken ct)
    {
        if (engine.PagerChange(patientId) != since) return true;
        var (changes, subscription) = engine.ListenForPager(patientId);
        using (subscription)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Min(wait, 25)));
            try
            {
                while (engine.PagerChange(patientId) == since)
                    await changes.ReadAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        return true;
    }

    /// Fork: the page or reply <paramref name="about"/> belongs to a page to everyone: it is one, or it
    /// answers one.
    private static async Task<bool> AnswersEveryoneAsync(HubStore store, Guid patientId, Guid about)
    {
        if (await store.PagerMessageAsync(patientId, about) is not { } answered) return false;
        var page = answered.Reply && answered.About is { } root
            ? await store.PagerMessageAsync(patientId, root)
            : answered;
        return page is { Reply: false, To: null };
    }

    /// Why a user's photo may not be set or removed by the caller; null when it may.
    private static IResult? PhotoProblem(HubEngine.RenameCheck check) => check switch
    {
        HubEngine.RenameCheck.Unknown => Results.Problem("unknown user", statusCode: 404),
        HubEngine.RenameCheck.NotYours => Results.Problem("only the user, or an admin, sets a user's photo",
            statusCode: 403),
        _ => null,
    };

    /// The request's body, when it is a photo LF Hub keeps (<see cref="HubEngine.IsPhoto"/>).
    private static async Task<byte[]?> ReadPhotoAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is > HubEngine.MaxPhotoBytes) return null;
        var buffer = new byte[HubEngine.MaxPhotoBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await request.Body.ReadAsync(buffer.AsMemory(length), ct);
            if (read == 0) break;
            length += read;
        }
        return HubEngine.IsPhoto(buffer.AsSpan(0, length)) ? buffer.AsSpan(0, length).ToArray() : null;
    }

    private static UserDeviceEntry UserDeviceEntryOf(HubEngine.UserDevice device) =>
        new(device.Id, device.Kind switch
        {
            HubEngine.DeviceKind.Watch => "watch",
            HubEngine.DeviceKind.Mac => "mac",
            _ => "phone",
        });

    private static void MapMacs(RouteGroupBuilder v1, TimeProvider time)
    {
        v1.MapGet("/devices/macs", async (HttpContext ctx, HubStore store) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var devices = await store.DevicesForPatientAsync(device.PatientId);
            return Results.Ok(new MacListResponse(HubEngine.MacClaims(devices)
                .Select(m => new MacEntry(m.Id, m.ClaimedBy, m.ClaimedByName)).ToList()));
        });

        // A Mac's BG widget shows the Live Activity card as the iPhone that claimed it sets it: that
        // phone's "laCard" client setting, with the meal reminder the calling device counts down, of
        // those the patient's devices set, as "meal" (HubEngine.MealFor). A phone gets its own card;
        // 404 when there is none.
        v1.MapGet("/device/card", async (HttpContext ctx, HubStore store) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var devices = await store.DevicesForPatientAsync(device.PatientId);
            var source = HubEngine.CardSource(device, devices);
            if (source?.ClientSettings[CardSettingKey] is not JsonObject card) return Results.NotFound();
            var body = (JsonObject)card.DeepClone();
            var now = time.GetUtcNow().UtcDateTime;
            if (HubEngine.MealFor(device, HubEngine.SharedMeals(devices, now), now) is { } meal) body["meal"] = meal;
            return Results.Content(body.ToJsonString(), "application/json");
        });

        // A device's widget token, for its BG widget, which reads GET /v1/widget with it while the app is
        // closed. The widget keeps no device key; the token reads nothing else (HubEngine.WidgetToken).
        v1.MapGet("/device/widgettoken", async (HttpContext ctx, HubStore store) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var key = ctx.Request.Headers.Authorization.ToString()["Bearer ".Length..].Trim();
            return Results.Ok(new WidgetTokenResponse(HubEngine.WidgetToken(device.Id, HubStore.KeyHashOf(key))));
        });

        // A Mac's report of what its BG widget did (reloads, fetches, push token), which the app relays
        // from the App Group, logged as it came, to see why a widget does not update. It holds no token.
        v1.MapPost("/device/widgetreport", async (JsonObject report, HttpContext ctx, HubStore store,
            ILogger<HubEngine> log) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var text = report.ToJsonString();
            if (text.Length > WidgetReportLimit) text = text[..WidgetReportLimit] + "…";
            log.LogInformation("BG widget report from {Device}: {Report}", device.Id, text);
            return Results.NoContent();
        });

        // What a BG widget shows, for its widget token in the X-LFHub-Widget header: the Live Activity
        // snapshot, the readings of its graph, and the card look and meal reminder of the iPhone whose
        // card it shows (HubEngine.WidgetBody). 404 while the hub has no snapshot.
        v1.MapGet("/widget", async (HttpContext ctx, HubStore store, HubEngine engine) =>
        {
            var token = ctx.Request.Headers[WidgetTokenHeader].ToString();
            if (HubEngine.WidgetTokenDevice(token) is not { } id
                || await store.KeyHashAsync(id) is not { } keyHash
                || !HubEngine.WidgetTokenMatches(token, id, keyHash)
                || await store.DeviceAsync(id) is not { } device)
                return Results.Unauthorized();
            var devices = await store.DevicesForPatientAsync(device.PatientId);
            return engine.WidgetBody(device, devices) is { } body
                ? Results.Content(body.ToJsonString(), "application/json")
                : Results.NotFound();
        });

        // With ?ownUser=true, for testing, the Mac is claimed by itself: a user of its own, "Test" until
        // renamed, which pages and is paged apart from whoever claimed it before.
        v1.MapPost("/devices/{deviceId:guid}/claim", async (Guid deviceId, bool? ownUser, HttpContext ctx,
            HubStore store, HubEngine engine, ILogger<HubEngine> log) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var devices = await store.DevicesForPatientAsync(device.PatientId);
            var own = ownUser == true;
            var (check, mac) = HubEngine.CheckMacClaim(device, deviceId, devices, release: false, ownUser: own);
            if (ClaimProblem(check, mac) is { } problem) return problem;
            var settings = new System.Text.Json.Nodes.JsonObject
            {
                [HubEngine.ClaimedByKey] = own ? deviceId.ToString() : device.Id.ToString(),
            };
            if (own && !HubEngine.HasUserName(devices.First(d => d.Id == deviceId)))
                settings[HubEngine.UserNameKey] = "Test";
            await store.MergeSettingsAsync(deviceId, settings);
            if (own) log.LogInformation("Mac {Mac} made a user of its own by {Device}", deviceId, device.Id);
            else log.LogInformation("Mac {Mac} claimed by {Device}", deviceId, device.Id);
            // Its person changed: the Mac's open Pager, and everyone's users, follow at once.
            engine.PeopleChanged(device.PatientId);
            var claimed = HubEngine.MacClaims(await store.DevicesForPatientAsync(device.PatientId))
                .First(m => m.Id == deviceId);
            return Results.Ok(new MacEntry(claimed.Id, claimed.ClaimedBy, claimed.ClaimedByName));
        });

        v1.MapDelete("/devices/{deviceId:guid}/claim", async (Guid deviceId, HttpContext ctx, HubStore store,
            HubEngine engine, ILogger<HubEngine> log) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var devices = await store.DevicesForPatientAsync(device.PatientId);
            var (check, mac) = HubEngine.CheckMacClaim(device, deviceId, devices, release: true);
            if (ClaimProblem(check, mac) is { } problem) return problem;
            await store.MergeSettingsAsync(deviceId,
                new System.Text.Json.Nodes.JsonObject { [HubEngine.ClaimedByKey] = null });
            log.LogInformation("Mac {Mac} released by {Device}", deviceId, device.Id);
            engine.PeopleChanged(device.PatientId);
            return Results.NoContent();
        });
    }

    /// Fork: why a claim, or its release, is refused; null when it is allowed.
    private static IResult? ClaimProblem(HubEngine.ClaimCheck check, HubEngine.MacClaim? mac) => check switch
    {
        HubEngine.ClaimCheck.Allowed => null,
        HubEngine.ClaimCheck.Unknown => Results.Problem("unknown device", statusCode: 404),
        HubEngine.ClaimCheck.NotAMac => Results.Problem("only a Mac is claimed", statusCode: 400),
        HubEngine.ClaimCheck.NotAPerson => Results.Problem("claim a Mac from an iPhone", statusCode: 403),
        HubEngine.ClaimCheck.ClaimedByAnother => Results.Problem(
            $"{mac?.ClaimedByName ?? "someone"} claimed this Mac; they or an admin release it first", statusCode: 409),
        HubEngine.ClaimCheck.NotTheMacOrAnAdmin => Results.Problem(
            "only the Mac itself, or an admin, makes it a user of its own", statusCode: 403),
        _ => Results.Problem("only the person who claimed this Mac, or an admin, releases it", statusCode: 403),
    };

    private static IResult BadPageTarget() => Results.Problem("to: \"all\" or the id of a person", statusCode: 400);

    private static IResult BadPageText() =>
        Results.Problem($"text: at most {LFHub.Apns.PageAlertText.MaxLength} characters", statusCode: 400);

    /// <summary>
    /// Fork: the body of POST /v1/pager/voice, when it is a voice clip: not empty, at most
    /// <see cref="MaxVoiceClipBytes"/>, and an ISO media file (MP4, M4A), whose first box, the file
    /// type, has "ftyp" in bytes 4 to 7. Null for anything else.
    /// </summary>
    private static async Task<byte[]?> ReadVoiceClipAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is > MaxVoiceClipBytes) return null;
        var buffer = new byte[MaxVoiceClipBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await request.Body.ReadAsync(buffer.AsMemory(length), ct);
            if (read == 0) break;
            length += read;
        }
        if (length > MaxVoiceClipBytes || !IsMp4(buffer.AsSpan(0, length))) return null;
        return buffer.AsSpan(0, length).ToArray();
    }

    private static bool IsMp4(ReadOnlySpan<byte> clip) => clip.Length >= 8 && clip[4..8].SequenceEqual("ftyp"u8);

    /// <summary>
    /// Fork: a voice clip's length from <c>?ms=</c>, clamped to 0 to <see cref="MaxVoiceClipMs"/>;
    /// 0 when it is missing or not a number.
    /// </summary>
    private static int VoiceClipMs(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && double.IsFinite(ms)
            ? (int)Math.Clamp(Math.Round(ms, MidpointRounding.AwayFromZero), 0, MaxVoiceClipMs)
            : 0;

    /// <summary>The shortest and longest window a page may ask for, in seconds.</summary>
    internal const int MinPageWindow = 60;

    internal const int MaxPageWindow = 24 * 60 * 60;

    /// <summary>
    /// Fork: how long a page asks to stay open: until someone takes it, or for its window, in seconds,
    /// kept between <see cref="MinPageWindow"/> and <see cref="MaxPageWindow"/>; null for neither, as an
    /// older app asks.
    /// </summary>
    internal static HubEngine.PageLife? PageLifeOf(int? windowSeconds, bool? untilTaken) =>
        untilTaken == true ? new HubEngine.PageLife(null, true)
        : windowSeconds is > 0 and var seconds
            ? new HubEngine.PageLife(TimeSpan.FromSeconds(Math.Clamp(seconds, MinPageWindow, MaxPageWindow)), false)
            : null;

    /// <summary>The most of a device's presses the log keeps, in characters.</summary>
    internal const int MaxPagerPresses = 400;

    /// <summary>
    /// Fork: how long a device's Pager presses since its last page lasted, as LF sends them with a page:
    /// "120x,430p@-41", milliseconds, then x a brush that sent nothing, p a page, v a voice message or c
    /// one slid off, then the loudest the microphone heard, in dB. Kept to the characters they use and
    /// <see cref="MaxPagerPresses"/> of them, for the log; null for none.
    /// </summary>
    internal static string? PagerPresses(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        var kept = new string(raw.Where(c => char.IsAsciiDigit(c) || c is 'x' or 'p' or 'v' or 'c' or ',' or '@' or '-')
            .Take(MaxPagerPresses).ToArray());
        return kept.Length == 0 ? null : kept;
    }

    private static void LogPresses(ILogger log, Guid device, string? raw)
    {
        if (PagerPresses(raw) is { } presses) log.LogInformation("Pager presses on {Device}: {Presses}", device, presses);
    }
}
