using System.Globalization;
using System.Text.Json.Nodes;
using LFHub.Engine.State;
using LFHub.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace LFHub.Tests.State;

/// <summary>
/// Fork: Trio's smoothed BG as Trio uploads it with each loop, as LoopFollow's TrioSmoothing.swift
/// pairs it with the readings, and the hub following a Trio device's smoothing.
/// </summary>
public class TrioSmoothingTests
{
    private const double Base = 1_800_000_000;

    /// Real readings, and the BG Trio uploaded with its loop on each; its smoothing went on after the first.
    private static readonly int[] Raw = [290, 287, 257, 239, 216];
    private static readonly int[] Trio = [290, 289, 274, 257, 235];

    private static List<TrioSmoothing.Point> Readings() =>
        [.. Raw.Select((sgv, i) => new TrioSmoothing.Point(Base + i * 300, sgv))];

    private static List<TrioSmoothing.Loop> Loops(int count = 5) =>
        [.. Trio.Take(count).Select((bg, i) => new TrioSmoothing.Loop(Base + i * 300 + 9, bg))];

    private const double Now = Base + 4 * 300 + 30;

    [Fact]
    public void EachReading_TakesTheBgTrioUploadedWithItsLoop() =>
        Assert.Equal(Trio.Select(bg => (double?)bg), TrioSmoothing.LoopValues(Readings(), Loops()));

    [Fact]
    public void Readings_ShowTriosValuesWithTheArrowOfTheirSlope()
    {
        var shown = TrioSmoothing.Shown(Readings(), Loops(), Now);
        Assert.Equal(Trio, shown.Select(s => s!.Value.Sgv));
        Assert.Equal("DoubleDown", shown[^1]!.Value.Direction);
        Assert.Null(shown[0]!.Value.Direction);
    }

    [Fact]
    public void TheNewestReading_WaitsForTriosLoop_ThenShowsRawIfTrioIsNotLooping()
    {
        Assert.Null(TrioSmoothing.Shown(Readings(), Loops(4), Now)[^1]);
        Assert.Equal(216, TrioSmoothing.Shown(Readings(), Loops(4), Base + 4 * 300 + TrioSmoothing.LoopWait + 1)[^1]!.Value.Sgv);
    }

    [Fact]
    public void ACopyTrioPassedOver_IsLeftOut()
    {
        var readings = Readings();
        readings.Insert(2, new TrioSmoothing.Point(Base + 580, 256));
        var shown = TrioSmoothing.Shown(readings, Loops(), Now);
        Assert.Null(shown[2]);
        Assert.Equal(274, shown[3]!.Value.Sgv);
    }

    [Fact]
    public void ALoopAfterAFingerStick_IsNotTakenForTheReadingBefore()
    {
        var readings = Readings();
        readings.Add(new TrioSmoothing.Point(Base + 4 * 300 + 5, 100, IsManual: true));
        var values = TrioSmoothing.LoopValues(readings, Loops());
        Assert.Null(values[4]);
        Assert.Null(values[5]);
    }

    [Fact]
    public void ThreeLoopsOffTheReading_MeanSmoothing()
    {
        Assert.True(TrioSmoothing.Smoothing(Loops(), Readings(), Now));
        var rawLoops = Raw.Select((sgv, i) => new TrioSmoothing.Loop(Base + i * 300 + 9, sgv));
        Assert.Null(TrioSmoothing.Smoothing(rawLoops, Readings(), Now));
    }

    [Fact]
    public void EightLoopsOnTheRawValue_OrOneOffInTwelve_MeanNoSmoothing()
    {
        var readings = Enumerable.Range(0, 12).Select(i => new TrioSmoothing.Point(Base + i * 300, 100 + i * 7 % 40)).ToList();
        var loops = readings.Select(r => new TrioSmoothing.Loop(r.Date + 9, r.Sgv)).ToList();
        const double later = Base + 11 * 300 + 30;
        Assert.False(TrioSmoothing.Smoothing(loops, readings, later));
        loops[9] = loops[9] with { Bg = loops[9].Bg + 1 };
        Assert.False(TrioSmoothing.Smoothing(loops, readings, later));
        loops[10] = loops[10] with { Bg = loops[10].Bg + 1 };
        Assert.Null(TrioSmoothing.Smoothing(loops, readings, later));
    }

