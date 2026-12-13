using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed partial class MailStore
{
    private sealed record FocusEvidenceMail(long EmailId, string Subject, bool Processed);

    public async Task SaveFocusDecisionAsync(FocusDecision decision, CancellationToken token)
    {
        if (decision.Kind == "topic")
        {
            if (string.IsNullOrWhiteSpace(decision.Key) || decision.Key.Length > 200)
                throw new ArgumentException("话题名称无效。");
        }
        else CheckFocusKey(decision.Key);
        var valid = decision.Kind switch
        {
            "topic" => decision.Value is "follow" or "lower" or "hide" or "default",
            "track" => decision.Value is "enabled" or "closed" or "default",
            "trackEmail" => decision.Value == "enabled" && long.TryParse(decision.Key, out var id) && id > 0,
            "trackingMode" => decision.Key == "local" && decision.Value is "auto" or "manual",
            "level" => decision.Value is "strong" or "medium" or "weak" or "default",
            "saved" => decision.Value is "yes" or "no",
            "open" or "reset" => decision.Value == "yes",
            _ => false
        };
        if (!valid) throw new ArgumentException("未知的邮件关注操作。");
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        var settings = CurrentWorkmate();
        await WriteFocusDecisionAsync(db, tx, decision, token);
        await RecordWorkmateDecisionAsync(db, tx, settings, decision.Kind, decision.Key, decision.Value, token);
        await tx.CommitAsync(token);
    }

    private static async Task WriteFocusDecisionAsync(SqliteConnection db, SqliteTransaction tx,
        FocusDecision decision, CancellationToken token)
    {
        if (decision.Kind == "trackEmail")
        {
            var id = long.Parse(decision.Key);
            using var source = HomeCommand(db, tx, "SELECT subject FROM emails WHERE id=$id;", ("$id", id));
            var subject = await source.ExecuteScalarAsync(token) as string ?? throw new ArgumentException("原邮件已不存在。");
            var key = $"manual-email-{id}";
            var issue = new FocusIssue(key, null, string.IsNullOrWhiteSpace(subject) ? "邮件后续" : subject,
                "active", false, null, null, "跟进这封邮件的后续进展", "用户手动追踪", [id]);
            using var create = HomeCommand(db, tx, """
                INSERT OR IGNORE INTO mail_focus_issues VALUES($key,NULL,$title,NULL,'active',0,$detail);
                INSERT OR IGNORE INTO mail_focus_issue_evidence VALUES($key,$email);
                INSERT INTO mail_home_changes(email_id,reason)
                    SELECT $email,'manualTracking' WHERE NOT EXISTS(
                        SELECT 1 FROM mail_focus_decisions WHERE kind='track' AND key=$key AND value='enabled');
                """, ("$key", key), ("$title", issue.Title), ("$detail", JsonSerializer.Serialize(issue, FocusJson)), ("$email", id));
            await create.ExecuteNonQueryAsync(token);
            decision = new("track", key, "enabled");
        }
        if (decision.Kind == "topic" && decision.Value == "follow")
        {
            using var topic = HomeCommand(db, tx, """
                INSERT OR IGNORE INTO mail_focus_topics VALUES($key,$key,'',date('now','localtime'),date('now','localtime'),NULL,0);
                """, ("$key", decision.Key));
            await topic.ExecuteNonQueryAsync(token);
        }
        var sql = decision.Kind switch
        {
            "open" => """
                INSERT OR IGNORE INTO mail_home_feedback(email_id,day,opened_at)
                SELECT id,$day,$now FROM emails WHERE id=$key;
                """,
            "reset" => "DELETE FROM mail_home_feedback;",
            _ => """
                INSERT INTO mail_focus_decisions(kind,key,value,updated_at) VALUES($kind,$key,$value,$now)
                ON CONFLICT(kind,key) DO UPDATE SET value=excluded.value,updated_at=excluded.updated_at;
                """
        };
        using var command = HomeCommand(db, tx, sql, ("$key", decision.Key), ("$kind", decision.Kind),
            ("$value", decision.Value), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ("$day", MailHomeEndpoints.Iso(DateOnly.FromDateTime(DateTime.Now))));
        await command.ExecuteNonQueryAsync(token);
    }

    private static string[] FocusStrings(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? [] : JsonSerializer.Deserialize<string[]>(reader.GetString(ordinal)) ?? [];

    private static async Task<object> ReadHomeFocusAsync(SqliteConnection db, SqliteTransaction tx, DateOnly today,
        CancellationToken token)
    {
        var topicRows = await ReadHomeRowsAsync(db, tx, $"""
            SELECT t.key,t.title,t.summary,t.last_sent,COALESCE(d.value,'default'),
                   (SELECT json_group_array(json_object('emailId',e.id,'subject',e.subject,
                       'processed',json(CASE WHEN {ReadEmail("e")} THEN 'true' ELSE 'false' END))
                       ORDER BY e.received_at_ms DESC,e.id DESC)
                    FROM mail_focus_topic_evidence b JOIN emails e ON e.id=b.email_id
                    WHERE b.key=t.key AND {ReceivedEmail("e")})
            FROM mail_focus_topics t LEFT JOIN mail_focus_decisions d ON d.kind='topic' AND d.key=t.key
            WHERE d.value='follow' OR (COALESCE(d.value,'default')!='hide' AND t.summary!=''
                AND EXISTS(SELECT 1 FROM mail_focus_topic_evidence b JOIN emails e ON e.id=b.email_id WHERE b.key=t.key
                    AND COALESCE(e.sent_at_ms,e.received_at_ms)>=$start))
            ORDER BY d.value='follow' DESC,d.value='lower',t.last_sent DESC,t.key;
            """, token, r => new { key = r.GetString(0), title = r.GetString(1),
                summary = r.GetString(2), lastSentAtMs = NullableId(r, 3), decision = r.GetString(4),
                evidenceEmails = (JsonSerializer.Deserialize<FocusEvidenceMail[]>(r.GetString(5), FocusJson) ?? [])
                    .Select(email => email with { Subject = LegacyChineseEncoding.Repair(email.Subject) }).ToArray() },
            ("$start", MailHomeEndpoints.DayBounds(today.AddDays(-29)).Start));
        var tracking = await ReadHomeRowsAsync(db, tx, """
            SELECT i.key,i.topic_key,i.title,i.due_date,i.status,i.scope_known,COALESCE(d.value,'default'),
                   COALESCE(t.party_key,''),COALESCE(t.party,'待确认'),COALESCE(t.expected,'跟进邮件后续'),
                   COALESCE(p.state,t.state,'waiting'),COALESCE(t.source_email_id,
                   (SELECT MIN(email_id) FROM mail_focus_issue_evidence WHERE key=i.key)),p.occurred_at,p.summary,p.email_id,COALESCE(t.key,'')
            FROM mail_focus_issues i LEFT JOIN mail_focus_tracking t ON t.issue_key=i.key
            LEFT JOIN mail_focus_decisions d ON d.kind='track' AND d.key=i.key
            LEFT JOIN mail_focus_progress p ON p.rowid=(SELECT rowid FROM mail_focus_progress
                WHERE tracking_key=t.key ORDER BY occurred_at DESC,rowid DESC LIMIT 1)
            WHERE t.key IS NOT NULL OR d.value IN ('enabled','closed')
            ORDER BY i.due_date IS NULL,i.due_date,p.occurred_at DESC,i.key,t.party_key;
            """, token, r => new { key = r.GetString(0), topicKey = NullableText(r, 1), title = r.GetString(2),
                dueDate = NullableText(r, 3), status = r.GetString(4), scopeKnown = r.GetBoolean(5), decision = r.GetString(6),
                partyKey = r.GetString(7), party = r.GetString(8), expected = r.GetString(9), state = r.GetString(10),
                sourceEmailId = NullableId(r, 11), occurredAtMs = NullableId(r, 12),
                summary = NullableText(r, 13), evidenceEmailId = NullableId(r, 14), trackingKey = r.GetString(15) });
        var progress = await ReadHomeRowsAsync(db, tx, """
            SELECT tracking_key,occurred_at,state,summary,email_id FROM mail_focus_progress ORDER BY occurred_at DESC,rowid DESC;
            """, token, r => new { trackingKey = r.GetString(0), occurredAtMs = r.GetInt64(1), state = r.GetString(2),
                summary = r.GetString(3), emailId = NullableId(r, 4) });
        var history = progress.ToLookup(p => p.trackingKey);
        var modes = await ReadHomeRowsAsync(db, tx, """
            SELECT value FROM mail_focus_decisions WHERE kind='trackingMode' AND key='local';
            """, token, r => r.GetString(0));
        var autoTracking = modes.FirstOrDefault() == "auto";
        var issues = tracking.GroupBy(r => r.key).Select(group =>
        {
            var item = group.First();
            var active = group.Where(r => r.state != "cancelled").GroupBy(r => r.partyKey).ToArray();
            var fulfilled = active.Count(p => p.All(r => r.state == "fulfilled"));
            var enabled = item.decision == "enabled" || (item.decision == "default" && autoTracking);
            var done = item.decision == "closed" || item.status != "active" ||
                (item.scopeKnown && fulfilled == active.Length);
            return new { item.key, item.topicKey, item.title, item.dueDate, item.scopeKnown, item.decision,
                enabled, done, fulfilled, total = active.Length,
                outstanding = active.Where(p => p.Any(r => r.state != "fulfilled")).Select(p => p.First().party),
                latest = group.OrderByDescending(r => r.occurredAtMs).First(),
                requirements = group.Select(r => new { item = r, progress = history[r.trackingKey] }) };
        }).OrderBy(i => i.dueDate is null).ThenBy(i => i.dueDate).ThenByDescending(i => i.latest.occurredAtMs).ToArray();
        var saved = await ReadHomeRowsAsync(db, tx, $"""
            SELECT e.id,e.subject FROM mail_focus_decisions d JOIN emails e ON e.id=d.key
            WHERE d.kind='saved' AND d.value='yes' AND {ReceivedEmail("e")} ORDER BY d.updated_at DESC;
            """, token, r => new { emailId = r.GetInt64(0), subject = LegacyChineseEncoding.Repair(r.GetString(1)) });
        var hiddenTopics = await ReadHomeRowsAsync(db, tx, """
            SELECT t.key,t.title FROM mail_focus_topics t JOIN mail_focus_decisions d ON d.key=t.key
            WHERE d.kind='topic' AND d.value='hide' ORDER BY t.title;
            """, token, r => new { key = r.GetString(0), title = r.GetString(1) });
        return new { trackedIssues = issues.Where(i => i.enabled && !i.done),
            trackingSuggestions = issues.Where(i => !i.enabled && !i.done),
            trackingHistory = issues.Where(i => i.done), sentTopics = topicRows.Select(t => new {
                t.key, t.title, t.summary, t.lastSentAtMs, t.decision, t.evidenceEmails,
                sentEvidenceEmailIds = t.evidenceEmails.Select(email => email.EmailId)
            }), hiddenTopics, saved, autoTracking };
    }
}
