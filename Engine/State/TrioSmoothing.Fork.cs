namespace LFHub.Engine.State;

/// <summary>
/// Fork: Trio's glucose smoothing, ported line for line from Trio's
/// FetchGlucoseManager.applyExponentialSmoothingAndStore with the same settings, as LoopFollow's
/// TrioSmoothing.swift has it. Trio uploads its readings raw; while its smoothing is on, each loop's
/// BG in Nightscout is the smoothed value its algorithm ran on. The hub tells the two apart to know
/// when Trio smooths, and then shows and alarms on what Trio sees.
/// </summary>
internal static class TrioSmoothing
{
    /// <param name="Date">Seconds since 1970.</param>
    /// <param name="IsManual">A finger stick: never smoothed, as in Trio.</param>
    internal readonly record struct Point(double Date, int Sgv, bool IsManual = false);

    /// <param name="Date">When the loop ran, seconds since 1970.</param>
    /// <param name="Bg">The BG it ran on, mg/dL.</param>
    internal readonly record struct Loop(double Date, double Bg);

    /// <summary>Trio's readings are at least this far apart; a closer one is dropped as it arrives.</summary>
    internal const double FilterTime = 3.5 * 60;

    private const int MinimumWindowSize = 4;
    private const int MaximumAllowedGapMinutes = 12;
    private const int XDripErrorGlucose = 38;
    private const decimal MinimumSmoothedGlucose = 39m;
    private const decimal FirstOrderWeight = 0.4m;
    private const decimal FirstOrderAlpha = 0.5m;
    private const decimal SecondOrderAlpha = 0.4m;
    private const decimal SecondOrderBeta = 1.0m;

    /// <summary>
    /// Each reading's smoothed value, in the order given. Sensor readings within 3.5 minutes after a
    /// kept one take its value; finger sticks keep their own.
    /// </summary>
    internal static int[] Smoothed(IReadOnlyList<Point> readings)
    {
        var result = readings.Select(r => r.Sgv).ToArray();
        var order = Enumerable.Range(0, readings.Count)
            .Where(i => !readings[i].IsManual)
            .OrderBy(i => readings[i].Date)
            .ToList();
        var kept = new List<int>();
        var follows = new Dictionary<int, int>();
        foreach (var index in order)
        {
            if (kept.Count > 0 && readings[index].Date - FilterTime <= readings[kept[^1]].Date)
            {
                follows[index] = kept[^1];
                continue;
            }
            kept.Add(index);
        }
        var values = SmoothedInOrder(kept.Select(i => readings[i]).ToList());
        for (var k = 0; k < kept.Count; k++) result[kept[k]] = values[k];
        foreach (var (index, keptIndex) in follows) result[index] = result[keptIndex];
        return result;
    }

    /// <summary>
    /// Each reading's smoothed value and Nightscout arrow, in the order given: the arrow from the
    /// sensor reading before. One within 3.5 minutes of the one before shares its value and arrow;
    /// finger sticks keep their value and get no arrow.
    /// </summary>
    internal static (int Sgv, string? Direction)[] SmoothedWithArrows(IReadOnlyList<Point> readings)
    {
        var values = Smoothed(readings);
        var arrows = new string?[readings.Count];
        Point? lastKept = null;
        string? lastArrow = null;
        foreach (var index in Enumerable.Range(0, readings.Count).Where(i => !readings[i].IsManual).OrderBy(i => readings[i].Date))
        {
            var reading = readings[index] with { Sgv = values[index] };
            if (lastKept is { } kept && reading.Date - kept.Date <= FilterTime)
            {
                arrows[index] = lastArrow;
            }
            else
            {
                lastArrow = lastKept is { } before ? Direction(before, reading) : null;
                arrows[index] = lastArrow;
                lastKept = reading;
            }
        }
        return [.. values.Select((v, i) => (v, arrows[i]))];
    }

