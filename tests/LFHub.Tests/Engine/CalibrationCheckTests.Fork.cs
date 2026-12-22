using System.Globalization;
using System.Text.Json.Nodes;
using LFHub.Engine.Alarms;
using LFHub.Engine.State;
using LFHub.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: the calibration check runs once for a patient, however many devices have the alarm on, and
/// each device then alerts by its own At Most Every.
/// </summary>
public class CalibrationCheckTests
{
    private static string Iso(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// A Trio loop just done, with little insulin acting and a flat forecast.
    private static string SteadyLoop(DateTime now) => new JsonArray(new JsonObject
    {
        ["device"] = "Trio",
        ["created_at"] = Iso(now),
        ["openaps"] = new JsonObject
        {
            ["iob"] = new JsonObject { ["iob"] = 0.2, ["activity"] = 0.001, ["time"] = Iso(now) },
            ["suggested"] = new JsonObject
            {
                ["ISF"] = 100,
                ["deliverAt"] = Iso(now),
                ["timestamp"] = Iso(now),
                ["predBGs"] = new JsonObject { ["IOB"] = new JsonArray(110, 110, 110, 110, 110, 110, 110, 110) },
            },
        },
        ["pump"] = new JsonObject { ["clock"] = Iso(now) },
    }).ToJsonString();

    [Fact]
    public async Task OneCheckServesEveryDevice_AndEachAlertsByItsOwnAtMostEvery()
    {
        var h = new EngineHarness();
        h.Nightscout.Route("/api/v1/devicestatus.json", _ => SteadyLoop(h.Now));
        foreach (var (token, hours) in new[] { ("mine", 0.25), ("second", 0.5), ("laptop", 4.0) })
        {
            var alarm = Alarm.Create(AlarmType.CalibrationOpportunity);
            alarm.ActiveOption = ActiveOption.Always;
            alarm.Threshold = hours;
            h.AlarmDevice([alarm], edit: r => r.Apns = r.Apns! with { Token = token });
        }
        h.Readings(Enumerable.Repeat(110, 24).ToArray());
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.Equal(["laptop", "mine", "second"], h.Apns.AlarmTokens.Order());
        Assert.Single(h.Logs.Logger.Lines, l => l.Contains("Calibration check for patient", StringComparison.Ordinal) && l.EndsWith("good time", StringComparison.Ordinal));
        Assert.Equal(3, h.Logs.Logger.Lines.Count(l => l.Contains("Calibration opportunity on", StringComparison.Ordinal) && l.EndsWith("alerted", StringComparison.Ordinal)));

        // Glucose stays steady for another hour and a few minutes, and the phones confirm their alerts.
        var confirmed = 0;
        for (var tick = 1; tick <= 130; tick++)
        {
            while (confirmed < h.Apns.Alarms.Count) h.Store.Receipt(h.Apns.Alarms[confirmed++].Receipt);
            h.Advance(TimeSpan.FromSeconds(30));
            if (tick % 10 == 0) h.Reading(110);
            await h.TickAsync();
        }
        int Alerts(string token) => h.Apns.AlarmTokens.Count(t => t == token);
        Assert.Equal((5, 3, 1), (Alerts("mine"), Alerts("second"), Alerts("laptop")));
        // Its result never changed, so the one check is logged once, not once a device.
        Assert.Single(h.Logs.Logger.Lines, l => l.Contains("Calibration check for patient", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DevicesShareTheCheck_UntilDataComesInOrItsTimeIsUp()
    {
        var now = EngineHarness.Start;
        var ns = new FakeNightscout()
            .Route("/api/v1/entries.json", _ => new JsonArray(Enumerable.Range(0, 24).Select(i => (JsonNode)new JsonObject
            {
                ["sgv"] = 110,
                ["date"] = (long)(now.AddMinutes(-5 * i) - DateTime.UnixEpoch).TotalMilliseconds,
                ["direction"] = "Flat",
                ["type"] = "sgv",
            }).ToArray()).ToJsonString())
            .Route("/api/v1/devicestatus.json", _ => SteadyLoop(now));
        var state = new PatientState(new HttpClient(ns), "https://ns.example.org", null, NullLogger.Instance) { UtcNow = () => now };
        await state.RefreshAsync(true, TestContext.Current.CancellationToken);

        var phone = ClientSettings.Default;
        var laptop = ClientSettings.Default with { Mmol = true, DownloadDays = 3 };
        var first = state.BuildAlarmData(phone, now)!.Calibration!;
        Assert.Same(first, state.BuildAlarmData(laptop, now.AddSeconds(2))!.Calibration);
        Assert.Same(first.SteadyFor(20), first.SteadyFor(20));
        Assert.True(first.SteadyFor(20).IsOpportunity);
        Assert.Null(state.BuildAlarmData(phone with { DownloadTreatments = false }, now)!.Calibration);

        // A calibration one phone lists reaches the others' waits at once.
        state.NoteCalibration(new JsonObject { [PatientState.LastCalibrationKey] = (now.AddMinutes(-1) - DateTime.UnixEpoch).TotalSeconds });
        var second = state.BuildAlarmData(laptop, now.AddSeconds(3))!.Calibration!;
        Assert.NotSame(first, second);
        Assert.Equal(now.AddMinutes(-1), second.Inputs.LastCalibration);
        Assert.NotSame(second, state.BuildAlarmData(phone, now.AddSeconds(33))!.Calibration);
    }
}
