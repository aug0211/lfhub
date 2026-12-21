using System.Text.Json.Nodes;
using LFHub.Engine.State;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Nightscout;

/// <summary>
/// Fork: Trio's smoothed glucose. An entry's sgv is the value Trio doses from; rawSgv is the raw CGM
/// reading and sgvKind says which sgv is. Entries without them are raw. The bundle and the alarm data
/// carry the raw reading, unknown (null) for a smoothed entry without one and for Dexcom Share.
/// </summary>
public partial class DexcomShareTests
{
    private static CancellationToken SmoothingCt => TestContext.Current.CancellationToken;

    private static JsonObject Sgv(DateTime at, int sgv, int? raw = null, string? kind = null)
    {
        var o = new JsonObject { ["sgv"] = sgv, ["date"] = (long)(Unix(at) * 1000), ["direction"] = "Flat", ["type"] = "sgv" };
        if (raw is { } r) o["rawSgv"] = r;
        if (kind is not null) o["sgvKind"] = kind;
        return o;
    }

    private static JsonArray BundleEntries(PatientState state) =>
        state.Bundle()["parts"]!["entries"]!["data"]!.AsArray();

    private static string TrioStatus(DateTime at, bool? smoothGlucose)
    {
        var openaps = new JsonObject();
        if (smoothGlucose is { } on) openaps["smoothGlucose"] = on;
        return new JsonArray(new JsonObject
        {
            ["created_at"] = at.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["device"] = "Trio",
            ["openaps"] = openaps,
        }).ToJsonString();
    }

    [Fact]
    public async Task SmoothedEntries_CarryTheirRawReading_ToTheBundleAndTheAlarms()
    {
        var clock = new Clock();
        var state = NightscoutOnly(clock, NightscoutWith(
            Sgv(clock.Now, 61, 52, "smoothed"),
            Sgv(clock.Now.AddMinutes(-5), 70, 66, "smoothed")));
        await state.RefreshAsync(false, SmoothingCt);

        Assert.Equal((clock.Now, 61), state.LatestReading);
        var newest = BundleEntries(state)[0]!;
        Assert.Equal(61, newest["sgv"]!.GetValue<int>());
        Assert.Equal(52, newest["rawSgv"]!.GetValue<int>());
        Assert.Equal("smoothed", newest["sgvKind"]!.GetValue<string>());

        var data = state.BuildAlarmData(ClientSettings.Default, clock.Now)!;
        Assert.Equal([66, 52], data.BgReadings.Select(g => g.RawSgv));
        Assert.Equal([70, 61], data.BgReadings.Select(g => g.Sgv));
        Assert.True(data.SmoothingOn);
    }

    [Fact]
    public async Task EntriesWithoutTheFields_AreRaw()
    {
        var clock = new Clock();
        var state = NightscoutOnly(clock, NightscoutWith(
            Sgv(clock.Now, 61),
            Sgv(clock.Now.AddMinutes(-5), 70)));
        await state.RefreshAsync(false, SmoothingCt);

        var newest = BundleEntries(state)[0]!;
        Assert.Equal(61, newest["rawSgv"]!.GetValue<int>());
        Assert.Null(newest["sgvKind"]);
        var data = state.BuildAlarmData(ClientSettings.Default, clock.Now)!;
        Assert.Equal([70, 61], data.BgReadings.Select(g => g.RawSgv));
        Assert.False(data.SmoothingOn);
        Assert.False(data.SmoothingKnown);
    }

    [Fact]
    public async Task WhileTrioSmooths_AnUntaggedReadingsRawValueIsUnknown()
    {
        // Another uploader's entry may carry Share's copy of the smoothed value: it is no raw reading.
        var clock = new Clock();
        var ns = NightscoutWith(
                Sgv(clock.Now, 61),
                Sgv(clock.Now.AddMinutes(-5), 70, 66, "smoothed"))
            .Route("/api/v1/devicestatus.json", TrioStatus(clock.Now.AddMinutes(-1), true));
        var state = NightscoutOnly(clock, ns);
        await state.RefreshAsync(false, SmoothingCt);

        var data = state.BuildAlarmData(ClientSettings.Default, clock.Now)!;
        Assert.Equal([66, null], data.BgReadings.Select(g => g.RawSgv));
        Assert.True(data.SmoothingOn);
        Assert.True(LFHub.Engine.Alarms.UrgentLow.RawUnavailable(data));
    }