    /// <summary>
    /// Smoothed values of sensor readings oldest first, as Trio stores them: each run of readings
    /// without a gap of 12 minutes or more, or an xDrip error value of 38, is smoothed from its start;
    /// a run of fewer than 4 keeps its raw values, at least 39. Each value depends only on the readings
    /// before it, as each run in Trio smooths up to the newest.
    /// </summary>
    internal static int[] SmoothedInOrder(IReadOnlyList<Point> data)
    {
        var result = data.Select(r => r.Sgv).ToArray();
        if (data.Count == 0) return result;
        var start = 0;
        for (var index = 1; index <= data.Count; index++)
        {
            var ends = index == data.Count
                || (int)Math.Round((data[index].Date - data[index - 1].Date) / 60.0, MidpointRounding.AwayFromZero) >= MaximumAllowedGapMinutes
                || data[index].Sgv == XDripErrorGlucose;
            if (!ends) continue;
            SmoothRun(data, start, index, result);
            // A 38 is no reading for smoothing; the run after it starts past it.
            start = index < data.Count && data[index].Sgv == XDripErrorGlucose ? index + 1 : index;
        }
        return result;
    }

    private static void SmoothRun(IReadOnlyList<Point> data, int start, int end, int[] result)
    {
        if (start >= end) return;
        var count = end - start;
        if (count < MinimumWindowSize)
        {
            for (var i = start; i < end; i++) result[i] = (int)Math.Max(data[i].Sgv, MinimumSmoothedGlucose);
            return;
        }

        // ---- 1st order smoothing ----
        var firstOrder = new decimal[count];
        var firstOrderCurrent = (decimal)data[start].Sgv;
        firstOrder[0] = firstOrderCurrent;
        for (var k = 1; k < count; k++)
        {
            var raw = (decimal)data[start + k].Sgv;
            firstOrderCurrent += FirstOrderAlpha * (raw - firstOrderCurrent);
            firstOrder[k] = firstOrderCurrent;
        }

        // ---- 2nd order smoothing ----
        var secondOrder = new decimal[count];
        var previousSmoothed = (decimal)data[start].Sgv;
        var previousDelta = (decimal)(data[start + 1].Sgv - data[start].Sgv);
        secondOrder[0] = previousSmoothed;
        for (var k = 1; k < count; k++)
        {
            var raw = (decimal)data[start + k].Sgv;
            var nextSmoothed = SecondOrderAlpha * raw + (1 - SecondOrderAlpha) * (previousSmoothed + previousDelta);
            var nextDelta = SecondOrderBeta * (nextSmoothed - previousSmoothed) + (1 - SecondOrderBeta) * previousDelta;
            previousSmoothed = nextSmoothed;
            previousDelta = nextDelta;
            secondOrder[k] = nextSmoothed;
        }

        // ---- Weighted blend ----
        for (var k = 0; k < count; k++)
        {
            var blended = FirstOrderWeight * firstOrder[k] + (1 - FirstOrderWeight) * secondOrder[k];
            result[start + k] = (int)Math.Max(Math.Round(blended, 0, MidpointRounding.AwayFromZero), MinimumSmoothedGlucose);
        }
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
    /// Whether Trio's loops ran on smoothed values: on when 3 or more of its last 12 loops ran on a
    /// value other than the reading they ran after, off when its last 8 all ran on it, or at most 1 of
    /// 12 did not; null while that is not clear yet. Loops older than 2 hours, and loops after a finger
    /// stick, count for nothing. A reading can differ by a point now and then without smoothing, when
    /// Nightscout keeps another uploader's copy of it.
    /// </summary>
    internal static bool? Smoothing(IEnumerable<Loop> loops, IReadOnlyList<Point> readings, double nowUnix)
    {
        var sensor = readings.Where(r => !r.IsManual).OrderBy(r => r.Date).ToList();
        if (sensor.Count == 0) return null;
        var manual = readings.Where(r => r.IsManual).Select(r => r.Date).ToList();
        var since = nowUnix - 2 * 3600;
        var byReading = new SortedDictionary<double, bool>();
        foreach (var loop in loops.Where(l => l.Date >= since).OrderBy(l => l.Date))
        {
            var reading = sensor.LastOrDefault(r => r.Date <= loop.Date + 5);
            if (reading == default || loop.Date - reading.Date >= 6 * 60) continue;
            if (manual.Exists(m => m > reading.Date && m <= loop.Date + 5)) continue;
            byReading[reading.Date] = (int)Math.Round(loop.Bg, MidpointRounding.AwayFromZero) == reading.Sgv;
        }
        var matched = byReading.Values.TakeLast(12).ToList();
        var differ = matched.Count(same => !same);
        if (differ >= 3) return true;
        if (matched.Count >= 8 && matched.TakeLast(8).All(same => same)) return false;
        if (matched.Count >= 12 && differ <= 1) return false;
        return null;
    }
}
