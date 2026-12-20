using LFHub.Engine;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: POST /v1/readings/deleted's engine side: for a followed patient, a reading Nightscout no longer
/// has is dropped from the bundle at once and stays out of every later fetch; one Nightscout still has is
/// kept; a patient the hub does not follow drops nothing.
/// </summary>
public class DeletedReadingsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static double Unix(DateTime utc) => (utc - DateTime.UnixEpoch).TotalSeconds;

    private static List<int> Sgvs(EngineHarness h) =>
        h.Engine.Bundle(h.Patient.Id)!["parts"]!["entries"]!["data"]!.AsArray().Select(e => e!["sgv"]!.GetValue<int>())
            .ToList();

    [Fact]
    public async Task AReadingDeletedFromNightscout_IsDroppedFromTheBundle_AndLogged()
    {
        var h = new EngineHarness();
        h.Readings(120, 40, 125);
        var bogus = h.Now.AddMinutes(-5);
        var phone = h.AddDevice().ToDevice();
        Assert.Equal(HubEngine.ReadingDeleteOutcome.ReadingNotFollowed,
            await h.Engine.ReadingDeletedAsync(phone, Unix(bogus), Ct));

        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.Contains(40, Sgvs(h));

        // Nightscout still has it: nothing is dropped.
        Assert.Equal(HubEngine.ReadingDeleteOutcome.StillInNightscout,
            await h.Engine.ReadingDeletedAsync(phone, Unix(bogus), Ct));
        Assert.Contains(40, Sgvs(h));
        Assert.Contains("Nightscout still has a reading then", h.Logs.Logger.Text, StringComparison.Ordinal);

        h.RemoveReading(bogus);
        Assert.Equal(HubEngine.ReadingDeleteOutcome.Dropped, await h.Engine.ReadingDeletedAsync(phone, Unix(bogus), Ct));
        Assert.Equal([125, 120], Sgvs(h));
        Assert.Contains("deleted from Nightscout by", h.Logs.Logger.Text, StringComparison.Ordinal);

        await h.NewDataAsync();
        Assert.Equal([125, 120], Sgvs(h));
    }
}
