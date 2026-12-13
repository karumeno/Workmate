using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed partial class MailStore
{
    private static async Task MigrateWorkmatePeersAsync(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        using var command = HomeCommand(db, tx, """
            CREATE TABLE IF NOT EXISTS workmate_sync_operations(
                scope TEXT NOT NULL, kind TEXT NOT NULL, target TEXT NOT NULL, value TEXT NOT NULL,
                clock INTEGER NOT NULL, device TEXT NOT NULL, mail TEXT,
                PRIMARY KEY(scope,device,clock,kind,target));
            CREATE INDEX IF NOT EXISTS ix_workmate_operations_recent ON workmate_sync_operations(scope,clock);
            CREATE TABLE IF NOT EXISTS workmate_peer_projections(
                scope TEXT NOT NULL, device TEXT NOT NULL, revision INTEGER NOT NULL,
                projection TEXT NOT NULL, consumer TEXT NOT NULL, applied_at INTEGER NOT NULL, digest TEXT,
                PRIMARY KEY(scope,device));
            INSERT OR IGNORE INTO workmate_sync_operations(scope,kind,target,value,clock,device,mail)
            SELECT scope,kind,target,value,clock,device,mail FROM workmate_sync_decisions;
            UPDATE workmate_sync_state SET uid=0
            WHERE NOT EXISTS(SELECT 1 FROM schema_migrations WHERE version=30);
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
            VALUES(30,'workmate_peer_sync',unixepoch('subsec')*1000);
            """);
        await command.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    private static async Task RememberWorkmateOperationAsync(SqliteConnection db, SqliteTransaction tx,
        string scope, WorkmateDecision operation, CancellationToken token)
    {
        using var command = HomeCommand(db, tx, """
            INSERT OR IGNORE INTO workmate_sync_operations(scope,kind,target,value,clock,device,mail)
            VALUES($scope,$kind,$target,$value,$clock,$device,$mail);
            """, ("$scope", scope), ("$kind", operation.Kind), ("$target", operation.Target), ("$value", operation.Value),
            ("$clock", operation.Clock), ("$device", operation.Device),
            ("$mail", operation.Mail is null ? null : SerializeWorkmate(operation.Mail)));
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task MergePeerProjectionAsync(SqliteConnection db, SqliteTransaction tx, WorkmatePacket packet,
        CancellationToken token, string? digest = null)
    {
        if (packet.Projection is null || packet.Authority?.Consumer is not { } consumer) return;
        using var command = HomeCommand(db, tx, """
            INSERT INTO workmate_peer_projections(scope,device,revision,projection,consumer,applied_at,digest)
            VALUES($scope,$device,$revision,$projection,$consumer,$now,$digest)
            ON CONFLICT(scope,device) DO UPDATE SET revision=excluded.revision,projection=excluded.projection,
                consumer=excluded.consumer,applied_at=excluded.applied_at,digest=excluded.digest
            WHERE excluded.revision>workmate_peer_projections.revision
                OR (excluded.revision=workmate_peer_projections.revision AND excluded.digest IS NOT NULL);
            """, ("$scope", packet.Scope), ("$device", packet.Device), ("$revision", packet.Revision),
            ("$projection", SerializeWorkmate(packet.Projection)), ("$consumer", consumer),
            ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$digest", digest));
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task<(long Revision, string? Digest)> PeerPublicationAsync(WorkmateEnrollment settings, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var command = HomeCommand(db, null, """
            SELECT revision,digest FROM workmate_peer_projections WHERE scope=$scope AND device=$device;
            """, ("$scope", settings.Scope), ("$device", settings.Device));
        using var row = await command.ExecuteReaderAsync(token);
        return await row.ReadAsync(token) ? (row.GetInt64(0), NullableText(row, 1)) : (0, null);
    }

    internal async Task<long> PeerRevisionAsync(string scope, string device, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var command = HomeCommand(db, null, """
            SELECT revision FROM workmate_peer_projections WHERE scope=$scope AND device=$device;
            """, ("$scope", scope), ("$device", device));
        return await command.ExecuteScalarAsync(token) as long? ?? 0;
    }

    internal async Task<long> CloudKeyRevisionAsync(string scope, string key, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var command = HomeCommand(db, null, """
            SELECT revision FROM workmate_cloud_cursors WHERE scope=$scope AND signing_key=$key;
            """, ("$scope", scope), ("$key", key));
        return await command.ExecuteScalarAsync(token) as long? ?? 0;
    }

    private static async Task SaveCloudKeyRevisionAsync(SqliteConnection db, SqliteTransaction tx, WorkmatePacket packet,
        string? key, CancellationToken token)
    {
        if (key is null) return;
        using var command = HomeCommand(db, tx, """
            INSERT INTO workmate_cloud_cursors VALUES($scope,$key,$revision)
            ON CONFLICT(scope,signing_key) DO UPDATE SET revision=MAX(revision,excluded.revision);
            """, ("$scope", packet.Scope), ("$key", key), ("$revision", packet.Revision));
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task<long?> PeerAppliedAtAsync(string scope, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var command = HomeCommand(db, null, "SELECT MAX(applied_at) FROM workmate_peer_projections WHERE scope=$scope;",
            ("$scope", scope));
        return await command.ExecuteScalarAsync(token) as long?;
    }

    internal async Task CopyOwnWorkmateOperationsAsync(WorkmateEnrollment from, WorkmateEnrollment to, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var command = HomeCommand(db, null, """
            INSERT OR IGNORE INTO workmate_sync_operations(scope,kind,target,value,clock,device,mail)
            SELECT $to,kind,target,value,clock,device,mail FROM workmate_sync_operations
            WHERE scope=$from AND device=$device AND clock >= $since;
            """, ("$from", from.Scope), ("$to", to.Scope), ("$device", from.Device),
            ("$since", DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds() * 1000));
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task<(WorkmatePacket Packet, string Digest)> CreatePeerPacketAsync(WorkmateEnrollment settings, CancellationToken token)
    {
        var now = DateTimeOffset.Now;
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var existing = await PeerPublicationAsync(settings, token);
        var revision = Math.Max(now.ToUnixTimeMilliseconds(), existing.Revision + 1);
        var legacy = (await ReadWorkmateStateAsync(settings.Scope, token)).Authority;
        var preserveHandoff = legacy?.Device == settings.Device;
        var authority = new WorkmateAuthority(preserveHandoff ? legacy!.Term : 1,
            settings.Device, WorkmateEnrollment.ResolveConsumer(settings.Consumer));
        var snapshot = await CaptureWorkmateProjectionAsync(authority, today, token, includeHandoff: preserveHandoff);
        var changes = await ReadOwnWorkmateDecisionsAsync(settings, now.AddDays(-7).ToUnixTimeMilliseconds(), token);
        var packet = new WorkmatePacket(WorkmatePackage.PeerVersion, settings.Scope, settings.Device, authority, snapshot, changes);
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(packet, WorkmatePackage.Json)));
        return (packet with { Revision = revision, Projection = snapshot with { Sequence = revision } }, digest);
    }

    internal async Task SavePeerPublicationAsync(WorkmatePacket packet, string digest, CancellationToken token, string? key = null)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        await MergePeerProjectionAsync(db, tx, packet, token, digest);
        await SaveCloudKeyRevisionAsync(db, tx, packet, key, token);
        using var prune = HomeCommand(db, tx, """
            DELETE FROM workmate_sync_operations WHERE scope=$scope AND clock < $cutoff;
            """, ("$scope", packet.Scope), ("$cutoff", DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds() * 1000));
        await prune.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
    }

    internal async Task MergeCloudWorkmatePacketAsync(WorkmateEnrollment settings, WorkmatePacket packet, CancellationToken token,
        string? key = null)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction();
        await MergePeerProjectionAsync(db, tx, packet, token);
        await SaveCloudKeyRevisionAsync(db, tx, packet, key, token);
        foreach (var operation in packet.Decisions.Where(op => ValidWorkmateDecision(op, packet.Device)))
        {
            await RememberWorkmateOperationAsync(db, tx, settings.Scope, operation, token);
            if (operation.Kind is not ("open" or "aiTask"))
                await UpsertWorkmateDecisionAsync(db, tx, settings.Scope, operation, false, token);
        }
        await tx.CommitAsync(token);
    }

    internal async Task<object[]> ReadWorkmateOperationsAsync(WorkmateEnrollment settings, CancellationToken token,
        long? before = null, string? beforeDevice = null)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        var changes = await ReadHomeRowsAsync(db, tx, """
            SELECT kind,target,value,clock,device,mail FROM workmate_sync_operations
            WHERE scope=$scope AND clock >= $since AND ($before IS NULL OR (clock,device) < ($before,$device))
            ORDER BY clock DESC,device DESC LIMIT 100;
            """, token, ReadWorkmateDecision, ("$scope", settings.Scope), ("$before", before), ("$device", beforeDevice ?? ""),
            ("$since", DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds() * 1000));
        var matched = new Dictionary<string, (long? Id, string? Subject)>();
        var result = new List<object>();
        foreach (var change in changes)
        {
            if (change.Mail is not null && !matched.ContainsKey(change.Target))
            {
                var id = await MatchWorkmateMailAsync(db, tx, change.Mail, token);
                using var command = HomeCommand(db, tx, "SELECT subject FROM emails WHERE id=$id;", ("$id", id));
                var title = id.HasValue ? await command.ExecuteScalarAsync(token) as string : null;
                matched[change.Target] = (id, LegacyChineseEncoding.Repair(title));
            }
            var item = matched.GetValueOrDefault(change.Target);
            result.Add(new { change.Kind, change.Value, change.Device, change.Clock, atMs = change.Clock / 1000,
                emailId = item.Id, subject = item.Subject, target = change.Mail is null ? change.Target : null });
        }
        return result.ToArray();
    }

    private sealed record PeerProjectionRevision(string Device, long Revision, long AppliedAt, string? Digest, string Consumer);
    private sealed record PeerHomeCache(string Scope, List<PeerProjectionRevision> Revisions,
        WorkmateProjection Projection, WorkmateAuthority Author);
    private PeerHomeCache? _peerHomeCache;

    private async Task<(WorkmateProjection? Projection, WorkmateAuthority? Author)> ReadPeerHomeAsync(
        SqliteConnection db, SqliteTransaction tx, WorkmateEnrollment settings, WorkmateState state, CancellationToken token)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds();
        var revisions = await ReadHomeRowsAsync(db, tx, """
            SELECT device,revision,applied_at,digest,consumer FROM workmate_peer_projections
            WHERE scope=$scope AND revision >= $cutoff ORDER BY revision DESC,device DESC;
            """, token, row => new PeerProjectionRevision(row.GetString(0), row.GetInt64(1),
                row.GetInt64(2), NullableText(row, 3), row.GetString(4)),
            ("$scope", settings.Scope), ("$cutoff", cutoff));
        if (revisions.Count == 0) return (state.Projection, state.Authority);

        // Cache only the merged peer snapshots. Local IDs, read status and decisions
        // are still resolved against the current transaction on each request.
        var canCache = state.Projection is null || revisions.Any(row => row.Device == state.Projection.Device);
        var cached = Volatile.Read(ref _peerHomeCache);
        if (canCache && cached is not null && cached.Scope == settings.Scope && revisions.SequenceEqual(cached.Revisions))
            return (cached.Projection, cached.Author);

        var peers = await ReadHomeRowsAsync(db, tx, """
            SELECT projection,consumer FROM workmate_peer_projections
            WHERE scope=$scope AND revision >= $cutoff ORDER BY revision DESC,device DESC;
            """, token, r => (Projection: ReadWorkmateJson<WorkmateProjection>(r, 0)!, Consumer: r.GetString(1)),
            ("$scope", settings.Scope), ("$cutoff", cutoff));
        // Keep the legacy projection as a bootstrap source for devices upgrading at different times.
        if (state.Projection is { } legacy && !peers.Any(p => p.Projection.Device == legacy.Device))
            peers.Add((legacy, state.Authority?.Consumer ?? legacy.Device));
        var ordered = peers.Select(p => (p.Projection, p.Consumer, Time: LatestAnalysis(p.Projection)))
            .OrderByDescending(p => p.Time).ThenByDescending(p => p.Projection.Sequence)
            .ThenByDescending(p => p.Projection.Device, StringComparer.Ordinal).ToArray();
        var first = ordered[0];
        var view = JsonNode.Parse(first.Projection.Home.GetRawText())!.AsObject();
        var references = new Dictionary<long, WorkmateMailRef>();
        var idsByKey = new Dictionary<string, long>();
        var updates = new Dictionary<string, long>();
        var emails = new Dictionary<long, (JsonObject Entry, long Time)>();
        var eventKeys = new HashSet<string>();
        var taskKeys = new HashSet<string>();
        var topicKeys = new HashSet<string>();
        var issueKeys = new HashSet<string>();
        view["emails"] = new JsonArray();
        view["events"] = new JsonArray();
        view["tasks"] = new JsonArray();
        var focus = view["focus"]!.AsObject();
        string[] issueLists = ["trackedIssues", "trackingSuggestions", "trackingHistory"];
        foreach (var list in issueLists.Append("sentTopics")) focus[list] = new JsonArray();

        foreach (var (snapshot, _, analysis) in ordered)
        {
            var source = JsonNode.Parse(snapshot.Home.GetRawText())!.AsObject();
            var map = new Dictionary<long, long>();
            foreach (var (id, reference) in snapshot.References)
            {
                var key = WorkmateMailKey(reference);
                if (!idsByKey.TryGetValue(key, out var assigned))
                {
                    assigned = references.Count + 1;
                    references.Add(assigned, reference);
                    idsByKey.Add(key, assigned);
                }
                map[id] = assigned;
            }
            RemapWorkmateLinks(source, map, snapshot.References, repairSubjects: false);
            foreach (var (day, stamp) in snapshot.Updates)
                updates[day] = Math.Max(updates.GetValueOrDefault(day), stamp);
            foreach (var email in source["emails"]!.AsArray().OfType<JsonObject>())
            {
                if (WorkmateId(email["emailId"]) is not long id) continue;
                var revised = WorkmateId(email["analysisUpdatedAtMs"]) ?? analysis;
                if (!emails.TryGetValue(id, out var previous) || previous.Time < revised)
                    emails[id] = (email, revised);
            }
            MergeUnique(view, source, "events", eventKeys);
            MergeUnique(view, source, "tasks", taskKeys);
            var sourceFocus = source["focus"]!.AsObject();
            MergeUnique(focus, sourceFocus, "sentTopics", topicKeys);
            foreach (var list in issueLists) MergeUnique(focus, sourceFocus, list, issueKeys);
        }
        foreach (var (email, _) in emails.Values.OrderByDescending(item => WorkmateId(item.Entry["receivedAtMs"])))
            view["emails"]!.AsArray().Add(email.DeepClone());
        var merged = first.Projection with
        {
            Home = JsonSerializer.SerializeToElement(view, WorkmatePackage.Json),
            References = references,
            Updates = updates
        };
        var author = new WorkmateAuthority(1, first.Projection.Device, first.Consumer);
        if (canCache) Volatile.Write(ref _peerHomeCache, new(settings.Scope, revisions, merged, author));
        return (merged, author);
    }

    private static long LatestAnalysis(WorkmateProjection snapshot) =>
        snapshot.Updates.Values.Append(snapshot.Home.TryGetProperty("updatedAtMs", out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var time) ? time : 0).Max();

    private static void MergeUnique(JsonObject destination, JsonObject source, string name, HashSet<string> keys)
    {
        foreach (var entry in source[name]!.AsArray().OfType<JsonObject>())
            if (keys.Add(ItemKey(entry))) destination[name]!.AsArray().Add(entry.DeepClone());
    }
}
