using System.Globalization;

namespace LFHub.Engine.State;

/// <summary>
/// Fork: a reading someone deleted from Nightscout as bogus stays gone. The app deletes it from
/// Nightscout itself, with the phone's own Nightscout token, then tells the hub; the hub checks with its
/// own read of Nightscout that no reading is left within <see cref="DeletedReadingSpan"/> of it, so no one
/// can hide a real reading without being able to delete it from Nightscout. For
/// <see cref="DeletedReadingKept"/> after, any reading that close is dropped from every source before it
/// is kept (<see cref="ProcessBg"/>): Dexcom Share keeps the copy the uploader sent it, and the
/// Nightscout-first fallback would otherwise bring a deleted newest reading back.
/// </summary>
public sealed partial class PatientState
{
    /// Fork: how long a deleted reading is kept from coming back: longer than Share keeps readings.
    internal static readonly TimeSpan DeletedReadingKept = TimeSpan.FromHours(25);

    /// Fork: how far either side of a deleted reading's time a reading counts as the same one, in seconds.
    internal const double DeletedReadingSpan = SameReadingSeconds;

    /// Fork: the deleted readings' times, Unix seconds, each with when it is forgotten. Under <c>_lock</c>.
    private readonly List<(double At, DateTime Until)> _deletedReadings = [];

    /// Fork: what came of a deletion the app reported.
    public enum DeletedReadingCheck
    {
        /// Nightscout has no reading there any more: it is dropped from every source.
        Dropped,

        /// Nightscout still has a reading within the span: nothing is dropped.
        StillInNightscout,

        /// The patient has no Nightscout to check against.
        NoNightscout,

        /// Nightscout could not be read.
        NightscoutFailed,
    }

    /// <summary>
    /// Fork: the reading at <paramref name="at"/> (Unix seconds) was deleted from Nightscout. When
    /// Nightscout indeed has none within <see cref="DeletedReadingSpan"/>, it is dropped from what the
    /// hub holds now and from every fetch for <see cref="DeletedReadingKept"/>, and BG is due at once.
    /// </summary>
    public async Task<DeletedReadingCheck> ReadingDeletedAsync(double at, CancellationToken ct)
    {
        if (_rest is null) return DeletedReadingCheck.NoNightscout;
        var query = new Dictionary<string, string>
        {
            ["count"] = "10",
            ["find[date][$gte]"] = ((long)((at - DeletedReadingSpan) * 1000)).ToString(CultureInfo.InvariantCulture),
            ["find[date][$lte]"] = ((long)((at + DeletedReadingSpan) * 1000)).ToString(CultureInfo.InvariantCulture),
            ["find[type][$ne]"] = "cal",
        };
        List<Reading>? entries;
        try
        {
            entries = DecodeEntries(await GetAsync("sgv", "/api/v1/entries.json", query, ct));
        }
        catch (FetchFailed)
        {
            return DeletedReadingCheck.NightscoutFailed;
        }
        if (entries is null) return DeletedReadingCheck.NightscoutFailed;
        if (entries.Exists(r => Math.Abs(r.Date - at) <= DeletedReadingSpan)) return DeletedReadingCheck.StillInNightscout;

        Bg? held;
        int days;
        int bgUpdateDelay;
        lock (_lock)
        {
            var now = UtcNow();
            _deletedReadings.RemoveAll(d => d.Until <= now);
            _deletedReadings.Add((at, now + DeletedReadingKept));
            if (_bgShown is { } shown) _bgShown = shown with { Readings = WithoutDeleted(shown.Readings) };
            held = _bg;
            days = _needs.BgFetchDays;
            bgUpdateDelay = _needs.BgUpdateDelay;
        }
        // What the hub holds now, and the bundle's entries, lose it at once; the fetch due now confirms it.
        if (held is not null) ProcessBg(held.Readings, days, bgUpdateDelay);
        lock (_lock) _due[Endpoint.Bg] = UtcNow();
        return DeletedReadingCheck.Dropped;
    }

    /// Fork: the readings deleted from Nightscout, of the last <see cref="DeletedReadingKept"/>.
    internal int DeletedReadingCount
    {
        get
        {
            lock (_lock)
            {
                var now = UtcNow();
                return _deletedReadings.Count(d => d.Until > now);
            }
        }
    }

    /// Fork: <paramref name="readings"/> without any within <see cref="DeletedReadingSpan"/> of a deleted one.
    private List<Reading> WithoutDeleted(List<Reading> readings)
    {
        lock (_lock)
        {
            var now = UtcNow();
            _deletedReadings.RemoveAll(d => d.Until <= now);
            if (_deletedReadings.Count == 0) return readings;
            return readings.FindAll(r => !_deletedReadings.Exists(d => Math.Abs(r.Date - d.At) <= DeletedReadingSpan));
        }
    }
}
