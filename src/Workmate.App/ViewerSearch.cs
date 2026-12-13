using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record ViewerSearchQuery(
    string? Subject = null, string? From = null, string? To = null, string? Cc = null,
    string? Body = null, string? AttachmentName = null, string? AttachmentBody = null,
    long? SinceMs = null, long? BeforeMs = null, string? Filter = null);
internal sealed record ViewerSearchPage(IReadOnlyList<EmailRow> Items, long Total, int Page, int PageSize, int TotalPages);

internal sealed partial class MailStore
{
    private const string ReceivedSource = "s.imap_non_received=0 AND workmate_received_folder(s.folder_name)";

    private static void RegisterFolderClassifier(SqliteConnection connection) =>
        connection.CreateFunction<string?, bool>("workmate_received_folder", MailboxFolderPath.IsReceived, isDeterministic: true);

    private static string ReceivedEmail(string emailAlias) =>
        $"EXISTS(SELECT 1 FROM email_sources s WHERE s.email_id={emailAlias}.id AND {ReceivedSource})";

    private static string ReadEmail(string emailAlias) =>
        $"EXISTS(SELECT 1 FROM mail_home_processed p WHERE p.email_id={emailAlias}.id) OR " +
        $"EXISTS(SELECT 1 FROM email_sources s WHERE s.email_id={emailAlias}.id AND s.imap_seen=1 AND {ReceivedSource})";

    public async Task<IReadOnlyList<EmailRow>> SearchViewerAsync(ViewerSearchQuery query)
        => (await SearchViewerPageAsync(query, 1)).Items;

    public async Task<ViewerSearchPage> SearchViewerPageAsync(
        ViewerSearchQuery query, int page, string? folder = null,
        bool defaultRecentWindow = false, bool includeFullContent = true, long? nowMs = null)
    {
        const int pageSize = 100;
        if (page < 1) throw new ArgumentException("页码必须大于0。");
        if (query.SinceMs.HasValue && query.BeforeMs.HasValue && query.SinceMs >= query.BeforeMs)
            throw new ArgumentException("邮件开始日期必须早于结束日期。");

        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        RegisterFolderClassifier(connection);
        await using var command = connection.CreateCommand();
        var where = new List<string> { "1=1" };
        var onlyReceived = string.IsNullOrWhiteSpace(folder) && query.Filter != "sent";
        if (onlyReceived) where.Add(ReceivedEmail("e"));
        switch (query.Filter)
        {
            case "saved":
                where.Add("EXISTS(SELECT 1 FROM mail_focus_decisions d WHERE d.kind='saved' AND d.key=CAST(e.id AS TEXT) AND d.value='yes')");
                break;
            case "processed":
                where.Add($"({ReadEmail("e")})");
                break;
            case "inbox":
            case "sent":
                var sent = query.Filter == "sent";
                var names = sent ? "'sent','sent items','sent mail','已发送','已发送邮件','发件箱'" : "'inbox','收件箱','收件'";
                where.Add($"EXISTS(SELECT 1 FROM email_sources s WHERE s.email_id=e.id AND lower(COALESCE(s.folder_name,'')) IN ({names}))");
                break;
            case null:
                break;
            default:
                throw new ArgumentException("未知邮件筛选条件。");
        }

        if (defaultRecentWindow)
        {
            var recent = (nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) - (long)TimeSpan.FromDays(3).TotalMilliseconds;
            var parameter = Param(command, recent);
            // Default browsing is the union of all mail received in the last three days
            // and the latest 100 messages, so a quiet mailbox still shows 100 entries.
            var latestScope = onlyReceived ? $"WHERE {ReceivedEmail("recent")}" : "";
            where.Add($"(e.received_at_ms>={parameter} OR e.id IN (SELECT recent.id FROM emails recent {latestScope} ORDER BY recent.received_at_ms DESC,recent.id DESC LIMIT 100))");
        }

        void AddTerms(string? input, params string[] columns)
        {
            foreach (var term in QueryTerms(input ?? string.Empty, "all"))
            {
                var parameter = Param(command, Like(term));
                where.Add("(" + string.Join(" OR ", columns.Select(column => $"COALESCE({column},'') LIKE {parameter} ESCAPE '\\'")) + ")");
            }
        }

        AddTerms(query.Subject, "e.subject");
        AddTerms(query.From, "e.from_name", "e.from_address");
        AddTerms(query.To, "e.to_recipients");
        AddTerms(query.Cc, "e.cc_recipients");
        AddTerms(query.Body, "e.body_clean", "e.body_text");

        foreach (var term in QueryTerms(query.AttachmentName ?? string.Empty, "all"))
        {
            var parameter = Param(command, Like(term));
            where.Add($"EXISTS(SELECT 1 FROM email_attachments a WHERE a.email_id=e.id AND a.is_inline=0 AND a.original_filename LIKE {parameter} ESCAPE '\\')");
        }
        foreach (var term in QueryTerms(query.AttachmentBody ?? string.Empty, "all"))
        {
            var parameter = Param(command, Like(term));
            where.Add($"EXISTS(SELECT 1 FROM email_attachments a JOIN attachment_conversions c ON c.attachment_file_id=a.attachment_file_id WHERE a.email_id=e.id AND a.is_inline=0 AND c.status='completed' AND COALESCE(c.markdown_text,'') LIKE {parameter} ESCAPE '\\')");
        }
        if (query.SinceMs.HasValue)
            where.Add("COALESCE(e.sent_at_ms,e.received_at_ms)>=" + Param(command, query.SinceMs.Value));
        if (query.BeforeMs.HasValue)
            where.Add("COALESCE(e.sent_at_ms,e.received_at_ms)<" + Param(command, query.BeforeMs.Value));
        if (!string.IsNullOrWhiteSpace(folder))
        {
            var aliases = MailboxFolderPath.ViewerAliases(folder);
            var parameters = aliases.Select(alias => Param(command, alias)).ToArray();
            where.Add($"EXISTS(SELECT 1 FROM email_sources s WHERE s.email_id=e.id AND COALESCE(NULLIF(trim(s.folder_name),''),'根目录') IN ({string.Join(',', parameters)}))");
        }

        command.CommandText = $"SELECT COUNT(*) FROM emails e WHERE {string.Join(" AND ", where)}";
        var total = Convert.ToInt64(await command.ExecuteScalarAsync());
        var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        if (page > totalPages) page = totalPages;
        var contentColumns = includeFullContent
            ? "e.body_text,e.body_html_sanitized,e.body_clean"
            : "NULL AS body_text,NULL AS body_html_sanitized,substr(COALESCE(NULLIF(e.body_clean,''),e.body_text,''),1,240) AS body_clean";
        command.CommandText = $"""
            SELECT e.id,e.subject,e.from_name,e.from_address,e.sent_at_ms,e.received_at_ms,
                   e.to_recipients,e.cc_recipients,e.bcc_recipients,e.email_size_bytes,
                   {contentColumns},e.attachment_count
            FROM emails e
            WHERE {string.Join(" AND ", where)}
            ORDER BY COALESCE(e.sent_at_ms,e.received_at_ms) DESC,e.id DESC
            LIMIT {pageSize} OFFSET {(page - 1) * pageSize}
            """;
        var items = await ReadEmailsAsync(command);
        return new(items, total, page, pageSize, totalPages);
    }
}
