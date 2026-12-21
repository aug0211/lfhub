using LFHub.Engine.State;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Nightscout;

/// <summary>
/// Fork: with <c>LFHUB_NIGHTSCOUT_FIRST</c>, BG comes from Nightscout, even when Share's reading is
/// newer, and Share is not asked at all; Share's newer readings fill in once Nightscout has had nothing
/// for 330 seconds; and the log times each source's newest reading. Share's readings here are 100-106,
/// Nightscout's 110-114.
/// </summary>
public partial class DexcomShareTests
{
    private static PatientState NightscoutFirst(Clock clock, FakeDexcom dex, FakeNightscout ns, ListLogger log) =>
        new(new HttpClient(new Router(dex, ns)), "https://ns.example.org", null,
            new DexcomCredentials("test-user", Password, "US"), log)
        {
            UtcNow = () => clock.Now,
            NightscoutFirst = true,
        };

    [Fact]
    public async Task NightscoutFirst_UsesNightscout_ThoughShareIsNewer_AndDoesNotAskShare()
    {
        var clock = new Clock();
        var log = new ListLogger();
        var dex = new FakeDexcom(clock) { NewestAge = 2 };
        var state = NightscoutFirst(clock, dex, Nightscout(clock, TimeSpan.FromSeconds(8)), log);
        await state.RefreshAsync(false, TestContext.Current.CancellationToken);

        Assert.Equal((clock.Now.AddSeconds(-8), 110), state.LatestReading);
        Assert.DoesNotContain("glucose", dex.Paths);
        Assert.Contains(log.Lines, l => l.Contains("Nightscout has the reading of 11:59:52 UTC (110 mg/dL), 8.0 s after", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NightscoutFirst_ShareFillsIn_OnceNightscoutHasHadNothingFor330Seconds()
    {
        var clock = new Clock();
        var log = new ListLogger();
        var state = NightscoutFirst(clock, new FakeDexcom(clock) { NewestAge = 60 },
            Nightscout(clock, PatientState.ShareFallbackAfter + TimeSpan.FromSeconds(30)), log);
        await state.RefreshAsync(false, TestContext.Current.CancellationToken);

        Assert.Equal((clock.Now.AddSeconds(-60), 100), state.LatestReading);
        Assert.Contains(log.Lines, l => l.Contains("Dexcom Share's", StringComparison.Ordinal));
    }
}
