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

    /// <summary>Fork: the name a device gives itself (PUT /v1/device/name).</summary>
    public async Task RenameDeviceAsync(Guid deviceId, string name)
    {
        await using var cmd = _ds.CreateCommand("UPDATE lfhub.devices SET name = @n WHERE id = @id");
        cmd.Parameters.AddWithValue("n", name);
        cmd.Parameters.AddWithValue("id", deviceId);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<bool> ReceiptOutstandingAsync(string tokenHash)
    {
        await using var cmd = _ds.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM lfhub.alarm_receipts WHERE token_hash = @h)");
        cmd.Parameters.AddWithValue("h", tokenHash);
        return await cmd.ExecuteScalarAsync() is true;
    }

    /// <summary>
    /// Fork: the device's own key, just set, goes to the patient's devices that share a key from
    /// inside its app (<see cref="SetSharedAppApnsAsync"/>), as <see cref="SetApnsAsync"/> passes it
    /// to those of the same app.
    /// </summary>
    public async Task FollowAppKeyAsync(Guid deviceId)
    {
        await using var cmd = _ds.CreateCommand(
            "UPDATE lfhub.devices d SET apns_key_id = a.apns_key_id, apns_key_sealed = a.apns_key_sealed " +
            "FROM lfhub.devices a WHERE a.id = @id AND NOT a.apns_key_shared AND a.apns_key_sealed IS NOT NULL " +
            "AND d.patient_id = a.patient_id AND d.id <> a.id AND d.apns_key_shared " +
            "AND d.apns_team_id = a.apns_team_id AND starts_with(d.apns_bundle_id, a.apns_bundle_id || '.')");
        cmd.Parameters.AddWithValue("id", deviceId);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Fork: as <see cref="SetSharedApnsAsync"/>, for an app inside another, such as the watch app
    /// "org.example.app.watchkitapp" of "org.example.app": the key of a device of the patient that
    /// pushes for the same team and the containing app with a key of its own, an admin device's
    /// first. An APN key belongs to the team, so the containing app's key pushes to the inner one too.
    /// </summary>
    public async Task<bool> SetSharedAppApnsAsync(Guid deviceId, string token, string env, string bundleId,
        string teamId)
    {
        await using var cmd = _ds.CreateCommand(
            "UPDATE lfhub.devices d SET apns_token = @t, apns_env = @e, apns_bundle_id = @b, apns_team_id = @tm, " +
            "apns_key_id = a.apns_key_id, apns_key_sealed = a.apns_key_sealed, apns_key_shared = true, " +
            "last_badge = NULL, last_push_status = NULL, push_token_gone = false " +
            "FROM (SELECT apns_key_id, apns_key_sealed FROM lfhub.devices WHERE NOT apns_key_shared " +
            "AND apns_key_sealed IS NOT NULL AND apns_team_id = @tm AND starts_with(@b, apns_bundle_id || '.') " +
            "AND id <> @id AND patient_id = (SELECT patient_id FROM lfhub.devices WHERE id = @id) " +
            "ORDER BY role = 'admin' DESC, last_seen_at DESC NULLS LAST LIMIT 1) a WHERE d.id = @id");
        cmd.Parameters.AddWithValue("t", token);
        cmd.Parameters.AddWithValue("e", env);
        cmd.Parameters.AddWithValue("b", bundleId);
        cmd.Parameters.AddWithValue("tm", teamId);
        cmd.Parameters.AddWithValue("id", deviceId);
        if (await cmd.ExecuteNonQueryAsync() == 0) return false;

        await using var dedupe = _ds.CreateCommand(
            "DELETE FROM lfhub.devices WHERE id <> @id AND apns_token = @t AND apns_bundle_id = @b");
        dedupe.Parameters.AddWithValue("id", deviceId);
        dedupe.Parameters.AddWithValue("t", token);
        dedupe.Parameters.AddWithValue("b", bundleId);
        await dedupe.ExecuteNonQueryAsync();
        return true;
    }
}
