using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal static class AttachmentProcessingActivity
{
    private static readonly ConcurrentDictionary<(long FileId, string Kind), ActiveAttachmentProcessing> Active = new();

    public static IDisposable Begin(long fileId, string kind)
    {
        var key = (fileId, kind);
        var activity = new ActiveAttachmentProcessing(DateTimeOffset.UtcNow);
        Active[key] = activity;
        return new Scope(key, activity);
    }

    public static ActiveAttachmentProcessing? Get(long fileId, string kind) =>
        Active.TryGetValue((fileId, kind), out var activity) ? activity : null;

    public static void SetPage(long fileId, int number, int total, bool retrying)
    {
        if (Get(fileId, "ocr") is { } activity)
        {
            activity.PageNumber = number;
            activity.PageCount = total;
            activity.Retrying = retrying;
        }
    }

    private sealed class Scope((long, string) key, ActiveAttachmentProcessing value) : IDisposable
    {
        public void Dispose() => Active.TryRemove(new KeyValuePair<(long, string), ActiveAttachmentProcessing>(key, value));
    }
}

internal sealed class ActiveAttachmentProcessing(DateTimeOffset started)
{
    public DateTimeOffset Started { get; } = started;
    public int? PageNumber { get; set; }
    public int? PageCount { get; set; }
    public bool Retrying { get; set; }
}

internal sealed record AttachmentProcessingRow(
    long FileId, long EmailId, string Name, string RelativePath, string? MimeType, string Kind,
    int RetryCount, long? NextAttempt, string? ResultStatus, long? UpdatedAt,
    string? Error, int Pages, int DonePages, int FailedPages);

internal sealed partial class MailStore
{
    public async Task<List<AttachmentProcessingRow>> ReadAttachmentProcessingAsync(
        ProcessingSettings settings, CancellationToken token)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = paths.DatabasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync(token);
        using var command = connection.CreateCommand();
        command.CommandText = """
            WITH candidates AS (
                SELECT attachment_file_id file_id, CASE extract_status WHEN 'ocr_pending' THEN 'ocr' ELSE 'markitdown' END kind,
                       MIN(id) queued_id
                FROM email_attachments
                WHERE is_inline=0 AND extract_status IN ('pending','ocr_pending')
                GROUP BY attachment_file_id,extract_status
            ), latest AS (
                SELECT k.*, (SELECT id FROM attachment_conversions c
                    WHERE c.attachment_file_id=k.file_id AND c.conversion_type=k.kind
                    ORDER BY c.completed_at_ms DESC,c.id DESC LIMIT 1) conversion_id
                FROM candidates k
            )
            SELECT k.file_id,a.email_id,a.original_filename,f.relative_path,f.detected_mime_type,k.kind,
                   a.retry_count,a.next_attempt_at_ms,c.status,c.completed_at_ms,c.error_summary,
                   CASE WHEN k.kind='ocr' THEN COALESCE(p.total,0) ELSE 0 END,
                   CASE WHEN k.kind='ocr' THEN COALESCE(p.done,0) ELSE 0 END,
                   CASE WHEN k.kind='ocr' THEN COALESCE(p.failed,0) ELSE 0 END,
                   EXISTS(SELECT 1 FROM attachment_conversions local
                       WHERE local.attachment_file_id=k.file_id AND local.conversion_type='markitdown'
                         AND local.engine_version='0.1.7' AND local.status NOT IN ('failed','pending'))
            FROM latest k
            JOIN attachment_files f ON f.id=k.file_id
            JOIN email_attachments a ON a.id=k.queued_id
            LEFT JOIN attachment_conversions c ON c.id=k.conversion_id
            LEFT JOIN (
                SELECT file_id,COUNT(*) total,COUNT(CASE WHEN status='completed' THEN 1 END) done,
                       COUNT(CASE WHEN status='failed' THEN 1 END) failed
                FROM local_ocr_pages GROUP BY file_id
            ) p ON p.file_id=k.file_id AND k.kind='ocr'
            ORDER BY c.completed_at_ms DESC,k.file_id DESC,k.kind;
            """;
        var rows = new List<AttachmentProcessingRow>();
        using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var row = new AttachmentProcessingRow(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                NullableText(reader, 4), reader.GetString(5), reader.GetInt32(6), NullableId(reader, 7),
                NullableText(reader, 8), NullableId(reader, 9), NullableText(reader, 10),
                reader.GetInt32(11), reader.GetInt32(12), reader.GetInt32(13));
            var mode = row.Kind == "ocr" ? settings.OcrMode : settings.AttachmentMode;
            if (mode != "local" || (row.Kind == "markitdown" && reader.GetBoolean(14)))
                continue;
            rows.Add(row);
        }
        return rows;
    }
}
