using System.Text.Json;
using LFHub.Api;
using Npgsql;
using NpgsqlTypes;

namespace LFHub.Db;

public sealed partial class HubStore
{
    /// <summary>Fork: the hash the hub keeps of a device key, as it keys a widget token (HubEngine.WidgetToken).</summary>
    internal static string KeyHashOf(string key) => Hash(key);

    /// <summary>Fork: the hash kept of a device's key; null for no such device. For its widget token.</summary>
    public async Task<string?> KeyHashAsync(Guid deviceId)
    {
        await using var cmd = _ds.CreateCommand("SELECT key_hash FROM lfhub.devices WHERE id = @id");
        cmd.Parameters.AddWithValue("id", deviceId);
        return await cmd.ExecuteScalarAsync() as string;
    }

    /// <summary>
    /// Fork: puts <paramref name="patch"/>'s keys into the device's client settings in one statement,
    /// leaving its other keys as they are, so a whole upload of the client settings stored at the
    /// same moment is not undone (PUT /v1/device/meals).
    /// </summary>
    public async Task MergeClientSettingsAsync(Guid deviceId, System.Text.Json.Nodes.JsonObject patch)
    {
        await using var cmd = _ds.CreateCommand(
            "UPDATE lfhub.devices SET client_settings = client_settings || @s WHERE id = @id");
        cmd.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Jsonb) { Value = patch.ToJsonString() });
        cmd.Parameters.AddWithValue("id", deviceId);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Fork: the fork's own tables, made if they are missing as the migrations finish, under their
    /// lock (<see cref="Migrate(int)"/>), rather than as migrations, so the schema version stays
    /// upstream's and upstream's next migration still runs. Pager's pages and replies, for a day;
    /// their messages sealed as the hub's other secrets are. Each statement holds for a table made
    /// by an earlier one, so later columns are added the same way.
    /// </summary>
    private static void MigrateFork(NpgsqlConnection conn)
    {
        using var cmd = new NpgsqlCommand(
            """
            CREATE TABLE IF NOT EXISTS lfhub.pager_messages (
                id            UUID PRIMARY KEY,
                patient_id    UUID NOT NULL REFERENCES lfhub.patients(id) ON DELETE CASCADE,
                from_id       UUID NOT NULL,
                from_name     TEXT NOT NULL,
                to_id         UUID,
                about         UUID,
                reply         BOOLEAN NOT NULL DEFAULT false,
                text_sealed   TEXT,
                voice_ms      INT,
                sent_at       TIMESTAMPTZ NOT NULL,
                done_by       UUID,
                done_by_name  TEXT,
                done_at       TIMESTAMPTZ
            );
            CREATE INDEX IF NOT EXISTS pager_messages_patient_sent ON lfhub.pager_messages (patient_id, sent_at);
            ALTER TABLE lfhub.pager_messages ADD COLUMN IF NOT EXISTS canceled_at TIMESTAMPTZ;
            ALTER TABLE lfhub.pager_messages ADD COLUMN IF NOT EXISTS voice_sealed TEXT;
            ALTER TABLE lfhub.pager_messages ADD COLUMN IF NOT EXISTS expires_at TIMESTAMPTZ;
            ALTER TABLE lfhub.pager_messages ADD COLUMN IF NOT EXISTS until_taken BOOLEAN NOT NULL DEFAULT false;
            ALTER TABLE lfhub.pager_messages ADD COLUMN IF NOT EXISTS replaced_by UUID;
            ALTER TABLE lfhub.pager_messages ADD COLUMN IF NOT EXISTS replaced_at TIMESTAMPTZ;
            ALTER TABLE lfhub.pager_messages ADD COLUMN IF NOT EXISTS expired_at TIMESTAMPTZ;
            CREATE TABLE IF NOT EXISTS lfhub.pager_receipts (
                page_id       UUID NOT NULL REFERENCES lfhub.pager_messages(id) ON DELETE CASCADE,
                person_id     UUID NOT NULL,
                person_name   TEXT NOT NULL,
                token_hash    TEXT NOT NULL,
                delivered_at  TIMESTAMPTZ,
                read_at       TIMESTAMPTZ,
                PRIMARY KEY (page_id, person_id)
            );
            CREATE UNIQUE INDEX IF NOT EXISTS pager_receipts_token ON lfhub.pager_receipts (token_hash);
            CREATE TABLE IF NOT EXISTS lfhub.pager_reactions (
                page_id      UUID NOT NULL REFERENCES lfhub.pager_messages(id) ON DELETE CASCADE,
                person_id    UUID NOT NULL,
                person_name  TEXT NOT NULL,
                emoji        TEXT NOT NULL,
                reacted_at   TIMESTAMPTZ NOT NULL,
                PRIMARY KEY (page_id, person_id)
            );
            CREATE TABLE IF NOT EXISTS lfhub.user_photos (
                person_id   UUID PRIMARY KEY REFERENCES lfhub.devices(id) ON DELETE CASCADE,
                photo       BYTEA NOT NULL,
                updated_at  TIMESTAMPTZ NOT NULL
            );
            """, conn);
        cmd.ExecuteNonQuery();
    }

    private const string PagerMessageColumns =
        "id, patient_id, from_id, from_name, to_id, about, reply, text_sealed, voice_ms, sent_at, done_by, " +
        "done_by_name, done_at, canceled_at, expires_at, until_taken, replaced_by, replaced_at, expired_at";

    /// Fork: a page neither done, canceled, replaced nor expired, as SQL tests it.
    private const string PagerOpen =
        "NOT reply AND done_by IS NULL AND canceled_at IS NULL AND replaced_by IS NULL AND expired_at IS NULL";

    public async Task AddPagerMessageAsync(PagerMessage message, DateTime keepSince)
    {
        await using (var purge = _ds.CreateCommand(
                         "DELETE FROM lfhub.pager_messages WHERE patient_id = @p AND sent_at < @since"))
        {
            purge.Parameters.AddWithValue("p", message.PatientId);
            purge.Parameters.Add(new NpgsqlParameter("since", NpgsqlDbType.TimestampTz) { Value = keepSince });
            await purge.ExecuteNonQueryAsync();
        }
        await using var cmd = _ds.CreateCommand(
            $"INSERT INTO lfhub.pager_messages ({PagerMessageColumns}) " +
            "VALUES (@id, @p, @f, @fn, @to, @about, @reply, @text, @voice, @at, NULL, NULL, NULL, NULL, @expires, @taken, " +
            "NULL, NULL, NULL)");
        cmd.Parameters.AddWithValue("id", message.Id);
        cmd.Parameters.AddWithValue("p", message.PatientId);
        cmd.Parameters.AddWithValue("f", message.FromId);
        cmd.Parameters.AddWithValue("fn", message.FromName);
        cmd.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.Uuid) { Value = (object?)message.To ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("about", NpgsqlDbType.Uuid) { Value = (object?)message.About ?? DBNull.Value });
        cmd.Parameters.AddWithValue("reply", message.Reply);
        cmd.Parameters.Add(new NpgsqlParameter("text", NpgsqlDbType.Text)
        {
            Value = message.Text is { } text ? _box.Seal(text) : DBNull.Value,
        });
        cmd.Parameters.Add(new NpgsqlParameter("voice", NpgsqlDbType.Integer) { Value = (object?)message.VoiceMs ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = message.SentAt });
        cmd.Parameters.Add(new NpgsqlParameter("expires", NpgsqlDbType.TimestampTz)
        {
            Value = (object?)message.ExpiresAt ?? DBNull.Value,
        });
        cmd.Parameters.AddWithValue("taken", message.UntilTaken);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task SetPagerVoiceAsync(Guid pageId, ReadOnlyMemory<byte> audio)
    {
        await using var cmd = _ds.CreateCommand("UPDATE lfhub.pager_messages SET voice_sealed = @v WHERE id = @id");
        cmd.Parameters.AddWithValue("id", pageId);
        cmd.Parameters.Add(new NpgsqlParameter("v", NpgsqlDbType.Text)
        {
            Value = _box.Seal(Convert.ToBase64String(audio.Span)),
        });
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<byte[]?> PagerVoiceAsync(Guid patientId, Guid pageId)
    {
        await using var cmd = _ds.CreateCommand(
            "SELECT voice_sealed FROM lfhub.pager_messages WHERE patient_id = @p AND id = @id");
        cmd.Parameters.AddWithValue("p", patientId);
        cmd.Parameters.AddWithValue("id", pageId);
        return await cmd.ExecuteScalarAsync() is string voice ? Convert.FromBase64String(_box.Open(voice)) : null;
    }

    public async Task<List<PagerMessage>> PagerMessagesAsync(Guid patientId, DateTime since)
    {
        await using var cmd = _ds.CreateCommand(
            $"SELECT {PagerMessageColumns} FROM lfhub.pager_messages WHERE patient_id = @p AND sent_at > @since " +
            "ORDER BY sent_at, id");
        cmd.Parameters.AddWithValue("p", patientId);
        cmd.Parameters.Add(new NpgsqlParameter("since", NpgsqlDbType.TimestampTz) { Value = since });
        await using var r = await cmd.ExecuteReaderAsync();
        var messages = new List<PagerMessage>();
        while (await r.ReadAsync()) messages.Add(ReadPagerMessage(r));
        return messages;
    }

    public async Task<PagerMessage?> PagerMessageAsync(Guid patientId, Guid id)
    {
        await using var cmd = _ds.CreateCommand(
            $"SELECT {PagerMessageColumns} FROM lfhub.pager_messages WHERE patient_id = @p AND id = @id");
        cmd.Parameters.AddWithValue("p", patientId);
        cmd.Parameters.AddWithValue("id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? ReadPagerMessage(r) : null;
    }

    public async Task<bool> PagerMessageDoneAsync(Guid patientId, Guid id, Guid by, string byName, DateTime at)
    {
        await using var cmd = _ds.CreateCommand(
            "UPDATE lfhub.pager_messages SET done_by = @by, done_by_name = @n, done_at = @at " +
            $"WHERE patient_id = @p AND id = @id AND {PagerOpen}");
        cmd.Parameters.AddWithValue("by", by);
        cmd.Parameters.AddWithValue("n", byName);
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
        cmd.Parameters.AddWithValue("p", patientId);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    public async Task<bool> PagerMessageCancelAsync(Guid patientId, Guid id, DateTime at)
    {
        await using var cmd = _ds.CreateCommand(
            "UPDATE lfhub.pager_messages SET canceled_at = @at " +
            $"WHERE patient_id = @p AND id = @id AND {PagerOpen}");
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
        cmd.Parameters.AddWithValue("p", patientId);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    public async Task<bool> PagerMessageReplacedAsync(Guid patientId, Guid id, Guid by, DateTime at)
    {
        await using var cmd = _ds.CreateCommand(
            "UPDATE lfhub.pager_messages SET replaced_by = @by, replaced_at = @at " +
            $"WHERE patient_id = @p AND id = @id AND NOT until_taken AND {PagerOpen}");
        cmd.Parameters.AddWithValue("by", by);
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
        cmd.Parameters.AddWithValue("p", patientId);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    public async Task<bool> PagerMessageExpiredAsync(Guid patientId, Guid id, DateTime at)
    {
        await using var cmd = _ds.CreateCommand(
            "UPDATE lfhub.pager_messages SET expired_at = @at " +
            $"WHERE patient_id = @p AND id = @id AND expires_at <= @at AND {PagerOpen}");
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
        cmd.Parameters.AddWithValue("p", patientId);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    public async Task SetUserPhotoAsync(Guid personId, byte[] photo, DateTime at)
    {
        await using var cmd = _ds.CreateCommand(
            "INSERT INTO lfhub.user_photos (person_id, photo, updated_at) VALUES (@id, @photo, @at) " +
            "ON CONFLICT (person_id) DO UPDATE SET photo = excluded.photo, updated_at = excluded.updated_at");
        cmd.Parameters.AddWithValue("id", personId);
        cmd.Parameters.Add(new NpgsqlParameter("photo", NpgsqlDbType.Bytea) { Value = photo });
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<bool> DeleteUserPhotoAsync(Guid personId)
    {
        await using var cmd = _ds.CreateCommand("DELETE FROM lfhub.user_photos WHERE person_id = @id");
        cmd.Parameters.AddWithValue("id", personId);
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    public async Task<(byte[] Photo, DateTime At)?> UserPhotoAsync(Guid personId)
    {
        await using var cmd = _ds.CreateCommand(
            "SELECT photo, updated_at FROM lfhub.user_photos WHERE person_id = @id");
        cmd.Parameters.AddWithValue("id", personId);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? ((byte[])r[0], r.GetDateTime(1)) : null;
    }

    public async Task<Dictionary<Guid, DateTime>> UserPhotoTimesAsync(Guid patientId)
    {
        await using var cmd = _ds.CreateCommand(
            "SELECT p.person_id, p.updated_at FROM lfhub.user_photos p " +
            "JOIN lfhub.devices d ON d.id = p.person_id WHERE d.patient_id = @p");
        cmd.Parameters.AddWithValue("p", patientId);
        await using var r = await cmd.ExecuteReaderAsync();
        var times = new Dictionary<Guid, DateTime>();
        while (await r.ReadAsync()) times[r.GetGuid(0)] = r.GetDateTime(1);
        return times;
    }

    public async Task AddPagerReceiptsAsync(Guid pageId, IReadOnlyList<PagerReceiptToken> receipts)
    {
        foreach (var receipt in receipts)
        {
            await using var cmd = _ds.CreateCommand(
                "INSERT INTO lfhub.pager_receipts (page_id, person_id, person_name, token_hash) " +
                "VALUES (@page, @person, @name, @h) ON CONFLICT DO NOTHING");
            cmd.Parameters.AddWithValue("page", pageId);
            cmd.Parameters.AddWithValue("person", receipt.PersonId);
            cmd.Parameters.AddWithValue("name", receipt.PersonName);
            cmd.Parameters.AddWithValue("h", receipt.TokenHash);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async Task<(bool Known, Guid? PatientId)> PagerDeliveredAsync(string tokenHash, DateTime at)
    {
        await using (var cmd = _ds.CreateCommand(
                         "UPDATE lfhub.pager_receipts r SET delivered_at = @at FROM lfhub.pager_messages m " +
                         "WHERE r.token_hash = @h AND r.delivered_at IS NULL AND m.id = r.page_id RETURNING m.patient_id"))
        {
            cmd.Parameters.AddWithValue("h", tokenHash);
            cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
            if (await cmd.ExecuteScalarAsync() is Guid patientId) return (true, patientId);
        }
        await using var known = _ds.CreateCommand(
            "SELECT EXISTS (SELECT 1 FROM lfhub.pager_receipts WHERE token_hash = @h)");
        known.Parameters.AddWithValue("h", tokenHash);
        return (await known.ExecuteScalarAsync() is true, null);
    }

    public async Task<int> PagerReadAsync(Guid patientId, Guid personId, IReadOnlyCollection<Guid> pageIds,
        DateTime at)
    {
        await using var cmd = _ds.CreateCommand(
            "UPDATE lfhub.pager_receipts r SET read_at = @at, delivered_at = coalesce(r.delivered_at, @at) " +
            "FROM lfhub.pager_messages m WHERE m.id = r.page_id AND m.patient_id = @p AND r.person_id = @who " +
            "AND r.read_at IS NULL AND r.page_id = ANY(@ids)");
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
        cmd.Parameters.AddWithValue("p", patientId);
        cmd.Parameters.AddWithValue("who", personId);
        cmd.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = pageIds.ToArray() });
        return await cmd.ExecuteNonQueryAsync();
    }

    public async Task SetPagerReactionAsync(Guid pageId, Guid personId, string personName, string? emoji,
        DateTime at)
    {
        await using var cmd = _ds.CreateCommand(emoji is null
            ? "DELETE FROM lfhub.pager_reactions WHERE page_id = @page AND person_id = @person"
            : "INSERT INTO lfhub.pager_reactions (page_id, person_id, person_name, emoji, reacted_at) " +
              "VALUES (@page, @person, @name, @emoji, @at) ON CONFLICT (page_id, person_id) DO UPDATE SET " +
              "person_name = excluded.person_name, emoji = excluded.emoji, reacted_at = excluded.reacted_at");
        cmd.Parameters.AddWithValue("page", pageId);
        cmd.Parameters.AddWithValue("person", personId);
        if (emoji is not null)
        {
            cmd.Parameters.AddWithValue("name", personName);
            cmd.Parameters.AddWithValue("emoji", emoji);
            cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
        }
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<List<PagerReaction>> PagerReactionsAsync(Guid patientId, DateTime since)
    {
        await using var cmd = _ds.CreateCommand(
            "SELECT r.page_id, r.person_id, r.person_name, r.emoji, r.reacted_at FROM lfhub.pager_reactions r " +
            "JOIN lfhub.pager_messages m ON m.id = r.page_id WHERE m.patient_id = @p AND m.sent_at > @since");
        cmd.Parameters.AddWithValue("p", patientId);
        cmd.Parameters.Add(new NpgsqlParameter("since", NpgsqlDbType.TimestampTz) { Value = since });
        await using var r = await cmd.ExecuteReaderAsync();
        var reactions = new List<PagerReaction>();
        while (await r.ReadAsync())
            reactions.Add(new PagerReaction(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetDateTime(4)));
        return reactions;
    }

    public async Task<List<PagerReceipt>> PagerReceiptsAsync(Guid patientId, DateTime since)
    {
        await using var cmd = _ds.CreateCommand(
            "SELECT r.page_id, r.person_id, r.person_name, r.delivered_at, r.read_at FROM lfhub.pager_receipts r " +
            "JOIN lfhub.pager_messages m ON m.id = r.page_id WHERE m.patient_id = @p AND m.sent_at > @since");
        cmd.Parameters.AddWithValue("p", patientId);
        cmd.Parameters.Add(new NpgsqlParameter("since", NpgsqlDbType.TimestampTz) { Value = since });
        await using var r = await cmd.ExecuteReaderAsync();
        var receipts = new List<PagerReceipt>();
        while (await r.ReadAsync())
        {
            receipts.Add(new PagerReceipt(r.GetGuid(0), r.GetGuid(1), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetDateTime(3), r.IsDBNull(4) ? null : r.GetDateTime(4)));
        }
        return receipts;
    }

    /// A page or reply, its message opened; a message that does not open under the current master
    /// key reads as none.
    private PagerMessage ReadPagerMessage(NpgsqlDataReader r) => new(
        r.GetGuid(0),
        r.GetGuid(1),
        r.GetGuid(2),
        r.GetString(3),
        r.IsDBNull(4) ? null : r.GetGuid(4),
        r.IsDBNull(5) ? null : r.GetGuid(5),
        r.GetBoolean(6),
        r.IsDBNull(7) ? null : OpenOrNull(r.GetString(7), "Pager message", r.GetGuid(0)),
        r.IsDBNull(8) ? null : r.GetInt32(8),
        r.GetDateTime(9),
        r.IsDBNull(10) ? null : r.GetGuid(10),
        r.IsDBNull(11) ? null : r.GetString(11),
        r.IsDBNull(12) ? null : r.GetDateTime(12),
        r.IsDBNull(13) ? null : r.GetDateTime(13),
        r.IsDBNull(14) ? null : r.GetDateTime(14),
        r.GetBoolean(15),
        r.IsDBNull(16) ? null : r.GetGuid(16),
        r.IsDBNull(17) ? null : r.GetDateTime(17),
        r.IsDBNull(18) ? null : r.GetDateTime(18));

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
            "AND d.apns_team_id = a.apns_team_id AND (starts_with(d.apns_bundle_id, a.apns_bundle_id || '.') " +
            "OR d.apns_bundle_id = 'maccatalyst.' || a.apns_bundle_id)");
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
            "AND apns_key_sealed IS NOT NULL AND apns_team_id = @tm " +
            "AND (starts_with(@b, apns_bundle_id || '.') OR @b = 'maccatalyst.' || apns_bundle_id) " +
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
