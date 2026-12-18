using System.Globalization;
using System.Text.Json.Nodes;
using LFHub.Engine.State;
using LFHub.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace LFHub.Tests.State;

/// <summary>
/// Fork: Trio's glucose smoothing as LoopFollow's TrioSmoothing.swift ports it, and the hub following
/// a Trio device's smoothing from its loops.
/// </summary>
public class TrioSmoothingTests
{
    /// Thirty real readings; the 4:20 PM one (raw 287) is the one Trio's loop ran on as 289.
    private static readonly int[] RealValues =
    [
        271, 248, 235, 229, 225, 238, 240, 238, 228, 222, 226, 223, 239, 264, 288,
        303, 316, 301, 284, 285, 283, 290, 295, 292, 286, 294, 290, 290, 287, 257,
    ];

    private static readonly double[] RealTimes =
    [
        0, 300, 600, 901, 1200, 1500, 1800, 2101, 2401, 2700, 3000, 3301, 3601, 3901, 4200,
        4501, 4800, 5100, 5400, 5700, 6000, 6301, 6601, 6900, 7201, 7500, 7800, 8101, 8401, 8701,
    ];

    private static readonly int[] RealSmoothed =
    [
        271, 253, 236, 226, 221, 227, 235, 240, 238, 231, 226, 222, 227, 245, 270,
        295, 316, 318, 306, 291, 280, 278, 284, 289, 291, 294, 294, 292, 289, 273,
    ];

    private const double Base = 1_800_000_000;

    private static List<TrioSmoothing.Point> Points(int[] values, double[] times) =>
        [.. values.Select((v, i) => new TrioSmoothing.Point(Base + times[i], v))];

    [Fact]
    public void RealReadings_AreSmoothedAsTrioDoes() =>
        Assert.Equal(RealSmoothed, TrioSmoothing.Smoothed(Points(RealValues, RealTimes)));

    [Fact]
    public void TheOrderGiven_DoesNotMatter()
    {
        var backward = Points(RealValues, RealTimes);
        backward.Reverse();
        Assert.Equal(Enumerable.Reverse(RealSmoothed), TrioSmoothing.Smoothed(backward));
    }

    [Fact]
    public void AfterAGap_FewerThanFourReadingsStayRaw()
    {
        double[] times = [0, 300, 600, 900, 1200, 1500, 2700, 3000, 3300];
        int[] values = [100, 104, 110, 118, 124, 131, 150, 152, 149];
        int[] short3 = [100, 103, 108, 114, 121, 128, 150, 152, 149];
        int[] grown = [100, 103, 108, 114, 121, 128, 150, 152, 151, 149];
        Assert.Equal(short3, TrioSmoothing.Smoothed(Points(values, times)));
        Assert.Equal(grown, TrioSmoothing.Smoothed(Points([.. values, 147], [.. times, 3600])));
    }

    [Fact]
    public void FingerSticks_KeepTheirValueAndAreLeftOut()
    {
        var input = Points(RealValues, RealTimes);
        input.Insert(15, new TrioSmoothing.Point(Base + 4300, 400, IsManual: true));
        var smoothed = TrioSmoothing.Smoothed(input).ToList();
        Assert.Equal(400, smoothed[15]);
        smoothed.RemoveAt(15);
        Assert.Equal(RealSmoothed, smoothed);
    }

    [Fact]
    public void AReadingWithinThreeAndAHalfMinutes_TakesTheValueBefore()
    {
        var input = Points(RealValues, RealTimes);
        input.Add(new TrioSmoothing.Point(Base + 8761, 200));
        Assert.Equal(273, TrioSmoothing.Smoothed(input)[^1]);
    }

    [Fact]
    public void Arrows_FollowTheSmoothedSlope()
    {
        var result = TrioSmoothing.SmoothedWithArrows(Points(RealValues, RealTimes));
        Assert.Equal(273, result[^1].Sgv);
        Assert.Equal("SingleDown", result[^1].Direction);
        Assert.Null(result[0].Direction);
        var older = new TrioSmoothing.Point(0, 100);
        string? Arrow(int delta) => TrioSmoothing.Direction(older, new TrioSmoothing.Point(300, 100 + delta));
        Assert.Equal("Flat", Arrow(5));
        Assert.Equal("FortyFiveDown", Arrow(-5));
        Assert.Equal("SingleUp", Arrow(15));
        Assert.Equal("DoubleDown", Arrow(-20));
        Assert.Null(TrioSmoothing.Direction(older, new TrioSmoothing.Point(1200, 100)));
    }

    private static IEnumerable<TrioSmoothing.Loop> Loops(IEnumerable<double> bgs) =>
        bgs.Select((bg, i) => new TrioSmoothing.Loop(Base + RealTimes[i] + 6, bg));

    private const double Now = Base + 8701 + 30;

