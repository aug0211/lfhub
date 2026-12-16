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
    /// Fork: a page from a family member (<see cref="LFHub.Engine.HubEngine.PageAsync"/>) with the
    /// Pager chirp, to the device <paramref name="cfg"/> names: a critical alert, which sounds
    /// through silent mode, where the device allows those, else time sensitive.
    /// </summary>
    Task<PushResult> SendPageAsync(ApnsConfig cfg, PagePush page, bool critical, CancellationToken ct);
}

/// <summary>Fork: one page, as each person it goes to gets it.</summary>
/// <param name="FromId">The person who paged: their phone's device id, or the watch's own with no phone naming it.</param>
/// <param name="FromName">That device's name on the hub.</param>
/// <param name="ToAll">The page went to everyone, not this person alone.</param>
public sealed record PagePush(Guid PageId, Guid FromId, string FromName, bool ToAll, DateTime At);
