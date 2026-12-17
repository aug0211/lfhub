using LFHub.Db;

namespace LFHub.Apns;

public partial interface IApnsClient
{
    /// <summary>
    /// Fork: a WidgetKit push (apns-push-type widgets) that has the watch reload its complication's
    /// timeline. <paramref name="cfg"/> brings the phone's key and environment; <paramref name="token"/>
    /// is the watch widget's own.
    /// </summary>
    Task<PushResult> SendWidgetsAsync(ApnsConfig cfg, string token, string topic, string priority,
        CancellationToken ct);

    /// <summary>
    /// Fork: a page from a family member (<c>HubEngine.PageAsync</c>) with the Pager beep, to the
    /// device <paramref name="cfg"/> names: a critical alert, which sounds through silent mode, where
    /// the device allows those, else time sensitive. A page with a voice clip names the clip, for the
    /// recipient to fetch.
    /// </summary>
    Task<PushResult> SendPageAsync(ApnsConfig cfg, PagePush page, bool critical, CancellationToken ct);
}

/// <summary>Fork: one page, as each person it goes to gets it.</summary>
/// <param name="FromId">The person who paged: their phone's device id, or the watch's own with no phone naming it.</param>
/// <param name="FromName">That device's name on the hub.</param>
/// <param name="ToAll">The page went to everyone, not this person alone.</param>
/// <param name="Voice">The voice clip that came with the page; null for a page alone.</param>
/// <param name="Text">The short message that came with the page (<see cref="PageAlertText"/>); null for none.</param>
public sealed record PagePush(Guid PageId, Guid FromId, string FromName, bool ToAll, DateTime At,
    PageVoice? Voice = null, string? Text = null)
{
    /// A page not delivered within this is not delivered late.
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// Leaves the message out, so a page that is logged or printed never shows what it said.
    public override string ToString() =>
        $"PagePush {{ PageId = {PageId}, FromId = {FromId}, ToAll = {ToAll}, At = {At:O}, Voice = {Voice}, " +
        $"Text = {(Text is null ? "none" : "given")} }}";
}

/// <summary>
/// Fork: the voice clip a page carries, as its push names it (<c>lfPage.voice</c>). The recipient
/// fetches it at GET /v1/pager/voice/{id} with <see cref="Token"/> in the X-LFHub-Clip header.
/// </summary>
/// <param name="Id">The clip's id on the hub.</param>
/// <param name="Ms">How long the clip plays, in milliseconds, as the sender gave it.</param>
/// <param name="Token">The clip's bearer capability, base64url; never logged.</param>
public sealed record PageVoice(Guid Id, int Ms, string Token)
{
    /// A voice message is for now: the hub keeps the clip this long after the page, and the watch
    /// plays it within this long, once.
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// The clip's length in whole seconds, at least one, for the alert ("Voice message, 7s").
    public int Seconds => Math.Max(1, (int)Math.Round(Ms / 1000.0, MidpointRounding.AwayFromZero));

    /// Leaves the token out, so a page or clip that is logged or printed never shows it.
    public override string ToString() => $"PageVoice {{ Id = {Id}, Ms = {Ms} }}";
}
