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

    /// Fork: the Pager beep, four quick walkie-talkie beeps, in the LoopFollow app and in its watch app.
    internal const string PageSound = "Pager_Beep.wav";

    /// Fork: the notification category of a page, in the LoopFollow app and in its watch app.
    internal const string PageCategory = "lfhub-page";

    /// Fork: a page not delivered within this is not delivered late.
    private static readonly TimeSpan PagePushLifetime = PagePush.Lifetime;

    /// <summary>
    /// Fork: a page with the Pager beep, a critical alert where the device allows those, else time
    /// sensitive. `mutable-content` routes it through the
    /// watch app's notification service extension, which names the sender as the watch's Pager
    /// does and readies the button that pages them back; `lfPage` carries who paged and when. A page
    /// with a voice clip says so in its body, and `lfPage.voice` names the clip: its id, its length in
    /// milliseconds and the token that fetches it.
    /// </summary>
    public Task<PushResult> SendPageAsync(ApnsConfig cfg, PagePush page, bool critical, CancellationToken ct)
    {
        var alert = new JsonObject { ["title"] = $"{page.FromName} paged you" };
        if (page.ToAll) alert["body"] = "Paged everyone";
        var lfPage = new JsonObject
        {
            ["id"] = page.PageId.ToString().ToUpperInvariant(),
            ["from"] = page.FromId.ToString().ToUpperInvariant(),
            ["fromName"] = page.FromName,
            ["all"] = page.ToAll,
            ["at"] = new DateTimeOffset(page.At, TimeSpan.Zero).ToUnixTimeSeconds(),
        };
        if (page.Voice is { } voice)
        {
            alert["body"] = page.ToAll
                ? $"Voice message to everyone, {voice.Seconds} s"
                : $"Voice message, {voice.Seconds} s";
            lfPage["voice"] = new JsonObject
            {
                ["id"] = voice.Id.ToString().ToUpperInvariant(),
                ["ms"] = voice.Ms,
                ["token"] = voice.Token,
            };
        }
        var payload = new JsonObject
        {
            ["aps"] = new JsonObject
            {
                ["alert"] = alert,
                ["sound"] = critical
                    ? new JsonObject { ["critical"] = 1, ["name"] = PageSound, ["volume"] = 1.0 }
                    : PageSound,
                ["category"] = PageCategory,
                ["thread-id"] = PageCategory,
                ["interruption-level"] = critical ? "critical" : "time-sensitive",
                ["mutable-content"] = 1,
            },
            ["lfPage"] = lfPage,
        };
        var headers = new Dictionary<string, string>
        {
            ["apns-expiration"] = _time.GetUtcNow().Add(PagePushLifetime).ToUnixTimeSeconds()
                .ToString(CultureInfo.InvariantCulture),
        };
        return SendAsync(cfg, cfg.Token, cfg.BundleId, payload, "alert", "10", ct, headers);
    }
}
