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
    /// (an older Trio, another uploader) is raw: its raw reading is its sgv. A smoothed entry without
    /// its raw reading leaves it unknown (null), never the smoothed value, so the Urgent Low rule
    /// knows it cannot check the raw reading.
    /// </summary>
    internal static Reading WithRaw(Reading reading, JsonObject entry)
    {
        var kind = Swift.Str(entry, "sgvKind");
        int? raw = Swift.Dbl(entry, "rawSgv") is { } value && value > 0 ? Swift.RoundToInt(value) : null;
        return kind switch
        {
            "smoothed" => reading with { RawSgv = raw, Kind = kind },
            null when raw is { } r && r != reading.Sgv => reading with { RawSgv = r, Kind = "smoothed" },
            null => reading with { RawSgv = reading.Sgv, Kind = "raw" },
            _ => reading with { RawSgv = raw ?? reading.Sgv, Kind = kind },
        };
    }

    /// <summary>
    /// Fork: Trio smooths glucose: its latest devicestatus says so, or a reading of the last half hour
    /// is smoothed. Either one is enough, so a missing or late devicestatus, or the minutes after the
    /// setting changed, never count as off while smoothed readings are still coming.
    /// </summary>
    private bool SmoothingOn(double now, List<Reading> bg) =>
        _status.SmoothGlucose == true
        || bg.Any(r => r.Kind == "smoothed" && r.Date >= now - SmoothedReadingsWindowSeconds);
}
