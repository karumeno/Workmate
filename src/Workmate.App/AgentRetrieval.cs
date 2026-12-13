using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace Workmate;

internal sealed record MailQuery(string Query = "", string Mode = "all", string? Account = null,
    string? Folder = null, bool IncludeSubfolders = false, string? From = null, string? To = null,
    string? Cc = null, string? Participant = null, string? Subject = null, string? Body = null,
    string? AttachmentName = null, string? AttachmentContent = null, long? SinceMs = null,
    long? BeforeMs = null, bool? HasAttachments = null, string? AttachmentType = null,
    string? SourceType = null, int PageSize = 20, string? Cursor = null, string Sort = "newest",
    long? EmailId = null);
internal sealed record AgentPage<T>(IReadOnlyList<T> Items, long Total, string? NextCursor, bool Truncated, long SnapshotId);
internal sealed record MailHit(long Id, string Subject, string? FromName, string? FromAddress, long? SentAtMs,
    long ReceivedAtMs, int AttachmentCount, string Excerpt, string ExcerptKind = "body_context");
internal sealed record SourceView(string Account, string AccountName, string SourceType, string Folder);
internal sealed record TextSlice(string Text, int Offset, int TotalCharacters, int? NextOffset, bool Truncated,
    int StartLine, int EndLine, string OffsetUnit = "UTF-16 code units");
internal sealed record AttachmentPassage(long EmailId, long FileId, int AttachmentIndex, string Filename,
    string? MimeType, bool IsInline, string ExtractStatus, long? ConversionId, string? ConversionStatus,
    string? ConversionType, TextSlice Passage, int? Page, string? Sheet, string LocationBasis, string Citation, string TextVersion,
    string ExtractionCoverage = "not_recorded; text pagination does not guarantee the entire original attachment was extracted");

internal sealed partial class MailStore
{
    private static readonly JsonSerializerOptions AgentJson = new(JsonSerializerDefaults.Web);
    private sealed record PageCursor(int Offset, long Snapshot, string Fingerprint);
    internal static string[] QueryTerms(string query, string mode)
    {
        if (query.Length > 256) throw new ArgumentException("query 最多 256 字符。");
        if (mode is not ("all" or "any" or "phrase")) throw new ArgumentException("mode 必须是 all、any 或 phrase。");
        if (string.IsNullOrWhiteSpace(query)) return [];
        if (mode == "phrase") return [query.Trim()];
        if (query.Count(c => c == '"') % 2 != 0) throw new ArgumentException("查询中的双引号必须成对。");
        var terms = Regex.Matches(query, "\"([^\"]+)\"|(\\S+)").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (terms.Length > 8) throw new ArgumentException("每次最多 8 个关键词/短语。");
        return terms;
    }

    private static string Like(string text) => "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
    private static string Param(SqliteCommand c, object value)
    {
        var key = "$v" + c.Parameters.Count; c.Parameters.AddWithValue(key, value); return key;
    }

