using System.Text.Json;
using System.Text.Json.Nodes;

namespace LFHub.Engine.State;

/// <summary>
/// Fork: a finger stick is no CGM reading. Trio uploads a finger stick entered in Trio, and the one a
/// CGM calibration was made with, as a Nightscout entry of type "mbg". Read as a reading, it would sit on
/// the CGM line and drive the BG alarms, the Live Activity and the complications. Such entries are left
/// out of the readings (<see cref="DecodeEntries"/>) and kept apart: the bundle's entries carry them
/// with type "mbg", in date order among the readings, so LoopFollow draws them as finger sticks.
/// </summary>
public sealed partial class PatientState
{
    /// Fork: the finger sticks of the last Nightscout fetch of readings.
    private List<(int Mgdl, double Date)> _manualEntries = [];

    /// Fork: how many finger sticks the hub holds.
    public int ManualEntryCount
    {
        get
        {
            lock (_lock) return _manualEntries.Count;
        }
    }

    /// Fork: an entry of type "mbg", a finger stick.
    private static bool IsManualEntry(JsonObject entry) =>
        entry["type"] is JsonValue type && type.GetValueKind() == JsonValueKind.String && type.GetValue<string>() == "mbg";

    /// Fork: keeps the finger sticks of a Nightscout entries response and returns the response as it is.
    private JsonNode? NoteManualEntries(JsonNode? response)
    {
        if (response is not JsonArray entries) return response;
        var manual = new List<(int Mgdl, double Date)>();
        foreach (var x in entries)
        {
            if (x is not JsonObject o || !IsManualEntry(o)) continue;
            double? value = null;
            foreach (var key in (ReadOnlySpan<string>)["mbg", "glucose"])
                if (o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number)
                {
                    value = v.GetValue<double>();
                    break;
                }
            if (value is not { } mgdl || o["date"] is not JsonValue dv || dv.GetValueKind() != JsonValueKind.Number) continue;
            manual.Add((Swift.RoundToInt(mgdl), Math.Round(dv.GetValue<double>() / 1000, MidpointRounding.ToEven)));
        }
        lock (_lock) _manualEntries = manual;
        return response;
    }

    /// Fork: the bundle's entries: the readings, newest first, with the finger sticks among them by date.
    private JsonArray WithManualEntries(JsonArray readings)
    {
        List<(int Mgdl, double Date)> manual;
        lock (_lock) manual = _manualEntries;
        if (manual.Count == 0) return readings;

        var existing = readings.ToList();
        readings.Clear();
        var nodes = new List<(double Date, JsonNode? Node)>(existing.Count + manual.Count);
        foreach (var node in existing)
        {
            // The readings' dates were built as numbers, not parsed: read as they were made.
            double date = node?["date"] is not JsonValue dv ? 0
                : dv.TryGetValue<long>(out var ms) ? ms
                : dv.TryGetValue<double>(out var value) ? value
                : 0;
            nodes.Add((date, node));
        }
        foreach (var (mgdl, date) in manual)
        {
            var ms = (long)(date * 1000);
            nodes.Add((ms, new JsonObject { ["mbg"] = mgdl, ["date"] = ms, ["type"] = "mbg" }));
        }
        // Newest first; a stable sort keeps readings of the same time in their order.
        return new JsonArray(nodes.OrderByDescending(n => n.Date).Select(n => n.Node).ToArray());
    }
}
