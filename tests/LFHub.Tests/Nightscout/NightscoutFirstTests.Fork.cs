using LFHub.Engine.State;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Nightscout;

/// <summary>
/// Fork: with <c>LFHUB_NIGHTSCOUT_FIRST</c>, BG comes from Nightscout, even when Share's reading is
/// newer; Share's newer readings fill in once Nightscout has had nothing for six minutes; and the log
/// times each source's newest reading. Share's readings here are 100-106, Nightscout's 110-114.
/// </summary>
public partial class DexcomShareTests
{
    private static PatientState NightscoutFirst(Clock clock, FakeDexcom dex, FakeNightscout ns, ListLogger log) =>
        new(new HttpClient(new Router(dex, ns)), "https://ns.example.org", null,
            new DexcomCredentials("test-user", Password, "US"), log)
        {
            UtcNow = () => clock.Now,
            NightscoutFirst = true,
            ShareCheckDelay = _ => Task.CompletedTask,
        };

    [Fact]
    public async Task NightscoutFirst_UsesNightscout_ThoughShareIsNewer()
    {
        var clock = new Clock();
        var log = new ListLogger();
        var state = NightscoutFirst(clock, new FakeDexcom(clock) { NewestAge = 2 },
            Nightscout(clock, TimeSpan.FromSeconds(8)), log);
        await state.RefreshAsync(false, TestContext.Current.CancellationToken);
        await state.ShareCheckAsync();

        Assert.Equal((clock.Now.AddSeconds(-8), 110), state.LatestReading);
        Assert.Contains(log.Lines, l => l.Contains("Nightscout has the reading of 11:59:52 UTC (110 mg/dL), 8.0 s after", StringComparison.Ordinal));
        Assert.Contains(log.Lines, l => l.Contains("Dexcom Share has the reading of 11:59:58 UTC (100 mg/dL), 2.0 s after", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NightscoutFirst_ShareFillsIn_OnceNightscoutHasHadNothingForSixMinutes()
    {
        var clock = new Clock();
        var log = new ListLogger();
        var state = NightscoutFirst(clock, new FakeDexcom(clock) { NewestAge = 60 },
            Nightscout(clock, PatientState.ShareFallbackAfter + TimeSpan.FromSeconds(30)), log);
        await state.RefreshAsync(false, TestContext.Current.CancellationToken);

        Assert.Equal((clock.Now.AddSeconds(-60), 100), state.LatestReading);
        Assert.Contains(log.Lines, l => l.Contains("Dexcom Share's", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NightscoutFirst_ShareIsCheckedFiveMinutesAtMost_ForAReadingItLacks()
    {
        var clock = new Clock();
        var log = new ListLogger();
        var dex = new FakeDexcom(clock) { NewestAge = 308 };
        var state = NightscoutFirst(clock, dex, Nightscout(clock, TimeSpan.FromSeconds(5)), log);
        await state.RefreshAsync(false, TestContext.Current.CancellationToken);
        await state.ShareCheckAsync();

        Assert.Equal(110, state.LatestReading?.Mgdl);
        Assert.Equal(20, dex.Paths.Count(p => p == "glucose"));
        Assert.Contains(log.Lines, l => l.Contains("Dexcom Share did not have the reading of 11:59:55 UTC within 5 min", StringComparison.Ordinal));
    }
}
