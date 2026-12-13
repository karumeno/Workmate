using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record FocusEmail(long EmailId, long Revision, string Level, int BaseScore, string GroupTitle,
    string Reason, string[]? Topics, string[]? ActionTags, string[]? IssueKeys,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Summary = null);
internal sealed record FocusTopic(string Key, string Title, string Summary, string WindowStart, string WindowEnd,
    long[] SentEvidenceEmailIds);
internal sealed record FocusIssue(string Key, string? TopicKey, string Title, string Status, bool ScopeKnown,
    string? DueDate, string? MyRole, string? ExpectedOutcome, string? Reason, long[]? EvidenceEmailIds);
internal sealed record FocusTracking(string Key, string IssueKey, long SourceSentEmailId, string PartyKey, string Party,
    string RequirementKey, string Expected, string State, long[]? EvidenceEmailIds);
internal sealed record FocusProgress(string TrackingKey, string Key, long OccurredAtMs, string State,
    string Summary, long EvidenceEmailId);
internal sealed record FocusUpdate(string Consumer, string Mode, string BatchId, long PolicyVersion,
    long? FromCursor, long? ToCursor, bool CompleteBootstrap, FocusEmail[]? Emails, FocusTopic[]? TopicSummaries,
    FocusIssue[]? Interests, FocusTracking[]? Tracking, FocusProgress[]? Progress, MailHomeEvent[]? Events,
    MailHomeTask[]? Tasks);
internal sealed record FocusDecision(string Kind, string Key, string Value);
internal sealed class FocusConflict(string message) : Exception(message);

internal sealed partial class MailStore
{
    private static readonly JsonSerializerOptions FocusJson = new(JsonSerializerDefaults.Web);
    private const string SentFolders = """
        lower(replace(folder_name,char(92),'/')) IN ('sent','sent items','sent mail','已发送','已发送邮件','[gmail]/sent mail')
        OR lower(replace(folder_name,char(92),'/')) LIKE '%/sent items'
        OR replace(folder_name,char(92),'/') LIKE '%/已发送'
        """;

    // The stored reply links and explicit topic assignments are the source of truth.
    // Resolving on read also covers out-of-order imports and later classification of a parent.
    private static string EffectiveTopicIds(string emailIdSql) => $"""
        (WITH RECURSIVE ancestors(id) AS (
            SELECT {emailIdSql}
            UNION
            SELECT parent.id FROM ancestors a JOIN email_thread_links link ON link.email_id=a.id
            JOIN emails parent ON parent.message_id=link.linked_message_id
            WHERE link.kind='in_reply_to' OR NOT EXISTS(
                SELECT 1 FROM email_thread_links direct JOIN emails known ON known.message_id=direct.linked_message_id
                WHERE direct.email_id=a.id AND direct.kind='in_reply_to')
        ), keys(key) AS (
            SELECT j.value FROM ancestors a JOIN mail_home_email_analysis m ON m.email_id=a.id
            JOIN json_each(m.topics) j WHERE j.type='text'
            UNION
            SELECT evidence.key FROM ancestors a JOIN mail_focus_topic_evidence evidence ON evidence.email_id=a.id
        ) SELECT json_group_array(key) FROM (SELECT key FROM keys ORDER BY key))
        """;

    internal async Task<object> ListMailTopicsAsync(string? cursor, int pageSize, CancellationToken token)
    {
        if (pageSize is < 1 or > 100) throw new ArgumentException("page_size 必须在 1–100 之间。");
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        var rows = await ReadHomeRowsAsync(db, tx, """
            WITH keys(key) AS (
                SELECT key FROM mail_focus_topics WHERE key>$after
                UNION
                SELECT j.value FROM mail_home_email_analysis a JOIN json_each(a.topics) j
                WHERE j.type='text' AND j.value>$after
            )
            SELECT k.key,COALESCE(t.title,k.key),COALESCE(t.summary,'') FROM keys k
            LEFT JOIN mail_focus_topics t ON t.key=k.key ORDER BY k.key LIMIT $limit
            """, token, r => new { key = r.GetString(0), title = r.GetString(1), summary = r.GetString(2) },
            ("$after", cursor ?? ""), ("$limit", pageSize + 1));
        return new { topics = rows.Take(pageSize), nextCursor = rows.Count > pageSize ? rows[pageSize - 1].key : null };
    }

