using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed partial class MailStore
{
    private static async Task MigrateMailHomeTaskDecisionsAsync(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = HomeCommand(connection, transaction, """
            CREATE TABLE IF NOT EXISTS mail_home_task_decisions(
                task_key TEXT PRIMARY KEY REFERENCES mail_home_tasks(key) ON DELETE CASCADE,
                status TEXT NOT NULL CHECK(status IN ('completed','ignored')),
                decided_at_ms INTEGER NOT NULL);
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(20,'mail_home_task_decisions',unixepoch('subsec')*1000);
            """);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<bool> SaveMailHomeTaskDecisionAsync(MailHomeTaskDecision decision, CancellationToken token)
    {
        using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        using var tx = connection.BeginTransaction();
        var settings = CurrentWorkmate();
        if (!await WriteMailHomeTaskDecisionAsync(connection, tx, decision, token))
        {
            if (settings is null || !await WorkmateSnapshotHasTaskAsync(connection, tx, settings.Scope, decision.Key, token))
                return false;
        }
        await RecordWorkmateDecisionAsync(connection, tx, settings, "task", decision.Key, decision.Status, token);
        await tx.CommitAsync(token);
        return true;
    }

    private static async Task<bool> WriteMailHomeTaskDecisionAsync(SqliteConnection connection, SqliteTransaction tx,
        MailHomeTaskDecision decision, CancellationToken token)
    {
        using var command = HomeCommand(connection, tx, """
            INSERT INTO mail_home_task_decisions(task_key,status,decided_at_ms)
            SELECT key,$status,$now FROM mail_home_tasks WHERE key=$key
            ON CONFLICT(task_key) DO UPDATE SET status=excluded.status,decided_at_ms=excluded.decided_at_ms;
            """, ("$key", decision.Key), ("$status", decision.Status), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        return await command.ExecuteNonQueryAsync(token) > 0;
    }

    private static async Task MigrateMailHomeAsync(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = HomeCommand(connection, transaction, """
            CREATE TABLE IF NOT EXISTS mail_home_runs(
                day TEXT PRIMARY KEY, updated_at_ms INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS mail_home_emails(
                day TEXT NOT NULL REFERENCES mail_home_runs(day) ON DELETE CASCADE,
                email_id INTEGER NOT NULL REFERENCES emails(id) ON DELETE CASCADE,
                level TEXT NOT NULL CHECK(level IN ('strong','medium','weak')),
                group_title TEXT NOT NULL, reason TEXT, position INTEGER NOT NULL,
                PRIMARY KEY(day,email_id));
            CREATE INDEX IF NOT EXISTS ix_mail_home_email_id ON mail_home_emails(email_id);
            CREATE TABLE IF NOT EXISTS mail_home_events(
                key TEXT PRIMARY KEY, day TEXT NOT NULL, title TEXT NOT NULL,
                start_time TEXT, end_time TEXT,
                source_email_id INTEGER REFERENCES emails(id) ON DELETE SET NULL);
            CREATE INDEX IF NOT EXISTS ix_mail_home_event_day ON mail_home_events(day,start_time);
            CREATE INDEX IF NOT EXISTS ix_mail_home_event_source ON mail_home_events(source_email_id);
            CREATE TABLE IF NOT EXISTS mail_home_tasks(
                key TEXT PRIMARY KEY, title TEXT NOT NULL, due_date TEXT,
                source_email_id INTEGER REFERENCES emails(id) ON DELETE SET NULL,
                status TEXT NOT NULL CHECK(status IN ('pending','completed','cancelled')));
            CREATE INDEX IF NOT EXISTS ix_mail_home_task_due ON mail_home_tasks(status,due_date);
            CREATE INDEX IF NOT EXISTS ix_mail_home_task_source ON mail_home_tasks(source_email_id);
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(18,'mail_home',unixepoch('subsec')*1000);
            """);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<object> ReadMailHomeInputAsync(DateOnly day, long afterId, int limit, CancellationToken token)
    {
        var (start, end) = MailHomeEndpoints.DayBounds(day);
        using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        RegisterFolderClassifier(connection);
        using var command = HomeCommand(connection, null, $"""
            SELECT e.id,e.subject,e.from_name,e.from_address,e.to_recipients,e.cc_recipients,
                   e.received_at_ms,substr(COALESCE(NULLIF(e.body_clean,''),e.body_text,''),1,4000),
                   e.attachment_count,
                   (SELECT group_concat(DISTINCT folder_name) FROM email_sources WHERE email_id=e.id),
                   (SELECT group_concat(DISTINCT account_key) FROM email_sources WHERE email_id=e.id)
            FROM emails e
            WHERE e.received_at_ms >= $start AND e.received_at_ms < $end AND e.id > $after
                AND {ReceivedEmail("e")}
            ORDER BY e.id LIMIT $limit
            """, ("$start", start), ("$end", end), ("$after", afterId), ("$limit", limit + 1));
        var items = new List<object>(limit);
        long? nextAfterId = null;
        long last = afterId;
        using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            if (items.Count == limit) { nextAfterId = last; break; }
            last = reader.GetInt64(0);
            items.Add(new { id = last, subject = LegacyChineseEncoding.Repair(reader.GetString(1)), fromName = NullableText(reader, 2),
                fromAddress = NullableText(reader, 3), to = NullableText(reader, 4), cc = NullableText(reader, 5),
                receivedAtMs = reader.GetInt64(6), bodyExcerpt = reader.GetString(7), attachmentCount = reader.GetInt64(8),
                folders = NullableText(reader, 9), accountKeys = NullableText(reader, 10) });
        }
        return new { date = MailHomeEndpoints.Iso(day), timeZone = TimeZoneInfo.Local.Id, items, nextAfterId };
    }

    public async Task<object> ReadMailHomeAsync(DateOnly day, DateOnly month, DateOnly today, CancellationToken token,
        (long Start, long End)? range = null, bool workmateExport = false, string? rangeName = null,
        bool defaultDay = false, bool defaultMonth = false, MailHomeTiming? timing = null)
    {
        using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        RegisterFolderClassifier(connection);
        using var transaction = connection.BeginTransaction(deferred: true);
        var settings = workmateExport ? null : CurrentWorkmate(requireEnabled: false);
        var workmate = settings is not null && settings.SyncMode != "off"
            ? await ReadWorkmateStateAsync(connection, transaction, settings.Scope, token) : null;
        timing?.Mark("setup");
        if (settings is not null && workmate is not null)
        {
            var (snapshot, author) = await ReadPeerHomeAsync(connection, transaction, settings, workmate, token);
            timing?.Mark("peer_merge");
            if (snapshot is not null)
                return await ReadSyncedWorkmateHomeAsync(connection, transaction, settings, snapshot, author,
                    day, month, range, rangeName, defaultDay, defaultMonth, token, timing);
        }
        var date = MailHomeEndpoints.Iso(day);
        var firstDay = range is { } window ? MailHomeEndpoints.Iso(DateOnly.FromDateTime(
            DateTimeOffset.FromUnixTimeMilliseconds(window.Start).LocalDateTime)) : date;
        var lastDay = range is { } period ? MailHomeEndpoints.Iso(DateOnly.FromDateTime(
            DateTimeOffset.FromUnixTimeMilliseconds(period.End - 1).LocalDateTime)) : date;
        using var run = HomeCommand(connection, transaction, """
            SELECT MAX(value) FROM (
                SELECT MAX(updated_at_ms) AS value FROM mail_home_runs WHERE day BETWEEN $first AND $last
                UNION ALL SELECT MAX(a.updated_at) FROM mail_home_email_analysis a JOIN emails e ON e.id=a.email_id
                    WHERE e.received_at_ms >= $start AND e.received_at_ms < $end);
            """, ("$first", firstDay), ("$last", lastDay),
            ("$start", range?.Start ?? MailHomeEndpoints.DayBounds(day).Start),
            ("$end", range?.End ?? MailHomeEndpoints.DayBounds(day).End));
        var updatedAtMs = await run.ExecuteScalarAsync(token) is long updated ? (long?)updated : null;
        timing?.Mark("local_revision");
        // Drive the correlated ranking query from recent feedback, not from the entire mailbox.
        var emails = await ReadHomeRowsAsync(connection, transaction, $"""
            WITH classified AS MATERIALIZED (
                SELECT e.id,a.level,a.group_title,a.reason,a.base_score,
                    COALESCE(NULLIF({EffectiveTopicIds("a.email_id")},'[]'),json_array(a.group_title)) AS topics,
                    a.actions,a.issues,NULL AS position,a.updated_at,NULL AS legacy_day,a.summary AS agent_summary
                FROM mail_home_email_analysis a JOIN emails e ON e.id=a.email_id
                WHERE e.received_at_ms >= $start AND e.received_at_ms < $end AND {ReceivedEmail("e")}
                UNION ALL
                SELECT m.email_id,m.level,m.group_title,m.reason,NULL,COALESCE(NULLIF({EffectiveTopicIds("m.email_id")},'[]'),json_array(m.group_title)),NULL,NULL,m.position,NULL,m.day,m.summary
                FROM mail_home_emails m JOIN emails e ON e.id=m.email_id
                WHERE m.day BETWEEN $first AND $last AND e.received_at_ms >= $start AND e.received_at_ms < $end
                    AND {ReceivedEmail("e")}
                    AND NOT EXISTS(SELECT 1 FROM mail_home_email_analysis a WHERE a.email_id=m.email_id)
            ), scored AS (
                SELECT c.*, e.subject,e.from_name,e.from_address,e.received_at_ms,
                    NULLIF(c.agent_summary,'') AS summary,
                    COALESCE(NULLIF(d.value,'default'),c.level) AS display_level,
                    NULLIF(d.value,'default') AS manual_level,
                    COALESCE(s.value='yes',0) AS saved,({ReadEmail("e")}) AS processed,
                    COALESCE((SELECT MAX(CASE t.value WHEN 'follow' THEN .5 ELSE 0 END)
                        FROM json_each(c.topics) j LEFT JOIN mail_focus_decisions t ON t.kind='topic' AND t.key=j.value),0)
                    - COALESCE((SELECT MAX(CASE t.value WHEN 'lower' THEN .3 ELSE 0 END)
                        FROM json_each(c.topics) j LEFT JOIN mail_focus_decisions t ON t.kind='topic' AND t.key=j.value),0)
                    + .15 * EXISTS(SELECT 1 FROM mail_focus_decisions f JOIN mail_home_email_analysis b ON b.email_id=f.key
                        WHERE f.kind='saved' AND f.value='yes' AND EXISTS(
                            SELECT 1 FROM json_each(c.topics) x JOIN json_each(b.topics) y ON x.value=y.value))
                    + MIN(.20, COALESCE((SELECT SUM(.05 * pow(.5,MAX(0,$now-f.opened_at)/2592000000.0)
                        * CASE WHEN e.from_address IS NOT NULL AND lower(e.from_address)=lower(peer.from_address)
                               THEN 1 ELSE .5 END)
                        FROM mail_home_feedback f
                        CROSS JOIN mail_home_email_analysis b ON b.email_id=f.email_id
                        CROSS JOIN emails peer ON peer.id=f.email_id
                        WHERE f.opened_at>=$recent AND EXISTS(
                            SELECT 1 FROM json_each(c.topics) x JOIN json_each(b.topics) y ON x.value=y.value)),0)) AS weight
                FROM classified c JOIN emails e ON e.id=c.id
                LEFT JOIN mail_focus_decisions d ON d.kind='level' AND d.key=CAST(c.id AS TEXT)
                LEFT JOIN mail_focus_decisions s ON s.kind='saved' AND s.key=CAST(c.id AS TEXT)
            )
            SELECT id,display_level,group_title,reason,subject,from_name,from_address,received_at_ms,
                base_score,topics,actions,issues,saved,base_score+MAX(-.75,MIN(.75,weight)),level,manual_level,processed,summary,updated_at
            FROM scored ORDER BY base_score+MAX(-.75,MIN(.75,weight)) DESC,
                legacy_day DESC,
                position,received_at_ms DESC,id;
            """, token, r => new { emailId = r.GetInt64(0), level = r.GetString(1), groupTitle = r.GetString(2),
                reason = NullableText(r, 3), subject = LegacyChineseEncoding.Repair(r.GetString(4)), fromName = NullableText(r, 5),
                fromAddress = NullableText(r, 6), receivedAtMs = r.GetInt64(7), baseScore = NullableId(r, 8),
                topics = FocusStrings(r, 9), actionTags = FocusStrings(r, 10), issueKeys = FocusStrings(r, 11),
                saved = r.GetBoolean(12), displayScore = r.IsDBNull(13) ? (double?)null : r.GetDouble(13),
                agentLevel = r.GetString(14), manualLevel = NullableText(r, 15), processed = r.GetBoolean(16),
                summary = NullableText(r, 17), analysisUpdatedAtMs = NullableId(r, 18), receivedMail = true },
            ("$first", firstDay), ("$last", lastDay), ("$start", range?.Start ?? MailHomeEndpoints.DayBounds(day).Start),
            ("$end", range?.End ?? MailHomeEndpoints.DayBounds(day).End),
            ("$now", workmateExport ? MailHomeEndpoints.DayBounds(today).Start : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ("$recent", DateTimeOffset.UtcNow.AddDays(-365).ToUnixTimeMilliseconds()));
        timing?.Mark("local_emails");
        var events = await ReadHomeRowsAsync(connection, transaction, """
            SELECT day,title,start_time,end_time,source_email_id,key FROM mail_home_events
            WHERE $export OR (day >= $first AND day < $end) ORDER BY day,start_time IS NULL,start_time,key
            """, token, r => new { date = r.GetString(0), title = r.GetString(1), startTime = NullableText(r, 2),
                endTime = NullableText(r, 3), sourceEmailId = NullableId(r, 4), key = r.GetString(5) },
            ("$first", MailHomeEndpoints.Iso(month)), ("$end", MailHomeEndpoints.Iso(month.AddMonths(1))), ("$export", workmateExport));
        var tasks = await ReadHomeRowsAsync(connection, transaction, """
            SELECT key,title,due_date,source_email_id FROM mail_home_tasks t
            WHERE status='pending' AND NOT EXISTS (SELECT 1 FROM mail_home_task_decisions d WHERE d.task_key=t.key)
            ORDER BY due_date IS NULL,due_date,key
            """, token, r => new { key = r.GetString(0), title = r.GetString(1), dueDate = NullableText(r, 2), sourceEmailId = NullableId(r, 3) });
        timing?.Mark("local_calendar");
        var focus = await ReadHomeFocusAsync(connection, transaction, today, token);
        timing?.Mark("local_focus");
        return new { date, today = MailHomeEndpoints.Iso(today), timeZone = TimeZoneInfo.Local.Id, updatedAtMs, emails, events, tasks, focus,
            consumer = workmateExport ? null : WorkmateEnrollment.ResolveConsumer(settings?.Consumer ?? workmate?.Authority?.Consumer),
            workmateEnabled = settings is not null && settings.SyncMode != "off" };
    }

    public async Task<object> SaveMailHomeAsync(MailHomeRun run, CancellationToken token)
    {
        var day = MailHomeEndpoints.Date(run.Date);
        var date = MailHomeEndpoints.Iso(day);
        var (start, end) = MailHomeEndpoints.DayBounds(day);
        var emails = run.Emails ?? throw new ArgumentException("缺少 emails 数组。");
        var events = run.Events ?? [];
        var tasks = run.Tasks ?? [];
        ValidateRun(emails, events, tasks);

        using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        using (var pragma = HomeCommand(connection, null, "PRAGMA foreign_keys=ON;"))
            await pragma.ExecuteNonQueryAsync(token);
        using var transaction = connection.BeginTransaction();
        async Task<int> Execute(string sql, params (string, object?)[] args)
        {
            using var command = HomeCommand(connection, transaction, sql, args);
            return await command.ExecuteNonQueryAsync(token);
        }
        var updated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (run.PolicyVersion is long policyVersion)
        {
            using var policy = HomeCommand(connection, transaction,
                "SELECT 1 FROM mail_agent_policy_versions WHERE policy_version=$version;", ("$version", policyVersion));
            if (await policy.ExecuteScalarAsync(token) is null)
                throw new ArgumentException("未知的邮件整理规则版本，请重新读取规则。");
        }
        await Execute("""
            INSERT INTO mail_home_runs(day,updated_at_ms,policy_version) VALUES($day,$now,$policy)
            ON CONFLICT(day) DO UPDATE SET updated_at_ms=excluded.updated_at_ms,policy_version=excluded.policy_version;
            DELETE FROM mail_home_emails WHERE day=$day;
            """, ("$day", date), ("$now", updated), ("$policy", run.PolicyVersion));
        for (var position = 0; position < emails.Length; position++)
        {
            var item = emails[position];
            if (await Execute("""
                INSERT INTO mail_home_emails(day,email_id,level,group_title,reason,position,summary)
                SELECT $day,id,$level,$group,$reason,$position,$summary FROM emails
                WHERE id=$id AND received_at_ms >= $start AND received_at_ms < $end
                """, ("$day", date), ("$id", item.EmailId), ("$level", item.Level), ("$group", item.GroupTitle.Trim()),
                ("$reason", item.Reason?.Trim()), ("$position", position), ("$start", start), ("$end", end),
                ("$summary", item.Summary?.Trim())) == 0)
                throw new ArgumentException($"邮件 {item.EmailId} 不存在或不属于 {date}。");
        }
        await SaveHomeScheduleAsync(events, tasks, Execute);
        await transaction.CommitAsync(token);
        return new { date, updatedAtMs = updated, emails = emails.Length, events = events.Length, tasks = tasks.Length };
    }

    private static async Task SaveHomeScheduleAsync(MailHomeEvent[] events, MailHomeTask[] tasks,
        Func<string, (string, object?)[], Task<int>> execute)
    {
        foreach (var item in events)
        {
            if (item.Status == "cancelled")
                await execute("""
                    DELETE FROM mail_home_events WHERE key=$key;
                    INSERT OR REPLACE INTO workmate_sync_revisions(kind,target,changed_at)
                    SELECT 'event',$key,CAST(unixepoch('subsec')*1000 AS INTEGER) WHERE EXISTS(SELECT 1 FROM workmate_sync_handoff)
                    """, [("$key", item.Key)]);
            else
                await execute("""
                    INSERT INTO mail_home_events(key,day,title,start_time,end_time,source_email_id)
                    VALUES($key,$day,$title,$start,$end,$source)
                    ON CONFLICT(key) DO UPDATE SET day=excluded.day,title=excluded.title,start_time=excluded.start_time,
                        end_time=excluded.end_time,source_email_id=COALESCE(excluded.source_email_id,mail_home_events.source_email_id)
                    """, [("$key", item.Key), ("$day", item.Date), ("$title", item.Title.Trim()),
                    ("$start", item.StartTime), ("$end", item.EndTime), ("$source", item.SourceEmailId)]);
        }
        foreach (var item in tasks)
            await execute("""
                INSERT INTO mail_home_tasks(key,title,due_date,source_email_id,status)
                VALUES($key,$title,$due,$source,COALESCE($status,'pending'))
                ON CONFLICT(key) DO UPDATE SET title=excluded.title,due_date=excluded.due_date,
                    source_email_id=COALESCE(excluded.source_email_id,mail_home_tasks.source_email_id),
                    status=COALESCE($status,mail_home_tasks.status)
                """, [("$key", item.Key), ("$title", item.Title.Trim()), ("$due", item.DueDate),
                ("$source", item.SourceEmailId), ("$status", item.Status)]);
    }

    private static void ValidateRun(MailHomeEmail[] emails, MailHomeEvent[] events, MailHomeTask[] tasks)
    {
        static bool Text(string? value, int length) => !string.IsNullOrWhiteSpace(value) && value.Length <= length;
        static bool Key(string? value) => Text(value, 160) && value == value!.Trim();
        static bool Clock(string value) => TimeOnly.TryParseExact(value, "HH:mm",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
        if (emails.Length > 5000 || events.Length > 500 || tasks.Length > 500)
            throw new ArgumentException("每次最多提交 5000 封邮件、500 项日程和 500 项任务。");
        var ids = new HashSet<long>();
        foreach (var item in emails)
            if (item is null || item.EmailId <= 0 || !ids.Add(item.EmailId)
                || item.Level is not ("strong" or "medium" or "weak")
                || !Text(item.GroupTitle, 200) || item.Reason is { Length: > 1000 } || item.Summary is { Length: > 500 })
                throw new ArgumentException("邮件分类字段无效或存在重复邮件 ID。");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in events)
        {
            if (item is null || !Key(item.Key) || !keys.Add(item.Key)
                || item.Status is not (null or "scheduled" or "cancelled"))
                throw new ArgumentException("日程字段无效或存在重复 key。");
            if (item.Status == "cancelled") continue;
            MailHomeEndpoints.Date(item.Date);
            if (!Text(item.Title, 200) || item.SourceEmailId is <= 0
                || (item.StartTime is not null && !Clock(item.StartTime))
                || (item.EndTime is not null && (!Clock(item.EndTime) || item.StartTime is null ||
                    string.CompareOrdinal(item.StartTime, item.EndTime) >= 0)))
                throw new ArgumentException("日程标题、来源或时间无效。");
        }
        keys.Clear();
        foreach (var item in tasks)
        {
            if (item is null || !Key(item.Key) || !keys.Add(item.Key) || !Text(item.Title, 200)
                || item.SourceEmailId is <= 0 || item.Status is not (null or "pending" or "completed" or "cancelled"))
                throw new ArgumentException("任务字段无效或存在重复 key。");
            if (item.DueDate is not null) MailHomeEndpoints.Date(item.DueDate);
        }
    }

    private static async Task<List<T>> ReadHomeRowsAsync<T>(SqliteConnection connection, SqliteTransaction transaction,
        string sql, CancellationToken token, Func<SqliteDataReader, T> map, params (string, object?)[] args)
    {
        using var command = HomeCommand(connection, transaction, sql, args);
        using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<T>();
        while (await reader.ReadAsync(token)) rows.Add(map(reader));
        return rows;
    }

    private static SqliteCommand HomeCommand(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object? Value)[] args)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static string? NullableText(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    private static long? NullableId(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt64(index);
}
