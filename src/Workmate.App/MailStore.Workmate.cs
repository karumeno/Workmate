using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record WorkmateState(string? Folder, uint Validity, uint Uid, WorkmateAuthority? Authority,
    WorkmateProjection? Projection, string? LastPublished, long? ProjectionAppliedAt = null);

internal sealed partial class MailStore
{
    internal WorkmateEnrollment? CurrentWorkmate(bool requireEnabled = true)
    {
        var settings = new WorkmateSettings(paths).Load();
        if (settings is null || requireEnabled && settings.SyncMode == "off") return null;
        var profile = new ProtectedProfileStore(paths).Load();
        if (settings.SyncMode == "cloud")
            return settings.CloudMailbox is not null &&
                string.Equals(settings.CloudMailbox.Trim(), profile?.EmailAddress.Trim(), StringComparison.OrdinalIgnoreCase) ? settings : null;
        return profile is not null && profile.ServerType.Equals("IMAP", StringComparison.OrdinalIgnoreCase) &&
            WorkmateEnrollment.ForAccount(profile) == settings.Account ? settings : null;
    }

    private static async Task MigrateWorkmateAsync(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        await EnsureColumnAsync(db, tx, "mail_home_email_analysis", "summary", "TEXT");
        await EnsureColumnAsync(db, tx, "mail_home_emails", "summary", "TEXT");
        using var cmd = HomeCommand(db, tx, """
            CREATE TABLE IF NOT EXISTS workmate_sync_state(
                scope TEXT PRIMARY KEY, folder TEXT, validity INTEGER NOT NULL DEFAULT 0, uid INTEGER NOT NULL DEFAULT 0,
                authority TEXT, projection TEXT, last_published TEXT);
            CREATE TABLE IF NOT EXISTS workmate_sync_decisions(
                scope TEXT NOT NULL, kind TEXT NOT NULL, target TEXT NOT NULL, value TEXT NOT NULL,
                clock INTEGER NOT NULL, device TEXT NOT NULL, mail TEXT, applied INTEGER NOT NULL,
                PRIMARY KEY(scope,kind,target));
            CREATE TABLE IF NOT EXISTS workmate_sync_handoff(
                scope TEXT PRIMARY KEY, term INTEGER NOT NULL, since INTEGER NOT NULL, projection TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS workmate_sync_revisions(
                kind TEXT NOT NULL, target TEXT NOT NULL, changed_at INTEGER NOT NULL, PRIMARY KEY(kind,target));
            CREATE INDEX IF NOT EXISTS ix_workmate_sync_unapplied ON workmate_sync_decisions(scope,applied);
            CREATE INDEX IF NOT EXISTS ix_workmate_mail_body_hash ON emails(body_sha256);
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(26,'workmate_mailbox_sync',unixepoch('subsec')*1000);
            """);
        await cmd.ExecuteNonQueryAsync();
        // Only a successor needs to distinguish newly authored rows from its pre-existing local data.
        foreach (var (table, kind, expression) in new[]
        {
            ("mail_home_email_analysis", "mail", "ROW.email_id"),
            ("mail_home_runs", "day", "ROW.day"),
            ("mail_home_events", "event", "ROW.key"),
            ("mail_home_tasks", "task", "ROW.key"),
            ("mail_focus_topics", "topic", "ROW.key"),
            ("mail_focus_issues", "issue", "ROW.key"),
            ("mail_focus_tracking", "issue", "ROW.issue_key"),
            ("mail_focus_progress", "issue", "(SELECT issue_key FROM mail_focus_tracking WHERE key=ROW.tracking_key)")
        })
        {
            foreach (var action in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var row = action == "DELETE" ? "OLD" : "NEW";
                var target = expression.Replace("ROW.", row + ".", StringComparison.Ordinal);
                var condition = table == "mail_focus_topics" ? $" AND {row}.updated_at>0" : "";
                using var trigger = HomeCommand(db, tx, $"""
                    CREATE TRIGGER IF NOT EXISTS workmate_{table}_{action} AFTER {action} ON {table}
                    WHEN EXISTS(SELECT 1 FROM workmate_sync_handoff){condition}
                    BEGIN
                        INSERT OR REPLACE INTO workmate_sync_revisions(kind,target,changed_at)
                        SELECT '{kind}',CAST({target} AS TEXT),CAST(unixepoch('subsec')*1000 AS INTEGER)
                        WHERE {target} IS NOT NULL;
                    END;
                    """);
                await trigger.ExecuteNonQueryAsync();
            }
        }
        await tx.CommitAsync();
    }

