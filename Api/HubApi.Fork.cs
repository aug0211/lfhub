using System.Globalization;
using LFHub.Db;
using LFHub.Engine;

namespace LFHub.Api;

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
    }
}