    [Fact]
    public void WithoutRecentLoops_NothingIsDecided()
    {
        Assert.Null(TrioSmoothing.Smoothing(Loops(), Readings(), Base + 3 * 3600));
        Assert.Null(TrioSmoothing.Smoothing([], Readings(), Now));
    }

    // MARK: - The hub following Trio

    private static string Iso(double unix) =>
        DateTime.UnixEpoch.AddSeconds(unix).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// A Nightscout with the real readings, whose devicestatus answers each read with Trio's next loop,
    /// from <paramref name="device"/>; the hub reads it <paramref name="reads"/> times.
    private static async Task<PatientState> Patient(Func<DateTime> clock, int reads, string device = "Trio")
    {
        var entries = new JsonArray([.. Enumerable.Range(0, Raw.Length).Reverse().Select(i => (JsonNode)new JsonObject
        {
            ["sgv"] = Raw[i],
            ["date"] = (long)((Base + i * 300) * 1000),
            ["direction"] = "Flat",
            ["type"] = "sgv",
        })]);
        var loop = 0;
        var ns = new FakeNightscout()
            .Route("/api/v1/entries.json", entries.ToJsonString())
            .Route("/api/v1/devicestatus.json", _ =>
            {
                var i = Math.Min(loop++, Raw.Length - 1);
                return new JsonArray(new JsonObject
                {
                    ["device"] = device,
                    ["created_at"] = Iso(Base + i * 300 + 10),
                    ["openaps"] = new JsonObject
                    {
                        ["suggested"] = new JsonObject { ["bg"] = Trio[i], ["timestamp"] = Iso(Base + i * 300 + 9) },
                    },
                }).ToJsonString();
            });
        var state = new PatientState(new HttpClient(ns), "https://ns.example.org", null, NullLogger.Instance) { UtcNow = clock };
        for (var r = 0; r < reads; r++) await state.RefreshAsync(true, TestContext.Current.CancellationToken);
        return state;
    }

    private static DateTime At(double unix) => DateTime.UnixEpoch.AddSeconds(unix);

    [Fact]
    public async Task WhileTrioSmooths_TheLiveActivityShowsTriosValue()
    {
        var now = At(Now);
        using var state = await Patient(() => now, reads: 5);
        Assert.True(state.TrioSmooths);
        var snapshot = state.BuildSnapshot(ClientSettings.Default, now)!;
        Assert.Equal(235, snapshot["glucose"]!.GetValue<double>());
        Assert.Equal(-22, snapshot["delta"]!.GetValue<double>());
        Assert.Equal(235, state.LatestReading?.Mgdl);
        Assert.Equal("DoubleDown", state.LatestDirection);
        // The bundle keeps the raw readings: LoopFollow pairs them with Trio's loops itself.
        var entries = state.BundleChanges(0, null)["parts"]!["entries"]!["data"]!.AsArray();
        Assert.Equal(216, entries[0]!["sgv"]!.GetValue<int>());
    }

    [Fact]
    public async Task TheNewestReading_WaitsForTriosLoop_ThenShowsRaw()
    {
        var now = At(Now);
        using var state = await Patient(() => now, reads: 4);
        Assert.True(state.TrioSmooths);
        Assert.Equal(257, state.BuildSnapshot(ClientSettings.Default, now)!["glucose"]!.GetValue<double>());
        now = At(Base + 4 * 300 + TrioSmoothing.LoopWait + 1);
        Assert.Equal(216, state.BuildSnapshot(ClientSettings.Default, now)!["glucose"]!.GetValue<double>());
    }

    [Fact]
    public async Task AnotherLoopingApp_IsNeverTakenForTrioSmoothing()
    {
        var now = At(Now);
        using var state = await Patient(() => now, reads: 5, device: "openaps://phone");
        Assert.False(state.TrioSmooths);
        Assert.Equal(216, state.BuildSnapshot(ClientSettings.Default, now)!["glucose"]!.GetValue<double>());
    }
}
