using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record AiTaskRequest(long[] EmailIds, string? Kind, string? Instructions, Guid? RequestId = null);
internal sealed record AiTaskClaim(string Agent, long? TaskId = null, Guid? WorkBuddyId = null);
internal sealed record AiTaskOutput(string Title, string Format, string Content, string? DraftReference = null);
internal sealed record AiTaskFinish(string Lease, string? Summary, AiTaskOutput[]? Outputs, string? Error);
internal sealed record AiTaskItem(long Id, long[] EmailIds, string Kind, string Instructions, string Status,
    long CreatedAtMs, long? StartedAtMs, long? CompletedAtMs, string? Agent, string? Summary, AiTaskOutput[] Outputs,
    string? Error, Guid? WorkBuddyId, string? Owner, long? DispatchedAtMs, string? DispatchError, long? DispatchUpdatedAtMs);

internal sealed partial class MailStore
{
    private const long AiTaskLeaseMs = 30 * 60 * 1000;

    private static async Task MigrateAiTasksAsync(SqliteConnection connection)
    {
        using var tx = connection.BeginTransaction();
        using var command = HomeCommand(connection, tx, """
            CREATE TABLE IF NOT EXISTS mail_ai_tasks(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                email_ids TEXT NOT NULL,
                kind TEXT NOT NULL CHECK(kind IN ('auto','reply','document')),
                instructions TEXT NOT NULL,
                status TEXT NOT NULL CHECK(status IN ('pending','processing','completed','failed')),
                created_at INTEGER NOT NULL,
                started_at INTEGER,
                finished_at INTEGER,
                agent TEXT,
                lease TEXT,
                lease_until INTEGER,
                summary TEXT,
                outputs TEXT,
                error TEXT);
            CREATE INDEX IF NOT EXISTS ix_mail_ai_tasks_status ON mail_ai_tasks(status,id);
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(23,'mail_ai_tasks',unixepoch('subsec')*1000);
            """);
        await command.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    private static async Task MigrateAiTaskDispatchAsync(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        await EnsureColumnAsync(db, tx, "mail_ai_tasks", "workbuddy_id", "TEXT");
        await EnsureColumnAsync(db, tx, "mail_ai_tasks", "workbuddy_owner", "TEXT");
        await EnsureColumnAsync(db, tx, "mail_ai_tasks", "dispatched_at", "INTEGER");
        await EnsureColumnAsync(db, tx, "mail_ai_tasks", "dispatch_error", "TEXT");
        await EnsureColumnAsync(db, tx, "mail_ai_tasks", "dispatch_updated_at", "INTEGER");
        using var command = HomeCommand(db, tx, """
            CREATE UNIQUE INDEX IF NOT EXISTS ix_mail_ai_tasks_workbuddy ON mail_ai_tasks(workbuddy_id)
                WHERE workbuddy_id IS NOT NULL;
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(36,'mail_ai_workbuddy_dispatch',unixepoch('subsec')*1000);
            """);
        await command.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    public async Task<long> EnqueueAiTaskAsync(AiTaskRequest request, CancellationToken token, bool dispatch = false)
    {
        var instructions = request.Instructions?.Trim() ?? "";
        var kind = request.Kind ?? "auto";
        if (request.EmailIds is not { Length: > 0 and <= 200 } || request.EmailIds.Any(id => id <= 0) ||
            kind is not ("auto" or "reply" or "document") || instructions.Length > 4000 || request.RequestId == Guid.Empty)
            throw new ArgumentException("请关联 1–200 封邮件，处理要求最多 4000 字。");
        var ids = JsonSerializer.Serialize(request.EmailIds.Distinct().Order());
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        var dispatchId = dispatch ? (request.RequestId ?? Guid.NewGuid()).ToString("D") : null;
        using var verify = HomeCommand(db, tx, """
            SELECT COUNT(*) FROM json_each($ids) j WHERE NOT EXISTS(SELECT 1 FROM emails WHERE id=j.value);
            """, ("$ids", ids));
        if ((long)(await verify.ExecuteScalarAsync(token))! != 0)
            throw new ArgumentException("部分关联邮件已不存在，请刷新后重试。");
        using var existing = HomeCommand(db, tx, """
            SELECT id FROM mail_ai_tasks
            WHERE workbuddy_id=$dispatch AND email_ids=$ids AND kind=$kind AND instructions=$text
                OR ($request IS NULL AND email_ids=$ids AND kind=$kind AND instructions=$text
                    AND status IN ('pending','processing') AND ($dispatch IS NOT NULL OR workbuddy_id IS NULL))
            ORDER BY id LIMIT 1;
            """, ("$ids", ids), ("$kind", kind), ("$text", instructions),
            ("$dispatch", dispatchId), ("$request", dispatch ? request.RequestId?.ToString("D") : null));
        if (await existing.ExecuteScalarAsync(token) is long existingId) return existingId;
        if (request.RequestId is not null && dispatch)
        {
            using var conflict = HomeCommand(db, tx, "SELECT id FROM mail_ai_tasks WHERE workbuddy_id=$id;", ("$id", dispatchId));
            if (await conflict.ExecuteScalarAsync(token) is long) throw new ArgumentException("这次提交编号已用于不同的任务内容。");
        }
        using var insert = HomeCommand(db, tx, """
            INSERT INTO mail_ai_tasks(email_ids,kind,instructions,status,created_at,workbuddy_id)
            VALUES($ids,$kind,$text,'pending',$now,$dispatch)
            RETURNING id;
            """, ("$ids", ids), ("$kind", kind), ("$text", instructions), ("$now", now), ("$dispatch", dispatchId));
        var id = (long)(await insert.ExecuteScalarAsync(token))!;
        if (CurrentWorkmate() is { } settings)
            foreach (var email in request.EmailIds.Distinct())
                await RecordWorkmateDecisionAsync(db, tx, settings, "aiTask",
                    email.ToString(System.Globalization.CultureInfo.InvariantCulture), kind, token);
        await tx.CommitAsync(token);
        return id;
    }

    private const string AiTaskColumns = """
        id,email_ids,kind,instructions,
        CASE WHEN workbuddy_id IS NULL AND status='processing' AND lease_until<=$now THEN 'pending' ELSE status END,
        created_at,started_at,finished_at,agent,summary,outputs,error,workbuddy_id,workbuddy_owner,
        dispatched_at,dispatch_error,dispatch_updated_at
        """;

    private static AiTaskItem ReadAiTask(SqliteDataReader r) => new(r.GetInt64(0),
        JsonSerializer.Deserialize<long[]>(r.GetString(1))!, r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5),
        NullableId(r, 6), NullableId(r, 7), NullableText(r, 8), NullableText(r, 9),
        r.IsDBNull(10) ? [] : JsonSerializer.Deserialize<AiTaskOutput[]>(r.GetString(10), FocusJson) ?? [],
        NullableText(r, 11), r.IsDBNull(12) ? null : Guid.Parse(r.GetString(12)), NullableText(r, 13),
        NullableId(r, 14), NullableText(r, 15), NullableId(r, 16));

    internal async Task<List<AiTaskItem>> ReadAiTasksAsync(long? before, CancellationToken token, long? id = null)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        return await ReadHomeRowsAsync(db, tx, $"""
            SELECT {AiTaskColumns} FROM mail_ai_tasks
            WHERE ($before IS NULL OR id<$before) AND ($id IS NULL OR id=$id) ORDER BY id DESC LIMIT 21;
            """, token, ReadAiTask, ("$id", id), ("$before", before), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    }

    internal async Task<AiTaskItem?> BindAiTaskAsync(long id, string? owner, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var command = HomeCommand(db, null, $"""
            UPDATE mail_ai_tasks SET
                workbuddy_id=COALESCE(workbuddy_id,$guid), workbuddy_owner=COALESCE(workbuddy_owner,$owner),
                status=CASE WHEN workbuddy_id IS NULL THEN 'pending' ELSE status END,
                lease=CASE WHEN workbuddy_id IS NULL THEN NULL ELSE lease END,
                lease_until=CASE WHEN workbuddy_id IS NULL THEN NULL ELSE lease_until END
            WHERE id=$id AND (workbuddy_id IS NOT NULL OR status='pending' OR (status='processing' AND lease_until<=$now))
            RETURNING {AiTaskColumns};
            """, ("$guid", Guid.NewGuid().ToString("D")), ("$owner", owner), ("$id", id), ("$now", now));
        using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadAiTask(reader) : null;
    }

    internal async Task RecordAiDispatchAsync(long id, long? submitted, string? error)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync();
        using var command = HomeCommand(db, null, """
            UPDATE mail_ai_tasks SET dispatched_at=COALESCE(dispatched_at,$submitted),dispatch_error=$error,
                dispatch_updated_at=$now WHERE id=$id AND (dispatched_at IS NULL OR $submitted IS NOT NULL);
            """, ("$id", id), ("$submitted", submitted), ("$error", error), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        await command.ExecuteNonQueryAsync();
    }

    public async Task<object?> ClaimAiTaskAsync(AiTaskClaim request, CancellationToken token)
    {
        CheckFocusKey(request.Agent);
        if (request.TaskId is <= 0 || request.WorkBuddyId is not null && request.TaskId is null)
            throw new ArgumentException("请指定有效的任务编号。");
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // The same agent can resume a claim after losing the HTTP response.
        using var command = HomeCommand(db, tx, """
            UPDATE mail_ai_tasks SET
                lease=CASE WHEN status='processing' AND agent=$agent AND lease_until>$now THEN lease ELSE $lease END,
                started_at=CASE WHEN status='processing' AND agent=$agent AND lease_until>$now THEN started_at ELSE $now END,
                status='processing',agent=$agent,lease_until=$until
            WHERE id=COALESCE($id,
                (SELECT id FROM mail_ai_tasks WHERE workbuddy_id IS NULL AND status='processing' AND agent=$agent AND lease_until>$now ORDER BY id LIMIT 1),
                (SELECT id FROM mail_ai_tasks WHERE workbuddy_id IS NULL AND (status='pending' OR (status='processing' AND lease_until<=$now))
                 ORDER BY id LIMIT 1))
              AND workbuddy_id IS $guid AND ($guid IS NULL OR workbuddy_owner IS NOT NULL)
              AND (status='pending' OR (status='processing' AND (agent=$agent OR lease_until<=$now)))
            RETURNING id,email_ids,kind,instructions,lease,lease_until;
            """, ("$agent", request.Agent), ("$now", now), ("$until", now + AiTaskLeaseMs),
            ("$lease", Guid.NewGuid().ToString("N")), ("$id", request.TaskId), ("$guid", request.WorkBuddyId?.ToString("D")));
        object? result;
        using (var r = await command.ExecuteReaderAsync(token))
            result = await r.ReadAsync(token) ? new { id = r.GetInt64(0),
                emailIds = JsonSerializer.Deserialize<long[]>(r.GetString(1)), kind = r.GetString(2),
                instructions = r.GetString(3), lease = r.GetString(4), leaseUntilMs = r.GetInt64(5) } : null;
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<bool> FinishAiTaskAsync(long id, AiTaskFinish finish, CancellationToken token)
    {
        var outputs = finish.Outputs ?? [];
        if (!Guid.TryParseExact(finish.Lease, "N", out _) || finish.Summary is { Length: > 4000 } ||
            finish.Error is { Length: > 4000 } || outputs.Length > 10 || outputs.Any(o => o is null ||
                string.IsNullOrWhiteSpace(o.Title) || o.Title.Length > 200 || o.Format is not ("draft" or "markdown" or "text") ||
                string.IsNullOrWhiteSpace(o.Content) || o.Content.Length > 100000 || o.DraftReference is { Length: > 2000 }) ||
            (string.IsNullOrWhiteSpace(finish.Error) && outputs.Length == 0 && string.IsNullOrWhiteSpace(finish.Summary)))
            throw new ArgumentException("任务结果格式无效。");
        var status = string.IsNullOrWhiteSpace(finish.Error) ? "completed" : "failed";
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var tx = db.BeginTransaction();
        using var binding = HomeCommand(db, tx, "SELECT workbuddy_id FROM mail_ai_tasks WHERE id=$id;", ("$id", id));
        if (await binding.ExecuteScalarAsync(token) is string)
            outputs = outputs.Select(output => output with { DraftReference = null }).ToArray();
        using var command = HomeCommand(db, tx, """
            UPDATE mail_ai_tasks SET
                finished_at=COALESCE(finished_at,$now),status=$status,summary=$summary,outputs=$outputs,error=$error
            WHERE id=$id AND lease=$lease AND (
                (status='processing' AND (lease_until>$now OR workbuddy_id IS NOT NULL)) OR
                (status=$status AND summary IS $summary AND outputs=$outputs AND error IS $error))
            RETURNING id;
            """, ("$id", id), ("$lease", finish.Lease), ("$now", now), ("$status", status),
            ("$summary", finish.Summary), ("$outputs", JsonSerializer.Serialize(outputs, FocusJson)), ("$error", finish.Error));
        var saved = await command.ExecuteScalarAsync(token) is long;
        await tx.CommitAsync(token);
        return saved;
    }

}
