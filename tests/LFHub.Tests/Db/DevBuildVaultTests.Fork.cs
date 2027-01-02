using LFHub.Db;
using Npgsql;

namespace LFHub.Tests.Db;

/// Fork: DevBuildVault against a real Postgres (see PostgresFixture).
public sealed class DevBuildVaultTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("lfhub-vault-tests-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string FileOf(int bytes, byte first)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        var content = new byte[bytes];
        Random.Shared.NextBytes(content);
        content[0] = first;
        File.WriteAllBytes(path, content);
        return path;
    }

    private async Task<long> RowsAsync(string table)
    {
        await using var cmd = db.DataSource.CreateCommand($"SELECT count(*) FROM {table}");
        return (long)(await cmd.ExecuteScalarAsync(Ct))!;
    }

    [Fact]
    public async Task ABuild_ComesBackAsItWasSaved_InPieces()
    {
        var vault = new DevBuildVault(db.DataSource, pieceBytes: 1000);
        var build = FileOf(3500, 1);

        Assert.Null(await vault.SaveAsync("trio", build, "about\ntrio\n", ct: Ct));
        Assert.Equal(4, await RowsAsync("lfhub.dev_build_trio"));

        var back = Path.Combine(_dir, "back");
        Assert.Equal("about\ntrio\n", await vault.RestoreAsync("trio", back, Ct));
        Assert.Equal(File.ReadAllBytes(build), File.ReadAllBytes(back));

        // The other slots hold nothing.
        Assert.Null(await vault.RestoreAsync("mac", Path.Combine(_dir, "none"), Ct));
        Assert.False(File.Exists(Path.Combine(_dir, "none")));
    }

    [Fact]
    public async Task ANewBuild_TakesTheOldOnesPlace()
    {
        var vault = new DevBuildVault(db.DataSource, pieceBytes: 1000);
        Assert.Null(await vault.SaveAsync("ios", FileOf(5000, 1), "first", ct: Ct));
        var second = FileOf(2000, 2);
        Assert.Null(await vault.SaveAsync("ios", second, "second", ct: Ct));

        Assert.Equal(2, await RowsAsync("lfhub.dev_build_ios"));
        var back = Path.Combine(_dir, "back");
        Assert.Equal("second", await vault.RestoreAsync("ios", back, Ct));
        Assert.Equal(File.ReadAllBytes(second), File.ReadAllBytes(back));
    }

    [Fact]
    public async Task ABuildTheDatabaseHasNoRoomFor_IsNotSaved_AndTheSlotIsLeftEmpty()
    {
        Assert.Null(await new DevBuildVault(db.DataSource, pieceBytes: 1000).SaveAsync("mac", FileOf(3000, 1), "old", ct: Ct));

        // A limit the database is already past: nothing may be added.
        var full = new DevBuildVault(db.DataSource, limit: 1, pieceBytes: 1000);
        var why = await full.SaveAsync("mac", FileOf(3000, 2), "new", ct: Ct);

        Assert.NotNull(why);
        Assert.Contains("would pass", why);
        Assert.Equal(0, await RowsAsync("lfhub.dev_build_mac"));
        Assert.Null(await full.RestoreAsync("mac", Path.Combine(_dir, "back"), Ct));
    }

    [Fact]
    public async Task ASaveCutShort_ReadsAsNoBuild()
    {
        var vault = new DevBuildVault(db.DataSource, pieceBytes: 1000);
        Assert.Null(await vault.SaveAsync("trio", FileOf(3000, 1), "whole", ct: Ct));
        // As if the last piece never arrived.
        await using (var cut = db.DataSource.CreateCommand("DELETE FROM lfhub.dev_build_trio WHERE seq = 2"))
            await cut.ExecuteNonQueryAsync(Ct);

        var back = Path.Combine(_dir, "back");
        Assert.Null(await vault.RestoreAsync("trio", back, Ct));
        Assert.False(File.Exists(back));
    }

    [Fact]
    public async Task ASlotNotNamedHere_IsRefused()
    {
        var vault = new DevBuildVault(db.DataSource);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => vault.SaveAsync("x; DROP TABLE y", FileOf(10, 1), "a", ct: Ct));
    }
}
