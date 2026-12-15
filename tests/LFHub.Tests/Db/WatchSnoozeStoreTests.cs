using System.Text.Json;
using LFHub.Api;
using LFHub.Db;
using LFHub.Engine.Alarms;

namespace LFHub.Tests.Db;

/// Fork: HubStore.WatchSnoozeAsync against a real Postgres (see PostgresFixture).
public class WatchSnoozeStoreTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private static readonly DateTime Until = new(2026, 10, 24, 20, 30, 0, DateTimeKind.Utc);

    [Fact]
    public async Task WatchSnooze_IsAddedToTheAlarmStateAndMovesTheRevision()
    {
        var store = db.Store;
        var patientId = (await store.PatientAsync())?.Id ?? await store.CreatePatientAsync("Test patient");
        var (deviceId, _) = await store.CreateDeviceAsync(patientId, "Test phone", Roles.Admin);
        var alarmId = Guid.NewGuid();
        var other = Guid.NewGuid();

        // Without any alarm state yet.
        await store.WatchSnoozeAsync(deviceId, other, Until);
        var first = (await store.DeviceAsync(deviceId))!;
        Assert.Equal(1, first.AlarmRev);
        Assert.Equal(Until, JsonSerializer.Deserialize<AlarmState>(first.AlarmStateJson!)!.WatchSnoozes![other]);

        // Over an evaluation's state, as the engine reads it back.
        var state = new AlarmState
        {
            CurrentAlarmId = alarmId,
            LastCOBNotified = 12,
            WatchSnoozes = new Dictionary<Guid, DateTime> { [other] = Until },
        };
        Assert.True(await store.SaveAlarmEvaluationAsync(deviceId, 1,
            JsonSerializer.Serialize(state, StoredJsonContext.Default.AlarmState), null, []));
        await store.WatchSnoozeAsync(deviceId, alarmId, Until.AddMinutes(5));
        var second = (await store.DeviceAsync(deviceId))!;
        Assert.Equal(2, second.AlarmRev);
        var stored = JsonSerializer.Deserialize(second.AlarmStateJson!, StoredJsonContext.Default.AlarmState)!;
        Assert.Equal(alarmId, stored.CurrentAlarmId);
        Assert.Equal(12, stored.LastCOBNotified);
        Assert.Equal(Until, stored.WatchSnoozes![other]);
        Assert.Equal(Until.AddMinutes(5), stored.WatchSnoozes[alarmId]);

        // Handling the alarm keeps the snoozes.
        await store.AlarmHandledAsync(deviceId, alarmId);
        var handled = JsonSerializer.Deserialize<AlarmState>((await store.DeviceAsync(deviceId))!.AlarmStateJson!)!;
        Assert.Null(handled.CurrentAlarmId);
        Assert.Equal(2, handled.WatchSnoozes!.Count);
    }
}
