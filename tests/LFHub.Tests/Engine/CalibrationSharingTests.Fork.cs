using System.Text.Json.Nodes;
using LFHub.Engine;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// Fork: a calibration one device sent shows on all of the patient's devices (HubEngine.CalibrationSharing.Fork.cs).
public class CalibrationSharingTests
{
    private static long Unix(DateTime t) => (long)(t - DateTime.UnixEpoch).TotalSeconds;

    private static JsonObject Calibration(string id, DateTime at, string status = "accepted", double mgdl = 104) => new()
    {
        ["id"] = id,
        ["at"] = Unix(at),
        ["mgdl"] = mgdl,
        ["status"] = status,
        ["statusAt"] = Unix(at.AddMinutes(4)),
        ["sentAt"] = Unix(at.AddMinutes(1)),
    };

    private static JsonObject Listing(params JsonObject[] calibrations) =>
        new() { [HubEngine.CalibrationsKey] = new JsonArray(calibrations.Select(c => (JsonNode?)c).ToArray()) };

    private static FakeStore.Row Phone(EngineHarness h, string name, JsonObject clientSettings) =>
        h.AddDevice(r =>
        {
            r.Settings = new JsonObject { [HubEngine.UserNameKey] = name };
            // As the hub reads them from its database: parsed JSON.
            r.ClientSettings = JsonNode.Parse(clientSettings.ToJsonString())!.AsObject();
            r.Apns = r.Apns! with { Token = name };
        });

    private static JsonArray Shared(EngineHarness h) =>
        h.Engine.BundleChanges(h.Patient.Id, 0, null)!["parts"]!["calibrations"]!["data"]!["calibrations"]!.AsArray();

    private static async Task StartAsync(EngineHarness h)
    {
        h.Readings(120, 125);
        await h.ReconcileAsync();
        await h.NewDataAsync();
    }

    [Fact]
    public async Task CalibrationsOfEveryDevice_AreListedOldestFirst_WithWhoSentEach()
    {
        var h = new EngineHarness();
        Phone(h, "Dad", Listing(Calibration("A", EngineHarness.Start.AddMinutes(-90))));
        Phone(h, "Mom", Listing(Calibration("B", EngineHarness.Start.AddMinutes(-30), "queued", 98.4)));
        await StartAsync(h);

        var shared = Shared(h);
        Assert.Equal(2, shared.Count);
        Assert.Equal("A", shared[0]!["id"]!.GetValue<string>());
        Assert.Equal("Dad", shared[0]!["by"]!.GetValue<string>());
        Assert.Equal("accepted", shared[0]!["status"]!.GetValue<string>());
        Assert.Equal("B", shared[1]!["id"]!.GetValue<string>());
        Assert.Equal("Mom", shared[1]!["by"]!.GetValue<string>());
        Assert.Equal(98.0, shared[1]!["mgdl"]!.GetValue<double>());
        Assert.Equal((double)Unix(EngineHarness.Start.AddMinutes(-30)), shared[1]!["at"]!.GetValue<double>());
    }

    [Fact]
    public async Task OldOrMalformedCalibrations_AreLeftOut()
    {
        var h = new EngineHarness();
        var bad = Calibration("C", EngineHarness.Start.AddMinutes(-10));
        bad["status"] = "applied";
        var noValue = Calibration("D", EngineHarness.Start.AddMinutes(-10));
        noValue["mgdl"] = 5;
        Phone(h, "Dad", Listing(
            Calibration("Old", EngineHarness.Start.AddHours(-27)),
            bad,
            noValue,
            Calibration("Good", EngineHarness.Start.AddMinutes(-20))));
        Phone(h, "Mom", new JsonObject { [HubEngine.CalibrationsKey] = "none" });
        await StartAsync(h);

        Assert.Equal("Good", Assert.Single(Shared(h))!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task StatusChangesAndWarnings_ArePassedOn_WellFormedOnesOnly()
    {
        var h = new EngineHarness();
        var at = EngineHarness.Start.AddMinutes(-20);
        var calibration = Calibration("A", at);
        calibration["events"] = new JsonArray(
            new JsonObject { ["status"] = "sent", ["at"] = Unix(at.AddMinutes(1)), ["local"] = true },
            new JsonObject { ["status"] = "queued", ["at"] = Unix(at.AddMinutes(2)), ["local"] = false },
            new JsonObject { ["status"] = "accepted", ["at"] = Unix(at.AddMinutes(4)), ["reason"] = "ok", ["local"] = false },
            new JsonObject { ["status"] = "applied", ["at"] = Unix(at.AddMinutes(5)) },
            new JsonObject { ["status"] = "queued" });
        calibration["flags"] = new JsonArray(
            new JsonObject { ["id"] = "changing", ["title"] = "BG is changing", ["detail"] = "It moved 12 in 15 min.", ["blocks"] = false },
            new JsonObject { ["id"] = "x" });
        Phone(h, "Dad", Listing(calibration));
        Phone(h, "Mom", Listing(Calibration("B", at.AddMinutes(5))));
        await StartAsync(h);

        var shared = Shared(h);
        var events = shared[0]!["events"]!.AsArray();
        Assert.Equal(3, events.Count);
        Assert.Equal("sent", events[0]!["status"]!.GetValue<string>());
        Assert.True(events[0]!["local"]!.GetValue<bool>());
        Assert.Equal("ok", events[2]!["reason"]!.GetValue<string>());
        Assert.False(events[2]!["local"]!.GetValue<bool>());
        var flag = Assert.Single(shared[0]!["flags"]!.AsArray())!;
        Assert.Equal("BG is changing", flag["title"]!.GetValue<string>());
        Assert.Equal("It moved 12 in 15 min.", flag["detail"]!.GetValue<string>());
        Assert.Empty(shared[1]!["events"]!.AsArray());
        Assert.Empty(shared[1]!["flags"]!.AsArray());
    }

    [Fact]
    public async Task StatusChange_MovesThePart_AndTheSameListLeavesIt()
    {
        var h = new EngineHarness();
        var dad = Phone(h, "Dad", Listing(Calibration("A", EngineHarness.Start.AddMinutes(-5), "queued")));
        await StartAsync(h);
        var before = h.Engine.BundleChanges(h.Patient.Id, 0, null)!["parts"]!["calibrations"]!["data"]!.ToJsonString();

        await h.FromAppAsync();
        Assert.Equal(before, h.Engine.BundleChanges(h.Patient.Id, 0, null)!["parts"]!["calibrations"]!["data"]!.ToJsonString());

        dad.ClientSettings = JsonNode.Parse(Listing(Calibration("A", EngineHarness.Start.AddMinutes(-5))).ToJsonString())!.AsObject();
        await h.FromAppAsync();
        Assert.Equal("accepted", Assert.Single(Shared(h))!["status"]!.GetValue<string>());
        Assert.NotEqual(before, h.Engine.BundleChanges(h.Patient.Id, 0, null)!["parts"]!["calibrations"]!["data"]!.ToJsonString());
    }
}