    internal async Task<WorkmateState> ReadWorkmateStateAsync(string scope, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        return await ReadWorkmateStateAsync(db, tx, scope, token);
    }

    private static async Task<WorkmateState> ReadWorkmateStateAsync(SqliteConnection db, SqliteTransaction tx,
        string scope, CancellationToken token)
    {
        using var cmd = HomeCommand(db, tx,
            "SELECT folder,validity,uid,authority,projection,last_published,projection_applied_at FROM workmate_sync_state WHERE scope=$scope;",
            ("$scope", scope));
        using var row = await cmd.ExecuteReaderAsync(token);
        return await row.ReadAsync(token)
            ? new(NullableText(row, 0), (uint)row.GetInt64(1), (uint)row.GetInt64(2), ReadWorkmateJson<WorkmateAuthority>(row, 3),
                ReadWorkmateJson<WorkmateProjection>(row, 4), NullableText(row, 5), NullableId(row, 6))
            : new(null, 0, 0, null, null, null);
    }

    private static T? ReadWorkmateJson<T>(SqliteDataReader row, int column) where T : class =>
        row.IsDBNull(column) ? null : JsonSerializer.Deserialize<T>(row.GetString(column), WorkmatePackage.Json);

    internal async Task ClaimWorkmatePublisherAsync(WorkmateEnrollment settings, string consumer, CancellationToken token)
    {
        CheckFocusKey(consumer);
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        var state = await ReadWorkmateStateAsync(db, tx, settings.Scope, token);
        var authority = new WorkmateAuthority(checked((state.Authority?.Term ?? 0) + 1), settings.Device, consumer);
        if (state.Authority?.Device == settings.Device && state.Authority.Consumer == consumer) return;
        // Retain the last view until a new publisher has a snapshot ready.
        using var cmd = HomeCommand(db, tx, """
            INSERT INTO workmate_sync_state(scope,authority) VALUES($scope,$authority)
            ON CONFLICT(scope) DO UPDATE SET authority=excluded.authority,last_published=NULL;
            """, ("$scope", settings.Scope), ("$authority", SerializeWorkmate(authority)));
        await cmd.ExecuteNonQueryAsync(token);
        if (state.Projection is not null && state.Authority?.Device != settings.Device)
        {
            using var inherit = HomeCommand(db, tx, """
                INSERT INTO workmate_sync_handoff(scope,term,since,projection)
                VALUES($scope,$term,CAST(unixepoch('subsec')*1000 AS INTEGER),$projection)
                ON CONFLICT(scope) DO UPDATE SET term=excluded.term,since=excluded.since,projection=excluded.projection;
                """, ("$scope", settings.Scope), ("$term", authority.Term),
                ("$projection", SerializeWorkmate(state.Projection)));
            await inherit.ExecuteNonQueryAsync(token);
        }
        else if (state.Authority?.Device == settings.Device)
        {
            using var keep = HomeCommand(db, tx, "UPDATE workmate_sync_handoff SET term=$term WHERE scope=$scope;",
                ("$term", authority.Term), ("$scope", settings.Scope));
            await keep.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
    }

    internal async Task MergeWorkmatePacketAsync(WorkmateEnrollment settings, string folder, uint validity, uint uid,
        WorkmatePacket? packet, CancellationToken token, DateTimeOffset? storedAt = null)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        var state = await ReadWorkmateStateAsync(db, tx, settings.Scope, token);
        if (state.Folder == folder && state.Validity == validity && uid <= state.Uid) return;
        var authority = state.Authority;
        var projection = state.Projection;
        if (packet?.Version == WorkmatePackage.PeerVersion)
            await MergePeerProjectionAsync(db, tx, packet, token);
        else if (packet?.Authority is { } incoming)
        {
            var order = CompareWorkmateAuthority(incoming, authority);
            // Only the device named in a claim may introduce that authority.
            if (order > 0 && incoming.Device == packet.Device) authority = incoming;
            if (incoming == authority && incoming.Device == packet.Device && packet.Projection is { } received &&
                (projection is null || projection.Term != received.Term || projection.Device != received.Device ||
                    projection.Sequence < received.Sequence))
                projection = received;
        }
        if (packet is not null)
        {
            foreach (var decision in packet.Decisions)
                if (ValidWorkmateDecision(decision, packet.Device))
                {
                    await RememberWorkmateOperationAsync(db, tx, settings.Scope, decision, token);
                    if (decision.Kind is not ("open" or "aiTask"))
                        await UpsertWorkmateDecisionAsync(db, tx, settings.Scope, decision, false, token);
                }
            if (storedAt.HasValue)
                await SaveWorkmateRetentionAsync(db, tx, settings.Scope, folder, validity, uid, storedAt.Value, packet, token);
        }
        var incomingProjection = ReferenceEquals(projection, state.Projection) ? null : projection;
        using var write = HomeCommand(db, tx, """
            INSERT INTO workmate_sync_state(scope,folder,validity,uid,authority,projection,projection_applied_at)
            VALUES($scope,$folder,$validity,$uid,$authority,$projection,$applied)
            ON CONFLICT(scope) DO UPDATE SET folder=excluded.folder,validity=excluded.validity,uid=excluded.uid,
                authority=excluded.authority,projection=COALESCE(excluded.projection,workmate_sync_state.projection),
                projection_applied_at=COALESCE(excluded.projection_applied_at,workmate_sync_state.projection_applied_at);
            """, ("$scope", settings.Scope), ("$folder", folder), ("$validity", (long)validity), ("$uid", (long)uid),
            ("$authority", authority is null ? null : SerializeWorkmate(authority)),
            ("$projection", incomingProjection is null ? null : SerializeWorkmate(incomingProjection)),
            ("$applied", incomingProjection is null ? null : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        await write.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
    }

    internal static int CompareWorkmateAuthority(WorkmateAuthority incoming, WorkmateAuthority? current)
    {
        if (current is null) return 1;
        var term = incoming.Term.CompareTo(current.Term);
        return term == 0 ? StringComparer.Ordinal.Compare(incoming.Device, current.Device) : term;
    }

    internal async Task SavePublishedWorkmateAsync(WorkmateEnrollment settings, WorkmatePacket packet,
        string digest, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        var state = await ReadWorkmateStateAsync(db, tx, settings.Scope, token);
        if (packet.Authority != state.Authority) return;
        using var command = HomeCommand(db, tx, """
            INSERT INTO workmate_sync_state(scope,last_published,projection,projection_applied_at) VALUES($scope,$digest,$projection,$applied)
            ON CONFLICT(scope) DO UPDATE SET last_published=excluded.last_published,
                projection=COALESCE(excluded.projection,workmate_sync_state.projection),
                projection_applied_at=COALESCE(excluded.projection_applied_at,workmate_sync_state.projection_applied_at);
            """, ("$scope", settings.Scope), ("$digest", digest),
            ("$projection", packet.Projection is null ? null : SerializeWorkmate(packet.Projection)),
            ("$applied", packet.Projection is null ? null : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        await command.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
    }

    private static string SerializeWorkmate<T>(T value) => JsonSerializer.Serialize(value, WorkmatePackage.Json);

    internal static string WorkmateMailKey(WorkmateMailRef mail) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            mail.MessageId is { Length: > 0 } message ? "id:" + message : "body:" + mail.BodyHash)));

    private static async Task<WorkmateMailRef?> ReadWorkmateMailRefAsync(SqliteConnection db, SqliteTransaction tx,
        long id, CancellationToken token)
    {
        using var cmd = HomeCommand(db, tx, "SELECT message_id,body_sha256,received_at_ms FROM emails WHERE id=$id;", ("$id", id));
        using var row = await cmd.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? new(NullableText(row, 0), row.GetString(1), row.GetInt64(2)) : null;
    }

    private static async Task<long?> MatchWorkmateMailAsync(SqliteConnection db, SqliteTransaction tx,
        WorkmateMailRef mail, CancellationToken token)
    {
        // A unique Message-ID can still match when different importers normalized the body differently.
        var matches = await ReadHomeRowsAsync(db, tx, """
            SELECT id,body_sha256 FROM emails WHERE message_id=$message LIMIT 16;
            """, token, row => (Id: row.GetInt64(0), Hash: row.GetString(1)), ("$message", mail.MessageId));
        if (matches.Count == 1) return matches[0].Id;
        if (matches.Count > 1)
        {
            var exact = matches.Where(item => item.Hash == mail.BodyHash).ToArray();
            return matches.Count < 16 && exact.Length == 1 ? exact[0].Id : null;
        }
        var byBody = await ReadHomeRowsAsync(db, tx, """
            SELECT id FROM emails WHERE body_sha256=$hash AND (message_id IS NULL OR $message IS NULL)
                AND received_at_ms BETWEEN $received - 1000 AND $received + 1000 LIMIT 2;
            """, token, row => row.GetInt64(0), ("$hash", mail.BodyHash), ("$message", mail.MessageId),
            ("$received", mail.ReceivedAt));
        return byBody.Count == 1 ? byBody[0] : null;
    }

    private async Task RecordWorkmateDecisionAsync(SqliteConnection db, SqliteTransaction tx, WorkmateEnrollment? settings,
        string kind, string target, string value, CancellationToken token)
    {
        if (settings is null || kind == "reset") return;
        WorkmateMailRef? mail = null;
        if (kind == "trackEmail" || (kind == "track" && target.StartsWith("manual-email-", StringComparison.Ordinal)) ||
            kind is "level" or "saved" or "processed" or "open" or "aiTask")
        {
            if (kind == "trackEmail") kind = "track";
            else if (kind == "track") target = target["manual-email-".Length..];
            if (!long.TryParse(target, out var id)) return;
            mail = await ReadWorkmateMailRefAsync(db, tx, id, token);
            if (mail is null) return;
            target = WorkmateMailKey(mail);
        }
        using var cmd = HomeCommand(db, tx, """
            SELECT MAX($now, COALESCE((SELECT MAX(clock) FROM workmate_sync_decisions WHERE scope=$scope),0)+1,
                COALESCE((SELECT MAX(clock) FROM workmate_sync_operations WHERE scope=$scope),0)+1);
            """, ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000), ("$scope", settings.Scope));
        var clock = Convert.ToInt64(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
        var operation = new WorkmateDecision(kind, target, value, clock, settings.Device, mail);
        await RememberWorkmateOperationAsync(db, tx, settings.Scope, operation, token);
        if (kind is not ("open" or "aiTask")) await UpsertWorkmateDecisionAsync(db, tx, settings.Scope, operation, true, token);
    }

    private static bool ValidWorkmateDecision(WorkmateDecision decision, string device) =>
        decision is not null && decision.Device == device && decision.Clock is > 0 and < long.MaxValue &&
        decision.Target is { Length: > 0 and <= 200 } &&
        (decision.Mail is null || (decision.Mail.BodyHash is { Length: > 0 and <= 128 } &&
            decision.Mail.MessageId is not { Length: > 2000 } && WorkmateMailKey(decision.Mail) == decision.Target)) &&
        (decision.Kind switch
        {
            "level" => decision.Mail is not null && decision.Value is "strong" or "medium" or "weak" or "default",
            "saved" => decision.Mail is not null && decision.Value is "yes" or "no",
            "open" => decision.Mail is not null && decision.Value == "yes",
            "aiTask" => decision.Mail is not null && decision.Value is "auto" or "reply" or "document",
            "processed" => decision.Mail is not null && decision.Value == "yes",
            "topic" => decision.Mail is null && decision.Value is "follow" or "lower" or "hide" or "default",
            "track" => decision.Value is "enabled" or "closed" or "default",
            "trackingMode" => decision.Mail is null && decision.Target == "local" && decision.Value is "auto" or "manual",
            "task" => decision.Mail is null && decision.Value is "completed" or "ignored",
            _ => false
        });

    private static async Task UpsertWorkmateDecisionAsync(SqliteConnection db, SqliteTransaction tx, string scope,
        WorkmateDecision change, bool applied, CancellationToken token)
    {
        using var cmd = HomeCommand(db, tx, """
            INSERT INTO workmate_sync_decisions(scope,kind,target,value,clock,device,mail,applied)
            VALUES($scope,$kind,$target,$value,$clock,$device,$mail,$applied)
            ON CONFLICT(scope,kind,target) DO UPDATE SET value=excluded.value,clock=excluded.clock,
                device=excluded.device,mail=excluded.mail,applied=excluded.applied
            WHERE (excluded.clock,excluded.device)>(workmate_sync_decisions.clock,workmate_sync_decisions.device);
            """, ("$scope", scope), ("$kind", change.Kind), ("$target", change.Target), ("$value", change.Value),
            ("$clock", change.Clock), ("$device", change.Device),
            ("$mail", change.Mail is null ? null : SerializeWorkmate(change.Mail)), ("$applied", applied));
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static WorkmateDecision ReadWorkmateDecision(SqliteDataReader row) =>
        new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt64(3), row.GetString(4),
            ReadWorkmateJson<WorkmateMailRef>(row, 5));

    internal async Task<WorkmateDecision[]> ReadOwnWorkmateDecisionsAsync(WorkmateEnrollment settings,
        long since, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        var rows = await ReadHomeRowsAsync(db, tx, """
            SELECT kind,target,value,clock,device,mail FROM workmate_sync_decisions
            WHERE scope=$scope AND device=$device AND clock >= $since
            UNION
            SELECT kind,target,value,clock,device,mail FROM workmate_sync_operations
            WHERE scope=$scope AND device=$device AND clock >= $since
            ORDER BY clock,kind,target;
            """, token, ReadWorkmateDecision, ("$scope", settings.Scope), ("$device", settings.Device), ("$since", since * 1000));
        return rows.ToArray();
    }

    internal async Task ApplyPendingWorkmateDecisionsAsync(WorkmateEnrollment settings, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        var changes = await ReadHomeRowsAsync(db, tx, """
            SELECT kind,target,value,clock,device,mail FROM workmate_sync_decisions
            WHERE scope=$scope AND applied=0 ORDER BY clock,device;
            """, token, ReadWorkmateDecision, ("$scope", settings.Scope));
        foreach (var change in changes)
        {
            var id = change.Mail is null ? null : await MatchWorkmateMailAsync(db, tx, change.Mail, token);
            if (change.Mail is not null && id is null) continue;
            switch (change.Kind)
            {
                case "processed":
                    using (var processed = HomeCommand(db, tx, """
                        INSERT OR IGNORE INTO mail_home_processed(email_id,processed_at_ms) VALUES($id,$now);
                        """, ("$id", id), ("$now", change.Clock / 1000)))
                        await processed.ExecuteNonQueryAsync(token);
                    break;
                case "task":
                    if (!await WriteMailHomeTaskDecisionAsync(db, tx, new(change.Target, change.Value), token))
                        continue;
                    break;
                default:
                    var decision = change.Kind == "track" && id.HasValue
                        ? change.Value == "enabled" ? new("trackEmail", id.Value.ToString(CultureInfo.InvariantCulture), change.Value)
                        : new FocusDecision("track", $"manual-email-{id}", change.Value)
                        : new FocusDecision(change.Kind, id?.ToString(CultureInfo.InvariantCulture) ?? change.Target, change.Value);
                    await WriteFocusDecisionAsync(db, tx, decision, token);
                    break;
            }
            using var done = HomeCommand(db, tx, """
                UPDATE workmate_sync_decisions SET applied=1 WHERE scope=$scope AND kind=$kind AND target=$target;
                """, ("$scope", settings.Scope), ("$kind", change.Kind), ("$target", change.Target));
            await done.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
    }
}
