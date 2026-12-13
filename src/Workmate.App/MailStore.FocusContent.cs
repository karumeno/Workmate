using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed partial class MailStore
{
    private static async Task SaveFocusContentAsync(SqliteConnection db, SqliteTransaction tx, FocusUpdate update,
        long cursor, long target, CancellationToken token)
    {
        async Task<int> Execute(string sql, params (string, object?)[] args)
        {
            using var command = HomeCommand(db, tx, sql, args);
            return await command.ExecuteNonQueryAsync(token);
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var emails = update.Emails ?? [];
        var events = update.Events ?? [];
        var tasks = update.Tasks ?? [];
        if (emails.Any(e => e is null) || (update.TopicSummaries ?? []).Any(t => t is null) ||
            (update.Interests ?? []).Any(i => i is null) || (update.Tracking ?? []).Any(t => t is null) ||
            (update.Progress ?? []).Any(p => p is null))
            throw new ArgumentException("整理数组不能包含空条目。");
        ValidateRun(emails.Select(e => new MailHomeEmail(e.EmailId, e.Level, e.GroupTitle, e.Reason)).ToArray(), events, tasks);
        foreach (var item in update.TopicSummaries ?? [])
        {
            CheckFocusKey(item.Key);
            var start = MailHomeEndpoints.Date(item.WindowStart);
            var end = MailHomeEndpoints.Date(item.WindowEnd);
            if (end < start || end.DayNumber - start.DayNumber > 29 || item.SentEvidenceEmailIds is not { Length: <= 200 } ||
                string.IsNullOrWhiteSpace(item.Title) || item.Title.Length > 200 || item.Summary is null || item.Summary.Length > 3000 ||
                (item.SentEvidenceEmailIds.Length > 0) != !string.IsNullOrWhiteSpace(item.Summary))
                throw new ArgumentException("话题窗口、摘要或发件依据无效。");
            await Execute("""
                INSERT INTO mail_focus_topics VALUES($key,$title,$summary,$start,$end,NULL,$now)
                ON CONFLICT(key) DO UPDATE SET title=excluded.title,summary=excluded.summary,window_start=excluded.window_start,
                    window_end=excluded.window_end,updated_at=excluded.updated_at;
                DELETE FROM mail_focus_topic_evidence WHERE key=$key;
                """, ("$key", item.Key), ("$title", item.Title), ("$summary", item.Summary),
                ("$start", item.WindowStart), ("$end", item.WindowEnd), ("$now", now));
            foreach (var id in item.SentEvidenceEmailIds.Distinct())
                if (await Execute($"""
                    INSERT INTO mail_focus_topic_evidence(key,email_id)
                    SELECT $key,e.id FROM emails e WHERE e.id=$id
                        AND COALESCE(e.sent_at_ms,e.received_at_ms)>=$start AND COALESCE(e.sent_at_ms,e.received_at_ms)<$end
                        AND EXISTS (SELECT 1 FROM email_sources WHERE email_id=e.id AND ({SentFolders}));
                    """, ("$key", item.Key), ("$id", id), ("$start", MailHomeEndpoints.DayBounds(start).Start),
                    ("$end", MailHomeEndpoints.DayBounds(end).End)) == 0)
                    throw new ArgumentException($"邮件 {id} 不是窗口内可核实的已发送邮件。");
            await Execute("""
                UPDATE mail_focus_topics SET last_sent=COALESCE(
                    (SELECT MAX(COALESCE(e.sent_at_ms,e.received_at_ms)) FROM mail_focus_topic_evidence b
                     JOIN emails e ON e.id=b.email_id WHERE b.key=$key), last_sent) WHERE key=$key;
                """, ("$key", item.Key));
        }
        foreach (var item in update.Interests ?? [])
        {
            CheckFocusKey(item.Key);
            if (item.DueDate is not null) MailHomeEndpoints.Date(item.DueDate);
            if (item.Status is not ("active" or "completed" or "cancelled") || string.IsNullOrWhiteSpace(item.Title))
                throw new ArgumentException("事项状态或标题无效。");
            await Execute("""
                INSERT INTO mail_focus_issues VALUES($key,$topic,$title,$due,$status,$scope,$json)
                ON CONFLICT(key) DO UPDATE SET topic_key=COALESCE(excluded.topic_key,topic_key),
                    title=excluded.title,due_date=COALESCE(excluded.due_date,due_date),status=excluded.status,
                    scope_known=excluded.scope_known,detail=excluded.detail;
                """, ("$key", item.Key), ("$topic", item.TopicKey), ("$title", item.Title), ("$due", item.DueDate),
                ("$status", item.Status), ("$scope", item.ScopeKnown), ("$json", JsonSerializer.Serialize(item, FocusJson)));
            foreach (var id in item.EvidenceEmailIds ?? [])
                await Execute("""
                    INSERT OR IGNORE INTO mail_focus_issue_evidence(key,email_id) VALUES($key,$email);
                    """, ("$key", item.Key), ("$email", id));
        }
        foreach (var item in update.Tracking ?? [])
        {
            CheckFocusKey(item.Key);
            CheckFocusKey(item.PartyKey);
            CheckFocusKey(item.RequirementKey);
            CheckTrackingState(item.State);
            if (string.IsNullOrWhiteSpace(item.Party) || string.IsNullOrWhiteSpace(item.Expected))
                throw new ArgumentException("缺少追踪对象或所求材料。");
            if (await Execute($"""
                INSERT INTO mail_focus_tracking
                SELECT $key,$issue,$partyKey,$party,$requirement,$expected,$state,$email,$json
                WHERE EXISTS(SELECT 1 FROM email_sources WHERE email_id=$email AND ({SentFolders}))
                    OR ($issue='manual-email-' || $email AND EXISTS(
                        SELECT 1 FROM mail_focus_issue_evidence WHERE key=$issue AND email_id=$email))
                ON CONFLICT(key) DO UPDATE SET party=excluded.party,expected=excluded.expected,state=excluded.state,detail=excluded.detail
                WHERE issue_key=excluded.issue_key AND party_key=excluded.party_key AND requirement_key=excluded.requirement_key;
                """, ("$key", item.Key), ("$issue", item.IssueKey), ("$partyKey", item.PartyKey), ("$party", item.Party),
                ("$requirement", item.RequirementKey), ("$expected", item.Expected), ("$state", item.State),
                ("$email", item.SourceSentEmailId), ("$json", JsonSerializer.Serialize(item, FocusJson))) != 1)
                throw new ArgumentException("追踪条目与原发件或既有标识不匹配。");
        }
        foreach (var item in update.Progress ?? [])
        {
            CheckFocusKey(item.Key);
            CheckTrackingState(item.State);
            if (item.OccurredAtMs is < 0 or > 253402300799999 || string.IsNullOrWhiteSpace(item.Summary))
                throw new ArgumentException("进展时间或摘要无效。");
            await Execute("""
                INSERT INTO mail_focus_progress VALUES($tracking,$key,$time,$state,$summary,$email)
                ON CONFLICT(tracking_key,key) DO UPDATE SET occurred_at=excluded.occurred_at,state=excluded.state,
                    summary=excluded.summary,email_id=excluded.email_id;
                """, ("$tracking", item.TrackingKey), ("$key", item.Key), ("$time", item.OccurredAtMs),
                ("$state", item.State), ("$summary", item.Summary), ("$email", item.EvidenceEmailId));
        }
        foreach (var item in emails)
        {
            var expectedLevel = item.BaseScore switch { 0 or 1 => "weak", 2 => "medium", 3 or 4 => "strong", _ => "" };
            if (item.Level != expectedLevel || string.IsNullOrWhiteSpace(item.Reason) || item.Summary is { Length: > 500 })
                throw new ArgumentException("基础分、分级、理由或摘要无效。摘要最多 500 字。");
            if ((item.ActionTags ?? []).Any(a => a is not ("reply" or "review" or "decide" or "deliver" or
                    "calendar" or "follow_topic" or "save" or "track_for_me")))
                throw new ArgumentException("存在未知的邮件动作。");
            foreach (var key in (item.Topics ?? []).Concat(item.IssueKeys ?? [])) CheckFocusKey(key);
            if (update.Mode == "changes")
            {
                using var revision = HomeCommand(db, tx, """
                    SELECT MAX(seq) FROM mail_home_changes WHERE email_id=$email AND seq>$from AND seq<=$to;
                    """, ("$email", item.EmailId), ("$from", cursor), ("$to", target));
                if (await revision.ExecuteScalarAsync(token) is not long sequence || sequence != item.Revision)
                    throw new FocusConflict("邮件版本与当前变化页不匹配。");
            }
            await Execute("""
                INSERT INTO mail_home_email_analysis(email_id,revision,policy_version,level,base_score,group_title,reason,
                    topics,actions,issues,updated_at,summary)
                VALUES($email,$revision,$policy,$level,$score,$title,$reason,$topics,$actions,$issues,$now,$summary)
                ON CONFLICT(email_id) DO UPDATE SET revision=excluded.revision,policy_version=excluded.policy_version,
                    level=excluded.level,base_score=excluded.base_score,group_title=excluded.group_title,
                    reason=excluded.reason,topics=excluded.topics,actions=excluded.actions,issues=excluded.issues,
                    updated_at=excluded.updated_at,summary=COALESCE(excluded.summary,mail_home_email_analysis.summary)
                WHERE excluded.revision>=revision;
                """, ("$email", item.EmailId), ("$revision", update.Mode == "bootstrap" ? 0 : item.Revision),
                ("$policy", update.PolicyVersion), ("$level", item.Level), ("$score", item.BaseScore),
                ("$title", item.GroupTitle), ("$reason", item.Reason), ("$now", now), ("$summary", item.Summary?.Trim()),
                ("$topics", JsonSerializer.Serialize(item.Topics ?? [], FocusJson)),
                ("$actions", JsonSerializer.Serialize(item.ActionTags ?? [], FocusJson)),
                ("$issues", JsonSerializer.Serialize(item.IssueKeys ?? [], FocusJson)));
        }
        await SaveHomeScheduleAsync(events, tasks, Execute);
    }
}
