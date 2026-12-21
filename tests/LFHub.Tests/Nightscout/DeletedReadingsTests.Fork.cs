using System.Text.Json.Nodes;
using LFHub.Engine.State;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Nightscout;

/// <summary>
/// Fork: a reading the app deleted from Nightscout as bogus is dropped from what the hub holds and from
/// every fetch for <see cref="PatientState.DeletedReadingKept"/>, Dexcom Share's copy too; but only once
/// the hub's own read of Nightscout finds no reading left at that time.
/// </summary>
public partial class DexcomShareTests
{
    private static CancellationToken DeleteCt => TestContext.Current.CancellationToken;

    /// A Nightscout that answers with <paramref name="readings"/>, as they are at each request.
    private static FakeNightscout NightscoutOf(List<(DateTime At, int Sgv)> readings) =>
        new FakeNightscout().Route("/api/v1/entries.json", _ =>
        {
            lock (readings)
            {
                return new JsonArray(readings.OrderByDescending(r => r.At).Select(r => (JsonNode)new JsonObject
                {
                    ["sgv"] = r.Sgv,
                    ["date"] = (long)(Unix(r.At) * 1000),
                    ["direction"] = "Flat",
                    ["type"] = "sgv",
                }).ToArray()).ToJsonString();
            }
        });

    private static PatientState NightscoutOnly(Clock clock, FakeNightscout ns) =>
        new(new HttpClient(ns), "https://ns.example.org", null, new ListLogger()) { UtcNow = () => clock.Now };

    private static List<int> BundleSgvs(PatientState state) =>
        state.Bundle()["parts"]!["entries"]!["data"]!.AsArray().Select(e => e!["sgv"]!.GetValue<int>()).ToList();

    [Fact]
    public async Task ADeletedReading_IsDroppedAtOnce_AndStaysGoneUntilItsTimeIsUp()
    {
        var clock = new Clock();
        var bogus = clock.Now.AddMinutes(-5);
        var readings = new List<(DateTime At, int Sgv)> { (clock.Now.AddMinutes(-10), 120), (bogus, 40), (clock.Now, 125) };
        var state = NightscoutOnly(clock, NightscoutOf(readings));
        await state.RefreshAsync(false, DeleteCt);
        Assert.Equal([125, 40, 120], BundleSgvs(state));

        // The app deleted it from Nightscout.
        lock (readings) readings.RemoveAll(r => r.At == bogus);
        Assert.Equal(PatientState.DeletedReadingCheck.Dropped, await state.ReadingDeletedAsync(Unix(bogus), DeleteCt));
        Assert.Equal([125, 120], BundleSgvs(state));
        Assert.Equal(1, state.DeletedReadingCount);

        // A copy that comes back, as Share's would, is dropped too.
        lock (readings) readings.Add((bogus.AddSeconds(10), 40));
        clock.Now += TimeSpan.FromMinutes(1);
        await state.RefreshAsync(true, DeleteCt);
        Assert.Equal([125, 120], BundleSgvs(state));

        // After its time it is a reading like any other.
        clock.Now += PatientState.DeletedReadingKept;
        await state.RefreshAsync(true, DeleteCt);
        Assert.Contains(40, BundleSgvs(state));
        Assert.Equal(0, state.DeletedReadingCount);
    }

    [Fact]
    public async Task AReadingNightscoutStillHas_IsNotDropped()
    {
        var clock = new Clock();
        var real = clock.Now.AddMinutes(-5);
        var readings = new List<(DateTime At, int Sgv)> { (clock.Now.AddMinutes(-10), 120), (real, 60), (clock.Now, 58) };
        var state = NightscoutOnly(clock, NightscoutOf(readings));
        await state.RefreshAsync(false, DeleteCt);

        // Within the span of it, too.
        Assert.Equal(PatientState.DeletedReadingCheck.StillInNightscout,
            await state.ReadingDeletedAsync(Unix(real) + 20, DeleteCt));
        Assert.Equal([58, 60, 120], BundleSgvs(state));
        Assert.Equal(0, state.DeletedReadingCount);
    }

    [Fact]
    public async Task ShareCopyOfADeletedReading_DoesNotFillIn()
    {
        var clock = new Clock();
        // Nightscout has had nothing for half a minute past the fallback; Share's newest, 100, is a minute old.
        var state = NightscoutFirst(clock, new FakeDexcom(clock) { NewestAge = 60 },
            Nightscout(clock, PatientState.ShareFallbackAfter + TimeSpan.FromSeconds(30)), new ListLogger());
        await state.RefreshAsync(false, DeleteCt);
        Assert.Equal((clock.Now.AddSeconds(-60), 100), state.LatestReading);
        var nightscoutNewest = clock.Now - PatientState.ShareFallbackAfter - TimeSpan.FromSeconds(30);

        Assert.Equal(PatientState.DeletedReadingCheck.Dropped,
            await state.ReadingDeletedAsync(Unix(clock.Now.AddSeconds(-60)), DeleteCt));
        Assert.Equal((nightscoutNewest, 110), state.LatestReading);

        await state.RefreshAsync(true, DeleteCt);
        Assert.Equal((nightscoutNewest, 110), state.LatestReading);
    }

    [Fact]
    public async Task WithoutNightscout_OrWhenItCannotBeRead_NothingIsDropped()
    {
        var clock = new Clock();
        var shareOnly = Dexcom(clock, new FakeDexcom(clock));
        Assert.Equal(PatientState.DeletedReadingCheck.NoNightscout,
            await shareOnly.ReadingDeletedAsync(Unix(clock.Now), DeleteCt));

        var broken = NightscoutOnly(clock, new FakeNightscout().Route("/api/v1/entries.json", "{}"));
        Assert.Equal(PatientState.DeletedReadingCheck.NightscoutFailed,
            await broken.ReadingDeletedAsync(Unix(clock.Now), DeleteCt));
        Assert.Equal(0, broken.DeletedReadingCount);
    }
}
