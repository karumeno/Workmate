using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record LocalOcrPage(int Number, string Status, int Attempts, long NextAt);

internal sealed partial class MailStore
{
    private static async Task MigrateLocalOcrPagesAsync(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS local_ocr_pages(
                file_id INTEGER NOT NULL REFERENCES attachment_files(id) ON DELETE CASCADE,
                page_number INTEGER NOT NULL,
                status TEXT NOT NULL DEFAULT 'pending',
                attempts INTEGER NOT NULL DEFAULT 0,
                next_at_ms INTEGER NOT NULL DEFAULT 0,
                text TEXT,
                error TEXT,
                PRIMARY KEY(file_id,page_number));
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(19,'local_ocr_pages',unixepoch('subsec')*1000);
            """;
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<IReadOnlyList<LocalOcrPage>> InitializeLocalOcrPagesAsync(long fileId, int pageCount, CancellationToken token)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        using var command = LocalPageCommand(connection, fileId, """
            WITH RECURSIVE pages(number) AS (
                SELECT 1 UNION ALL SELECT number+1 FROM pages WHERE number<$count
            )
            INSERT OR IGNORE INTO local_ocr_pages(file_id,page_number) SELECT $file,number FROM pages;
            """);
        command.Parameters.AddWithValue("$count", pageCount);
        await command.ExecuteNonQueryAsync(token);
        return await GetLocalOcrPagesAsync(fileId, token);
    }

    public async Task<IReadOnlyList<LocalOcrPage>> GetLocalOcrPagesAsync(long fileId, CancellationToken token)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        using var command = LocalPageCommand(connection, fileId, """
            SELECT page_number,status,attempts,next_at_ms FROM local_ocr_pages
            WHERE file_id=$file ORDER BY page_number;
            """);
        using var reader = await command.ExecuteReaderAsync(token);
        var pages = new List<LocalOcrPage>();
        while (await reader.ReadAsync(token))
            pages.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3)));
        return pages;
    }

    public async Task SaveLocalOcrPageAsync(long fileId, int page, string status, string? text, string? error, long nextAt, CancellationToken token)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        using var command = LocalPageCommand(connection, fileId, """
            UPDATE local_ocr_pages SET status=$status,attempts=attempts+1,next_at_ms=$next,text=$text,error=$error
            WHERE file_id=$file AND page_number=$page AND status='pending';
            """);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$next", nextAt);
        command.Parameters.AddWithValue("$text", (object?)text ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("$page", page);
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task DeferLocalOcrAsync(long fileId, long nextAt, CancellationToken token)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        using var command = LocalPageCommand(connection, fileId, """
            UPDATE email_attachments SET next_attempt_at_ms=NULLIF($next,0)
            WHERE attachment_file_id=$file AND extract_status='ocr_pending';
            """);
        command.Parameters.AddWithValue("$next", nextAt);
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task<(string Markdown, int Failed)> ReadLocalOcrResultAsync(long fileId, CancellationToken token)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        using var command = LocalPageCommand(connection, fileId, """
            SELECT page_number,status,text FROM local_ocr_pages WHERE file_id=$file ORDER BY page_number;
            """);
        using var reader = await command.ExecuteReaderAsync(token);
        var sections = new List<string>();
        var failed = 0;
        while (await reader.ReadAsync(token))
        {
            if (reader.GetString(1) == "failed") failed++;
            else if (reader.GetString(1) == "completed" && !reader.IsDBNull(2) && !string.IsNullOrWhiteSpace(reader.GetString(2)))
                sections.Add($"## 第 {reader.GetInt32(0)} 页\n\n{reader.GetString(2)}");
        }
        return (string.Join("\n\n", sections), failed);
    }

    private static SqliteCommand LocalPageCommand(SqliteConnection connection, long fileId, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$file", fileId);
        return command;
    }
}
