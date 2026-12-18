using System.Text.Json.Nodes;
using LFHub.Engine;
using LFHub.Engine.State;
using LFHub.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: while a reading is due, the hub asks Nightscout for it about once a second, so a new reading
/// reaches the devices some 2-3 s after its upload instead of 6-7 s, when Nightscout's socket
/// announces it. The engine runs here as it does in the hub, on a fake clock.
/// </summary>
public class ReadingProbeTests
{
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "timed out");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// Moves the clock on in small steps, letting the engine run between them.
    private static async Task AdvanceAsync(EngineHarness h, TimeSpan by, Func<bool>? until = null)
    {
        var end = h.Now + by;
        while (h.Now < end && until?.Invoke() != true)
        {
            h.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    /// The hub's questions for a newer reading (find[date][$gt]), as against its fetches ($gte).
    private static int Probes(EngineHarness h) =>
        h.Nightscout.Requests.ToArray().Count(r => r.Contains("%5B%24gt%5D", StringComparison.Ordinal));

    /// A running engine following the patient, with readings up to now fetched and the badge pushed.
    private static async Task<EngineHarness> StartAsync(bool probe)
    {
        var h = new EngineHarness(probeReadings: probe);
        h.AddDevice(r => r.Settings = new JsonObject { ["badge"] = true });
        h.Readings(120, 125);
        await h.Engine.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => h.Engine.Status(h.Patient.Id) is not null);
        await h.NewDataAsync();
        Assert.Equal([125], h.Apns.Badges.ToArray());
        return h;
    }

    [Fact]
    public async Task NextReading_IsFoundAndPushedWithoutTheSocket()
    {
        var h = await StartAsync(probe: true);

        // Not before the reading is due.
        await AdvanceAsync(h, TimeSpan.FromSeconds(275));
        Assert.Equal(0, Probes(h));

        // Due: the hub asks, and Nightscout has nothing newer yet.
        await AdvanceAsync(h, TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => Probes(h) > 0);
        Assert.Equal([125], h.Apns.Badges.ToArray());

        // Uploaded: found within a second, fetched once the uploader's burst is over.
        h.Reading(130);
        var uploadedAt = h.Now;
        await AdvanceAsync(h, TimeSpan.FromSeconds(10), () => h.Apns.Badges.ToArray().Length == 2);
        await WaitUntilAsync(() => h.Apns.Badges.ToArray().Length == 2);
        Assert.Equal([125, 130], h.Apns.Badges.ToArray());
        Assert.InRange(h.Now - uploadedAt, HubEngine.ProbeSettle, HubEngine.ProbeSettle + TimeSpan.FromSeconds(1.5));

        // Found once: no more questions until the next reading is due.
        var probes = Probes(h);
        await AdvanceAsync(h, TimeSpan.FromSeconds(30));
        Assert.Equal(probes, Probes(h));
        await h.Engine.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WithoutTheProbe_TheReadingWaitsForTheSocketOrTheTick()
    {
        var h = await StartAsync(probe: false);
        await AdvanceAsync(h, TimeSpan.FromSeconds(285));
        h.Reading(130);
        await AdvanceAsync(h, TimeSpan.FromSeconds(5));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(0, Probes(h));
        Assert.Equal([125], h.Apns.Badges.ToArray());
        await h.Engine.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task LateReading_IsLeftToTheSocketOnceTheWindowCloses()
    {
        var h = await StartAsync(probe: true);
        await AdvanceAsync(h, TimeSpan.FromSeconds(345));
        var asked = Probes(h);
        Assert.InRange(asked, 50, 61);

        await AdvanceAsync(h, TimeSpan.FromSeconds(60));
        Assert.Equal(asked, Probes(h));
        Assert.Equal([125], h.Apns.Badges.ToArray());
        await h.Engine.StopAsync(TestContext.Current.CancellationToken);
    }

    private static readonly DateTime Now = new(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);

    private static async Task<bool> HasNewerAsync(params DateTime[] entries)
    {
        var ns = new FakeNightscout().Route("/api/v1/entries.json", new JsonArray(entries
            .Select(at => (JsonNode)new JsonObject
            {
                ["sgv"] = 120,
                ["date"] = (long)(at - DateTime.UnixEpoch).TotalMilliseconds,
                ["type"] = "sgv",
            }).ToArray()).ToJsonString());
        var state = new PatientState(new HttpClient(ns), "https://ns.example.org", null, NullLogger.Instance)
        {
            UtcNow = () => Now,
        };
        return await state.NightscoutHasNewerAsync(Now.AddMinutes(-5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task NewerReading_CountsWhenItIsANewReading() =>
        Assert.True(await HasNewerAsync(Now));

    [Fact]
    public async Task SecondUploadersCopy_IsNotANewReading() =>
        Assert.False(await HasNewerAsync(Now.AddMinutes(-5).AddSeconds(10)));

    [Fact]
    public async Task ReadingFromAClockAhead_IsNotANewReading() =>
        Assert.False(await HasNewerAsync(Now.AddMinutes(10)));

    [Fact]
    public void Probe_OnlyWhereANightscoutReadingIsTheReadingAtOnce()
    {
        var dexcom = new DexcomCredentials("user", "password", "US");
        Assert.True(new PatientState(new HttpClient(), "https://ns.example.org", null, NullLogger.Instance).CanProbe);
        Assert.False(new PatientState(new HttpClient(), "https://ns.example.org", null, dexcom, NullLogger.Instance)
            .CanProbe);
        Assert.True(new PatientState(new HttpClient(), "https://ns.example.org", null, dexcom, NullLogger.Instance)
        {
            NewestReading = true,
        }.CanProbe);
        Assert.False(new PatientState(new HttpClient(), null, null, dexcom, NullLogger.Instance) { NewestReading = true }
            .CanProbe);
    }
}