    private static string FilterSql(SqliteCommand c, MailQuery q, bool attachmentRow = false)
    {
        if (q.PageSize < 1 || q.Sort is not ("newest" or "oldest")) throw new ArgumentException("page_size 必须为正整数；sort 为 newest 或 oldest。");
        if (q.SinceMs.HasValue && q.BeforeMs.HasValue && q.SinceMs >= q.BeforeMs) throw new ArgumentException("since_ms 必须早于 before_ms。");
        foreach (var value in new[] { q.Account, q.Folder, q.AttachmentType, q.SourceType })
            if (value?.Length > 512) throw new ArgumentException("筛选字段最多 512 字符。");
        var where = new List<string> { "1=1" };
        if (q.EmailId.HasValue)
        {
            if (q.EmailId <= 0) throw new ArgumentException("email_id 必须为正整数。");
            where.Add("e.id=" + Param(c, q.EmailId.Value));
        }
        RegisterFolderClassifier(c.Connection!);
        var source = new List<string> { "s.email_id=e.id", ReceivedSource };
        if (q.Account is not null) source.Add("s.account_key=" + Param(c, q.Account));
        if (q.SourceType is not null) source.Add("s.source_type=" + Param(c, q.SourceType));
        if (q.Folder is not null)
        {
            var aliases = MailboxFolderPath.ViewerAliases(q.Folder);
            source.Add("(" + string.Join(" OR ", aliases.Select(f =>
            {
                var p = Param(c, f); var exact = $"s.folder_name={p} COLLATE NOCASE";
                return !q.IncludeSubfolders ? exact : exact + " OR s.folder_name LIKE " + Param(c, Like(f + "/")[1..]) + " ESCAPE '\\'";
            })) + ")");
        }
        where.Add("EXISTS(SELECT 1 FROM email_sources s WHERE " + string.Join(" AND ", source) + ")");
        void TextFields(string? value, params string[] columns)
        {
            if (value is null) return;
            var terms = QueryTerms(value, "all");
            if (terms.Length == 0) return;
            where.Add("(" + string.Join(" AND ", terms.Select(term =>
            {
                var p = Param(c, Like(term));
                return "(" + string.Join(" OR ", columns.Select(f => $"e.{f} LIKE {p} ESCAPE '\\'")) + ")";
            })) + ")");
        }
        TextFields(q.From, "from_name", "from_address");
        TextFields(q.To, "to_recipients");
        TextFields(q.Cc, "cc_recipients");
        TextFields(q.Participant, "from_name", "from_address", "to_recipients", "cc_recipients", "bcc_recipients");
        TextFields(q.Subject, "subject");
        TextFields(q.Body, "body_clean");
        if (q.SinceMs.HasValue) where.Add("COALESCE(e.sent_at_ms,e.received_at_ms)>=" + Param(c, q.SinceMs.Value));
        if (q.BeforeMs.HasValue) where.Add("COALESCE(e.sent_at_ms,e.received_at_ms)<" + Param(c, q.BeforeMs.Value));
        if (q.HasAttachments.HasValue) where.Add(q.HasAttachments.Value ? "e.attachment_count>0" : "e.attachment_count=0");
        string? attachmentExtension = null;
        if (q.AttachmentType is not null)
        {
            var ext = q.AttachmentType.TrimStart('.').ToLowerInvariant();
            if (!Regex.IsMatch(ext, "^[a-z0-9]{1,16}$")) throw new ArgumentException("attachment_type 使用扩展名，例如 pdf 或 xlsx。");
            attachmentExtension = ext;
        }
        if (attachmentRow)
        {
            if (!string.IsNullOrWhiteSpace(q.AttachmentName))
                where.Add("(" + string.Join(" AND ", QueryTerms(q.AttachmentName, "all").Select(term =>
                    $"a.original_filename LIKE {Param(c, Like(term))} ESCAPE '\\'")) + ")");
            if (!string.IsNullOrWhiteSpace(q.AttachmentContent))
                where.Add("(c.status='completed' AND " + string.Join(" AND ", QueryTerms(q.AttachmentContent, "all").Select(term =>
                    $"c.markdown_text LIKE {Param(c, Like(term))} ESCAPE '\\'")) + ")");
            if (attachmentExtension is not null) where.Add("lower(a.original_filename) LIKE " + Param(c, "%." + attachmentExtension));
        }
        else if (!string.IsNullOrWhiteSpace(q.AttachmentName) || !string.IsNullOrWhiteSpace(q.AttachmentContent) || attachmentExtension is not null)
        {
            var attachmentConditions = new List<string> { "af.email_id=e.id", "af.is_inline=0" };
            if (!string.IsNullOrWhiteSpace(q.AttachmentName)) attachmentConditions.AddRange(QueryTerms(q.AttachmentName, "all").Select(term =>
                $"af.original_filename LIKE {Param(c, Like(term))} ESCAPE '\\'"));
            if (!string.IsNullOrWhiteSpace(q.AttachmentContent))
            {
                attachmentConditions.Add("ac.status='completed'");
                attachmentConditions.AddRange(QueryTerms(q.AttachmentContent, "all").Select(term =>
                    $"ac.markdown_text LIKE {Param(c, Like(term))} ESCAPE '\\'"));
            }
            if (attachmentExtension is not null) attachmentConditions.Add("lower(af.original_filename) LIKE " + Param(c, "%." + attachmentExtension));
            where.Add("""
                EXISTS(SELECT 1 FROM email_attachments af
                  LEFT JOIN attachment_conversions ac ON ac.id=(SELECT ac2.id FROM attachment_conversions ac2
                    WHERE ac2.attachment_file_id=af.attachment_file_id
                    ORDER BY CASE WHEN ac2.status='completed' THEN 0 ELSE 1 END,
                    CASE WHEN ac2.conversion_type='ocr' THEN 0 ELSE 1 END,ac2.completed_at_ms DESC,ac2.id DESC LIMIT 1)
                """ + " WHERE " + string.Join(" AND ", attachmentConditions) + ")");
        }
        return string.Join(" AND ", where);
    }

