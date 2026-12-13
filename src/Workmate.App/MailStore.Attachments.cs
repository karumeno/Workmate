using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record AttachmentSearchRow(
    long EmailId,
    string Subject,
    long FileId,
    string OriginalFilename,
    string? MimeType,
    long SizeBytes,
    string ExtractStatus,
    string? MarkdownExcerpt);

internal sealed record EmailAttachmentRow(
    long EmailId,
    long FileId,
    int AttachmentIndex,
    string OriginalFilename,
    string? MimeType,
    long SizeBytes,
    bool IsInline,
    string? ContentId,
    string ExtractStatus,
    string Sha256,
    string RelativePath,
    string? ConversionStatus,
    string? MarkdownText)
{
    public string StorageExtension => Path.GetExtension(RelativePath);
    internal string EffectiveFilename => Path.HasExtension(OriginalFilename) ? OriginalFilename : OriginalFilename + StorageExtension;
}

internal sealed record MailboxFolderRow(string Path, int MessageCount);

internal sealed partial class MailStore
{
    public async Task<IReadOnlyList<AttachmentSearchRow>> SearchAttachmentsAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();

        if (query.Trim().EnumerateRunes().Count() < 3)
        {
            var slash = ((char)92).ToString();
            var escaped = query.Trim().Replace(slash, slash + slash).Replace("%", slash + "%").Replace("_", slash + "_");
            command.CommandText = """
                SELECT e.id,e.subject,f.id,a.original_filename,f.detected_mime_type,
                       f.size_bytes,a.extract_status,substr(COALESCE(c.markdown_text,''),1,2000)
                FROM email_attachments AS a
                JOIN emails AS e ON e.id=a.email_id
                JOIN attachment_files AS f ON f.id=a.attachment_file_id
                LEFT JOIN attachment_conversions AS c
                  ON c.id=(
                    SELECT c2.id FROM attachment_conversions c2
                    WHERE c2.attachment_file_id=f.id
                    ORDER BY CASE WHEN c2.status='completed' THEN 0 ELSE 1 END,
                             CASE WHEN c2.conversion_type='ocr' THEN 0 ELSE 1 END,
                             c2.completed_at_ms DESC,c2.id DESC LIMIT 1)
                WHERE a.original_filename LIKE $q ESCAPE '\'
                   OR f.detected_mime_type LIKE $q ESCAPE '\'
                   OR c.markdown_text LIKE $q ESCAPE '\'
                ORDER BY e.received_at_ms DESC,a.attachment_index
                LIMIT 100;
                """;
            command.Parameters.AddWithValue("$q", "%" + escaped + "%");
        }
        else
        {
            var quote = ((char)34).ToString();
            var phrase = quote + query.Trim().Replace(quote, quote + quote) + quote;
            command.CommandText = """
                SELECT e.id,e.subject,f.id,a.original_filename,f.detected_mime_type,
                       f.size_bytes,a.extract_status,substr(COALESCE(c.markdown_text,''),1,2000)
                FROM attachments_fts
                JOIN attachment_files AS f ON f.id=attachments_fts.rowid
                JOIN email_attachments AS a ON a.attachment_file_id=f.id
                JOIN emails AS e ON e.id=a.email_id
                LEFT JOIN attachment_conversions AS c
                  ON c.id=(
                    SELECT c2.id FROM attachment_conversions c2
                    WHERE c2.attachment_file_id=f.id
                    ORDER BY CASE WHEN c2.status='completed' THEN 0 ELSE 1 END,
                             CASE WHEN c2.conversion_type='ocr' THEN 0 ELSE 1 END,
                             c2.completed_at_ms DESC,c2.id DESC LIMIT 1)
                WHERE attachments_fts MATCH $q
                ORDER BY bm25(attachments_fts),e.received_at_ms DESC,a.attachment_index
                LIMIT 100;
                """;
            command.Parameters.AddWithValue("$q", phrase);
        }

        var results = new List<AttachmentSearchRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            results.Add(new AttachmentSearchRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        return results;
    }

