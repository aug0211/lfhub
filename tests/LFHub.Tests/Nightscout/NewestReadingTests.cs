using LFHub.Engine.State;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Nightscout;

/// <summary>
/// Fork: with <c>LFHUB_NEWEST_READING</c>, a Nightscout reading newer than Share's newest
/// is used at once, rather than after Share catches up.
/// </summary>
public partial class DexcomShareTests
{
    private static PatientState Newest(Clock clock, FakeDexcom dex, FakeNightscout ns, bool newestReading) =>
        new(new HttpClient(new Router(dex, ns)), "https://ns.example.org", null,
            new DexcomCredentials("test-user", Password, "US"), new ListLogger())
        {
            UtcNow = () => clock.Now,
            NewestReading = newestReading,
        };

    [Fact]
    public async Task NewestReading_UsesNightscoutsReadingBeforeShareHasIt()
    {
        var clock = new Clock();
        var ns = Nightscout(clock, TimeSpan.FromSeconds(8));
        var state = Newest(clock, new FakeDexcom(clock) { NewestAge = 308 }, ns, newestReading: true);
        await state.RefreshAsync(false, TestContext.Current.CancellationToken);
        Assert.Equal(Unix(clock.Now) - 8, state.BuildSnapshot(ClientSettings.Default, clock.Now)!["updatedAt"]!.GetValue<double>(), 2);
        Assert.Equal(clock.Now.AddSeconds(-8), state.LatestReading?.At);
    }

    [Fact]
    public async Task WithoutNewestReading_ShareStillWins()
    {
        var clock = new Clock();
        var ns = Nightscout(clock, TimeSpan.FromSeconds(8));
        var state = Newest(clock, new FakeDexcom(clock) { NewestAge = 308 }, ns, newestReading: false);
        await state.RefreshAsync(false, TestContext.Current.CancellationToken);
        Assert.Equal(Unix(clock.Now) - 308, state.BuildSnapshot(ClientSettings.Default, clock.Now)!["updatedAt"]!.GetValue<double>(), 2);
    }
}