    private static string EmailTermsSql(SqliteCommand c, string[] terms, string mode)
    {
        var conditions = terms.Select(term =>
        {
            var p = Param(c, Like(term));
            var people = $"e.to_recipients LIKE {p} ESCAPE '\\' OR e.cc_recipients LIKE {p} ESCAPE '\\' OR e.bcc_recipients LIKE {p} ESCAPE '\\'";
            if (term.EnumerateRunes().Count() >= 3)
            {
                var fts = Param(c, "\"" + term.Replace("\"", "\"\"") + "\"");
                return $"(e.id IN (SELECT rowid FROM emails_fts WHERE emails_fts MATCH {fts} UNION SELECT a.email_id FROM attachments_fts JOIN email_attachments a ON a.attachment_file_id=attachments_fts.rowid WHERE attachments_fts MATCH {fts}) OR {people})";
            }
            return $"(e.subject LIKE {p} ESCAPE '\\' OR e.from_name LIKE {p} ESCAPE '\\' OR e.from_address LIKE {p} ESCAPE '\\' OR e.body_clean LIKE {p} ESCAPE '\\' OR {people} OR EXISTS(SELECT 1 FROM email_attachments a LEFT JOIN attachment_conversions c ON c.attachment_file_id=a.attachment_file_id AND c.status='completed' WHERE a.email_id=e.id AND (a.original_filename LIKE {p} ESCAPE '\\' OR c.markdown_text LIKE {p} ESCAPE '\\')))";
        });
        return terms.Length == 0 ? "1=1" : "(" + string.Join(mode == "any" ? " OR " : " AND ", conditions) + ")";
    }

