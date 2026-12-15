using System.Text.Json;
using LFHub.Api;
using Npgsql;
using NpgsqlTypes;

namespace LFHub.Db;

public sealed partial class HubStore
{
    /// <summary>
    /// Fork: adds the snooze to the <c>WatchSnoozes</c> of the device's alarm state, as
    /// System.Text.Json's defaults write <see cref="LFHub.Engine.Alarms.AlarmState"/>, and moves the
    /// alarm revision, so an alarm check that read the state before it is not saved.
    /// </summary>
    public async Task WatchSnoozeAsync(Guid deviceId, Guid alarmId, DateTime until)
    {
        await using var cmd = _ds.CreateCommand(
            """
            UPDATE lfhub.devices SET
                alarm_state = coalesce(alarm_state, '{}'::jsonb) || jsonb_build_object('WatchSnoozes',
                    CASE WHEN jsonb_typeof(alarm_state->'WatchSnoozes') = 'object'
                         THEN alarm_state->'WatchSnoozes' ELSE '{}'::jsonb END
                    || jsonb_build_object(@a::text, @until::jsonb)),
                alarm_rev   = alarm_rev + 1
            WHERE id = @id
            """);
        cmd.Parameters.AddWithValue("a", alarmId.ToString());
        cmd.Parameters.Add(new NpgsqlParameter("until", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(until, HubJsonContext.Default.DateTime) });
        cmd.Parameters.AddWithValue("id", deviceId);
        await cmd.ExecuteNonQueryAsync();
    }
}
