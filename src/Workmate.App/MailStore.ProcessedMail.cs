using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record ProcessMailRequest(long[] EmailIds);
internal sealed record ProcessMailTarget(long EmailId, bool Processed, ImapMessageLocation[] Locations, bool HasImapSource);

internal sealed partial class MailStore
{
    private static async Task MigrateProcessedMailAsync(SqliteConnection connection)
    {
        using var tx = connection.BeginTransaction();
        using var command = HomeCommand(connection, tx, """
            CREATE TABLE IF NOT EXISTS mail_home_processed(
                email_id INTEGER PRIMARY KEY REFERENCES emails(id) ON DELETE CASCADE,
                processed_at_ms INTEGER NOT NULL);
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(25,'mail_home_processed',unixepoch('subsec')*1000);
            """);
        await command.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    internal async Task<ProcessMailTarget[]> ReadProcessMailTargetsAsync(long[] ids, CancellationToken token,
        bool includeProcessedLocations = false)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        RegisterFolderClassifier(db);
        using var tx = db.BeginTransaction(deferred: true);
        var rows = await ReadHomeRowsAsync(db, tx, $"""
            SELECT e.id,p.email_id IS NOT NULL,s.source_key
            FROM json_each($ids) ids JOIN emails e ON e.id=ids.value
            LEFT JOIN mail_home_processed p ON p.email_id=e.id
            LEFT JOIN email_sources s ON ($includeProcessed OR p.email_id IS NULL) AND s.email_id=e.id
                AND s.source_type='imap' AND {ReceivedSource}
            WHERE {ReceivedEmail("e")}
            """, token, r => (Id: r.GetInt64(0), Processed: r.GetBoolean(1), Key: NullableText(r, 2)),
            ("$ids", JsonSerializer.Serialize(ids)), ("$includeProcessed", includeProcessedLocations));
        return rows.GroupBy(r => r.Id).Select(group =>
        {
            var keys = group.Select(r => r.Key).OfType<string>().ToArray();
            var locations = keys.Select(key => TryParseImapSourceKey(key, out var value) ? value : null)
                .OfType<ImapMessageLocation>().Distinct().ToArray();
            return new ProcessMailTarget(group.Key, group.First().Processed, locations, keys.Length != 0);
        }).ToArray();
    }

    internal async Task<long[]> SaveProcessedMailAsync(IEnumerable<long> ids, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        var settings = CurrentWorkmate();
        var json = JsonSerializer.Serialize(ids);
        var newlyProcessed = settings is null ? [] : await ReadHomeRowsAsync(db, tx, """
            SELECT e.id FROM json_each($ids) ids JOIN emails e ON e.id=ids.value
            WHERE NOT EXISTS(SELECT 1 FROM mail_home_processed p WHERE p.email_id=e.id);
            """, token, r => r.GetInt64(0), ("$ids", json));
        var processed = await ReadHomeRowsAsync(db, tx, """
            INSERT INTO mail_home_processed(email_id,processed_at_ms)
            SELECT e.id,$now FROM json_each($ids) ids JOIN emails e ON e.id=ids.value
            WHERE 1
            ON CONFLICT(email_id) DO UPDATE SET processed_at_ms=mail_home_processed.processed_at_ms
            RETURNING email_id;
            """, token, r => r.GetInt64(0),
            ("$ids", json), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        foreach (var id in newlyProcessed)
            await RecordWorkmateDecisionAsync(db, tx, settings, "processed",
                id.ToString(System.Globalization.CultureInfo.InvariantCulture), "yes", token);
        await tx.CommitAsync(token);
        return processed.ToArray();
    }
}
