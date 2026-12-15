namespace LFHub.Api;

/// <summary>
/// Fork: who a request comes from, for per-caller rate limits. On Heroku (DYNO is set) only
/// the router reaches the dyno, and it appends the caller's address to X-Forwarded-For, so
/// the last entry is the caller. Elsewhere it is the connection's address.
/// </summary>
internal static class ClientAddress
{
    private static readonly bool BehindHerokuRouter =
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DYNO"));

    public static string Of(HttpContext ctx)
    {
        if (BehindHerokuRouter)
        {
            var forwarded = ctx.Request.Headers["X-Forwarded-For"].ToString();
            var last = forwarded[(forwarded.LastIndexOf(',') + 1)..].Trim();
            if (last.Length > 0) return last;
        }
        return ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }
}
