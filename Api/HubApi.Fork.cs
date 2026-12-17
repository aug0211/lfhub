using System.Globalization;
using LFHub.Db;
using LFHub.Engine;

namespace LFHub.Api;

/// <summary>Fork: PUT /v1/device/name: the name a device gives itself.</summary>
public sealed record DeviceNameRequest(string? Name);

/// <summary>
/// Fork: POST /v1/pager/page: "all", or the id of the person to page, and a short message to go with
/// the page, if any (<see cref="LFHub.Apns.PageAlertText"/>).
/// </summary>
public sealed record PageRequest(string? To, string? Text = null);

/// <summary>Fork: how a page went: the people it reached of those it went to.</summary>
public sealed record PageResponse(int Reached, int People, DateTime At);

/// <summary>Fork: a person Pager can page: one of the patient's phones.</summary>
/// <param name="Me">The person who asked.</param>
/// <param name="HasWatch">Pages go to the person's watch.</param>
public sealed record PagerPersonEntry(Guid Id, string Name, bool Me, bool HasWatch);

public sealed record PagerPeopleResponse(IEnumerable<PagerPersonEntry> People);

public static partial class HubApi
{
    /// <summary>
    /// Fork: the rest of POST /v1/device/alarm/{id}/handled, for a phone and its watch
    /// (<see cref="HubEngine.LinkedAlarmHandledAsync"/>). The watch adds <c>action=snooze</c> for its
    /// Snooze button, and <c>at</c>, the Unix time it was tapped.
    /// </summary>
    private static Task LinkedHandledAsync(HttpContext ctx, HubEngine engine, Device device, Guid alarmId)
    {
        var query = ctx.Request.Query;
        var snooze = string.Equals(query["action"].ToString(), "snooze", StringComparison.Ordinal);
        DateTime? at = null;
        if (long.TryParse(query["at"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds is > 0 and <= (long)MaxUnixSeconds)
            at = DateTime.UnixEpoch.AddSeconds(seconds);
        return engine.LinkedAlarmHandledAsync(device, alarmId, snooze, at, CancellationToken.None);
    }

    /// <summary>
    /// Fork: PUT /v1/device/apns without a key: another device's key for the same team and app
    /// (<see cref="HubStore.SetSharedApnsAsync"/>), or for an app inside another, such as the watch app,
    /// the key of the app it is in (<see cref="HubStore.SetSharedAppApnsAsync"/>).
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
        v1.MapPut("/device/name", async (DeviceNameRequest req, HttpContext ctx, HubStore store,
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
            }
            return Results.NoContent();
        });

        MapPager(v1, time);
    }

    /// <summary>
    /// Fork: Pager, for any device of any role. GET /v1/pager/people lists the people a page can go
    /// to; POST /v1/pager/page pages one of them, or with "all", everyone but the sender
    /// (<c>HubEngine.PageAsync</c>). POST /v1/pager/voice does the same with a voice clip, which the
    /// people paged fetch at GET /v1/pager/voice/{id} with the token their page carries.
    /// </summary>
    private static void MapPager(RouteGroupBuilder v1, TimeProvider time)
    {
        // A page takes a 3 second hold on the watch: a few a minute per device is plenty. Pages with
        // and without a voice clip count together.
        var pages = new SlidingWindowLimiter<Guid>(6, TimeSpan.FromMinutes(1), time);
        // Voice clip fetches, per caller and across the hub. The token is the credential, so these
        // take no device key: a family's devices fetch a few a minute.
        var clipFetches = new SlidingWindowLimiter<string>(60, TimeSpan.FromMinutes(1), time);
        var allClipFetches = new SlidingWindowLimiter<string>(600, TimeSpan.FromMinutes(1), time);

        v1.MapGet("/pager/people", async (HttpContext ctx, HubStore store, HubEngine engine) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var people = await engine.PagerPeopleAsync(device);
            return Results.Ok(new PagerPeopleResponse(
                people.Select(p => new PagerPersonEntry(p.Id, p.Name, p.Me, p.HasWatch)).ToList()));
        });

        v1.MapPost("/pager/page", async (PageRequest req, HttpContext ctx, HubStore store, HubEngine engine) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            if (!pages.TryTake(device.Id)) return TooManyRequests(ctx, "too many pages");
            if (!TryPageTarget(req.To, out var to)) return BadPageTarget();
            if (!LFHub.Apns.PageAlertText.TryClean(req.Text, out var text)) return BadPageText();
            var outcome = await engine.PageAsync(device, to, null, text, CancellationToken.None);
            if (!outcome.Known) return Results.Problem("unknown person", statusCode: 404);
            return Results.Ok(new PageResponse(outcome.Reached, outcome.People, outcome.At));
        });

        // A page with a voice clip, in one request: ?to= as for /pager/page, ?ms= the clip's length,
        // ?text= a message, if any, and the clip itself as the body.
        v1.MapPost("/pager/voice", async (HttpContext ctx, HubStore store, HubEngine engine) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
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
            var outcome = await engine.PageAsync(device, to, clip, text, CancellationToken.None);
            if (!outcome.Known) return Results.Problem("unknown person", statusCode: 404);
            return Results.Ok(new PageResponse(outcome.Reached, outcome.People, outcome.At));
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
}
