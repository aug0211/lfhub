using System.Globalization;
using System.Text.Json.Nodes;
using LFHub.Db;

namespace LFHub.Apns;

public sealed partial class ApnsClient
{
    /// Fork: a widget push held longer than this would reload for a reading a newer push covers.
    private static readonly TimeSpan WidgetPushLifetime = TimeSpan.FromMinutes(5);

    public Task<PushResult> SendWidgetsAsync(ApnsConfig cfg, string token, string topic, string priority,
        CancellationToken ct)
    {
        var expires = _time.GetUtcNow().Add(WidgetPushLifetime).ToUnixTimeSeconds();
        var headers = new Dictionary<string, string>
        {
            ["apns-expiration"] = expires.ToString(CultureInfo.InvariantCulture),
        };
        var payload = new JsonObject { ["aps"] = new JsonObject { ["content-changed"] = true } };
        return SendAsync(cfg, token, topic, payload, "widgets", priority, ct, headers);
    }
}
