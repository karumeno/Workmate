using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace Workmate.Sharing;

internal sealed class ShareStore(string connectionString, bool mysql, TimeProvider clock)
{
    private DbConnection NewConnection() => mysql
        ? new MySqlConnection(connectionString)
        : new SqliteConnection(connectionString);

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    public async Task InitializeAsync(CancellationToken token = default)
    {
        await using var db = NewConnection();
        await db.OpenAsync(token);
        // mail_shares is intentionally separate from the main desktop database.
        var index = mysql ? ", INDEX ix_mail_shares_expiry(expires_at_ms)" : "";
        var engine = mysql ? " ENGINE=InnoDB" : "";
        await using (var command = Command(db, null, $"""
            CREATE TABLE IF NOT EXISTS mail_shares (
                token_hash CHAR(64) PRIMARY KEY,
                expires_at_ms BIGINT NOT NULL,
                manifest { (mysql ? "MEDIUMTEXT CHARACTER SET utf8mb4" : "TEXT") } NOT NULL
                {index}
            ){engine};
            """))
            await command.ExecuteNonQueryAsync(token);
        await using (var command = Command(db, null, $"""
            CREATE TABLE IF NOT EXISTS mail_share_files (
                token_hash CHAR(64) NOT NULL,
                file_index INTEGER NOT NULL,
                data LONGBLOB NOT NULL,
                PRIMARY KEY(token_hash,file_index),
                FOREIGN KEY(token_hash) REFERENCES mail_shares(token_hash) ON DELETE CASCADE
            ){engine};
            """))
            await command.ExecuteNonQueryAsync(token);
        if (!mysql)
        {
            await using var command = Command(db, null,
                "CREATE INDEX IF NOT EXISTS ix_mail_shares_expiry ON mail_shares(expires_at_ms);");
            await command.ExecuteNonQueryAsync(token);
        }
    }

    public async Task<(string Key, DateTimeOffset ExpiresAt)> SaveAsync(string manifest, IFormFileCollection files,
        int expiresInMinutes, CancellationToken token)
    {
        var key = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(12));
        var hash = Hash(key);
        var expiry = DateTimeOffset.FromUnixTimeMilliseconds(clock.GetUtcNow().AddMinutes(expiresInMinutes).ToUnixTimeMilliseconds());
        await using var db = NewConnection();
        await db.OpenAsync(token);
        await using var transaction = await db.BeginTransactionAsync(token);
        await using (var command = Command(db, transaction,
            "INSERT INTO mail_shares(token_hash,expires_at_ms,manifest) VALUES(@hash,@expiry,@manifest);",
            ("@hash", hash), ("@expiry", expiry.ToUnixTimeMilliseconds()), ("@manifest", manifest)))
            await command.ExecuteNonQueryAsync(token);
        for (var i = 0; i < files.Count; i++)
        {
            var data = new byte[checked((int)files[i].Length)];
            await using var stream = files[i].OpenReadStream();
            await stream.ReadExactlyAsync(data, token);
            await using var command = Command(db, transaction,
                "INSERT INTO mail_share_files(token_hash,file_index,data) VALUES(@hash,@index,@data);",
                ("@hash", hash), ("@index", i), ("@data", data));
            await command.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        return (key, expiry);
    }

    public async Task<(string Manifest, DateTimeOffset ExpiresAt)?> ReadManifestAsync(string key, CancellationToken token)
    {
        await using var db = NewConnection();
        await db.OpenAsync(token);
        await using var command = Command(db, null,
            "SELECT manifest,expires_at_ms FROM mail_shares WHERE token_hash=@hash AND expires_at_ms>@now;",
            ("@hash", Hash(key)), ("@now", clock.GetUtcNow().ToUnixTimeMilliseconds()));
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? (reader.GetString(0), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1))) : null;
    }

    public async Task<byte[]?> ReadFileAsync(string key, int index, CancellationToken token)
    {
        await using var db = NewConnection();
        await db.OpenAsync(token);
        await using var command = Command(db, null, """
            SELECT f.data FROM mail_share_files f JOIN mail_shares s ON s.token_hash=f.token_hash
            WHERE f.token_hash=@hash AND f.file_index=@index AND s.expires_at_ms>@now;
            """, ("@hash", Hash(key)), ("@index", index), ("@now", clock.GetUtcNow().ToUnixTimeMilliseconds()));
        return (byte[]?)await command.ExecuteScalarAsync(token);
    }

    public async Task<int> PurgeExpiredAsync(CancellationToken token)
    {
        await using var db = NewConnection();
        await db.OpenAsync(token);
        var statement = mysql
            ? "DELETE FROM mail_shares WHERE expires_at_ms<=@now ORDER BY expires_at_ms LIMIT 50;"
            : "DELETE FROM mail_shares WHERE token_hash IN (SELECT token_hash FROM mail_shares WHERE expires_at_ms<=@now ORDER BY expires_at_ms LIMIT 50);";
        await using var command = Command(db, null, statement, ("@now", clock.GetUtcNow().ToUnixTimeMilliseconds()));
        return await command.ExecuteNonQueryAsync(token);
    }

    private static DbCommand Command(DbConnection db, DbTransaction? transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
        return command;
    }
}

internal sealed class ExpiredShareWorker(ShareStore store, ILogger<ExpiredShareWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var interval = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                while (await store.PurgeExpiredAsync(stoppingToken) == 50)
                    stoppingToken.ThrowIfCancellationRequested();
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Expired share cleanup failed. Check database availability.");
            }
        } while (await interval.WaitForNextTickAsync(stoppingToken));
    }
}
