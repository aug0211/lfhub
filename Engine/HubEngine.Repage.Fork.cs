using System.Collections.Concurrent;
using LFHub.Apns;
using LFHub.Db;

namespace LFHub.Engine;

/// <summary>
/// Fork: a page still unread <see cref="RepageAfter"/> after it went is paged again, once, to each person
/// it went to who has not read it, on their phone and their watch at once, as a ❓ nudge goes, so the
/// watch's follow-up taps run too. Its alert takes the first one's place. A page to everyone goes again
/// only to those of them who have not read it. It does not go again once it is done, canceled, replaced
/// or expired, nor to a person who read it, replied to it or reacted to it. An alert swiped away unread
/// is still unread. Replies, Done and tapbacks are not paged again.
/// </summary>
public sealed partial class HubEngine
{
    /// Fork: how long a page waits unread before it is paged again.
    internal static readonly TimeSpan RepageAfter = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Fork: whether unread pages are paged again. On in the hub; the engine tests that count pushes
    /// leave it off, and the ones about it turn it on.
    /// </summary>
    public bool RepageUnread { get; init; } = true;

    /// Fork: the pages waiting to go again, for tests to wait on.
    private readonly ConcurrentDictionary<Guid, Task> _repages = new();

    /// Fork: for tests: the pages waiting to go again, gone or not.
    internal Task RepagesAsync() => Task.WhenAll(_repages.Values);

    /// <summary>
    /// Fork: pages <paramref name="page"/> again after <see cref="RepageAfter"/> to those of
    /// <paramref name="people"/> who have not read it by then, each with their own receipt token.
    /// </summary>
    private void RepageLater(Guid patientId, PagePush page, IReadOnlyDictionary<Guid, string> receipts,
        IReadOnlyCollection<Guid> people)
    {
        if (!RepageUnread || page.Kind != PageKind.Page || people.Count == 0) return;
        var id = Guid.NewGuid();
        var wait = RepageAsync(patientId, page, receipts, people);
        _repages[id] = wait;
        _ = wait.ContinueWith(_ => _repages.TryRemove(new KeyValuePair<Guid, Task>(id, wait)), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task RepageAsync(Guid patientId, PagePush page, IReadOnlyDictionary<Guid, string> receipts,
        IReadOnlyCollection<Guid> people)
    {
        try
        {
            await Task.Delay(RepageAfter, _time);
            var now = UtcNow;
            if (await StoredMessageAsync(patientId, page.PageId, now) is not { } message || !message.IsOpen(now))
            {
                _log.LogInformation("Page {Page} is not paged again: it is done, canceled, replaced, expired or gone",
                    page.PageId);
                return;
            }
            var since = message.SentAt - TimeSpan.FromSeconds(1);
            var seen = (await _store.PagerReceiptsAsync(patientId, since))
                .Where(r => r.PageId == page.PageId && r.ReadAt is not null)
                .Select(r => r.PersonId)
                .ToHashSet();
            seen.UnionWith((await _store.PagerReactionsAsync(patientId, since))
                .Where(r => r.PageId == page.PageId)
                .Select(r => r.PersonId));
            var devices = await _store.DevicesForPatientAsync(patientId);
            var unread = Phones(devices).Where(p => people.Contains(p.Id) && !seen.Contains(p.Id)).ToList();
            if (unread.Count == 0)
            {
                _log.LogInformation("Page {Page} is not paged again: everyone it went to read it", page.PageId);
                return;
            }
            foreach (var phone in unread)
            {
                var again = (receipts.TryGetValue(phone.Id, out var receipt) ? page with { Receipt = receipt } : page) with
                {
                    Bg = PagerBg(phone, now),
                    OnOpenPage = RoleOn(null, phone.Id, now), // as the page itself went
                    Loud = true,
                };
                // The new alert is where the person's update or cancel goes, even where they swiped the first away.
                _alertsGone.TryRemove((page.PageId, phone.Id), out _);
                if (await LinkedWatchAsync(phone) is { } watch) _alertsGone.TryRemove((page.PageId, watch.Id), out _);
                var reached = await PagePhoneThenWatchAsync(phone, again, CancellationToken.None);
                _log.LogInformation(
                    "Page {Page} unread by {Device} after {Seconds} s: paged again on the phone and the watch, {Outcome}",
                    page.PageId, phone.Id, (int)RepageAfter.TotalSeconds, reached ? "reached" : "not reached");
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("Paging {Page} again failed: {Message}", page.PageId, ex.Message);
        }
    }
}
