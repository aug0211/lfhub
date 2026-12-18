namespace LFHub.Engine.State;

/// <summary>
/// Fork: Trio's smoothed BG, exactly as Trio uploads it, as LoopFollow's TrioSmoothing.swift has it.
/// Trio uploads each reading raw to Nightscout, and with each loop the BG its algorithm ran on, which
/// is smoothed while Trio's Smooth Glucose Value is on. The hub smooths nothing: it pairs each loop
/// with the reading it ran on, tells from the pairs whether Trio smooths, and while it does takes
/// Trio's values instead of the raw readings.
/// </summary>
internal static class TrioSmoothing
{
    /// <param name="Date">Seconds since 1970.</param>
    /// <param name="IsManual">A finger stick: Trio runs on its own value.</param>
    internal readonly record struct Point(double Date, int Sgv, bool IsManual = false);

    /// <param name="Date">When the loop ran, seconds since 1970.</param>
    /// <param name="Bg">The BG it ran on, mg/dL, as Trio uploaded it.</param>
    internal readonly record struct Loop(double Date, double Bg);

    /// <summary>Trio keeps one reading in 3.5 minutes, and loops 5 to 20 seconds after each.</summary>
    internal const double ReadingGap = 3.5 * 60;

    /// <summary>How long the newest reading waits for Trio to loop on it before it shows raw: longer, Trio is not looping.</summary>
    internal const double LoopWait = 120;

    /// <summary>
    /// The BG of the latest loop that ran on each reading, in the order given: null for a finger stick
    /// and for a reading no loop ran on. A loop runs on the newest sensor reading before it, within 6
    /// minutes, unless a finger stick came between.
    /// </summary>
    internal static double?[] LoopValues(IReadOnlyList<Point> readings, IEnumerable<Loop> loops)
    {
        var values = new double?[readings.Count];
        foreach (var (index, bg) in Pairs(readings, loops)) values[index] = bg;
        return values;
    }

    /// <summary>
    /// The readings as Trio ran on them, in the order given: Trio's value and arrow where a loop ran on
    /// the reading, else the raw value. Null for a reading to leave out: the newest one while Trio has
    /// yet to loop on it (for <see cref="LoopWait"/>), so Trio's latest stays shown, and one Trio passed
    /// over for a reading it looped on less than 3.5 minutes later. The arrow is Nightscout's for the
    /// slope from the reading shown before.
    /// </summary>
    internal static (int Sgv, string? Direction)?[] Shown(IReadOnlyList<Point> readings, IEnumerable<Loop> loops, double nowUnix)
    {
        var values = LoopValues(readings, loops);
        var sensor = Enumerable.Range(0, readings.Count)
            .Where(i => !readings[i].IsManual)
            .OrderBy(i => readings[i].Date)
            .ToList();
        var looped = sensor.Where(i => values[i] is not null).Select(i => readings[i].Date).ToList();
        var result = new (int Sgv, string? Direction)?[readings.Count];
        for (var i = 0; i < readings.Count; i++) result[i] = (readings[i].Sgv, null);
        Point? previous = null;
        for (var position = 0; position < sensor.Count; position++)
        {
            var index = sensor[position];
            var reading = readings[index];
            if (values[index] is null)
            {
                var passedOver = looped.Exists(d => d > reading.Date && d - reading.Date < ReadingGap);
                var waiting = position == sensor.Count - 1 && looped.Count > 0 && nowUnix - reading.Date < LoopWait;
                if (passedOver || waiting)
                {
                    result[index] = null;
                    continue;
                }
            }
            var shown = values[index] is { } bg
                ? reading with { Sgv = (int)Math.Round(bg, MidpointRounding.AwayFromZero) }
                : reading;
            result[index] = (shown.Sgv, previous is { } before ? Direction(before, shown) : null);
            previous = shown;
        }
        return result;
    }

    /// <summary>Each reading a loop ran on, by index, with the BG of the latest such loop.</summary>
    private static Dictionary<int, double> Pairs(IReadOnlyList<Point> readings, IEnumerable<Loop> loops)
    {
        var sensor = Enumerable.Range(0, readings.Count)
            .Where(i => !readings[i].IsManual)
            .OrderBy(i => readings[i].Date)
            .ToList();
        var manual = readings.Where(r => r.IsManual).Select(r => r.Date).ToList();
        var result = new Dictionary<int, double>();
        foreach (var loop in loops.OrderBy(l => l.Date))
        {
            var found = sensor.FindLastIndex(i => readings[i].Date <= loop.Date + 5);
            if (found < 0) continue;
            var index = sensor[found];
            if (loop.Date - readings[index].Date >= 6 * 60) continue;
            if (manual.Exists(m => m > readings[index].Date && m <= loop.Date + 5)) continue;
            result[index] = loop.Bg;
        }
        return result;
    }

    /// <summary>Nightscout's arrow for the slope between two readings, in mg/dL per minute; null across more than 15 minutes.</summary>
    internal static string? Direction(Point older, Point newer)
    {
        var minutes = (newer.Date - older.Date) / 60;
        if (minutes <= 0 || minutes > 15) return null;
        var slope = (newer.Sgv - older.Sgv) / minutes;
        return slope switch
        {
            <= -3.5 => "DoubleDown",
            <= -2 => "SingleDown",
            <= -1 => "FortyFiveDown",
            <= 1 => "Flat",
            <= 2 => "FortyFiveUp",
            <= 3.5 => "SingleUp",
            _ => "DoubleUp",
        };
    }

    /// <summary>
    /// Whether Trio's loops ran on smoothed values, from the two values Trio uploads for each reading:
    /// on when 3 or more of its last 12 loops ran on a value other than the reading's, off when its last
    /// 8 all ran on it, or at most 1 of 12 did not; null while that is not clear yet. Loops older than 2
    /// hours count for nothing. A reading can differ by a point now and then without smoothing, when
    /// Nightscout keeps another uploader's copy of it.
    /// </summary>
    internal static bool? Smoothing(IEnumerable<Loop> loops, IReadOnlyList<Point> readings, double nowUnix)
    {
        var since = nowUnix - 2 * 3600;
        var matched = Pairs(readings, loops.Where(l => l.Date >= since))
            .OrderBy(p => readings[p.Key].Date)
            .Select(p => (int)Math.Round(p.Value, MidpointRounding.AwayFromZero) == readings[p.Key].Sgv)
            .TakeLast(12)
            .ToList();
        var differ = matched.Count(same => !same);
        if (differ >= 3) return true;
        if (matched.Count >= 8 && matched.TakeLast(8).All(same => same)) return false;
        if (matched.Count >= 12 && differ <= 1) return false;
        return null;
    }
}