    [Fact]
    public async Task ABridgesCopyOfTriosEntry_IsDropped()
    {
        var clock = new Clock();
        var state = NightscoutOnly(clock, NightscoutWith(
            Sgv(clock.Now.AddSeconds(10), 61),
            Sgv(clock.Now, 61, 52, "smoothed"),
            Sgv(clock.Now.AddMinutes(-5), 70, 66, "smoothed"),
            Sgv(clock.Now.AddMinutes(-10), 75)));
        await state.RefreshAsync(false, SmoothingCt);

        var data = state.BuildAlarmData(ClientSettings.Default, clock.Now.AddSeconds(20))!;
        Assert.Equal([75, 70, 61], data.BgReadings.Select(g => g.Sgv));
        Assert.Equal(52, data.BgReadings[^1].RawSgv);
        Assert.Equal(3, BundleEntries(state).Count);
    }

    [Fact]
    public async Task ASmoothedEntryWithoutItsRawReading_LeavesItUnknown()
    {
        var clock = new Clock();
        var state = NightscoutOnly(clock, NightscoutWith(
            Sgv(clock.Now, 61, kind: "smoothed"),
            Sgv(clock.Now.AddMinutes(-5), 70, 70, "raw"),
            Sgv(clock.Now.AddMinutes(-10), 72, kind: "raw_watch")));
        await state.RefreshAsync(false, SmoothingCt);

        var data = state.BuildAlarmData(ClientSettings.Default, clock.Now)!;
        Assert.Equal([72, 70, null], data.BgReadings.Select(g => g.RawSgv));
        Assert.Null(BundleEntries(state)[0]!["rawSgv"]);
        Assert.Equal("raw_watch", BundleEntries(state)[2]!["sgvKind"]!.GetValue<string>());
        Assert.True(data.SmoothingOn);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public async Task TheDevicestatusSays_WhetherTrioSmooths(bool? smoothGlucose, bool expected)
    {
        var clock = new Clock();
        var ns = NightscoutWith(Sgv(clock.Now, 61, 61, "raw"))
            .Route("/api/v1/devicestatus.json", TrioStatus(clock.Now.AddMinutes(-1), smoothGlucose));
        var state = NightscoutOnly(clock, ns);
        await state.RefreshAsync(false, SmoothingCt);

        var data = state.BuildAlarmData(ClientSettings.Default, clock.Now)!;
        Assert.Equal(expected, data.SmoothingOn);
        Assert.True(data.SmoothingKnown); // the reading is tagged
    }

    [Fact]
    public async Task SmoothedReadingsOlderThanHalfAnHour_NoLongerSaySmoothingIsOn()
    {
        var clock = new Clock();
        var state = NightscoutOnly(clock, NightscoutWith(
            Sgv(clock.Now, 100, 100, "raw"),
            Sgv(clock.Now.AddMinutes(-31), 100, 96, "smoothed")));
        await state.RefreshAsync(false, SmoothingCt);

        Assert.False(state.BuildAlarmData(ClientSettings.Default, clock.Now)!.SmoothingOn);
    }

    [Fact]
    public async Task ShareReadings_HaveNoRawReading()
    {
        var clock = new Clock();
        var state = Dexcom(clock, new FakeDexcom(clock) { NewestAge = 60, Count = 3 });
        await state.RefreshAsync(false, SmoothingCt);

        var data = state.BuildAlarmData(ClientSettings.Default, clock.Now)!;
        Assert.All(data.BgReadings, g => Assert.Null(g.RawSgv));
        Assert.All(BundleEntries(state), e => Assert.Null(e!["rawSgv"]));
        Assert.False(data.SmoothingOn);
    }

    [Fact]
    public async Task NightscoutFirst_ShareFillsIn_AfterSmoothedNightscoutReadings_WithTheRawReadingUnknown()
    {
        // Trio smooths; Nightscout has had nothing for 330 seconds and more, so Share's newer reading fills
        // in. It carries only the smoothed value, so the Urgent Low rule must see its raw reading as unknown.
        var clock = new Clock();
        var ns = NightscoutWith(
                Sgv(clock.Now - PatientState.ShareFallbackAfter - TimeSpan.FromSeconds(30), 80, 74, "smoothed"),
                Sgv(clock.Now - PatientState.ShareFallbackAfter - TimeSpan.FromSeconds(330), 84, 80, "smoothed"))
            .Route("/api/v1/devicestatus.json", TrioStatus(clock.Now.AddMinutes(-2), true));
        var state = NightscoutFirst(clock, new FakeDexcom(clock) { NewestAge = 60 }, ns, new ListLogger());
        await state.RefreshAsync(false, SmoothingCt);

        var data = state.BuildAlarmData(ClientSettings.Default, clock.Now)!;
        Assert.Equal(clock.Now.AddSeconds(-60), data.BgReadings[^1].Date);
        Assert.Null(data.BgReadings[^1].RawSgv);
        Assert.True(data.SmoothingOn);
        Assert.True(LFHub.Engine.Alarms.UrgentLow.RawUnavailable(data));
    }

    [Fact]
    public void ShareFallsBackAfter330Seconds() =>
        Assert.Equal(TimeSpan.FromSeconds(330), PatientState.ShareFallbackAfter);
}
