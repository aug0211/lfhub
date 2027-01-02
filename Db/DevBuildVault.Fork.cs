using Npgsql;
using NpgsqlTypes;

namespace LFHub.Db;

/// Fork: a copy of each development build (see Api/DevBuild) in the database, so that a build
/// outlives the daily restart that empties the disk.
///
/// The database is first of all the hub's own, for readings, alarms and pages, and it has a size
/// limit past which it takes no more writes. So a build never crowds it: each slot holds one build,
/// the old one is dropped with TRUNCATE (which gives its space back at once) before the new one is
/// measured, and a build that would take the database past <see cref="Limit"/> is not saved at all.
public sealed class DevBuildVault(NpgsqlDataSource db, long limit = DevBuildVault.Limit, int pieceBytes = DevBuildVault.PieceBytes)
{
    /// The most the whole database may hold once a build is saved: well inside a 1 GB plan.
    public const long Limit = 650L * 1024 * 1024;

    /// A build is kept in rows of this size, so none of it is in memory whole.
    public const int PieceBytes = 1024 * 1024;

    /// What the database's plan allows, past which it takes no more writes.
    public const long Capacity = 1024L * 1024 * 1024;

    public static readonly string[] Slots = ["ios", "mac", "trio"];

    /// The limit this vault saves under.
    public long SaveLimit => limit;

    /// How much the whole database holds now.
    public async Task<long> SizeAsync(CancellationToken ct = default)
    {
        await using var size = db.CreateCommand("SELECT pg_database_size(current_database())");
        return (long)(await size.ExecuteScalarAsync(ct))!;
    }

    /// One table a slot, named here and nowhere taken from a request.
    private static string Table(string slot) => slot switch
    {
        "ios" => "lfhub.dev_build_ios",
        "mac" => "lfhub.dev_build_mac",
        "trio" => "lfhub.dev_build_trio",
        _ => throw new ArgumentOutOfRangeException(nameof(slot)),
    };

    public async Task EnsureAsync(CancellationToken ct = default)
    {
        await using var cmd = db.CreateCommand("""
            CREATE SCHEMA IF NOT EXISTS lfhub;
            CREATE TABLE IF NOT EXISTS lfhub.dev_build_ios  (seq INT PRIMARY KEY, piece BYTEA NOT NULL);
            CREATE TABLE IF NOT EXISTS lfhub.dev_build_mac  (seq INT PRIMARY KEY, piece BYTEA NOT NULL);
            CREATE TABLE IF NOT EXISTS lfhub.dev_build_trio (seq INT PRIMARY KEY, piece BYTEA NOT NULL);
            CREATE TABLE IF NOT EXISTS lfhub.dev_build_about (slot TEXT PRIMARY KEY, about TEXT NOT NULL, bytes BIGINT NOT NULL);
            """);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// Replaces the slot's build with `file`. Returns null when saved, or why it was not; the slot
    /// is then empty. `progress` is called as pieces go in.
    public async Task<string?> SaveAsync(string slot, string file, string about, Func<Task>? progress = null,
        CancellationToken ct = default)
    {
        var table = Table(slot);
        await EnsureAsync(ct);
        // The old build goes first, and its row with it: a slot without that row holds no build.
        await using (var forget = db.CreateCommand("DELETE FROM lfhub.dev_build_about WHERE slot = @s"))
        {
            forget.Parameters.AddWithValue("s", slot);
            await forget.ExecuteNonQueryAsync(ct);
        }
        await using (var clear = db.CreateCommand($"TRUNCATE {table}"))
            await clear.ExecuteNonQueryAsync(ct);

        var bytes = new FileInfo(file).Length;
        var used = await SizeAsync(ct);
        if (used + bytes > limit)
            return $"the database holds {used / (1024 * 1024)} MB, and with this build would pass {limit / (1024 * 1024)} MB";

        try
        {
            await using var source = File.OpenRead(file);
            var buffer = new byte[pieceBytes];
            for (var seq = 0; ; seq++)
            {
                var read = await source.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
                if (read == 0) break;
                await using var insert = db.CreateCommand($"INSERT INTO {table} (seq, piece) VALUES (@n, @p)");
                insert.Parameters.AddWithValue("n", seq);
                insert.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Bytea) { Value = new ArraySegment<byte>(buffer, 0, read) });
                await insert.ExecuteNonQueryAsync(ct);
                if (progress is not null && seq % 8 == 7) await progress();
            }
            // Last, so that a save cut short leaves a slot that reads as empty.
            await using var done = db.CreateCommand("INSERT INTO lfhub.dev_build_about (slot, about, bytes) VALUES (@s, @a, @b)");
            done.Parameters.AddWithValue("s", slot);
            done.Parameters.AddWithValue("a", about);
            done.Parameters.AddWithValue("b", bytes);
            await done.ExecuteNonQueryAsync(ct);
            return null;
        }
        catch
        {
            await using var undo = db.CreateCommand($"TRUNCATE {table}");
            await undo.ExecuteNonQueryAsync(CancellationToken.None);
            throw;
        }
    }

    /// Writes the slot's build to `file` and returns what was saved about it; null when the slot
    /// holds none, or not all of one.
    public async Task<string?> RestoreAsync(string slot, string file, CancellationToken ct = default)
    {
        string about;
        long bytes;
        await using (var find = db.CreateCommand("SELECT about, bytes FROM lfhub.dev_build_about WHERE slot = @s"))
        {
            find.Parameters.AddWithValue("s", slot);
            await using var row = await find.ExecuteReaderAsync(ct);
            if (!await row.ReadAsync(ct)) return null;
            about = row.GetString(0);
            bytes = row.GetInt64(1);
        }

        var arriving = file + ".restoring";
        await using (var target = File.Create(arriving))
        {
            // A piece at a time: a query for all of them would hold the build in memory.
            for (var seq = 0; ; seq++)
            {
                await using var next = db.CreateCommand($"SELECT piece FROM {Table(slot)} WHERE seq = @n");
                next.Parameters.AddWithValue("n", seq);
                if (await next.ExecuteScalarAsync(ct) is not byte[] piece) break;
                await target.WriteAsync(piece, ct);
            }
            if (target.Length != bytes)
            {
                target.Close();
                File.Delete(arriving);
                return null;
            }
        }
        File.Move(arriving, file, overwrite: true);
        return about;
    }
}
