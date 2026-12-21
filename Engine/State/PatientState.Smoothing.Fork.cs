using System.Text.Json.Nodes;

namespace LFHub.Engine.State;

public sealed partial class PatientState
{
    /// <summary>
    /// Fork: how far back a reading Trio marked smoothed still says smoothing is on, for a devicestatus
    /// that does not say.
    /// </summary>
    internal const double SmoothedReadingsWindowSeconds = 30 * 60;

    /// <summary>
    /// Fork: a Nightscout entry's raw reading and kind. Trio uploads sgv as the value it doses from,
    /// smoothed when sgvKind is "smoothed", with the raw CGM reading in rawSgv. An entry without these
    /// (an older Trio, another uploader) is raw: its raw reading is its sgv, and its kind stays unknown
    /// (null), since while Trio smooths such an entry may be a Dexcom bridge's copy of Share's smoothed
    /// value (<see cref="AlarmRaw"/>). A smoothed entry without its raw reading leaves it unknown (null),
    /// never the smoothed value, so the Urgent Low rule knows it cannot check the raw reading.
    /// </summary>
    internal static Reading WithRaw(Reading reading, JsonObject entry)
    {
        var kind = Swift.Str(entry, "sgvKind");
        int? raw = Swift.Dbl(entry, "rawSgv") is { } value && value > 0 ? Swift.RoundToInt(value) : null;
        return kind switch
        {
            "smoothed" => reading with { RawSgv = raw, Kind = kind },
            null when raw is { } r && r != reading.Sgv => reading with { RawSgv = r, Kind = "smoothed" },
            null => reading with { RawSgv = reading.Sgv },
            _ => reading with { RawSgv = raw ?? reading.Sgv, Kind = kind },
        };
    }

    /// <summary>Fork: entries this close to a Trio entry of the same value are copies of it.</summary>
    private const double CopySeconds = 30;

    /// <summary>
    /// Fork: the readings without another uploader's copies of Trio's: an untagged entry with the value of
    /// a tagged one within 30 seconds, as a Dexcom bridge writes Share's copy of Trio's upload. Trio's own
    /// entry carries the raw reading. Without tagged entries (an older Trio) nothing is dropped.
    /// </summary>
    internal static List<Reading> WithoutUntaggedCopies(List<Reading> readings)
    {
        var tagged = readings.Where(r => r.Kind is not null).ToLookup(r => r.Sgv, r => r.Date);
        if (tagged.Count == 0) return readings;
        return [.. readings.Where(r => r.Kind is not null || !tagged[r.Sgv].Any(d => Math.Abs(d - r.Date) <= CopySeconds))];
    }

    /// <summary>
    /// Fork: the raw reading the alarms may use: while Trio smooths, an untagged reading's raw value is
    /// unknown, since it may be a copy of Share's smoothed value; a reading from Share has none.
    /// </summary>
    internal static int? AlarmRaw(Reading reading, bool smoothingOn) =>
        smoothingOn && reading.Kind is null ? null : reading.RawSgv;

    /// <summary>Fork: whether Trio's smoothing can be told: its devicestatus says, or recent readings carry its sgvKind.</summary>
    private bool SmoothingKnown(double now, List<Reading> bg) =>
        _status.SmoothGlucose is not null
        || bg.Any(r => r.Kind is not null && r.Date >= now - SmoothedReadingsWindowSeconds);

    /// <summary>
    /// Fork: Trio smooths glucose: its latest devicestatus says so, or a reading of the last half hour
    /// is smoothed. Either one is enough, so a missing or late devicestatus, or the minutes after the
    /// setting changed, never count as off while smoothed readings are still coming.
    /// </summary>
    private bool SmoothingOn(double now, List<Reading> bg) =>
        _status.SmoothGlucose == true
        || bg.Any(r => r.Kind == "smoothed" && r.Date >= now - SmoothedReadingsWindowSeconds);
}
