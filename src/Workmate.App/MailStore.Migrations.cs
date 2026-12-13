using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed partial class MailStore
{
    internal const int LatestSchemaVersion = 37;

    private async Task ApplyMigrationsAsync(SqliteConnection connection)
    {
        var version = 0L;
        await using (var versionCommand = connection.CreateCommand())
        {
            versionCommand.CommandText = "SELECT COALESCE(MAX(version),0) FROM schema_migrations;";
            version = Convert.ToInt64(await versionCommand.ExecuteScalarAsync());
        }

        if (version < 2)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DROP TABLE IF EXISTS emails_fts;
                CREATE VIRTUAL TABLE emails_fts USING fts5(subject, sender, body, tokenize='trigram');
                INSERT INTO emails_fts(rowid,subject,sender,body)
                    SELECT id,subject,COALESCE(from_name,'') || ' ' || COALESCE(from_address,''),COALESCE(body_clean,'') FROM emails;
                CREATE TABLE IF NOT EXISTS imap_folder_states(
                    id INTEGER PRIMARY KEY, account_address TEXT NOT NULL COLLATE NOCASE, folder_name TEXT NOT NULL,
                    uidvalidity INTEGER NOT NULL, last_uid INTEGER NOT NULL DEFAULT 0, message_count INTEGER NOT NULL,
                    last_success_at_ms INTEGER NOT NULL, UNIQUE(account_address,folder_name));
                INSERT INTO schema_migrations(version,name,applied_at_ms)
                    VALUES(2,'fts_checkpoint_retry',unixepoch('subsec') * 1000);
                """;
            await command.ExecuteNonQueryAsync();
            await EnsureColumnAsync(connection, transaction, "imap_folder_states", "last_uid", "INTEGER NOT NULL DEFAULT 0");
            await EnsureColumnAsync(connection, transaction, "email_attachments", "retry_count", "INTEGER NOT NULL DEFAULT 0");
            await EnsureColumnAsync(connection, transaction, "email_attachments", "next_attempt_at_ms", "INTEGER");
            await transaction.CommitAsync();
            version = 2;
        }

        if (version < 3)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS attachment_conversions(
                    id INTEGER PRIMARY KEY,
                    attachment_file_id INTEGER NOT NULL REFERENCES attachment_files(id) ON DELETE CASCADE,
                    conversion_type TEXT NOT NULL,
                    engine_name TEXT NOT NULL,
                    engine_version TEXT NOT NULL,
                    status TEXT NOT NULL,
                    markdown_text TEXT,
                    error_code TEXT,
                    error_summary TEXT,
                    completed_at_ms INTEGER,
                    UNIQUE(attachment_file_id,conversion_type,engine_version));

                DROP TABLE IF EXISTS attachments_fts;
                CREATE VIRTUAL TABLE attachments_fts
                    USING fts5(file_name,mime_type,body,tokenize='trigram');

                INSERT INTO attachments_fts(rowid,file_name,mime_type,body)
                SELECT
                    f.id,
                    COALESCE((
                        SELECT group_concat(a.original_filename,' ')
                        FROM email_attachments AS a
                        WHERE a.attachment_file_id=f.id
                    ),''),
                    COALESCE(f.detected_mime_type,''),
                    COALESCE((
                        SELECT c.markdown_text
                        FROM attachment_conversions AS c
                        WHERE c.attachment_file_id=f.id
                          AND c.conversion_type='markitdown'
                          AND c.status='completed'
                        ORDER BY c.completed_at_ms DESC,c.id DESC
                        LIMIT 1
                    ),'')
                FROM attachment_files AS f;

                UPDATE email_attachments
                SET extract_status=(
                        SELECT c.status
                        FROM attachment_conversions AS c
                        WHERE c.attachment_file_id=email_attachments.attachment_file_id
                          AND c.conversion_type='markitdown'
                          AND c.status IN ('completed','skipped')
                        ORDER BY c.completed_at_ms DESC,c.id DESC
                        LIMIT 1
                    ),
                    next_attempt_at_ms=NULL
                WHERE EXISTS(
                    SELECT 1
                    FROM attachment_conversions AS c
                    WHERE c.attachment_file_id=email_attachments.attachment_file_id
                      AND c.conversion_type='markitdown'
                      AND c.status IN ('completed','skipped')
                );

                INSERT INTO schema_migrations(version,name,applied_at_ms)
                    VALUES(3,'unique_attachment_conversion_fts',unixepoch('subsec') * 1000);
                """;
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        if (version < 4)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM attachment_conversions
                WHERE attachment_file_id IN (
                    SELECT attachment_file_id FROM email_attachments
                    WHERE lower(original_filename) LIKE '%.zip');

                UPDATE email_attachments SET extract_status='pending',retry_count=0,next_attempt_at_ms=NULL
                WHERE lower(original_filename) LIKE '%.zip';

                UPDATE attachment_conversions
                SET status='ocr_pending',markdown_text=NULL,error_code='requires_ocr',
                    error_summary='图片或无文本 PDF 等待 OCR。'
                WHERE attachment_file_id IN (
                    SELECT attachment_file_id FROM email_attachments
                    WHERE lower(original_filename) GLOB '*.jpg'
                       OR lower(original_filename) GLOB '*.jpeg'
                       OR lower(original_filename) GLOB '*.png'
                       OR lower(original_filename) GLOB '*.gif'
                       OR lower(original_filename) GLOB '*.bmp'
                       OR lower(original_filename) GLOB '*.tif'
                       OR lower(original_filename) GLOB '*.tiff'
                       OR lower(original_filename) GLOB '*.webp');

                UPDATE email_attachments SET extract_status='ocr_pending',next_attempt_at_ms=NULL
                WHERE lower(original_filename) GLOB '*.jpg'
                   OR lower(original_filename) GLOB '*.jpeg'
                   OR lower(original_filename) GLOB '*.png'
                   OR lower(original_filename) GLOB '*.gif'
                   OR lower(original_filename) GLOB '*.bmp'
                   OR lower(original_filename) GLOB '*.tif'
                   OR lower(original_filename) GLOB '*.tiff'
                   OR lower(original_filename) GLOB '*.webp';

                UPDATE attachment_conversions
                SET status='unsupported',markdown_text=NULL,error_code='unsupported_format',
                    error_summary='格式不在 MarkItDown 本地转换白名单中。'
                WHERE attachment_file_id IN (
                    SELECT attachment_file_id FROM email_attachments
                    WHERE lower(original_filename) GLOB '*.dat');
                UPDATE email_attachments SET extract_status='unsupported',next_attempt_at_ms=NULL
                WHERE lower(original_filename) GLOB '*.dat';

                DROP TABLE IF EXISTS attachments_fts;
                CREATE VIRTUAL TABLE attachments_fts
                    USING fts5(file_name,mime_type,body,tokenize='trigram');
                INSERT INTO attachments_fts(rowid,file_name,mime_type,body)
                SELECT f.id,
                    COALESCE((SELECT group_concat(a.original_filename,' ') FROM email_attachments a WHERE a.attachment_file_id=f.id),''),
                    COALESCE(f.detected_mime_type,''),
                    COALESCE((SELECT c.markdown_text FROM attachment_conversions c
                        WHERE c.attachment_file_id=f.id AND c.conversion_type='markitdown' AND c.status='completed'
                        ORDER BY c.completed_at_ms DESC,c.id DESC LIMIT 1),'')
                FROM attachment_files f;

                INSERT INTO schema_migrations(version,name,applied_at_ms)
                    VALUES(4,'attachment_format_routing',unixepoch('subsec') * 1000);
                """;
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            version = 4;
        }

        if (version < 5)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE email_attachments SET retry_count=0,next_attempt_at_ms=NULL
                    WHERE extract_status='ocr_pending';
                DROP TABLE IF EXISTS attachments_fts;
                CREATE VIRTUAL TABLE attachments_fts
                    USING fts5(file_name,mime_type,body,tokenize='trigram');
                INSERT INTO attachments_fts(rowid,file_name,mime_type,body)
                SELECT f.id,
                    COALESCE((SELECT group_concat(a.original_filename,' ') FROM email_attachments a WHERE a.attachment_file_id=f.id),''),
                    COALESCE(f.detected_mime_type,''),
                    COALESCE((SELECT group_concat(c.markdown_text,char(10) || char(10))
                        FROM attachment_conversions c
                        WHERE c.attachment_file_id=f.id AND c.status='completed'),'')
                FROM attachment_files f;
                INSERT INTO schema_migrations(version,name,applied_at_ms)
                    VALUES(5,'paddleocr_attachment_indexing',unixepoch('subsec') * 1000);
                """;
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        if (version < 6)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
            var sources = new List<(long Id, string SourceType, string SourceKey, string? FolderName)>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = "SELECT id,source_type,source_key,folder_name FROM email_sources;";
                await using var reader = await select.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    sources.Add((
                        reader.GetInt64(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3)));
                }
            }

            foreach (var source in sources)
            {
                var folderPath = source.SourceType.Equals("pst", StringComparison.OrdinalIgnoreCase) ||
                                 source.SourceType.Equals("ost", StringComparison.OrdinalIgnoreCase)
                    ? MailboxFolderPath.FromPstSourceKey(source.SourceKey)
                    : MailboxFolderPath.Normalize(source.FolderName);
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE email_sources SET folder_name=$folder WHERE id=$id;";
                update.Parameters.AddWithValue("$folder", folderPath);
                update.Parameters.AddWithValue("$id", source.Id);
                await update.ExecuteNonQueryAsync();
            }

            await using var migration = connection.CreateCommand();
            migration.Transaction = transaction;
            migration.CommandText = """
                CREATE INDEX IF NOT EXISTS ix_email_sources_folder_name
                    ON email_sources(folder_name);
                INSERT INTO schema_migrations(version,name,applied_at_ms)
                    VALUES(6,'normalized_mailbox_folder_paths',unixepoch('subsec') * 1000);
                """;
            await migration.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            version = 6;
        }

        if (version < 7)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS plugin_registry(
                    plugin_id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    version TEXT NOT NULL,
                    contract_version TEXT NOT NULL,
                    category TEXT NOT NULL,
                    isolation TEXT NOT NULL,
                    resource_class TEXT NOT NULL,
                    enabled INTEGER NOT NULL,
                    capabilities_json TEXT NOT NULL,
                    supported_extensions_json TEXT,
                    last_seen_at_ms INTEGER NOT NULL);

                CREATE TABLE IF NOT EXISTS plugin_audit_log(
                    id INTEGER PRIMARY KEY,
                    plugin_id TEXT NOT NULL,
                    operation TEXT NOT NULL,
                    status TEXT NOT NULL,
                    detail TEXT,
                    created_at_ms INTEGER NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_plugin_audit_created ON plugin_audit_log(created_at_ms DESC);

                CREATE TABLE IF NOT EXISTS source_checkpoints(
                    module_id TEXT NOT NULL,
                    account_key TEXT NOT NULL,
                    scope_key TEXT NOT NULL,
                    checkpoint_json TEXT NOT NULL,
                    updated_at_ms INTEGER NOT NULL,
                    PRIMARY KEY(module_id,account_key,scope_key));

                CREATE TABLE IF NOT EXISTS knowledge_items(
                    id INTEGER PRIMARY KEY,
                    public_id TEXT NOT NULL UNIQUE,
                    source_module_id TEXT NOT NULL,
                    source_key TEXT NOT NULL,
                    title TEXT NOT NULL,
                    plain_text TEXT,
                    markdown_text TEXT,
                    mime_type TEXT,
                    file_path TEXT,
                    content_sha256 TEXT NOT NULL,
                    modified_at_ms INTEGER NOT NULL,
                    indexed_at_ms INTEGER NOT NULL,
                    metadata_json TEXT,
                    UNIQUE(source_module_id,source_key));
                CREATE INDEX IF NOT EXISTS ix_knowledge_items_hash ON knowledge_items(content_sha256);
                CREATE VIRTUAL TABLE IF NOT EXISTS knowledge_items_fts
                    USING fts5(title,body,tokenize='trigram');

                CREATE TABLE IF NOT EXISTS ai_artifacts(
                    id INTEGER PRIMARY KEY,
                    entity_type TEXT NOT NULL,
                    entity_id INTEGER NOT NULL,
                    operation TEXT NOT NULL,
                    model_id TEXT,
                    prompt_version TEXT,
                    source_sha256 TEXT NOT NULL,
                    output_text TEXT,
                    status TEXT NOT NULL,
                    error_code TEXT,
                    error_summary TEXT,
                    audit_json TEXT,
                    created_at_ms INTEGER NOT NULL,
                    completed_at_ms INTEGER);
                CREATE INDEX IF NOT EXISTS ix_ai_artifacts_entity ON ai_artifacts(entity_type,entity_id,operation,created_at_ms DESC);

                INSERT INTO schema_migrations(version,name,applied_at_ms)
                    VALUES(7,'modular_plugin_knowledge_ai',unixepoch('subsec') * 1000);
                """;
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            version = 7;
        }

        if (version < 8)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE attachment_conversions
                SET status='unsupported',markdown_text=NULL,
                    error_code='image_processing_disabled',
                    error_summary='图片附件按配置不进行 OCR 或文字转换。',
                    completed_at_ms=unixepoch('subsec') * 1000
                WHERE conversion_type='markitdown'
                  AND status<>'completed'
                  AND attachment_file_id IN (
                    SELECT DISTINCT f.id
                    FROM attachment_files f
                    JOIN email_attachments a ON a.attachment_file_id=f.id
                    WHERE lower(a.original_filename) GLOB '*.jpg'
                       OR lower(a.original_filename) GLOB '*.jpeg'
                       OR lower(a.original_filename) GLOB '*.png'
                       OR lower(a.original_filename) GLOB '*.gif'
                       OR lower(a.original_filename) GLOB '*.bmp'
                       OR lower(a.original_filename) GLOB '*.tif'
                       OR lower(a.original_filename) GLOB '*.tiff'
                       OR lower(a.original_filename) GLOB '*.webp'
                       OR lower(a.original_filename) GLOB '*.jfif'
                       OR lower(a.original_filename) GLOB '*.svg'
                       OR lower(a.original_filename) GLOB '*.svgz'
                       OR lower(a.original_filename) GLOB '*.ico'
                       OR lower(a.original_filename) GLOB '*.heic'
                       OR lower(a.original_filename) GLOB '*.heif'
                       OR lower(a.original_filename) GLOB '*.avif'
                       OR lower(a.original_filename) GLOB '*.raw'
                       OR lower(a.original_filename) GLOB '*.dng'
                       OR lower(COALESCE(f.detected_mime_type,'')) LIKE 'image/%');

                UPDATE attachment_conversions
                SET status='skipped',markdown_text=NULL,
                    error_code='image_processing_disabled',
                    error_summary='图片附件按配置不进行 OCR。',
                    completed_at_ms=unixepoch('subsec') * 1000
                WHERE conversion_type='ocr'
                  AND status='failed'
                  AND attachment_file_id IN (
                    SELECT DISTINCT f.id
                    FROM attachment_files f
                    JOIN email_attachments a ON a.attachment_file_id=f.id
                    WHERE lower(a.original_filename) GLOB '*.jpg'
                       OR lower(a.original_filename) GLOB '*.jpeg'
                       OR lower(a.original_filename) GLOB '*.png'
                       OR lower(a.original_filename) GLOB '*.gif'
                       OR lower(a.original_filename) GLOB '*.bmp'
                       OR lower(a.original_filename) GLOB '*.tif'
                       OR lower(a.original_filename) GLOB '*.tiff'
                       OR lower(a.original_filename) GLOB '*.webp'
                       OR lower(a.original_filename) GLOB '*.jfif'
                       OR lower(a.original_filename) GLOB '*.svg'
                       OR lower(a.original_filename) GLOB '*.svgz'
                       OR lower(a.original_filename) GLOB '*.ico'
                       OR lower(a.original_filename) GLOB '*.heic'
                       OR lower(a.original_filename) GLOB '*.heif'
                       OR lower(a.original_filename) GLOB '*.avif'
                       OR lower(a.original_filename) GLOB '*.raw'
                       OR lower(a.original_filename) GLOB '*.dng'
                       OR lower(COALESCE(f.detected_mime_type,'')) LIKE 'image/%');

                UPDATE email_attachments
                SET extract_status='unsupported',retry_count=0,next_attempt_at_ms=NULL
                WHERE attachment_file_id IN (
                    SELECT DISTINCT f.id
                    FROM attachment_files f
                    JOIN email_attachments a ON a.attachment_file_id=f.id
                    WHERE lower(a.original_filename) GLOB '*.jpg'
                       OR lower(a.original_filename) GLOB '*.jpeg'
                       OR lower(a.original_filename) GLOB '*.png'
                       OR lower(a.original_filename) GLOB '*.gif'
                       OR lower(a.original_filename) GLOB '*.bmp'
                       OR lower(a.original_filename) GLOB '*.tif'
                       OR lower(a.original_filename) GLOB '*.tiff'
                       OR lower(a.original_filename) GLOB '*.webp'
                       OR lower(a.original_filename) GLOB '*.jfif'
                       OR lower(a.original_filename) GLOB '*.svg'
                       OR lower(a.original_filename) GLOB '*.svgz'
                       OR lower(a.original_filename) GLOB '*.ico'
                       OR lower(a.original_filename) GLOB '*.heic'
                       OR lower(a.original_filename) GLOB '*.heif'
                       OR lower(a.original_filename) GLOB '*.avif'
                       OR lower(a.original_filename) GLOB '*.raw'
                       OR lower(a.original_filename) GLOB '*.dng'
                       OR lower(COALESCE(f.detected_mime_type,'')) LIKE 'image/%');

                INSERT INTO schema_migrations(version,name,applied_at_ms)
                    VALUES(8,'disable_image_ocr',unixepoch('subsec') * 1000);
                """;
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            version = 8;
        }

        if (version < 9)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS pst_item_states(
                    source_identity TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    nid INTEGER NOT NULL,
                    item_signature TEXT NOT NULL,
                    folder_nid INTEGER NOT NULL,
                    last_seen_at_ms INTEGER NOT NULL,
                    PRIMARY KEY(source_identity,nid)
                );
                CREATE INDEX IF NOT EXISTS ix_pst_item_states_path ON pst_item_states(source_path);
                INSERT INTO schema_migrations(version,name,applied_at_ms)
                    VALUES(9,'pst_incremental_checkpoints',unixepoch('subsec') * 1000);
                """;
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            version = 9;
        }

        if (version < 10)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
            await EnsureColumnAsync(connection, transaction, "email_attachments", "content_id", "TEXT");
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE emails
                SET attachment_count=(
                        SELECT COUNT(*) FROM email_attachments
                        WHERE email_id=emails.id AND is_inline=0),
                    has_attachments=CASE WHEN EXISTS(
                        SELECT 1 FROM email_attachments
                        WHERE email_id=emails.id AND is_inline=0) THEN 1 ELSE 0 END;
                CREATE INDEX IF NOT EXISTS ix_email_attachments_content_id
                    ON email_attachments(email_id,content_id);
                INSERT INTO schema_migrations(version,name,applied_at_ms)
                    VALUES(10,'viewer_inline_images',unixepoch('subsec') * 1000);
                """;
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            version = 10;
        }

        if (version < 11)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
            var candidates = new List<(string Account, string Folder, uint Validity, uint Uid)>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT s.source_key
                    FROM email_sources AS s
                    JOIN emails AS e ON e.id=s.email_id
                    WHERE s.source_type='imap'
                      AND lower(COALESCE(e.body_html_sanitized,'')) LIKE '%cid:%'
                      AND NOT EXISTS(
                          SELECT 1 FROM email_attachments AS a
                          WHERE a.email_id=e.id AND a.content_id IS NOT NULL);
                    """;
                await using var reader = await select.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var parts = reader.GetString(0).Split('|');
                    if (parts.Length == 4 && uint.TryParse(parts[2], out var validity) && uint.TryParse(parts[3], out var uid))
                        candidates.Add((parts[0], parts[1], validity, uid));
                }
            }

            foreach (var group in candidates.GroupBy(x => (Account: x.Account.ToUpperInvariant(), x.Folder, x.Validity)))
            {
                var firstUid = group.OrderByDescending(x => x.Uid).Take(25).Min(x => x.Uid);
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE imap_folder_states
                    SET last_uid=MIN(last_uid,$lastUid)
                    WHERE account_address=$account COLLATE NOCASE
                      AND folder_name=$folder AND uidvalidity=$validity;
                    """;
                update.Parameters.AddWithValue("$lastUid", (long)(firstUid > 0 ? firstUid - 1 : 0));
                update.Parameters.AddWithValue("$account", group.First().Account);
                update.Parameters.AddWithValue("$folder", group.Key.Folder);
                update.Parameters.AddWithValue("$validity", (long)group.Key.Validity);
                await update.ExecuteNonQueryAsync();
            }

            await using var migration = connection.CreateCommand();
            migration.Transaction = transaction;
            migration.CommandText = """
                INSERT INTO schema_migrations(version,name,applied_at_ms)
                    VALUES(11,'queue_recent_inline_image_backfill',unixepoch('subsec') * 1000);
                """;
            await migration.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            version = 11;
        }

        if (version < 12)
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
            await EnsureColumnAsync(connection, transaction, "emails", "to_recipients", "TEXT");
            await EnsureColumnAsync(connection, transaction, "emails", "cc_recipients", "TEXT");
            await EnsureColumnAsync(connection, transaction, "emails", "bcc_recipients", "TEXT");
            await EnsureColumnAsync(connection, transaction, "emails", "email_size_bytes", "INTEGER");

            var candidates = new List<(string Account, string Folder, uint Validity, uint Uid)>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT s.source_key FROM email_sources AS s
                    JOIN emails AS e ON e.id=s.email_id
                    WHERE s.source_type='imap'
                      AND (e.to_recipients IS NULL OR e.email_size_bytes IS NULL);
                    """;
                await using var reader = await select.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var parts = reader.GetString(0).Split('|');
                    if (parts.Length == 4 && uint.TryParse(parts[2], out var validity) && uint.TryParse(parts[3], out var uid))
                        candidates.Add((parts[0], parts[1], validity, uid));
                }
            }
            foreach (var group in candidates.GroupBy(x => (Account: x.Account.ToUpperInvariant(), x.Folder, x.Validity)))
            {
                var firstUid = group.OrderByDescending(x => x.Uid).Take(25).Min(x => x.Uid);
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE imap_folder_states SET last_uid=MIN(last_uid,$lastUid)
                    WHERE account_address=$account COLLATE NOCASE
                      AND folder_name=$folder AND uidvalidity=$validity;
                    """;
                update.Parameters.AddWithValue("$lastUid", (long)(firstUid > 0 ? firstUid - 1 : 0));
                update.Parameters.AddWithValue("$account", group.First().Account);
                update.Parameters.AddWithValue("$folder", group.Key.Folder);
                update.Parameters.AddWithValue("$validity", (long)group.Key.Validity);
                await update.ExecuteNonQueryAsync();
            }

            await using var migration = connection.CreateCommand();
            migration.Transaction = transaction;
            migration.CommandText = """
                INSERT INTO schema_migrations(version,name,applied_at_ms)
                    VALUES(12,'viewer_envelope_metadata',unixepoch('subsec') * 1000);
                """;
            await migration.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            version = 12;
        }
        if (version < 13)
        {
            await MigrateAgentRetrievalAsync(connection);
            version = 13;
        }
        if (version < 14)
        {
            await RepairLegacyAttachmentNamesAsync(connection);
            version = 14;
        }
        if (version < 15)
        {
            await RepairLegacyEmailTextAsync(connection, 15);
            version = 15;
        }
        if (version < 16) await RepairLegacyEmailTextAsync(connection, 16);
        if (version < 17) await RepairLegacyEmailTextAsync(connection, 17);
        // Also handle copied databases whose migration records and tables do not match.
        if (version < 18 || !await HasMigrationTablesAsync(connection,
                "mail_home_runs", "mail_home_emails", "mail_home_events", "mail_home_tasks"))
            await MigrateMailHomeAsync(connection);
        if (version < 19 || !await HasMigrationTablesAsync(connection, "local_ocr_pages"))
            await MigrateLocalOcrPagesAsync(connection);
        if (version < 20 || !await HasMigrationTablesAsync(connection, "mail_home_task_decisions"))
            await MigrateMailHomeTaskDecisionsAsync(connection);
        await InitializeMailAgentPolicyAsync(connection);
        if (version < 22 || !await HasMigrationTablesAsync(connection, "mail_home_changes", "mail_home_email_analysis",
                "mail_focus_topics", "mail_focus_tracking", "mail_focus_decisions"))
            await MigratePersonalizationAsync(connection);
        if (version < 23 || !await HasMigrationTablesAsync(connection, "mail_ai_tasks"))
            await MigrateAiTasksAsync(connection);
        if (version < 24) await RequeueCorruptMarkItDownAsync(connection);
        if (version < 25 || !await HasMigrationTablesAsync(connection, "mail_home_processed"))
            await MigrateProcessedMailAsync(connection);
        if (version < 26 || !await HasMigrationTablesAsync(connection, "workmate_sync_state", "workmate_sync_decisions",
            "workmate_sync_handoff", "workmate_sync_revisions"))
            await MigrateWorkmateAsync(connection);
        if (version < 27 || !await HasMigrationTablesAsync(connection, "workmate_sync_retention"))
            await MigrateWorkmateRetentionAsync(connection);
        if (version < 28) await ReplayWorkmateSubjectsAsync(connection);
        if (version < 29)
        {
            using var tx = connection.BeginTransaction();
            await EnsureColumnAsync(connection, tx, "workmate_sync_state", "projection_applied_at", "INTEGER");
            using var marker = HomeCommand(connection, tx, """
                INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(29,'workmate_projection_applied_at',unixepoch('subsec')*1000);
                """);
            await marker.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        if (version < 30) await MigrateWorkmatePeersAsync(connection);
        if (version < 31)
        {
            using var tx = connection.BeginTransaction();
            using var schema = HomeCommand(connection, tx, """
                CREATE TABLE IF NOT EXISTS workmate_cloud_cursors(
                    scope TEXT NOT NULL, signing_key TEXT NOT NULL, revision INTEGER NOT NULL, PRIMARY KEY(scope,signing_key));
                INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(31,'workmate_cloud_signing_cursors',unixepoch('subsec')*1000);
                """);
            await schema.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        if (version < 32)
        {
            using var tx = connection.BeginTransaction();
            using var schema = HomeCommand(connection, tx, """
                CREATE VIEW IF NOT EXISTS schema_version AS
                    SELECT printf('0.0.%03d',COALESCE(MAX(version),0)) AS version FROM schema_migrations;
                INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(32,'schema_version_view',unixepoch('subsec')*1000);
                """);
            await schema.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        if (version < 33)
        {
            using var tx = connection.BeginTransaction();
            await EnsureColumnAsync(connection, tx, "email_sources", "imap_seen", "INTEGER NOT NULL DEFAULT 0");
            await EnsureColumnAsync(connection, tx, "email_sources", "imap_non_received", "INTEGER NOT NULL DEFAULT 0");
            using var schema = HomeCommand(connection, tx, """
                INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(33,'imap_read_flags',unixepoch('subsec')*1000);
                """);
            await schema.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        if (version < 34)
        {
            using var tx = connection.BeginTransaction();
            using var schema = HomeCommand(connection, tx, """
                CREATE TABLE IF NOT EXISTS imap_download_retries(
                    account_address TEXT NOT NULL COLLATE NOCASE,
                    folder_name TEXT NOT NULL,
                    uidvalidity INTEGER NOT NULL,
                    uid INTEGER NOT NULL,
                    next_attempt_at_ms INTEGER NOT NULL,
                    PRIMARY KEY(account_address,folder_name,uidvalidity,uid)
                ) WITHOUT ROWID;
                INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(34,'imap_download_retries',unixepoch('subsec')*1000);
                """);
            await schema.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        if (version < 35)
        {
            using var tx = connection.BeginTransaction();
            using var schema = HomeCommand(connection, tx, """
                CREATE INDEX IF NOT EXISTS ix_email_sources_mail_status
                    ON email_sources(email_id,imap_non_received,imap_seen,folder_name);
                INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(35,'email_source_status_index',unixepoch('subsec')*1000);
                """);
            await schema.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        if (version < 36) await MigrateAiTaskDispatchAsync(connection);
        if (version < 37) await MigrateAttachmentExtensionsAsync(connection);
    }

    private static async Task ReplayWorkmateSubjectsAsync(SqliteConnection connection)
    {
        using var tx = connection.BeginTransaction();
        using var command = HomeCommand(connection, tx, """
            UPDATE workmate_sync_state SET uid=0
            WHERE uid>0 AND NOT EXISTS (SELECT 1 FROM schema_migrations WHERE version=28);
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
            VALUES(28,'workmate_replay_sync_subjects',unixepoch('subsec')*1000);
            """);
        await command.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    private static async Task RequeueCorruptMarkItDownAsync(SqliteConnection connection)
    {
        using var tx = connection.BeginTransaction();
        using var command = HomeCommand(connection, tx, """
            UPDATE attachment_conversions
            SET status='pending',markdown_text=NULL,error_code=NULL,error_summary=NULL,completed_at_ms=NULL
            WHERE conversion_type='markitdown' AND engine_version='0.1.7' AND status='completed'
                AND length(markdown_text)-length(replace(markdown_text,char(65533),''))>=8
                AND (length(markdown_text)-length(replace(markdown_text,char(65533),'')))*10>=length(markdown_text)
            RETURNING attachment_file_id;
            """);
        var files = new List<long>();
        using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) files.Add(reader.GetInt64(0));
        foreach (var file in files)
        {
            using var reset = HomeCommand(connection, tx, """
                UPDATE email_attachments SET extract_status='pending',retry_count=0,next_attempt_at_ms=NULL
                WHERE attachment_file_id=$file AND extract_status='completed' AND is_inline=0
                    AND NOT EXISTS(SELECT 1 FROM attachment_conversions
                        WHERE attachment_file_id=$file AND status='completed');
                """, ("$file", file));
            await reset.ExecuteNonQueryAsync();
            await UpsertAttachmentFtsAsync(connection, tx, file);
        }
        using var version = HomeCommand(connection, tx, """
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(24,'markitdown_utf8',unixepoch('subsec')*1000);
            """);
        await version.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    private static async Task<bool> HasMigrationTablesAsync(SqliteConnection connection, params string[] names)
    {
        using var command = connection.CreateCommand();
        var parameters = names.Select((name, index) =>
        {
            var parameter = "$name" + index;
            command.Parameters.AddWithValue(parameter, name);
            return parameter;
        }).ToArray();
        command.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ({string.Join(",", parameters)});";
        return Convert.ToInt64(await command.ExecuteScalarAsync()) == names.Length;
    }
    private static async Task RepairLegacyAttachmentNamesAsync(SqliteConnection connection)
    {
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        var changed = new List<(long Id, long FileId, string Name)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT id,attachment_file_id,original_filename FROM email_attachments";
            await using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var original = reader.GetString(2);
                var repaired = LegacyChineseEncoding.Repair(original);
                if (!string.Equals(original, repaired, StringComparison.Ordinal))
                    changed.Add((reader.GetInt64(0), reader.GetInt64(1), repaired!));
            }
        }
        foreach (var item in changed)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE email_attachments SET original_filename=$name WHERE id=$id";
            update.Parameters.AddWithValue("$name", item.Name);
            update.Parameters.AddWithValue("$id", item.Id);
            await update.ExecuteNonQueryAsync();
        }
        foreach (var fileId in changed.Select(x => x.FileId).Distinct())
            await UpsertAttachmentFtsAsync(connection, transaction, fileId);
        await using var migration = connection.CreateCommand();
        migration.Transaction = transaction;
        migration.CommandText = "INSERT INTO schema_migrations(version,name,applied_at_ms) VALUES(14,'repair_legacy_attachment_names',unixepoch('subsec')*1000)";
        await migration.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static async Task RepairLegacyEmailTextAsync(SqliteConnection connection, int migrationVersion)
    {
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        await using (var backupTable = connection.CreateCommand())
        {
            backupTable.Transaction = transaction;
            backupTable.CommandText = """
                CREATE TABLE IF NOT EXISTS legacy_email_text_backup_v15(
                    email_id INTEGER PRIMARY KEY,subject TEXT NOT NULL,normalized_subject TEXT NOT NULL,
                    from_name TEXT,to_recipients TEXT,cc_recipients TEXT,bcc_recipients TEXT,
                    body_text TEXT,body_html_sanitized TEXT,body_clean TEXT,body_sha256 TEXT NOT NULL,
                    updated_at_ms INTEGER NOT NULL,backed_up_at_ms INTEGER NOT NULL);
                """;
            await backupTable.ExecuteNonQueryAsync();
        }
        var rows = new List<(long Id, string Subject, string? FromName, string? FromAddress,
            string? To, string? Cc, string? Bcc, string? BodyText, string? BodyHtml, string? BodyClean)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT id,subject,from_name,from_address,to_recipients,cc_recipients,bcc_recipients,body_text,body_html_sanitized,body_clean FROM emails";
            await using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add((reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        foreach (var row in rows)
        {
            var subject = LegacyChineseEncoding.Repair(row.Subject) ?? row.Subject;
            var fromName = LegacyChineseEncoding.Repair(row.FromName);
            var to = LegacyChineseEncoding.Repair(row.To);
            var cc = LegacyChineseEncoding.Repair(row.Cc);
            var bcc = LegacyChineseEncoding.Repair(row.Bcc);
            var bodyText = LegacyChineseEncoding.Repair(row.BodyText);
            var bodyHtml = LegacyChineseEncoding.Repair(row.BodyHtml);
            var repairedStoredClean = LegacyChineseEncoding.Repair(row.BodyClean);
            var textChanged = !string.Equals(bodyText, row.BodyText, StringComparison.Ordinal);
            var htmlChanged = !string.Equals(bodyHtml, row.BodyHtml, StringComparison.Ordinal);
            var bodyClean = textChanged && !string.IsNullOrWhiteSpace(bodyText) ? bodyText
                : htmlChanged && !string.IsNullOrWhiteSpace(bodyHtml) ? HtmlToText(bodyHtml)
                : repairedStoredClean;
            if (string.Equals(subject, row.Subject, StringComparison.Ordinal) &&
                string.Equals(fromName, row.FromName, StringComparison.Ordinal) &&
                string.Equals(to, row.To, StringComparison.Ordinal) && string.Equals(cc, row.Cc, StringComparison.Ordinal) &&
                string.Equals(bcc, row.Bcc, StringComparison.Ordinal) && string.Equals(bodyText, row.BodyText, StringComparison.Ordinal) &&
                string.Equals(bodyHtml, row.BodyHtml, StringComparison.Ordinal) && string.Equals(bodyClean, row.BodyClean, StringComparison.Ordinal))
                continue;

            await using (var backup = connection.CreateCommand())
            {
                backup.Transaction = transaction;
                backup.CommandText = """
                    INSERT OR IGNORE INTO legacy_email_text_backup_v15(
                        email_id,subject,normalized_subject,from_name,to_recipients,cc_recipients,bcc_recipients,
                        body_text,body_html_sanitized,body_clean,body_sha256,updated_at_ms,backed_up_at_ms)
                    SELECT id,subject,normalized_subject,from_name,to_recipients,cc_recipients,bcc_recipients,
                        body_text,body_html_sanitized,body_clean,body_sha256,updated_at_ms,unixepoch('subsec')*1000
                    FROM emails WHERE id=$id;
                    """;
                backup.Parameters.AddWithValue("$id", row.Id);
                await backup.ExecuteNonQueryAsync();
            }
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE emails SET subject=$subject,normalized_subject=$normalized,from_name=$fromName,
                    to_recipients=$to,cc_recipients=$cc,bcc_recipients=$bcc,body_text=$text,
                    body_html_sanitized=$html,body_clean=$clean,body_sha256=$hash,updated_at_ms=unixepoch('subsec')*1000
                WHERE id=$id;
                """;
            update.Parameters.AddWithValue("$subject", subject);
            update.Parameters.AddWithValue("$normalized", NormalizeSubject(subject));
            update.Parameters.AddWithValue("$fromName", (object?)fromName ?? DBNull.Value);
            update.Parameters.AddWithValue("$to", (object?)to ?? DBNull.Value);
            update.Parameters.AddWithValue("$cc", (object?)cc ?? DBNull.Value);
            update.Parameters.AddWithValue("$bcc", (object?)bcc ?? DBNull.Value);
            update.Parameters.AddWithValue("$text", (object?)bodyText ?? DBNull.Value);
            update.Parameters.AddWithValue("$html", (object?)bodyHtml ?? DBNull.Value);
            update.Parameters.AddWithValue("$clean", (object?)bodyClean ?? DBNull.Value);
            update.Parameters.AddWithValue("$hash", HashText(bodyClean ?? string.Empty));
            update.Parameters.AddWithValue("$id", row.Id);
            await update.ExecuteNonQueryAsync();
            await UpsertEmailFtsAsync(connection, transaction, row.Id, subject,
                ((fromName ?? string.Empty) + " " + (row.FromAddress ?? string.Empty)).Trim(), bodyClean ?? string.Empty);
        }

        await using var migration = connection.CreateCommand();
        migration.Transaction = transaction;
        migration.CommandText = "INSERT INTO schema_migrations(version,name,applied_at_ms) VALUES($version,$name,unixepoch('subsec')*1000)";
        migration.Parameters.AddWithValue("$version", migrationVersion);
        migration.Parameters.AddWithValue("$name", migrationVersion switch
        {
            15 => "repair_legacy_email_text",
            16 => "repair_legacy_email_punctuation",
            _ => "repair_mixed_legacy_email_text"
        });
        await migration.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string column,
        string definition)
    {
        await using var inspect = connection.CreateCommand();
        inspect.Transaction = transaction;
        inspect.CommandText = $"PRAGMA table_info({table});";
        var exists = false;
        await using (var reader = await inspect.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
        }

        if (exists) return;
        await using var alter = connection.CreateCommand();
        alter.Transaction = transaction;
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        await alter.ExecuteNonQueryAsync();
    }

    private static async Task UpsertEmailFtsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long emailId,
        string subject,
        string sender,
        string body)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO emails_fts(rowid,subject,sender,body) VALUES($id,$subject,$sender,$body);";
        command.Parameters.AddWithValue("$id", emailId);
        command.Parameters.AddWithValue("$subject", subject);
        command.Parameters.AddWithValue("$sender", sender);
        command.Parameters.AddWithValue("$body", body);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task UpsertAttachmentFtsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long attachmentFileId)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR REPLACE INTO attachments_fts(rowid,file_name,mime_type,body)
            SELECT
                f.id,
                COALESCE((
                    SELECT group_concat(a.original_filename,' ')
                    FROM email_attachments AS a
                    WHERE a.attachment_file_id=f.id
                ),''),
                COALESCE(f.detected_mime_type,''),
                COALESCE((
                    SELECT c.markdown_text
                    FROM attachment_conversions AS c
                    WHERE c.attachment_file_id=f.id
                      AND c.status='completed'
                    ORDER BY CASE WHEN c.conversion_type='ocr' THEN 0 ELSE 1 END,
                             c.completed_at_ms DESC,c.id DESC
                    LIMIT 1
                ),'')
            FROM attachment_files AS f
            WHERE f.id=$file;
            """;
        command.Parameters.AddWithValue("$file", attachmentFileId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task EnsureSourceInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long emailId,
        string sourceType,
        string sourceKey,
        string folderName,
        long now)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO email_sources(email_id,source_type,source_key,folder_name,last_verified_at_ms) VALUES($email,$type,$key,$folder,$now);";
        command.Parameters.AddWithValue("$email", emailId);
        command.Parameters.AddWithValue("$type", sourceType);
        command.Parameters.AddWithValue("$key", sourceKey);
        command.Parameters.AddWithValue("$folder", folderName);
        command.Parameters.AddWithValue("$now", now);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<IReadOnlyList<EmailRow>> SearchIndexedAsync(string query)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        RegisterFolderClassifier(connection);
        await using var command = connection.CreateCommand();

        if (query.EnumerateRunes().Count() < 3)
        {
            var slash = ((char)92).ToString();
            var escaped = query.Replace(slash, slash + slash).Replace("%", slash + "%").Replace("_", slash + "_");
            command.CommandText = $"""
                SELECT id,subject,from_name,from_address,sent_at_ms,received_at_ms,
                       to_recipients,cc_recipients,bcc_recipients,email_size_bytes,
                       body_text,body_html_sanitized,body_clean,attachment_count
                FROM emails
                WHERE {ReceivedEmail("emails")} AND (
                   subject LIKE $q ESCAPE '\'
                   OR from_name LIKE $q ESCAPE '\'
                   OR from_address LIKE $q ESCAPE '\'
                   OR body_clean LIKE $q ESCAPE '\'
                   OR EXISTS(
                        SELECT 1
                        FROM email_attachments AS a
                        JOIN attachment_files AS f ON f.id=a.attachment_file_id
                        LEFT JOIN attachment_conversions AS c
                          ON c.attachment_file_id=f.id
                         AND c.status='completed'
                        WHERE a.email_id=emails.id
                          AND (a.original_filename LIKE $q ESCAPE '\'
                            OR f.detected_mime_type LIKE $q ESCAPE '\'
                            OR c.markdown_text LIKE $q ESCAPE '\')
                   )
                )
                ORDER BY received_at_ms DESC;
                """;
            command.Parameters.AddWithValue("$q", "%" + escaped + "%");
        }
        else
        {
            var quote = ((char)34).ToString();
            var phrase = quote + query.Replace(quote, quote + quote) + quote;
            command.CommandText = $"""
                SELECT e.id,e.subject,e.from_name,e.from_address,e.sent_at_ms,e.received_at_ms,
                       e.to_recipients,e.cc_recipients,e.bcc_recipients,e.email_size_bytes,
                       e.body_text,e.body_html_sanitized,e.body_clean,e.attachment_count
                FROM emails AS e
                WHERE {ReceivedEmail("e")} AND e.id IN (
                    SELECT rowid FROM emails_fts WHERE emails_fts MATCH $q
                    UNION
                    SELECT a.email_id
                    FROM attachments_fts
                    JOIN email_attachments AS a ON a.attachment_file_id=attachments_fts.rowid
                    WHERE attachments_fts MATCH $q
                )
                ORDER BY
                    CASE WHEN e.id IN (
                        SELECT rowid FROM emails_fts WHERE emails_fts MATCH $q
                    ) THEN 0 ELSE 1 END,
                    e.received_at_ms DESC;
                """;
            command.Parameters.AddWithValue("$q", phrase);
        }

        return await ReadEmailsAsync(command);
    }
}
