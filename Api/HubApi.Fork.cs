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
}