    public async Task<IReadOnlyList<EmailAttachmentRow>> GetEmailAttachmentsAsync(long emailId)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.email_id,f.id,a.attachment_index,a.original_filename,f.detected_mime_type,
                   f.size_bytes,a.is_inline,a.content_id,a.extract_status,f.sha256,f.relative_path,c.status,c.markdown_text
            FROM email_attachments AS a
            JOIN attachment_files AS f ON f.id=a.attachment_file_id
            LEFT JOIN attachment_conversions AS c
              ON c.id=(
                SELECT c2.id FROM attachment_conversions c2
                WHERE c2.attachment_file_id=f.id
                ORDER BY CASE WHEN c2.status='completed' THEN 0 ELSE 1 END,
                         CASE WHEN c2.conversion_type='ocr' THEN 0 ELSE 1 END,
                         c2.completed_at_ms DESC,c2.id DESC LIMIT 1)
            WHERE a.email_id=$email
            ORDER BY a.attachment_index;
            """;
        command.Parameters.AddWithValue("$email", emailId);

        var results = new List<EmailAttachmentRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            results.Add(new EmailAttachmentRow(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5),
                reader.GetInt64(6) != 0,
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12)));
        }

        return results;
    }

    public async Task<EmailAttachmentRow?> GetEmailAttachmentAsync(long emailId, long fileId)
    {
        return (await GetEmailAttachmentsAsync(emailId)).FirstOrDefault(x => x.FileId == fileId);
    }

    public async Task RemoveInvalidAttachmentAsync(long fileId, CancellationToken cancellationToken)
    {
        string? relativePath;
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var emailIds = new List<long>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT email_id FROM email_attachments WHERE attachment_file_id=$file;";
            select.Parameters.AddWithValue("$file", fileId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) emailIds.Add(reader.GetInt64(0));
        }
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT relative_path FROM attachment_files WHERE id=$file;";
            select.Parameters.AddWithValue("$file", fileId);
            relativePath = Convert.ToString(await select.ExecuteScalarAsync(cancellationToken));
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS company_conversion_jobs(file_id INTEGER NOT NULL,kind TEXT NOT NULL,request_id TEXT NOT NULL,task_id TEXT,PRIMARY KEY(file_id,kind));
                CREATE TABLE IF NOT EXISTS company_ocr_pages(file_id INTEGER NOT NULL,page_number INTEGER NOT NULL,request_id TEXT NOT NULL,task_id TEXT,status TEXT NOT NULL DEFAULT 'pending',text TEXT,error_code TEXT,attempts INTEGER NOT NULL DEFAULT 0,next_at INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(file_id,page_number));
                DELETE FROM company_conversion_jobs WHERE file_id=$file;
                DELETE FROM company_ocr_pages WHERE file_id=$file;
                DELETE FROM attachment_conversions WHERE attachment_file_id=$file;
                DELETE FROM attachments_fts WHERE rowid=$file;
                DELETE FROM email_attachments WHERE attachment_file_id=$file;
                DELETE FROM attachment_files WHERE id=$file;
                """;
            command.Parameters.AddWithValue("$file", fileId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var emailId in emailIds.Distinct())
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE emails
                SET attachment_count=(SELECT COUNT(*) FROM email_attachments WHERE email_id=$email AND is_inline=0),
                    has_attachments=CASE WHEN EXISTS(SELECT 1 FROM email_attachments WHERE email_id=$email AND is_inline=0) THEN 1 ELSE 0 END,
                    updated_at_ms=$now
                WHERE id=$email;
                """;
            update.Parameters.AddWithValue("$email", emailId);
            update.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(relativePath))
        {
            var root = Path.GetFullPath(paths.AttachmentDirectory) + Path.DirectorySeparatorChar;
            var fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
            if (fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath))
            {
                try { File.Delete(fullPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public async Task<(IReadOnlyList<MailboxFolderRow> Folders, int ReceivedCount)> GetMailboxFoldersAsync()
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(NULLIF(trim(folder_name),''),'根目录'),email_id FROM email_sources;";
        var folders = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
        var received = new HashSet<long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var path = MailboxFolderPath.ToViewerPath(reader.GetString(0));
            if (!folders.TryGetValue(path, out var emailIds)) folders[path] = emailIds = [];
            var emailId = reader.GetInt64(1);
            emailIds.Add(emailId);
            if (MailboxFolderPath.IsReceived(path)) received.Add(emailId);
        }
        var ordered = folders.OrderBy(x => MailboxFolderPath.Kind(x.Key))
            .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => new MailboxFolderRow(x.Key, x.Value.Count)).ToArray();
        return (ordered, received.Count);
    }
}
