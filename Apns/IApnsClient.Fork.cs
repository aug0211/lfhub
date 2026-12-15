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
}
