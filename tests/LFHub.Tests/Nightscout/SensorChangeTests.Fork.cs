using System.Globalization;
using System.Text.Json.Nodes;
using LFHub.Engine.State;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Nightscout;

/// <summary>
/// Fork: after Trio changed the Dexcom G6 sensor it loops from. Its devicestatus says since when
/// (openaps.cgmSensors.activeSince) and when that sensor's session started (activeSessionStart). The
/// reading pushed to the Live Activity says when it has no delta, and the sensor's age is that of the
/// sensor in use.
/// </summary>
public partial class DexcomShareTests
{
    private static CancellationToken SensorCt => TestContext.Current.CancellationToken;

    private static string IsoMs(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// A devicestatus as Trio uploads it for a G6 it reads itself.
    private static string SensorsStatus(DateTime at, DateTime? activeSince = null, DateTime? activeSessionStart = null,
        bool sensors = true, string device = "Trio")
    {
        var openaps = new JsonObject();
        if (sensors)
        {
            var cgm = new JsonObject { ["active"] = "8L4CWX", ["secondary"] = "8LW6JL", ["secondaryReady"] = true };
            if (activeSince is { } since) cgm["activeSince"] = IsoMs(since);
            if (activeSessionStart is { } start) cgm["activeSessionStart"] = IsoMs(start);
            openaps["cgmSensors"] = cgm;
        }
        return new JsonArray(new JsonObject { ["created_at"] = IsoMs(at), ["device"] = device, ["openaps"] = openaps }).ToJsonString();
    }

    [Fact]
    public async Task TheFirstReadingOfAnotherSensor_HasNoDelta()
    {
        var clock = new Clock();
        // Trio dates the change one second after the old sensor's last reading.
        var changed = clock.Now.AddMinutes(-5).AddSeconds(1);
        var ns = NightscoutWith(Sgv(clock.Now, 150), Sgv(clock.Now.AddMinutes(-5), 111), Sgv(clock.Now.AddMinutes(-10), 112))
            .Route("/api/v1/devicestatus.json", SensorsStatus(clock.Now.AddMinutes(-4), activeSince: changed));
        var state = NightscoutOnly(clock, ns);
        await state.RefreshAsync(false, SensorCt);

        var snapshot = state.BuildSnapshot(ClientSettings.Default, clock.Now)!;
        Assert.True(snapshot["noDelta"]!.GetValue<bool>());
        Assert.Equal(39, snapshot["delta"]!.GetValue<double>()); // an app that does not know the flag shows it as before

        var data = state.BuildAlarmData(ClientSettings.Default, clock.Now)!;
        Assert.Equal(changed, data.SensorChangedAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.True(data.IsAcrossSensors(data.BgReadings[^2], data.BgReadings[^1]));
        Assert.False(data.IsAcrossSensors(data.BgReadings[^3], data.BgReadings[^2]));
    }

    [Fact]
    public async Task ReadingsOfOneSensor_KeepTheirDelta()
    {
        var clock = new Clock();
        string[] statuses =
        [
            SensorsStatus(clock.Now.AddMinutes(-1), activeSince: clock.Now.AddMinutes(-7)), // changed before both readings
            SensorsStatus(clock.Now.AddMinutes(-1), activeSince: clock.Now.AddHours(-30)),
            SensorsStatus(clock.Now.AddMinutes(-1)), // never changed
            SensorsStatus(clock.Now.AddMinutes(-1), sensors: false), // another CGM
        ];
        foreach (var status in statuses)
        {
            var ns = NightscoutWith(Sgv(clock.Now, 150), Sgv(clock.Now.AddMinutes(-5), 111))
                .Route("/api/v1/devicestatus.json", status);
            var state = NightscoutOnly(clock, ns);
            await state.RefreshAsync(false, SensorCt);
            var snapshot = state.BuildSnapshot(ClientSettings.Default, clock.Now)!;
            Assert.Null(snapshot["noDelta"]);
            Assert.Equal(39, snapshot["delta"]!.GetValue<double>());
            var data = state.BuildAlarmData(ClientSettings.Default, clock.Now)!;
            Assert.False(data.IsAcrossSensors(data.BgReadings[^2], data.BgReadings[^1]));
        }
    }

    [Fact]
    public async Task AnotherAppsDevicestatus_SaysNothingAboutTriosSensors()
    {
        var clock = new Clock();
        var ns = NightscoutWith(Sgv(clock.Now, 150), Sgv(clock.Now.AddMinutes(-5), 111))
            .Route("/api/v1/devicestatus.json", SensorsStatus(clock.Now.AddMinutes(-4),
                activeSince: clock.Now.AddMinutes(-5).AddSeconds(1), activeSessionStart: clock.Now.AddDays(-9), device: "openaps://phone"));
        var state = NightscoutOnly(clock, ns);
        await state.RefreshAsync(false, SensorCt);

        Assert.Null(state.BuildSnapshot(ClientSettings.Default, clock.Now)!["noDelta"]);
        var data = state.BuildAlarmData(ClientSettings.Default, clock.Now)!;
        Assert.Null(data.SensorChangedAt);
        Assert.Null(data.SageInsertTime);
    }

    [Fact]
    public async Task TheSensorsAge_IsThatOfTheSensorTrioLoopsFrom()
    {
        var clock = new Clock();
        var inUse = clock.Now.AddDays(-9).AddMilliseconds(400); // the session of the sensor Trio loops from
        var other = clock.Now.AddDays(-1); // Nightscout's newest Sensor Start: the other sensor's, after a swap back
        FakeNightscout Nightscout(string status) =>
            NightscoutWith(Sgv(clock.Now, 120), Sgv(clock.Now.AddMinutes(-5), 118))
                .Route("/api/v1/devicestatus.json", status)
                .Route("/api/v1/treatments.json", _ =>
                    $$"""[{"_id":"s1","eventType":"Sensor Start","created_at":"{{IsoMs(other)}}"}]""");

        var said = NightscoutOnly(clock, Nightscout(SensorsStatus(clock.Now.AddMinutes(-1), activeSessionStart: inUse)));
        await said.RefreshAsync(false, SensorCt);
        // To the second, as LoopFollow reads a Sensor Start.
        Assert.Equal(Math.Floor(Unix(inUse)), said.BuildSnapshot(ClientSettings.Default, clock.Now)!["sageInsertTime"]!.GetValue<double>());
        Assert.Equal(inUse.AddMilliseconds(-400), said.BuildAlarmData(ClientSettings.Default, clock.Now)!.SageInsertTime!.Value, TimeSpan.FromMilliseconds(1));

        // Without Trio's word, Nightscout's newest Sensor Start, as before.
        var unsaid = NightscoutOnly(clock, Nightscout(SensorsStatus(clock.Now.AddMinutes(-1))));
        await unsaid.RefreshAsync(false, SensorCt);
        Assert.Equal(Unix(other), unsaid.BuildSnapshot(ClientSettings.Default, clock.Now)!["sageInsertTime"]!.GetValue<double>());
        Assert.Equal(other, unsaid.BuildAlarmData(ClientSettings.Default, clock.Now)!.SageInsertTime!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Theory]
    [InlineData("2027-01-15T08:00:00.000Z", 1_800_000_000.0)]
    [InlineData("2027-01-15T08:00:00Z", 1_800_000_000.0)]
    [InlineData("2027-01-15T08:00:00.250Z", 1_800_000_000.25)]
    [InlineData("2027-01-15T09:00:00+01:00", 1_800_000_000.0)]
    [InlineData("soon", null)]
    [InlineData(null, null)]
    public void TriosDates_AreReadWithAndWithoutFractionsOfASecond(string? text, double? seconds) =>
        Assert.Equal(seconds, DeviceStatusState.IsoSeconds(text));
}
