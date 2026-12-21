using System.Text.Json.Nodes;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Nightscout;

/// <summary>
/// Fork: a finger stick (a Nightscout entry of type "mbg") is no CGM reading: it is left out of the
/// readings and carried in the bundle's entries with type "mbg", among the readings by date.
/// </summary>
public partial class DexcomShareTests
{
    private static CancellationToken ManualCt => TestContext.Current.CancellationToken;

    private static JsonObject Entry(DateTime at, int mgdl, string type) => type == "mbg"
        ? new JsonObject { ["mbg"] = mgdl, ["date"] = (long)(Unix(at) * 1000), ["type"] = "mbg" }
        : new JsonObject { ["sgv"] = mgdl, ["date"] = (long)(Unix(at) * 1000), ["direction"] = "Flat", ["type"] = "sgv" };

    private static FakeNightscout NightscoutWith(params JsonObject[] entries) =>
        new FakeNightscout().Route("/api/v1/entries.json", _ => new JsonArray(entries.Select(e => (JsonNode)e.DeepClone()).ToArray()).ToJsonString());

    private static List<string> BundleTypes(LFHub.Engine.State.PatientState state) =>
        state.Bundle()["parts"]!["entries"]!["data"]!.AsArray().Select(e => e!["type"]!.GetValue<string>()).ToList();

    [Fact]
    public async Task AFingerStick_IsNoReading_AndTheBundleCarriesItAmongTheReadings()
    {
        var clock = new Clock();
        var state = NightscoutOnly(clock, NightscoutWith(
            Entry(clock.Now, 125, "sgv"),
            Entry(clock.Now.AddMinutes(-2), 160, "mbg"),
            Entry(clock.Now.AddMinutes(-5), 120, "sgv")));
        await state.RefreshAsync(false, ManualCt);

        Assert.Equal((clock.Now, 125), state.LatestReading);
        Assert.Equal(1, state.ManualEntryCount);
        Assert.Equal(["sgv", "mbg", "sgv"], BundleTypes(state));
        var stick = state.Bundle()["parts"]!["entries"]!["data"]!.AsArray()[1]!;
        Assert.Equal(160, stick["mbg"]!.GetValue<int>());
        Assert.Null(stick["sgv"]);
    }

    [Fact]
    public async Task ANewestFingerStick_DoesNotBecomeTheLatestReading()
    {
        var clock = new Clock();
        var state = NightscoutOnly(clock, NightscoutWith(
            Entry(clock.Now, 180, "mbg"),
            Entry(clock.Now.AddMinutes(-5), 120, "sgv")));
        await state.RefreshAsync(false, ManualCt);

        Assert.Equal((clock.Now.AddMinutes(-5), 120), state.LatestReading);
        Assert.Equal(["mbg", "sgv"], BundleTypes(state));
    }
}