    private static string Fingerprint(MailQuery q, string scope) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope + JsonSerializer.Serialize(q with { Cursor = null }, AgentJson))));
    private static PageCursor DecodeCursor(MailQuery q, string scope, long snapshot)
    {
        var fingerprint = Fingerprint(q, scope);
        if (q.Cursor is null) return new(0, snapshot, fingerprint);
        try
        {
            if (q.Cursor.Length > 1024) throw new FormatException();
            var cursor = JsonSerializer.Deserialize<PageCursor>(Convert.FromBase64String(q.Cursor), AgentJson)!;
            if (cursor.Offset < 0 || cursor.Snapshot < 0 || cursor.Fingerprint != fingerprint) throw new FormatException();
            return cursor;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or NullReferenceException) { throw new ArgumentException("游标无效或查询参数已变化，请从第一页重新查询。"); }
    }
    private static AgentPage<T> MakePage<T>(List<T> items, long total, PageCursor cursor)
    {
        var next = cursor.Offset + items.Count;
        var more = items.Count > 0 && next < total;
        return new(items, total, more ? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(cursor with { Offset = next }, AgentJson)) : null, more, cursor.Snapshot);
    }

    public async Task<AgentPage<MailHit>> SearchEmailsPageAsync(MailQuery q)
    {
        var terms = QueryTerms(q.Query, q.Mode);
        await using var db = new SqliteConnection(ConnectionString); await db.OpenAsync();
        using var tx = db.BeginTransaction(deferred: true);
        using var c = db.CreateCommand(); c.Transaction = tx;
        c.CommandText = "SELECT COALESCE(MAX(id),0) FROM emails";
        var cursor = DecodeCursor(q, "emails", Convert.ToInt64(await c.ExecuteScalarAsync()));
        var where = FilterSql(c, q) + " AND e.id<=" + Param(c, cursor.Snapshot) + " AND " + EmailTermsSql(c, terms, q.Mode);
        c.CommandText = "SELECT COUNT(*) FROM emails e WHERE " + where;
        var total = Convert.ToInt64(await c.ExecuteScalarAsync());
        var snippet = SnippetSql(c, terms, "e.body_clean");
        c.CommandText = $"SELECT e.id,e.subject,e.from_name,e.from_address,e.sent_at_ms,e.received_at_ms,e.attachment_count,{snippet} FROM emails e WHERE {where} ORDER BY COALESCE(e.sent_at_ms,e.received_at_ms) {(q.Sort == "oldest" ? "ASC" : "DESC")},e.id {(q.Sort == "oldest" ? "ASC" : "DESC")} LIMIT {Param(c, q.PageSize)} OFFSET {Param(c, cursor.Offset)}";
        var hits = new List<MailHit>(); using var r = await c.ExecuteReaderAsync();
        while (await r.ReadAsync()) hits.Add(new(r.GetInt64(0), r.GetString(1), NullableString(r, 2), NullableString(r, 3), r.IsDBNull(4) ? null : r.GetInt64(4), r.GetInt64(5), r.GetInt32(6), r.GetString(7)));
        return MakePage(hits, total, cursor);
    }

    private static string SnippetSql(SqliteCommand c, string[] terms, string column)
    {
        var candidates = terms.Select(t => $"NULLIF(instr(lower(COALESCE({column},'')),lower({Param(c, t)})),0)").ToArray();
        var start = candidates.Length == 0 ? "1" : "max(1,COALESCE(" + string.Join(',', candidates) + ",1)-100)";
        return $"substr(COALESCE({column},''),{start},360)";
    }
    private static string? NullableString(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public async Task<object> ListMailSourcesAsync()
    {
        await using var db = new SqliteConnection(ConnectionString); await db.OpenAsync();
        using var c = db.CreateCommand(); c.CommandText = "SELECT account_key,account_name,source_type,folder_name,COUNT(DISTINCT email_id) FROM email_sources GROUP BY account_key,account_name,source_type,folder_name ORDER BY account_name,folder_name";
        var result = new List<object>(); using var r = await c.ExecuteReaderAsync();
        while (await r.ReadAsync()) result.Add(new { account = r.GetString(0), accountName = r.GetString(1), sourceType = r.GetString(2), folder = MailboxFolderPath.ToViewerPath(NullableString(r, 3)), emailCount = r.GetInt64(4) });
        return result;
    }

    internal static TextSlice Slice(string text, int offset, int length)
    {
        if (offset < 0 || offset > text.Length || length is < 1 or > 12000) throw new ArgumentException("offset 超出文本范围或 max_chars 不在 1—12000 内。");
        if (offset > 0 && offset < text.Length && char.IsLowSurrogate(text[offset]) && char.IsHighSurrogate(text[offset - 1])) throw new ArgumentException("offset 不能位于 Unicode 代理对中间。");
        var end = Math.Min(text.Length, offset + length);
        if (end > offset && end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end])) end--;
        if (end == offset && end < text.Length) end = Math.Min(text.Length, offset + 2);
        var startLine = 1 + text.AsSpan(0, offset).Count('\n');
        var endLine = startLine + text.AsSpan(offset, end - offset).Count('\n');
        return new(text[offset..end], offset, text.Length, end < text.Length ? end : null, end < text.Length, startLine, endLine);
    }

    public async Task<object> ReadEmailSectionAsync(long id, bool includeBody = false, int offset = 0, int maxChars = 4000)
    {
        if (id <= 0) throw new ArgumentException("id 必须为正整数。");
        await using var db = new SqliteConnection(ConnectionString); await db.OpenAsync();
        using var c = db.CreateCommand();
        c.CommandText = """
            SELECT id,subject,from_name,from_address,sent_at_ms,received_at_ms,to_recipients,cc_recipients,bcc_recipients,email_size_bytes,
              CASE WHEN $body=1 THEN body_text END,NULL,CASE WHEN $body=1 THEN body_clean END,attachment_count
            FROM emails WHERE id=$id
            """;
        c.Parameters.AddWithValue("$id", id); c.Parameters.AddWithValue("$body", includeBody ? 1 : 0);
        var mail = (await ReadEmailsAsync(c)).FirstOrDefault();
        if (mail is null) return new { found = false, id };
        c.CommandText = "SELECT account_key,account_name,source_type,folder_name FROM email_sources WHERE email_id=$id ORDER BY id";
        var sources = new List<SourceView>(); using (var r = await c.ExecuteReaderAsync())
            while (await r.ReadAsync()) sources.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), MailboxFolderPath.ToViewerPath(NullableString(r, 3))));
        c.CommandText = $"SELECT {EffectiveTopicIds("$id")}";
        var topicIds = JsonSerializer.Deserialize<string[]>((string)(await c.ExecuteScalarAsync())!);
        return new { found = true, topicIds, mail.Id, mail.Subject, mail.FromName, mail.FromAddress, mail.ToRecipients, mail.CcRecipients, mail.BccRecipients, mail.SentAtMs, mail.ReceivedAtMs, mail.EmailSizeBytes, mail.AttachmentCount, sources,
            body = includeBody ? Slice((mail.BodyClean ?? mail.BodyText ?? "").Replace("\r\n", "\n").Replace('\r', '\n'), offset, maxChars) : null };
    }

    internal static (string Key, string Name) SourceAccount(string type, string key)
    {
        var p = key.Split('|');
        if (type is "imap" or "pop3" && p.Length >= 3) return (type + ":" + p[0].ToLowerInvariant(), p[0]);
        if (type == "foxmail" && p.Length == 6) return ($"foxmail:{p[1]}:{p[2]}", p[2]);
        if (type == "coremail" && p.Length == 4) return ("coremail:" + p[1], "Coremail " + p[1][..Math.Min(8, p[1].Length)]);
        var archive = type is "pst" or "ost" ? p[0] : type;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(archive.ToUpperInvariant())))[..16];
        return ($"{type}:{digest}", type is "pst" or "ost" ? Path.GetFileName(archive) : "本地 " + type);
    }

    private static async Task SaveRetrievalMetadataAsync(SqliteConnection db, SqliteTransaction tx, long id, MimeMessage message, string sourceType, string sourceKey)
    {
        using var c = db.CreateCommand(); c.Transaction = tx;
        var account = SourceAccount(sourceType, sourceKey);
        c.CommandText = "UPDATE email_sources SET account_key=$account,account_name=$name WHERE source_type=$type AND source_key=$key; UPDATE emails SET thread_headers_known=1 WHERE id=$id";
        c.Parameters.AddWithValue("$account", account.Key); c.Parameters.AddWithValue("$name", account.Name); c.Parameters.AddWithValue("$type", sourceType); c.Parameters.AddWithValue("$key", sourceKey); c.Parameters.AddWithValue("$id", id);
        await c.ExecuteNonQueryAsync();
        foreach (var link in message.References.Select(x => (Id: (string?)x, Kind: "references")).Append((message.InReplyTo, "in_reply_to")))
        {
            if (string.IsNullOrWhiteSpace(link.Item1)) continue;
            using var add = db.CreateCommand(); add.Transaction = tx;
            add.CommandText = "INSERT OR IGNORE INTO email_thread_links(email_id,linked_message_id,kind) VALUES($id,$link,$kind)";
            add.Parameters.AddWithValue("$id", id); add.Parameters.AddWithValue("$link", NormalizeMessageId(link.Item1)); add.Parameters.AddWithValue("$kind", link.Item2);
            await add.ExecuteNonQueryAsync();
        }
    }

    private static async Task MigrateAgentRetrievalAsync(SqliteConnection db)
    {
        using (var count = db.CreateCommand())
        {
            count.CommandText = "SELECT EXISTS(SELECT 1 FROM emails)";
            if (Convert.ToInt64(await count.ExecuteScalarAsync()) != 0)
            {
                var backupDirectory = Path.Combine(Path.GetDirectoryName(db.DataSource)!, "Backups");
                Directory.CreateDirectory(backupDirectory);
                var backupPath = Path.Combine(backupDirectory, "before-agent-v13-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8] + ".db");
                using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Pooling = false }.ToString());
                await backup.OpenAsync(); db.BackupDatabase(backup);
            }
        }
        using var tx = db.BeginTransaction(); using var c = db.CreateCommand(); c.Transaction = tx;
        await EnsureColumnAsync(db, tx, "email_sources", "account_key", "TEXT NOT NULL DEFAULT ''");
        await EnsureColumnAsync(db, tx, "email_sources", "account_name", "TEXT NOT NULL DEFAULT ''");
        await EnsureColumnAsync(db, tx, "emails", "thread_headers_known", "INTEGER NOT NULL DEFAULT 0");
        c.CommandText = """
            CREATE TABLE IF NOT EXISTS email_thread_links(email_id INTEGER NOT NULL REFERENCES emails(id) ON DELETE CASCADE, linked_message_id TEXT NOT NULL,kind TEXT NOT NULL,PRIMARY KEY(email_id,linked_message_id,kind));
            CREATE INDEX IF NOT EXISTS ix_thread_link_message ON email_thread_links(linked_message_id,email_id);
            CREATE INDEX IF NOT EXISTS ix_source_account_folder ON email_sources(account_key,folder_name,email_id);
            CREATE INDEX IF NOT EXISTS ix_email_agent_date ON emails(COALESCE(sent_at_ms,received_at_ms),id);
            """;
        await c.ExecuteNonQueryAsync();
        c.CommandText = "SELECT id,source_type,source_key FROM email_sources";
        var sources = new List<(long Id, string Type, string Key)>();
        using (var r = await c.ExecuteReaderAsync()) while (await r.ReadAsync()) sources.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        foreach (var s in sources)
        {
            using var update = db.CreateCommand(); update.Transaction = tx; var a = SourceAccount(s.Type, s.Key);
            update.CommandText = "UPDATE email_sources SET account_key=$a,account_name=$n WHERE id=$id";
            update.Parameters.AddWithValue("$a", a.Key); update.Parameters.AddWithValue("$n", a.Name); update.Parameters.AddWithValue("$id", s.Id); await update.ExecuteNonQueryAsync();
        }
        c.CommandText = "INSERT INTO schema_migrations(version,name,applied_at_ms) VALUES(13,'agent_retrieval',unixepoch('subsec')*1000)"; await c.ExecuteNonQueryAsync(); tx.Commit();
    }
}
