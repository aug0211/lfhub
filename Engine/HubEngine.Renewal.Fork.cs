using System.Collections.Concurrent;
using LFHub.Apns;
using LFHub.Db;

namespace LFHub.Engine;

/// <summary>
/// Fork: when a Live Activity renewal sends a push-to-start. Each start Apple accepts puts a new
/// activity on the phone's lock screen, and only the app can end the activities it replaces, once
/// it runs and reports the new one's token. iOS does not always wake the app for a start, so a
/// start every half hour stacked activities that never updated. So after a start Apple accepted,
/// the hub waits for the app: it sends one more only once the old activity's token is gone
/// (Apple's 8-hour limit), since nothing then shows the readings, and none after that until the
/// app reports a new token.
///
/// A start Apple rejected made no activity, so it is tried again after
/// <see cref="FailedPushBackoff"/>; after Apple's "too many requests", after 10 minutes, doubling
/// with each one in a row up to an hour; and after an attempt with no push-to-start token, which
/// cannot succeed until the app sends one, after <see cref="RenewalRetry"/>. All of this is kept in
/// memory, so a restart of the hub during a renewal allows one start more.
/// </summary>
public sealed partial class HubEngine
{
    /// <param name="Starts">The starts Apple accepted for this renewal.</param>
    /// <param name="TokenAtStart">The activity token the hub held at the first of them; null for none.</param>
    /// <param name="LastStartAt">When Apple accepted the last of them.</param>
    /// <param name="Waiting">The wait for the app has been logged.</param>
    private sealed record RenewalStarts(int Starts, string? TokenAtStart, DateTime LastStartAt, bool Waiting);

    /// <param name="NoToken">The last attempt had no push-to-start token to send to.</param>
    /// <param name="TooManyInARow">Apple's "too many requests" answers in a row.</param>
    private sealed record StartRejections(bool NoToken, int TooManyInARow);

    private static readonly TimeSpan TooManyFirstWait = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TooManyMaxWait = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<Guid, RenewalStarts> _renewalStarts = new();
    private readonly ConcurrentDictionary<Guid, StartRejections> _startRejections = new();

    /// Whether a renewal whose deadline has passed sends a push-to-start now.
    private bool RenewalStartDue(Device device, DateTime now)
    {
        var tried = _lastRenewalAttempt.TryGetValue(device.Id, out var lastTry);
        bool due;
        if (_renewalStarts.TryGetValue(device.Id, out var renewal) && !NewActivitySince(device, renewal))
        {
            // The old activity is gone and nothing took its place: one more, at once the first time.
            if (renewal.Starts == 1 && device.LiveActivity.Token is null)
            {
                due = lastTry <= renewal.LastStartAt || now - lastTry >= RetryAfterRejection(device);
            }
            else
            {
                if (!renewal.Waiting)
                {
                    _renewalStarts[device.Id] = renewal with { Waiting = true };
                    _log.LogInformation(
                        "Live Activity renewal for {Device} waits for the app: {Starts} start(s) sent, no new activity reported",
                        device.Id, renewal.Starts);
                }
                return false;
            }
        }
        else
        {
            // No start accepted yet: the first, or again after one Apple rejected.
            due = !tried || now - lastTry >= RetryAfterRejection(device);
        }

        if (due && device.LiveActivity.PushToStartToken is null)
            _startRejections[device.Id] = new StartRejections(true, TooManyInARow(device));
        return due;
    }

    /// The app reported another activity since the starts: they are done with, and a renewal
    /// due now is a new one.
    private bool NewActivitySince(Device device, RenewalStarts renewal)
    {
        if (device.LiveActivity.Token is not { } token || token == renewal.TokenAtStart) return false;
        _renewalStarts.TryRemove(device.Id, out _);
        return true;
    }

    /// How long after a rejected attempt the next one waits.
    private TimeSpan RetryAfterRejection(Device device)
    {
        if (!_startRejections.TryGetValue(device.Id, out var rejections)) return FailedPushBackoff;
        if (rejections.NoToken) return RenewalRetry;
        return rejections.TooManyInARow > 0 ? TooManyWait(rejections.TooManyInARow) : FailedPushBackoff;
    }

    /// 10 minutes after one "too many requests", 20 after two in a row, then 40, then an hour.
    private static TimeSpan TooManyWait(int inARow) =>
        TimeSpan.FromTicks(Math.Min(TooManyMaxWait.Ticks, TooManyFirstWait.Ticks << Math.Min(inARow - 1, 8)));

    private int TooManyInARow(Device device) =>
        _startRejections.TryGetValue(device.Id, out var rejections) ? rejections.TooManyInARow : 0;

    /// Apple's answer to a push-to-start the renewal sent.
    private void NoteRenewalResult(Device device, PushResult result)
    {
        if (result.Delivered)
        {
            var now = UtcNow;
            _startRejections.TryRemove(device.Id, out _);
            _renewalStarts.AddOrUpdate(device.Id,
                _ => new RenewalStarts(1, device.LiveActivity.Token, now, false),
                (_, renewal) => renewal with { Starts = renewal.Starts + 1, LastStartAt = now, Waiting = false });
        }
        else if (result.Code == 429)
        {
            var inARow = TooManyInARow(device) + 1;
            _startRejections[device.Id] = new StartRejections(false, inARow);
            _log.LogInformation("Live Activity renewal for {Device}: Apple asks for fewer requests; next try in {Minutes} min",
                device.Id, (int)TooManyWait(inARow).TotalMinutes);
        }
        else
        {
            _startRejections[device.Id] = new StartRejections(false, 0);
        }
    }
}