    [Fact]
    public void ThreeLoopsOffTheReading_MeanSmoothing()
    {
        var input = Points(RealValues, RealTimes);
        var bgs = RealValues.Select(v => (double)v).ToArray();
        Assert.False(TrioSmoothing.Smoothing(Loops(bgs), input, Now));
        bgs[27] += 2;
        bgs[28] += 2;
        Assert.Null(TrioSmoothing.Smoothing(Loops(bgs), input, Now));
        bgs[29] += 16;
        Assert.True(TrioSmoothing.Smoothing(Loops(bgs), input, Now));
        Assert.True(TrioSmoothing.Smoothing(Loops(RealSmoothed.Select(v => (double)v)), input, Now));
    }

    [Fact]
    public void OneReadingAPointOff_LeavesSmoothingOff()
    {
        var bgs = RealValues.Select(v => (double)v).ToArray();
        bgs[22] += 1;
        Assert.False(TrioSmoothing.Smoothing(Loops(bgs), Points(RealValues, RealTimes), Now));
    }

    [Fact]
    public void WithoutRecentLoops_NothingIsDecided()
    {
        var bgs = RealValues.Select(v => (double)v);
        Assert.Null(TrioSmoothing.Smoothing(Loops(bgs), Points(RealValues, RealTimes), Now + 3 * 3600));
        Assert.Null(TrioSmoothing.Smoothing([], Points(RealValues, RealTimes), Now));
    }

    // MARK: - The hub following Trio

    private static string Iso(double unix) =>
        DateTime.UnixEpoch.AddSeconds(unix).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// A Nightscout with the real readings, the newest 20 seconds old, and a loop 6 seconds after each
    /// reading on <paramref name="loopBgs"/>, from <paramref name="device"/>.
    private static (PatientState State, DateTime Now) Patient(int[] loopBgs, string device = "Trio")
    {
        var now = DateTime.UnixEpoch.AddSeconds(Base + 8701 + 20);
        var entries = new JsonArray([.. Enumerable.Range(0, RealValues.Length).Reverse().Select(i => (JsonNode)new JsonObject
        {
            ["sgv"] = RealValues[i],
            ["date"] = (long)((Base + RealTimes[i]) * 1000),
            ["direction"] = "Flat",
            ["type"] = "sgv",
        })]);
        JsonObject Loop(int i) => new()
        {
            ["device"] = device,
            ["created_at"] = Iso(Base + RealTimes[i] + 8),
            ["openaps"] = new JsonObject
            {
                ["suggested"] = new JsonObject { ["bg"] = loopBgs[i], ["timestamp"] = Iso(Base + RealTimes[i] + 6) },
            },
        };
        var allLoops = new JsonArray([.. Enumerable.Range(0, RealValues.Length).Reverse().Select(i => (JsonNode)Loop(i))]);
        var ns = new FakeNightscout()
            .Route("/api/v1/entries.json", entries.ToJsonString())
            .Route("/api/v1/devicestatus.json", r => FakeNightscout.Query(r, "find[openaps][$exists]") == "true"
                ? allLoops.ToJsonString()
                : new JsonArray(Loop(RealValues.Length - 1)).ToJsonString());
        var state = new PatientState(new HttpClient(ns), "https://ns.example.org", null, NullLogger.Instance)
        {
            UtcNow = () => now,
        };
        return (state, now);
    }

    [Fact]
    public async Task WhileTrioSmooths_TheLiveActivityShowsWhatItsAlgorithmSees()
    {
        var (state, now) = Patient(RealSmoothed);
        using var _ = state;
        await state.RefreshAsync(true, TestContext.Current.CancellationToken);
        Assert.True(state.TrioSmooths);
        var snapshot = state.BuildSnapshot(ClientSettings.Default, now)!;
        Assert.Equal(273, snapshot["glucose"]!.GetValue<double>());
        Assert.Equal(-16, snapshot["delta"]!.GetValue<double>());
        Assert.Equal(273, state.LatestReading?.Mgdl);
        Assert.Equal("SingleDown", state.LatestDirection);
        // The app smooths the bundle's readings itself: they stay raw.
        var entries = state.BundleChanges(0, null)["parts"]!["entries"]!["data"]!.AsArray();
        Assert.Equal(257, entries[0]!["sgv"]!.GetValue<int>());
    }

    [Fact]
    public async Task WhileTrioDoesNotSmooth_TheReadingsStayRaw()
    {
        var (state, now) = Patient(RealValues);
        using var _ = state;
        await state.RefreshAsync(true, TestContext.Current.CancellationToken);
        Assert.False(state.TrioSmooths);
        Assert.Equal(257, state.BuildSnapshot(ClientSettings.Default, now)!["glucose"]!.GetValue<double>());
    }

    [Fact]
    public async Task AnotherLoopingApp_IsNeverTakenForTrioSmoothing()
    {
        var (state, now) = Patient(RealSmoothed, device: "openaps://phone");
        using var _ = state;
        await state.RefreshAsync(true, TestContext.Current.CancellationToken);
        Assert.False(state.TrioSmooths);
        Assert.Equal(257, state.BuildSnapshot(ClientSettings.Default, now)!["glucose"]!.GetValue<double>());
    }
}
