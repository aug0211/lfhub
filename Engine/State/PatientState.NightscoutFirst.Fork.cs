using System.Globalization;
using LFHub.Nightscout;

namespace LFHub.Engine.State;

/// <summary>
/// Fork: with Dexcom Share and Nightscout both, and <see cref="NightscoutFirst"/>, BG comes from
/// Nightscout, which has each reading a few seconds after it is taken, as the loop that uploads it
/// to both does, and with the loop's own values: below range as 40, as Trio records it. Share's
/// readings fill in only once Nightscout's newest is <see cref="ShareFallbackAfter"/> old, as when
/// the uploader stopped. While Share lacks Nightscout's newest reading, it is asked for its newest
/// every <see cref="ShareCheckEvery"/>, so the log shows how long after each reading was taken each
/// source had it.
/// </summary>
public sealed partial class PatientState
{
    /// Fork: BG from Nightscout first, Share as its fallback (LFHUB_NIGHTSCOUT_FIRST, on unless "false").
    public bool NightscoutFirst { get; init; }

    /// Fork: how old Nightscout's newest reading may be before Share's newer readings fill in.
    internal static readonly TimeSpan ShareFallbackAfter = TimeSpan.FromMinutes(6);

    /// Fork: how often Share is asked for its newest while it lacks Nightscout's.
    internal static readonly TimeSpan ShareCheckEvery = TimeSpan.FromSeconds(15);

    /// Fork: the most times Share is asked for one reading: five minutes' worth.
    private const int ShareChecksPerReading = 20;

    /// Fork: the waits between Share checks; replaceable for tests.
    internal Func<TimeSpan, Task> ShareCheckDelay { get; init; } = delay => Task.Delay(delay);

    /// Fork: each source's newest reading the log has timed, by name, as Unix seconds.
    private readonly Dictionary<string, double> _timedNewest = new(StringComparer.Ordinal);

    /// Fork: the Share check under way, if any.
    private Task? _shareCheck;

    private const string NightscoutSource = "Nightscout";
    private const string ShareSource = "Dexcom Share";

    /// Fork: for tests: the Share check under way, finished.
    internal Task ShareCheckAsync() => _shareCheck ?? Task.CompletedTask;

    /// Fork: BG with Nightscout first; Share fills in once Nightscout has had nothing for six minutes.
    private async Task FetchNightscoutFirstAsync(DexcomShare dexcom, int days, int bgUpdateDelay, TimeZoneInfo zone,
        CancellationToken ct)
    {
        var ns = await NightscoutReadingsAsync(days, zone, ct);
        var now = Swift.Unix(UtcNow());
        if (ns is { Count: > 0 })
        {
            NoteArrival(NightscoutSource, ns[0], now);
            if (now - ns[0].Date < ShareFallbackAfter.TotalSeconds)
            {
                ProcessBg(ns, days, bgUpdateDelay);
                CheckShareFor(dexcom, ns[0]);
                return;
            }
        }

        // Nightscout failed, has nothing, or has had nothing new for six minutes.
        var share = await ShareReadingsAsync(dexcom, 24 * days * 12, ct);
        if (share is { Count: > 0 })
        {
            NoteArrival(ShareSource, share[0], now);
            var after = ns is { Count: > 0 } ? ns[0].Date + SameReadingSeconds : double.MinValue;
            var newer = share.TakeWhile(r => r.Date > after).ToList();
            if (newer.Count > 0)
            {
                _log.LogInformation("Nightscout has had no reading for {Minutes} min; Dexcom Share's {Count} newer fill in",
                    ns is { Count: > 0 } ? (int)((now - ns[0].Date) / 60) : -1, newer.Count);
                ProcessBg([.. newer, .. ns ?? []], days, bgUpdateDelay);
                return;
            }
        }
        if (ns is { Count: > 0 })
            ProcessBg(ns, days, bgUpdateDelay);
        else if (ns is null)
            lock (_lock) _due[Endpoint.Bg] = UtcNow().AddSeconds(10);
    }

