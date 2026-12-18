using System.Text.Json.Nodes;

namespace LFHub.Engine.State;

/// <summary>
/// Fork: while the Trio device smooths its glucose, the hub takes Trio's smoothed BG, the value Trio
/// uploads with each loop, in place of the raw reading, as LoopFollow does: the Live Activity's BG,
/// delta and arrow, the badge, Speak BG and the BG alarms. The hub follows Trio on and off by itself:
/// while Trio smooths, the two values it uploads for a reading differ. It smooths nothing itself. The
/// bundle keeps the raw readings; LoopFollow pairs them with Trio's loops itself.
/// </summary>
public sealed partial class PatientState
{
    /// <summary>Trio's loops the hub has read: when each ran and the BG it uploaded.</summary>
    private readonly List<TrioSmoothing.Loop> _loops = [];

    private static readonly TimeSpan LoopsKept = TimeSpan.FromHours(6);

    private bool _smoothing;

    /// <summary>Whether the Trio device smooths its glucose, as its uploads show.</summary>
    public bool TrioSmooths
    {
        get
        {
            lock (_lock) return _smoothing;
        }
    }

    /// <summary>Takes the loop of a devicestatus response: Trio's value for a reading shows at once.</summary>
    private void NoteLoops(JsonNode? response)
    {
        lock (_lock)
        {
            AddLoops(response);
            var since = Swift.Unix(UtcNow()) - LoopsKept.TotalSeconds;
            _loops.RemoveAll(l => l.Date < since);
            EvaluateSmoothing();
            ApplySmoothing(_bg);
            if (!ReferenceEquals(_bgShown, _bg)) ApplySmoothing(_bgShown);
        }
    }

    private void AddLoops(JsonNode? response)
    {
        if (response is not JsonArray records) return;
        foreach (var record in records.OfType<JsonObject>())
        {
            if (Swift.Str(record, "device") != "Trio" || Swift.Obj(record, "openaps") is not { } openaps) continue;
            if ((Swift.Obj(openaps, "suggested") ?? Swift.Obj(openaps, "enacted")) is not { } eos) continue;
            if (Swift.Dbl(eos, "bg") is not { } bg || bg <= 0) continue;
            var date = Swift.IsoPrefix(Swift.Str(eos, "deliverAt") ?? Swift.Str(eos, "timestamp"))
                ?? Swift.ParseDate(Swift.Str(record, "created_at"));
            if (date is not { } at || _loops.Exists(l => l.Date == at)) continue;
            _loops.Add(new TrioSmoothing.Loop(at, bg));
        }
    }

    /// <summary>Whether Trio smooths now, from its loops and the readings. Under the lock.</summary>
    private void EvaluateSmoothing()
    {
        bool? smoothing = _status.Device switch
        {
            "" => null,
            "Trio" => _bg is null ? null : TrioSmoothing.Smoothing(_loops, Points(_bg.Readings), Swift.Unix(UtcNow())),
            _ => false,
        };
        if (smoothing is not { } on || on == _smoothing) return;
        _smoothing = on;
        _log.LogInformation("Trio smoothing is {State}: showing {Shown}", on ? "on" : "off", on ? "Trio's smoothed BG" : "the raw BG");
    }

    /// <summary>
    /// Gives the readings Trio's values while it smooths. The newest reading, while Trio has yet to
    /// loop on it, is left out until it does, or shows raw after <see cref="TrioSmoothing.LoopWait"/>;
    /// meanwhile devicestatus is read again soon. Under the lock.
    /// </summary>
    private void ApplySmoothing(Bg? bg)
    {
        if (bg is null) return;
        bg.Waiting = null;
        if (!_smoothing)
        {
            bg.Trio = null;
            return;
        }
        var now = UtcNow();
        var points = Points(bg.Readings);
        var shown = TrioSmoothing.Shown(points, _loops, Swift.Unix(now));
        var trio = new Dictionary<double, (int Sgv, string? Direction)?>();
        for (var i = 0; i < points.Count; i++)
            if (!points[i].IsManual) trio[points[i].Date] = shown[i];
        bg.Trio = trio;
        bg.Clock = UtcNow;
        var newest = points.Where(p => !p.IsManual).Select(p => p.Date).DefaultIfEmpty().Max();
        if (trio.TryGetValue(newest, out var value) && value is null && Swift.Unix(now) - newest < TrioSmoothing.LoopWait)
        {
            bg.Waiting = (newest, Swift.FromUnix(newest + TrioSmoothing.LoopWait));
            var soon = now.AddSeconds(15);
            if (_due[Endpoint.DeviceStatus] > soon) _due[Endpoint.DeviceStatus] = soon;
        }
    }

    private static List<TrioSmoothing.Point> Points(List<Reading> readings) =>
        [.. readings.Select(r => new TrioSmoothing.Point(r.Date, r.Sgv, r.IsManual))];

    private sealed partial record Bg
    {
        /// <summary>While the Trio device smooths, each sensor reading by date: Trio's value and arrow, or null to leave it out.</summary>
        public Dictionary<double, (int Sgv, string? Direction)?>? Trio { get; set; }

        /// <summary>The newest reading while it waits for Trio's loop, and when it shows raw instead.</summary>
        public (double Date, DateTime Until)? Waiting { get; set; }

        public Func<DateTime>? Clock { get; set; }

        /// <summary>A reading as Trio ran on it; null to leave it out.</summary>
        private Reading? Shown(Reading reading)
        {
            if (Trio is not { } trio || !trio.TryGetValue(reading.Date, out var value)) return reading;
            if (value is { } v) return reading with { Sgv = v.Sgv, Direction = v.Direction };
            if (Waiting is { } waiting && waiting.Date == reading.Date && Clock?.Invoke() >= waiting.Until) return reading;
            return null;
        }
    }
}
