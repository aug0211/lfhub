using System.Text.Json.Nodes;

namespace LFHub.Engine.State;

public sealed partial class PatientState
{
    /// <summary>
    /// Fork: the readings a BG widget graphs, from <paramref name="since"/>, oldest first, as LoopFollow's
    /// LARecentReadings keeps them: <c>date</c> in Unix seconds and <c>mgdl</c>. The readings the
    /// snapshot is built from (<see cref="BuildSnapshot"/>).
    /// </summary>
    public JsonArray WidgetReadings(DateTime since)
    {
        lock (_lock)
        {
            var bg = _bg?.Window(1) is { Count: >= 2 } current ? current : _bgShown?.Window(1) ?? [];
            var from = Swift.Unix(since);
            var readings = new JsonArray();
            foreach (var r in bg)
            {
                if (r.Date >= from && r.Sgv > 0)
                    readings.Add((JsonNode)new JsonObject { ["date"] = r.Date, ["mgdl"] = (double)r.Sgv });
            }
            return readings;
        }
    }
}