    /// Fork: Nightscout's readings, newest first, as FetchNsBgAsync reads them; null when the fetch failed.
    private async Task<List<Reading>?> NightscoutReadingsAsync(int days, TimeZoneInfo zone, CancellationToken ct)
    {
        var from = Swift.AddLocalDays(UtcNow(), -days, zone);
        var query = new Dictionary<string, string>
        {
            ["count"] = (days * MaxExpectedUploaders * 24 * 60 / 5).ToString(CultureInfo.InvariantCulture),
            ["find[date][$gte]"] = ((long)(Swift.Unix(from) * 1000)).ToString(CultureInfo.InvariantCulture),
            ["find[type][$ne]"] = "cal",
        };
        List<Reading>? entries;
        try
        {
            entries = DecodeEntries(await GetAsync("sgv", "/api/v1/entries.json", query, ct));
        }
        catch (FetchFailed)
        {
            return null;
        }
        if (entries is null) return null;
        var current = NotFuture(entries, Swift.Unix(UtcNow()));
        LogFuture(entries.Count, current, entries);
        var data = Dedup(current);
        NoteNightscoutNewest(data);
        return data;
    }

    /// Fork: Share's readings, newest first; null when the fetch failed or returned none.
    private async Task<List<Reading>?> ShareReadingsAsync(DexcomShare dexcom, int maxCount, CancellationToken ct)
    {
        var result = await dexcom.FetchAsync(maxCount, ct);
        if (result.Status != DexcomStatus.Ok)
        {
            if (result.Status == DexcomStatus.LoginBackoff)
                _log.LogDebug("Dexcom login backing off: {Detail}", result.Detail);
            else
                _log.LogWarning("Dexcom fetch failed: {Status} ({Detail})", result.Status, result.Detail);
            return null;
        }
        if (result.Readings is not { Count: > 0 } data) return null;
        var readings = data.Select(r => new Reading(r.Sgv, r.Date, r.Direction)).ToList();
        return Dedup(NotFuture(readings, Swift.Unix(UtcNow())));
    }

    /// <summary>
    /// Fork: logs the first time the hub has a source's newest reading, with its value and how long
    /// after it was taken, so the sources' delays can be compared. Readings over ten minutes old, as
    /// at a start, are not timed.
    /// </summary>
    private void NoteArrival(string source, Reading newest, double now)
    {
        bool first;
        lock (_lock)
        {
            first = !_timedNewest.TryGetValue(source, out var last) || newest.Date > last + SameReadingSeconds;
            if (first) _timedNewest[source] = newest.Date;
        }
        var lag = now - newest.Date;
        if (first && lag is >= 0 and < 600)
            _log.LogInformation("{Source} has the reading of {At} UTC ({Mgdl} mg/dL), {Lag} s after it was taken",
                source, Swift.FromUnix(newest.Date).ToString("HH:mm:ss", CultureInfo.InvariantCulture), newest.Sgv,
                lag.ToString("F1", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Fork: while Share lacks <paramref name="nsNewest"/>, asks it for its newest every
    /// <see cref="ShareCheckEvery"/>, five minutes at most, one check at a time, so the log times it.
    /// </summary>
    private void CheckShareFor(DexcomShare dexcom, Reading nsNewest)
    {
        lock (_lock)
        {
            if (_timedNewest.TryGetValue(ShareSource, out var shareNewest)
                && shareNewest >= nsNewest.Date - SameReadingSeconds) return;
            if (_shareCheck is { IsCompleted: false }) return;
            _shareCheck = CheckShareAsync(dexcom, nsNewest);
        }
    }

    private async Task CheckShareAsync(DexcomShare dexcom, Reading nsNewest)
    {
        await Task.Yield();
        try
        {
            for (var i = 0; i < ShareChecksPerReading; i++)
            {
                if (await ShareReadingsAsync(dexcom, 2, CancellationToken.None) is not { Count: > 0 } share) return;
                NoteArrival(ShareSource, share[0], Swift.Unix(UtcNow()));
                if (share[0].Date >= nsNewest.Date - SameReadingSeconds) return;
                await ShareCheckDelay(ShareCheckEvery);
            }
            _log.LogInformation("Dexcom Share did not have the reading of {At} UTC within {Minutes} min",
                Swift.FromUnix(nsNewest.Date).ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                ShareChecksPerReading * (int)ShareCheckEvery.TotalSeconds / 60);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Dexcom Share check failed: {Error}", ex.GetType().Name);
        }
    }
}
