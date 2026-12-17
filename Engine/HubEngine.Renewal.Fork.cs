using System.Collections.Concurrent;
using LFHub.Db;

namespace LFHub.Engine;

/// <summary>
/// Fork: how often a Live Activity renewal sends a push-to-start. Each start Apple accepts puts a
/// new activity on the phone's lock screen, and only the app can end the activities it replaces,
/// once it runs and reports the new one's token. iOS does not always wake the app for a start, so
/// a start every <see cref="RenewalRetry"/> stacked activities that never updated. So after a start
/// Apple accepted, the hub waits for the app: it sends one more only once the old activity's token
/// is gone (Apple's 8-hour limit), since nothing then shows the readings, and none after that until
/// the app reports a new token. A start Apple did not accept made no activity and is tried again
/// every <see cref="RenewalRetry"/>, as before. The starts are counted in memory, so a restart of
/// the hub during a renewal allows one start more.
/// </summary>
public sealed partial class HubEngine
{
    /// <param name="Starts">The starts Apple accepted for this renewal.</param>
    /// <param name="TokenAtStart">The activity token the hub held at the first of them; null for none.</param>
    /// <param name="LastStartAt">When Apple accepted the last of them.</param>
    /// <param name="Waiting">The wait for the app has been logged.</param>
    private sealed record RenewalStarts(int Starts, string? TokenAtStart, DateTime LastStartAt, bool Waiting);

    private readonly ConcurrentDictionary<Guid, RenewalStarts> _renewalStarts = new();

    /// <summary>
    /// Whether a renewal whose deadline has passed sends a push-to-start now: the first, or one
    /// that failed, every <see cref="RenewalRetry"/>; the one more as soon as the old activity's
    /// token is gone, then every <see cref="RenewalRetry"/> while it fails; none while the hub
    /// waits for the app.
    /// </summary>
    private bool RenewalStartDue(Device device, DateTime now)
    {
        var retryDue = !_lastRenewalAttempt.TryGetValue(device.Id, out var lastTry) || now - lastTry >= RenewalRetry;
        if (!_renewalStarts.TryGetValue(device.Id, out var renewal)) return retryDue;

        var token = device.LiveActivity.Token;
        if (token is not null && token != renewal.TokenAtStart)
        {
            // The app reported another activity since those starts: this is a new renewal.
            _renewalStarts.TryRemove(device.Id, out _);
            return retryDue;
        }
        // The old activity is gone and nothing took its place: one more, at once the first time.
        if (renewal.Starts == 1 && token is null) return retryDue || lastTry <= renewal.LastStartAt;

        if (!renewal.Waiting)
        {
            _renewalStarts[device.Id] = renewal with { Waiting = true };
            _log.LogInformation(
                "Live Activity renewal for {Device} waits for the app: {Starts} start(s) sent, no new activity reported",
                device.Id, renewal.Starts);
        }
        return false;
    }

    /// A push-to-start Apple accepted for the device's renewal.
    private void NoteRenewalStart(Device device)
    {
        var now = UtcNow;
        _renewalStarts.AddOrUpdate(device.Id,
            _ => new RenewalStarts(1, device.LiveActivity.Token, now, false),
            (_, renewal) => renewal with { Starts = renewal.Starts + 1, LastStartAt = now, Waiting = false });
    }
}
