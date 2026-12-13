using System.Text.Json;
using MimeKit;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record ImapCheckpoint(uint UidValidity, uint LastUid);

internal sealed partial class MailStore
{
    internal async Task SaveImapFolderFlagsAsync(string account, string folder, uint validity,
        bool received, IEnumerable<uint> seen, CancellationToken token, IEnumerable<uint>? drafts = null)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        var folderKey = $"{account.ToLowerInvariant()}|{folder}";
        // The source key index is ordered by type and then by the full binary key.
        using var flags = HomeCommand(db, tx, """
            WITH seen_keys AS MATERIALIZED (SELECT $uidPrefix || value AS key FROM json_each($seen)),
                 draft_keys AS MATERIALIZED (SELECT $uidPrefix || value AS key FROM json_each($drafts))
            UPDATE email_sources
            SET imap_seen=(source_key IN (SELECT key FROM seen_keys)),
                imap_non_received=($excluded OR source_key IN (SELECT key FROM draft_keys))
            WHERE source_type='imap' AND source_key >= $folderFirst AND source_key < $folderEnd
              AND substr(source_key,length($folderFirst)+1) NOT GLOB '*|*|*'
              AND (imap_seen != (source_key IN (SELECT key FROM seen_keys))
                OR imap_non_received != ($excluded OR source_key IN (SELECT key FROM draft_keys)));
            """, ("$uidPrefix", $"{folderKey}|{validity}|"), ("$folderFirst", folderKey + "|"),
            ("$folderEnd", folderKey + "}"), ("$excluded", !received),
            ("$seen", JsonSerializer.Serialize(seen)), ("$drafts", JsonSerializer.Serialize(drafts ?? [])));
        await flags.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
    }
    public async Task<HashSet<string>> GetSourceKeysAsync(string sourceType, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT source_key FROM email_sources WHERE source_type=$type;";
        command.Parameters.AddWithValue("$type", sourceType);

        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(reader.GetString(0));
        return result;
    }

    public async Task<bool> SourceExistsAsync(string sourceType, string sourceKey, CancellationToken token = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM email_sources WHERE source_type=$type AND source_key=$key);";
        command.Parameters.AddWithValue("$type", sourceType);
        command.Parameters.AddWithValue("$key", sourceKey);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token)) == 1;
    }

    public async Task UpdateSourceFolderAsync(string sourceType, string sourceKey, string folderName)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE email_sources SET folder_name=$folder,last_verified_at_ms=$now WHERE source_type=$type AND source_key=$key;";
        command.Parameters.AddWithValue("$folder", MailboxFolderPath.Normalize(folderName));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$type", sourceType);
        command.Parameters.AddWithValue("$key", sourceKey);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<bool> NeedsInlineResourceRefreshAsync(string sourceType, string sourceKey, CancellationToken token = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1
                FROM email_sources AS s
                JOIN emails AS e ON e.id=s.email_id
                WHERE s.source_type=$type AND s.source_key=$key
                  AND lower(COALESCE(e.body_html_sanitized,'')) LIKE '%cid:%'
                  AND NOT EXISTS(
                      SELECT 1 FROM email_attachments AS a
                      WHERE a.email_id=e.id AND a.content_id IS NOT NULL));
            """;
        command.Parameters.AddWithValue("$type", sourceType);
        command.Parameters.AddWithValue("$key", sourceKey);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token)) == 1;
    }

    public async Task<bool> NeedsMessageMetadataRefreshAsync(string sourceType, string sourceKey, CancellationToken token = default)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM email_sources AS s
                JOIN emails AS e ON e.id=s.email_id
                WHERE s.source_type=$type AND s.source_key=$key
                  AND (e.to_recipients IS NULL OR e.email_size_bytes IS NULL));
            """;
        command.Parameters.AddWithValue("$type", sourceType);
        command.Parameters.AddWithValue("$key", sourceKey);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token)) == 1;
    }

    public async Task<ImportResult> ImportMimeMessageAsync(MimeMessage message, string sourceType, string sourceKey,
        string folderName, CancellationToken token = default)
    {
        Directory.CreateDirectory(paths.TempDirectory);
        var temp = await WriteMimeMessageToTempAsync(message, token);
        try
        {
            var result = await ImportEmlAsync(temp, sourceType, sourceKey, folderName, token);
            if (!result.Inserted) await EnsureSourceAsync(result.EmailId, sourceType, sourceKey, folderName);
            return result;
        }
        finally
        {
            await DeleteTemporaryFileAsync(temp);
        }
    }

    private async Task<string> WriteMimeMessageToTempAsync(MimeMessage message, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            var temp = Path.Combine(paths.TempDirectory, Guid.NewGuid().ToString("N") + ".eml");
            try
            {
                await using var output = new FileStream(
                    temp, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                    bufferSize: 81920, useAsync: true);
                await message.WriteToAsync(output, token);
                await output.FlushAsync(token);
                return temp;
            }
            catch (Exception ex) when (
                attempt < 2 && ex is IOException or UnauthorizedAccessException)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await DeleteTemporaryFileAsync(temp);
                throw;
            }
        }
    }

    private static async Task DeleteTemporaryFileAsync(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            catch (Exception ex) when (
                attempt < 2 && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)));
            }
        }
    }

    public async Task<long> StartSyncRunAsync(string protocol, string triggerType)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO sync_runs(started_at_ms,status,trigger_type) VALUES($now,'running',$trigger); SELECT last_insert_rowid();";
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$trigger", protocol + ":" + triggerType);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    public async Task FinishSyncRunAsync(long runId, string status, int added, int merged, int failed, string? error)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE sync_runs SET finished_at_ms=$now,status=$status,messages_added=$added,messages_merged=$merged,failed_count=$failed,error_summary=$error WHERE id=$id;";
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$added", added);
        command.Parameters.AddWithValue("$merged", merged);
        command.Parameters.AddWithValue("$failed", failed);
        command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", runId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<ImapCheckpoint?> GetImapCheckpointAsync(string account, string folder, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT uidvalidity,last_uid FROM imap_folder_states WHERE account_address=$account AND folder_name=$folder;";
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$folder", folder);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new ImapCheckpoint((uint)reader.GetInt64(0), (uint)reader.GetInt64(1)) : null;
    }

    public async Task UpsertImapFolderStateAsync(string account, string folder, uint uidValidity, uint lastUid,
        int messageCount, CancellationToken token, IReadOnlyList<uint>? deferred = null, long retryAtMs = 0)
    {
        await using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        // The cursor may move past a missing message only when its retry is durable.
        using var command = HomeCommand(db, tx, """
            INSERT INTO imap_folder_states(account_address,folder_name,uidvalidity,last_uid,message_count,last_success_at_ms)
            VALUES($account,$folder,$validity,$lastUid,$count,$now)
            ON CONFLICT(account_address,folder_name) DO UPDATE SET
                uidvalidity=excluded.uidvalidity,last_uid=excluded.last_uid,
                message_count=excluded.message_count,last_success_at_ms=excluded.last_success_at_ms;
            DELETE FROM imap_download_retries
            WHERE account_address=$account AND folder_name=$folder AND uidvalidity<>$validity;
            INSERT OR IGNORE INTO imap_download_retries(account_address,folder_name,uidvalidity,uid,next_attempt_at_ms)
            SELECT $account,$folder,$validity,value,$retryAt FROM json_each($deferred);
            """, ("$account", account), ("$folder", folder), ("$validity", (long)uidValidity),
            ("$lastUid", (long)lastUid), ("$count", messageCount), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ("$retryAt", retryAtMs), ("$deferred", JsonSerializer.Serialize(deferred ?? [])));
        await command.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
    }

    internal async Task<(int Count, uint[] Due)> ReadImapRetriesAsync(string account, string folder, uint uidValidity,
        long nowMs, int limit, CancellationToken token)
    {
        await using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var command = HomeCommand(db, null, """
            SELECT uid,next_attempt_at_ms,COUNT(*) OVER()
            FROM imap_download_retries WHERE account_address=$account AND folder_name=$folder AND uidvalidity=$validity
            ORDER BY next_attempt_at_ms,uid LIMIT $limit;
            """, ("$account", account), ("$folder", folder), ("$validity", (long)uidValidity),
            ("$limit", limit));
        var count = 0;
        var due = new List<uint>();
        using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            count = reader.GetInt32(2);
            if (reader.GetInt64(1) <= nowMs) due.Add((uint)reader.GetInt64(0));
        }
        return (count, due.ToArray());
    }

    internal async Task SaveImapRetryResultsAsync(string account, string folder, uint uidValidity,
        IReadOnlyList<uint> attempted, IReadOnlyList<uint> failed, long nextAttemptAtMs, CancellationToken token)
    {
        await using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        using var command = HomeCommand(db, tx, """
            DELETE FROM imap_download_retries
            WHERE account_address=$account AND folder_name=$folder AND uidvalidity=$validity
              AND uid IN (SELECT value FROM json_each($attempted));
            INSERT OR IGNORE INTO imap_download_retries(account_address,folder_name,uidvalidity,uid,next_attempt_at_ms)
            SELECT $account,$folder,$validity,value,$retryAt FROM json_each($failed);
            """, ("$account", account), ("$folder", folder), ("$validity", (long)uidValidity),
            ("$attempted", JsonSerializer.Serialize(attempted)), ("$failed", JsonSerializer.Serialize(failed)),
            ("$retryAt", nextAttemptAtMs));
        await command.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
    }

    private async Task EnsureSourceAsync(long emailId, string sourceType, string sourceKey, string folderName)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO email_sources(email_id,source_type,source_key,folder_name,last_verified_at_ms) VALUES($email,$type,$key,$folder,$now);";
        command.Parameters.AddWithValue("$email", emailId);
        command.Parameters.AddWithValue("$type", sourceType);
        command.Parameters.AddWithValue("$key", sourceKey);
        command.Parameters.AddWithValue("$folder", folderName);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync();
    }
}
