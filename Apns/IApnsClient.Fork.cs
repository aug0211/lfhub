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
    /// recipient to fetch. A reply, and a page marked done (to its sender), go the same way; an
    /// update (<see cref="PageKind.Update"/>) or a cancel goes quietly, in place of the page's alert.
    /// </summary>
    Task<PushResult> SendPageAsync(ApnsConfig cfg, PagePush page, bool critical, CancellationToken ct);

    /// <summary>
    /// Fork: to a device that rings its own alarm for a meal reminder another device set: the reminder
    /// is no longer active (<c>HubEngine.TellMealsWithdrawnAsync</c>), so the app's notification service
    /// extension takes that alarm off. A quiet notification says so; <c>lfMealEnded</c> names the reminder.
    /// </summary>
    /// <param name="by">The name of the user who set the reminder.</param>
    /// <param name="dueAt">When the reminder would have rung: the push is not delivered after that.</param>
    Task<PushResult> SendMealEndedAsync(ApnsConfig cfg, string mealId, string by, DateTime dueAt, CancellationToken ct);
}

/// <summary>Fork: what a Pager push is.</summary>
public enum PageKind
{
    /// A page: open until one of the people it went to marks it done.
    Page,

    /// A reply to a page, to whoever the replier answers.
    Reply,

    /// To the sender of a page: one of the people it went to marked it done. From that person.
    Done,

    /// To the people a page went to, in place of its alert, quietly: the page is done.
    Update,

    /// <summary>
    /// To the people a page went to, in place of its alert, quietly: its sender canceled it, or, as
    /// <see cref="PagePush.Ended"/> says, a newer page replaced it or its window ended.
    /// </summary>
    Cancel,

    /// <summary>
    /// A tapback on a message, as in Messages: to whoever sent it, or, on one's own, to whom it went.
    /// A normal alert, never as loud as a page.
    /// </summary>
    Reaction,
}

/// <summary>
/// Fork: who gets a reply or a tapback about a page still open, as that page has them, for the buttons
/// on its alert (<see cref="PagePush.OnOpenPage"/>).
/// </summary>
public enum OpenPageRole
{
    /// It is about no page still open: Reply…, and Clear on an iPhone.
    None,

    /// One of the people the page went to: ✅ Done and the Quick Replies, as on the page's own alert.
    Recipient,

    /// One of the people an ask went to, open until someone takes it: I'm on it, as on its own alert.
    AskRecipient,

    /// One of the people a question went to, as "feel low?": 👍 Yes and 👎 No, as on its own alert.
    QuestionRecipient,

    /// The page's sender: ✅ Done, which closes it, then Reply….
    Sender,
}

/// <summary>Fork: one page, as each person it goes to gets it.</summary>
/// <param name="PageId">The page's id; for <see cref="PageKind.Update"/>, the id of the page that is done.</param>
/// <param name="FromId">The person who paged: their phone's device id, or the watch's own with no phone naming it.</param>
/// <param name="FromName">Their user's name (HubEngine.UserName).</param>
/// <param name="ToAll">The page went to everyone, not this person alone.</param>
/// <param name="Voice">The voice clip that came with the page; null for a page alone.</param>
/// <param name="Text">The short message that came with the page (<see cref="PageAlertText"/>); null for none.</param>
public sealed record PagePush(Guid PageId, Guid FromId, string FromName, bool ToAll, DateTime At,
    PageVoice? Voice = null, string? Text = null)
{
    /// A page not delivered within this is not delivered late.
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// An update, and a cancel, go until the page itself is gone from the hub: a device away that
    /// long still has the page's alert to update when it is back.
    public static readonly TimeSpan UpdateLifetime = TimeSpan.FromDays(1);

    public PageKind Kind { get; init; }

    /// The page a reply answers, or that was marked done.
    public Guid? About { get; init; }

    /// <summary>
    /// A page or reply: the token the device that shows it posts back to POST /v1/pager/receipt/{token},
    /// so its sender sees it delivered. One per person; null for none.
    /// </summary>
    public string? Receipt { get; init; }

    /// <see cref="PageKind.Done"/>: the page that was done came with a voice message.
    public bool HadVoice { get; init; }

    /// <see cref="PageKind.Update"/>: who marked the page done, and their name as this person reads it.
    public Guid? DoneBy { get; init; }

    public string? DoneByName { get; init; }

    /// <see cref="PageKind.Reaction"/>: the tapback, one of <c>HubEngine.Tapbacks</c>. Fork: a
    /// <see cref="PageKind.Done"/> or an <see cref="PageKind.Update"/>: the answer, 👍 or 👎, of a page
    /// answered yes or no (<c>HubEngine.Answers</c>); null for one marked done.
    public string? Emoji { get; init; }

    /// <see cref="PageKind.Reaction"/>: a ❓ nudge, as loud as a page.
    public bool Loud { get; init; }

    /// Fork: a Mac's copy (<c>HubEngine.ForMac</c>): a banner with no sound, never critical nor time sensitive.
    public bool Quiet { get; init; }

    /// A reply or a tapback: who gets it, as the page it is about has them while that page is open.
    public OpenPageRole OnOpenPage { get; init; }

    /// A page: when its window ends; null for none.
    public DateTime? ExpiresAt { get; init; }

    /// An ask open until someone takes it, as "I need help": its alert offers I'm on it, and its Done
    /// and update say who took it.
    public bool UntilTaken { get; init; }

    /// A page: the person's newest reading, "BG 68 ↓ -4", as their own alarms show it; null for none.
    public string? Bg { get; init; }

    /// A page: the message of the open page it replaces, or "a voice message"; null for none.
    public string? Replaces { get; init; }

    /// <see cref="PageKind.Cancel"/>: why the page ended when its sender did not cancel it.
    public PageEnd? Ended { get; init; }

    /// <see cref="PageEnd.Replaced"/>: the newer page's message, or "a voice message".
    public string? ReplacedBy { get; init; }

    /// Leaves the message out, so a page that is logged or printed never shows what it said.
    public override string ToString() =>
        $"PagePush {{ Kind = {Kind}, PageId = {PageId}, FromId = {FromId}, ToAll = {ToAll}, At = {At:O}, " +
        $"Voice = {Voice}, Text = {(Text is null ? "none" : "given")}, About = {About}, DoneBy = {DoneBy}, " +
        $"ExpiresAt = {ExpiresAt:O}, UntilTaken = {UntilTaken}, Ended = {Ended} }}";
}

/// <summary>Fork: why a page ended, other than its sender canceling it.</summary>
public enum PageEnd
{
    /// A newer page to the same person replaced it.
    Replaced,

    /// Its window ended before anyone marked it done.
    Expired,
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
