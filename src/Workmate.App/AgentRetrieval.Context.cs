using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed partial class MailStore
{
    private const string AttachmentJoin = """
        FROM email_attachments a JOIN emails e ON e.id=a.email_id
        JOIN attachment_files f ON f.id=a.attachment_file_id
        LEFT JOIN attachment_conversions c ON c.id=(SELECT c2.id FROM attachment_conversions c2
          WHERE c2.attachment_file_id=f.id ORDER BY CASE WHEN c2.status='completed' THEN 0 ELSE 1 END,
          CASE WHEN c2.conversion_type='ocr' THEN 0 ELSE 1 END,c2.completed_at_ms DESC,c2.id DESC LIMIT 1)
        """;
    private const string AttachmentColumns = "a.email_id,f.id,a.attachment_index,a.original_filename,f.detected_mime_type,a.is_inline,a.extract_status,c.id,c.status,c.conversion_type,c.markdown_text";

    public async Task<AgentPage<AttachmentPassage>> SearchAttachmentPassagesAsync(MailQuery q)
    {
        var terms = QueryTerms(q.Query, q.Mode);
        await using var db = new SqliteConnection(ConnectionString); await db.OpenAsync();
        using var tx = db.BeginTransaction(deferred: true); using var c = db.CreateCommand(); c.Transaction = tx;
        c.CommandText = "SELECT COALESCE(MAX(id),0) FROM emails";
        var cursor = DecodeCursor(q, "attachments", Convert.ToInt64(await c.ExecuteScalarAsync()));
        var where = FilterSql(c, q, attachmentRow: true) + " AND a.is_inline=0 AND e.id<=" + Param(c, cursor.Snapshot);
        var clauses = terms.Select(term =>
        {
            var p = Param(c, Like(term));
            return $"(a.original_filename LIKE {p} ESCAPE '\\' OR f.detected_mime_type LIKE {p} ESCAPE '\\' OR (c.status='completed' AND c.markdown_text LIKE {p} ESCAPE '\\'))";
        }).ToArray();
        if (clauses.Length > 0) where += " AND (" + string.Join(q.Mode == "any" ? " OR " : " AND ", clauses) + ")";
        // FTS is only a candidate accelerator; the predicate above verifies the currently selected conversion.
        var longTerms = terms.Where(t => t.EnumerateRunes().Count() >= 3).ToArray();
        if (longTerms.Length == terms.Length && longTerms.Length > 0)
        {
            var fts = Param(c, string.Join(q.Mode == "any" ? " OR " : " AND ", longTerms.Select(t => "\"" + t.Replace("\"", "\"\"") + "\"")));
            where += $" AND f.id IN (SELECT rowid FROM attachments_fts WHERE attachments_fts MATCH {fts})";
        }
        c.CommandText = "SELECT COUNT(*) " + AttachmentJoin + " WHERE " + where;
        var total = Convert.ToInt64(await c.ExecuteScalarAsync());
        var direction = q.Sort == "oldest" ? "ASC" : "DESC";
        c.CommandText = $"SELECT {AttachmentColumns} {AttachmentJoin} WHERE {where} ORDER BY COALESCE(e.sent_at_ms,e.received_at_ms) {direction},e.id {direction},a.attachment_index LIMIT {Param(c, q.PageSize)} OFFSET {Param(c, cursor.Offset)}";
        var hits = new List<AttachmentPassage>(); using var r = await c.ExecuteReaderAsync();
        while (await r.ReadAsync()) hits.Add(ReadPassage(r, terms, null, 1200, null));
        return MakePage(hits, total, cursor);
    }

    public async Task<AttachmentPassage?> ReadAttachmentPassageAsync(long emailId, int attachmentIndex, int offset = 0, int maxChars = 4000, string? textVersion = null)
    {
        if (emailId <= 0 || attachmentIndex < 0) throw new ArgumentException("email_id 必须为正整数，attachment_index 不能为负数。");
        await using var db = new SqliteConnection(ConnectionString); await db.OpenAsync();
        using var c = db.CreateCommand();
        c.CommandText = $"SELECT {AttachmentColumns} {AttachmentJoin} WHERE a.email_id=$email AND a.attachment_index=$index";
        c.Parameters.AddWithValue("$email", emailId); c.Parameters.AddWithValue("$index", attachmentIndex);
        using var r = await c.ExecuteReaderAsync();
        return await r.ReadAsync() ? ReadPassage(r, [], offset, maxChars, textVersion) : null;
    }

    private static AttachmentPassage ReadPassage(SqliteDataReader r, string[] terms, int? requestedOffset, int maxChars, string? expectedVersion)
    {
        var status = NullableString(r, 8);
        var text = (status == "completed" ? NullableString(r, 10) ?? "" : "").Replace("\r\n", "\n").Replace('\r', '\n');
        var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        if (expectedVersion is not null && version != expectedVersion) throw new ArgumentException("附件提取文本已更新，请重新搜索并使用新的 text_version。");
        var positions = terms.Select(t => text.IndexOf(t, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).ToArray();
        var offset = requestedOffset ?? (positions.Length > 0 ? Math.Max(0, positions.Min() - 100) : 0);
        if (requestedOffset is null && offset > 0 && char.IsLowSurrogate(text[offset])) offset--;
        var slice = Slice(text, offset, maxChars);
        var conversionType = NullableString(r, 9); var filename = r.GetString(3);
        int? page = null; string? sheet = null;
        // Only explicitly emitted headings carry location evidence; no page number is inferred from chunk length.
        if (conversionType == "ocr")
        {
            var heading = Regex.Matches(text, @"(?m)^## 第 (\d+) 页[^\S\n]*$").LastOrDefault(m => m.Index <= offset);
            if (heading is not null && int.TryParse(heading.Groups[1].Value, out var number)) page = number;
        }
        if (conversionType == "markitdown" && Path.GetExtension(filename).ToLowerInvariant() is ".xlsx" or ".xls")
        {
            var heading = Regex.Matches(text, @"(?m)^#{1,2} ([^\n]+)$").LastOrDefault(m => m.Index <= offset);
            if (heading is not null) sheet = heading.Groups[1].Value.Trim();
        }
        var emailId = r.GetInt64(0); var fileId = r.GetInt64(1); var index = r.GetInt32(2);
        return new(emailId, fileId, index, filename, NullableString(r, 4), r.GetInt64(5) != 0, r.GetString(6), r.IsDBNull(7) ? null : r.GetInt64(7), status, conversionType, slice, page, sheet,
            page.HasValue || sheet is not null ? "extracted_heading_at_passage_start" : "extracted_text_lines",
            $"[邮件{emailId}/附件{index}/{filename}/提取文本L{slice.StartLine}-L{slice.EndLine}/版本{version[..12]}]", version);
    }

    public async Task<object> GetThreadAsync(long id, int pageSize = 20, string? nextCursor = null)
    {
        if (id <= 0 || pageSize < 1) throw new ArgumentException("id 和 page_size 必须为正整数。");
        await using var db = new SqliteConnection(ConnectionString); await db.OpenAsync();
        using var tx = db.BeginTransaction(deferred: true); using var c = db.CreateCommand(); c.Transaction = tx;
        c.CommandText = "SELECT COALESCE(MAX(id),0) FROM emails";
        var query = new MailQuery(PageSize: pageSize, Cursor: nextCursor, Sort: "oldest");
        var cursor = DecodeCursor(query, "thread:" + id, Convert.ToInt64(await c.ExecuteScalarAsync()));
        c.Parameters.AddWithValue("$seed", id); c.Parameters.AddWithValue("$snapshot", cursor.Snapshot);
        c.CommandText = """
            WITH RECURSIVE edges(a,b) AS (
                SELECT COALESCE(e.message_id,'local:'||e.id),l.linked_message_id
                FROM email_thread_links l JOIN emails e ON e.id=l.email_id WHERE e.id<=$snapshot),
            nodes(node) AS (
                SELECT COALESCE(message_id,'local:'||id) FROM emails WHERE id=$seed AND id<=$snapshot
                UNION
                SELECT CASE WHEN edges.a=nodes.node THEN edges.b ELSE edges.a END
                FROM nodes JOIN edges ON edges.a=nodes.node OR edges.b=nodes.node LIMIT 5001)
            SELECT node FROM nodes
            """;
        var nodes = new List<string>(); using (var r = await c.ExecuteReaderAsync()) while (await r.ReadAsync()) nodes.Add(r.GetString(0));
        if (nodes.Count == 0) return new { found = false, id };
        var graphTruncated = nodes.Count >= 5001;
        var nodeParams = string.Join(',', nodes.Select(n => Param(c, n)));
        var where = $"e.id<=$snapshot AND COALESCE(e.message_id,'local:'||e.id) IN ({nodeParams})";
        c.CommandText = $"SELECT COUNT(*),COALESCE(SUM(CASE WHEN thread_headers_known=0 THEN 1 ELSE 0 END),0) FROM emails e WHERE {where}";
        long total, unknown; using (var r = await c.ExecuteReaderAsync()) { await r.ReadAsync(); total = r.GetInt64(0); unknown = r.GetInt64(1); }
        c.CommandText = $"SELECT e.id,e.subject,e.from_name,e.from_address,e.sent_at_ms,e.received_at_ms,e.attachment_count FROM emails e WHERE {where} ORDER BY COALESCE(e.sent_at_ms,e.received_at_ms),e.id LIMIT {Param(c, pageSize)} OFFSET {Param(c, cursor.Offset)}";
        var hits = new List<MailHit>(); using (var r = await c.ExecuteReaderAsync())
            while (await r.ReadAsync()) hits.Add(new(r.GetInt64(0), r.GetString(1), NullableString(r, 2), NullableString(r, 3), r.IsDBNull(4) ? null : r.GetInt64(4), r.GetInt64(5), r.GetInt32(6), "", "not_loaded"));
        c.CommandText = $"SELECT COALESCE(e.message_id,'local:'||e.id) FROM emails e WHERE {where}";
        var present = new HashSet<string>(); using (var r = await c.ExecuteReaderAsync()) while (await r.ReadAsync()) present.Add(r.GetString(0));
        return new { found = true, seedId = id, basis = "message_id/in_reply_to/references", page = MakePage(hits, total, cursor), graphTruncated,
            headersMissingCount = unknown, missingMessageIds = nodes.Where(n => !present.Contains(n)).ToArray(),
            missingMessageCount = nodes.Count(n => !present.Contains(n)), completeness = "known_header_links_only",
            warning = "仅连接已保存的邮件头关联；旧邮件或未导入邮件可能导致会话不完整。同主题邮件不自动合并。" };
    }
}