    public async Task<object> ReadFocusContextAsync(string consumer, CancellationToken token)
    {
        CheckFocusKey(consumer);
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        using (var initialize = HomeCommand(db, tx, """
            INSERT OR IGNORE INTO mail_home_consumers(consumer,cursor)
            SELECT $consumer,COALESCE(MAX(seq),0) FROM mail_home_changes;
            """, ("$consumer", consumer))) await initialize.ExecuteNonQueryAsync(token);
        var (cursor, initialized) = await ReadFocusCursorAsync(db, tx, consumer, token);
        var policy = await ReadMailAgentPolicyAsync(db, tx, token)
            ?? throw new InvalidOperationException("邮件整理规则尚未初始化。");
        var addresses = await ReadHomeRowsAsync(db, tx, """
            SELECT DISTINCT account_key FROM email_sources WHERE account_key LIKE '%@%' ORDER BY account_key;
            """, token, r => r.GetString(0));
        var topics = await ReadHomeRowsAsync(db, tx, """
            SELECT t.key,t.title,t.summary,t.window_start,t.window_end,
                (SELECT json_group_array(email_id) FROM mail_focus_topic_evidence WHERE key=t.key)
            FROM mail_focus_topics t ORDER BY updated_at DESC;
            """, token, r => new { key = r.GetString(0), title = r.GetString(1), summary = r.GetString(2),
                windowStart = r.GetString(3), windowEnd = r.GetString(4),
                sentEvidenceEmailIds = JsonSerializer.Deserialize<long[]>(r.GetString(5)) ?? [] });
        var interests = await ReadHomeRowsAsync(db, tx, """
            SELECT i.detail,(SELECT json_group_array(email_id) FROM mail_focus_issue_evidence WHERE key=i.key)
            FROM mail_focus_issues i;
            """, token, r => JsonSerializer.Deserialize<FocusIssue>(r.GetString(0), FocusJson)! with
            { EvidenceEmailIds = JsonSerializer.Deserialize<long[]>(r.GetString(1)) ?? [] });
        var tracking = await ReadHomeRowsAsync(db, tx, "SELECT detail FROM mail_focus_tracking;", token,
            r => JsonSerializer.Deserialize<FocusTracking>(r.GetString(0), FocusJson));
        var decisions = await ReadHomeRowsAsync(db, tx, "SELECT kind,key,value FROM mail_focus_decisions;", token,
            r => new FocusDecision(r.GetString(0), r.GetString(1), r.GetString(2)));
        var progress = await ReadHomeRowsAsync(db, tx, """
            SELECT tracking_key,key,occurred_at,state,summary,email_id FROM mail_focus_progress p
            WHERE rowid=(SELECT rowid FROM mail_focus_progress WHERE tracking_key=p.tracking_key
                ORDER BY occurred_at DESC,rowid DESC LIMIT 1);
            """, token, r => new { trackingKey = r.GetString(0), key = r.GetString(1), occurredAtMs = r.GetInt64(2),
                state = r.GetString(3), summary = r.GetString(4), evidenceEmailId = NullableId(r, 5) });
        var instructions = await InstructionsForConsumerAsync(db, tx, policy, consumer, token);
        await tx.CommitAsync(token);
        return new { policy.PolicyVersion, instructions, cursor, initialized, addresses, topics,
            interests, tracking, progress, decisions };
    }

    private static async Task<(long Cursor, bool Initialized)> ReadFocusCursorAsync(SqliteConnection db,
        SqliteTransaction tx, string consumer, CancellationToken token)
    {
        using var command = HomeCommand(db, tx,
            "SELECT cursor,initialized FROM mail_home_consumers WHERE consumer=$consumer;", ("$consumer", consumer));
        using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new FocusConflict("请先读取整理上下文。");
        return (reader.GetInt64(0), reader.GetBoolean(1));
    }

    public async Task<object> ReadFocusChangesAsync(string consumer, int limit, CancellationToken token)
    {
        CheckFocusKey(consumer);
        if (limit is < 1 or > 200) throw new ArgumentException("limit 必须在 1–200 之间。");
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        var (from, initialized) = await ReadFocusCursorAsync(db, tx, consumer, token);
        if (!initialized) throw new FocusConflict("请先提交完成初始化。");
        var rows = await ReadHomeRowsAsync(db, tx, $"""
            SELECT c.seq,c.email_id,c.reason,e.id,
                EXISTS(SELECT 1 FROM email_sources WHERE email_id=e.id AND ({SentFolders})), {EffectiveTopicIds("c.email_id")}
            FROM mail_home_changes c LEFT JOIN emails e ON e.id=c.email_id
            WHERE c.seq>$from ORDER BY c.seq LIMIT $limit;
            """, token, r => new { revision = r.GetInt64(0), emailId = r.GetInt64(1), reason = r.GetString(2),
                topicIds = JsonSerializer.Deserialize<string[]>(r.GetString(5)),
                direction = r.IsDBNull(3) ? "deleted" : r.GetBoolean(4) ? "sent" : "received",
                detail = r.IsDBNull(3) ? null : $"/api/emails/{r.GetInt64(1)}" },
            ("$from", from), ("$limit", limit + 1));
        var hasMore = rows.Count > limit;
        var page = rows.Take(limit).ToArray();
        var items = page.GroupBy(r => r.emailId).Select(g => g.Last()).OrderBy(r => r.revision);
        return new { fromCursor = from, toCursor = page.LastOrDefault()?.revision ?? from, hasMore, items };
    }

