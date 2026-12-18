using System.Globalization;
using System.Text.Json.Nodes;

namespace LFHub.Engine.State;

/// <summary>
/// Fork: while the Trio device smooths its glucose, the hub shows and alarms on what Trio's algorithm
/// sees, as LoopFollow does: the Live Activity's BG, delta and arrow, the badge, Speak BG and the BG
/// alarms take the smoothed readings. The hub follows Trio on and off by itself, from Trio's loops:
/// each loop's BG in Nightscout is the value its algorithm ran on, while the readings stay raw. The
/// bundle keeps the raw readings; LoopFollow smooths them itself.
/// </summary>
public sealed partial class PatientState
{
    /// <summary>Trio's loops of the last 2 hours: when each ran and the BG it ran on.</summary>
    private readonly List<TrioSmoothing.Loop> _loops = [];

    /// <summary>Whether the last 2 hours of loops were read once, as after a restart.</summary>
    private bool _loopsSeeded;

    private bool _smoothing;
    private DateTime _smoothingSince;

    /// <summary>Whether the Trio device smooths its glucose, as its loops show.</summary>
    public bool TrioSmooths
    {
        get
        {
            lock (_lock) return _smoothing;
        }
    }

    /// <summary>Takes the loops of a devicestatus response; the first time, the last 2 hours of them too.</summary>
    private async Task NoteLoopsAsync(JsonNode? response, CancellationToken ct)
    {
        JsonNode? earlier = null;
        if (!_loopsSeeded)
        {
            _loopsSeeded = true;
            try
            {
                earlier = await GetAsync("devicestatus", "/api/v1/devicestatus.json", new Dictionary<string, string>
                {
                    ["find[created_at][$gte]"] = UtcNow().AddHours(-2).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                    ["find[openaps][$exists]"] = "true",
                    ["count"] = "60",
                }, ct);
            }
            catch (FetchFailed)
            {
                _loopsSeeded = false;
            }
        }
        lock (_lock)
        {
            AddLoops(earlier);
            AddLoops(response);
            var since = Swift.Unix(UtcNow()) - 2 * 3600;
            _loops.RemoveAll(l => l.Date < since);
            EvaluateSmoothing();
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

    /// <summary>Whether Trio smooths now, from its loops and the readings; a change shows at once. Under the lock.</summary>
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
        if (on) _smoothingSince = UtcNow();
        _log.LogInformation("Trio smoothing is {State}: showing {Shown}", on ? "on" : "off", on ? "smoothed BG" : "the sensor's BG");
        ApplySmoothing(_bg);
        ApplySmoothing(_bgShown);
    }

    /// <summary>
    /// Gives the readings their smoothed values while Trio smooths: from the day before its smoothing
    /// went on, which Trio smooths when it goes on. Under the lock.
    /// </summary>
    private void ApplySmoothing(Bg? bg)
    {
        if (bg is null) return;
        if (!_smoothing)
        {
            bg.Smoothed = null;
            return;
        }
        var from = Swift.Unix(_smoothingSince) - 24 * 3600;
        var points = Points(bg.Readings);
        var values = TrioSmoothing.SmoothedWithArrows(points);
        var smoothed = new Dictionary<double, (int Sgv, string? Direction)>();
        for (var i = 0; i < points.Count; i++)
            if (!points[i].IsManual && points[i].Date >= from) smoothed[points[i].Date] = values[i];
        bg.Smoothed = smoothed;
    }

    private static List<TrioSmoothing.Point> Points(List<Reading> readings) =>
        [.. readings.Select(r => new TrioSmoothing.Point(r.Date, r.Sgv, r.IsManual))];

    private sealed partial record Bg
    {
        /// <summary>While the Trio device smooths, each sensor reading's smoothed value and arrow, by date.</summary>
        public Dictionary<double, (int Sgv, string? Direction)>? Smoothed { get; set; }

        /// <summary>A reading as Trio's algorithm sees it.</summary>
        private Reading Shown(Reading reading) =>
            Smoothed is { } smoothed && smoothed.TryGetValue(reading.Date, out var value)
                ? reading with { Sgv = value.Sgv, Direction = value.Direction }
                : reading;
    }
}