    public async Task<JsonElement> SaveFocusUpdateAsync(FocusUpdate update, CancellationToken token)
    {
        CheckFocusKey(update.Consumer);
        CheckFocusKey(update.BatchId);
        if (update.Mode is not ("bootstrap" or "changes")) throw new ArgumentException("未知的整理模式。");
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(update, FocusJson)));
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using (var foreignKeys = HomeCommand(db, null, "PRAGMA foreign_keys=ON;"))
            await foreignKeys.ExecuteNonQueryAsync(token);
        using var tx = db.BeginTransaction();
        using (var retry = HomeCommand(db, tx, """
            SELECT digest,response FROM mail_home_batches WHERE consumer=$consumer AND batch_id=$batch;
            """, ("$consumer", update.Consumer), ("$batch", update.BatchId)))
        using (var reader = await retry.ExecuteReaderAsync(token))
        {
            if (await reader.ReadAsync(token))
            {
                if (reader.GetString(0) != digest) throw new FocusConflict("批次键已用于不同内容。");
                return JsonSerializer.Deserialize<JsonElement>(reader.GetString(1));
            }
        }
        var (cursor, initialized) = await ReadFocusCursorAsync(db, tx, update.Consumer, token);
        if (update.Mode == "changes" && (!initialized || update.FromCursor != cursor ||
                update.ToCursor is null || update.ToCursor < cursor))
            throw new FocusConflict("游标已变化，请重新读取上下文与变更。");
        if (update.Mode == "bootstrap" && initialized) throw new FocusConflict("初始化已完成。");
        var target = update.Mode == "changes" ? update.ToCursor!.Value : cursor;
        using (var validate = HomeCommand(db, tx, """
            SELECT EXISTS(SELECT 1 FROM mail_agent_policy_versions WHERE policy_version=$policy),
                   (SELECT COUNT(*) FROM mail_home_changes WHERE seq>$from AND seq<=$to),
                   EXISTS(SELECT 1 FROM mail_home_changes WHERE seq=$to);
            """, ("$policy", update.PolicyVersion), ("$from", cursor), ("$to", target)))
        using (var reader = await validate.ExecuteReaderAsync(token))
        {
            await reader.ReadAsync(token);
            if (!reader.GetBoolean(0)) throw new ArgumentException("未知的邮件整理规则版本。");
            if (target > cursor && (!reader.GetBoolean(2) || reader.GetInt64(1) > 200))
                throw new FocusConflict("变更范围无效。");
        }
        await SaveFocusContentAsync(db, tx, update, cursor, target, token);
        var result = JsonSerializer.SerializeToElement(new { committedCursor = target,
            emails = update.Emails?.Length ?? 0, topics = update.TopicSummaries?.Length ?? 0,
            interests = update.Interests?.Length ?? 0, tracking = update.Tracking?.Length ?? 0,
            progress = update.Progress?.Length ?? 0, events = update.Events?.Length ?? 0, tasks = update.Tasks?.Length ?? 0 }, FocusJson);
        using var commit = HomeCommand(db, tx, """
            UPDATE mail_home_consumers SET cursor=$target,initialized=$initialized WHERE consumer=$consumer;
            INSERT INTO mail_home_batches(consumer,batch_id,digest,response,policy_version)
            VALUES($consumer,$batch,$digest,$response,$policy);
            """, ("$target", target), ("$initialized", initialized || update.CompleteBootstrap),
            ("$consumer", update.Consumer), ("$batch", update.BatchId), ("$digest", digest),
            ("$response", result.GetRawText()), ("$policy", update.PolicyVersion));
        await commit.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return result;
    }

    private static void CheckFocusKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 160 || key != key.Trim())
            throw new ArgumentException("标识必须为 1–160 个字符，且首尾不能有空格。");
    }

    private static void CheckTrackingState(string state)
    {
        if (state is not ("waiting" or "replied" or "partial" or "fulfilled" or "cancelled"))
            throw new ArgumentException("未知的交付状态。");
    }
}
