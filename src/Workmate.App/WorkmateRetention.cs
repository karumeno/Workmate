using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed record WorkmateDecisionStamp(string Kind, string Target, long Clock, string Device);
internal sealed record WorkmateRetentionPacket(uint Uid, long StoredAt, WorkmateAuthority? Authority, long Sequence,
    WorkmateDecisionStamp[] Decisions, string? Sender = null, int Version = 0);

internal static class WorkmateRetention
{
    internal static uint[] FindObsolete(IEnumerable<WorkmateRetentionPacket> packets, HashSet<uint> existing,
        HashSet<uint> usable, long cutoff)
    {
        var decisions = new Dictionary<(string Kind, string Target), WorkmateDecisionStamp>();
        WorkmateAuthority? latestAuthority = null;
        var latestSequence = 0L;
        var obsolete = new List<uint>();
        foreach (var packet in packets.OrderByDescending(packet => packet.Uid))
        {
            if (!existing.Contains(packet.Uid)) continue;
            var authorityOrder = packet.Authority is null ? 0 :
                MailStore.CompareWorkmateAuthority(packet.Authority, latestAuthority);
            var snapshotCovered = packet.Authority is null || authorityOrder < 0 ||
                (authorityOrder == 0 && packet.Sequence <= latestSequence);
            if (packet.StoredAt < cutoff && snapshotCovered && packet.Decisions.All(decision =>
                decisions.TryGetValue((decision.Kind, decision.Target), out var newer) && Compare(newer, decision) >= 0))
            {
                obsolete.Add(packet.Uid);
                continue;
            }
            // Never rely on a package already marked deleted to recover another package.
            if (!usable.Contains(packet.Uid)) continue;
            if (packet.Authority is not null && (authorityOrder > 0 || authorityOrder == 0 && packet.Sequence > latestSequence))
            {
                latestAuthority = packet.Authority;
                latestSequence = packet.Sequence;
            }
            foreach (var decision in packet.Decisions)
            {
                var key = (decision.Kind, decision.Target);
                if (!decisions.TryGetValue(key, out var known) || Compare(decision, known) > 0)
                    decisions[key] = decision;
            }
        }
        return obsolete.ToArray();
    }

    private static int Compare(WorkmateDecisionStamp a, WorkmateDecisionStamp b) =>
        a.Clock == b.Clock ? StringComparer.Ordinal.Compare(a.Device, b.Device) : a.Clock.CompareTo(b.Clock);
}

internal sealed partial class MailStore
{
    private static async Task MigrateWorkmateRetentionAsync(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        using var command = HomeCommand(db, tx, """
            CREATE TABLE IF NOT EXISTS workmate_sync_retention(
                scope TEXT NOT NULL, folder TEXT NOT NULL, validity INTEGER NOT NULL, uid INTEGER NOT NULL,
                descriptor TEXT NOT NULL, PRIMARY KEY(scope,folder,validity,uid));
            UPDATE workmate_sync_state SET uid=0;
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(27,'workmate_sync_retention',unixepoch('subsec')*1000);
            """);
        await command.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    private static async Task SaveWorkmateRetentionAsync(SqliteConnection db, SqliteTransaction tx, string scope,
        string folder, uint validity, uint uid, DateTimeOffset storedAt, WorkmatePacket packet, CancellationToken token)
    {
        var descriptor = new WorkmateRetentionPacket(uid, storedAt.ToUnixTimeMilliseconds(),
            packet.Projection is null ? null : packet.Authority, packet.Projection?.Sequence ?? 0,
            packet.Decisions.Where(decision => ValidWorkmateDecision(decision, packet.Device))
                .Select(decision => new WorkmateDecisionStamp(decision.Kind, decision.Target, decision.Clock, decision.Device))
                .ToArray(), packet.Device, packet.Version);
        using var command = HomeCommand(db, tx, """
            INSERT INTO workmate_sync_retention(scope,folder,validity,uid,descriptor)
            VALUES($scope,$folder,$validity,$uid,$descriptor)
            ON CONFLICT(scope,folder,validity,uid) DO UPDATE SET descriptor=excluded.descriptor;
            """, ("$scope", scope), ("$folder", folder), ("$validity", (long)validity), ("$uid", (long)uid),
            ("$descriptor", SerializeWorkmate(descriptor)));
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task<WorkmateRetentionPacket[]> ReadOwnWorkmateMailAsync(WorkmateEnrollment settings, string folder,
        uint validity, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        var rows = await ReadHomeRowsAsync(db, tx, """
            SELECT descriptor FROM workmate_sync_retention WHERE scope=$scope AND folder=$folder AND validity=$validity
                AND json_extract(descriptor,'$.sender')=$device ORDER BY uid DESC;
            """, token, row => ReadWorkmateJson<WorkmateRetentionPacket>(row, 0)!,
            ("$scope", settings.Scope), ("$folder", folder), ("$validity", (long)validity), ("$device", settings.Device));
        return rows.ToArray();
    }

    internal async Task<uint[]> FindObsoleteWorkmateUidsAsync(string scope, string folder, uint validity,
        HashSet<uint> existing, HashSet<uint> usable, DateTimeOffset cutoff, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        var packets = await ReadHomeRowsAsync(db, tx, """
            SELECT descriptor FROM workmate_sync_retention WHERE scope=$scope AND folder=$folder AND validity=$validity;
            """, token, row => ReadWorkmateJson<WorkmateRetentionPacket>(row, 0)!,
            ("$scope", scope), ("$folder", folder), ("$validity", (long)validity));
        return WorkmateRetention.FindObsolete(packets, existing, usable, cutoff.ToUnixTimeMilliseconds());
    }

    internal async Task ForgetWorkmateRetentionAsync(string scope, string folder, uint validity,
        IEnumerable<uint> uids, CancellationToken token)
    {
        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var command = HomeCommand(db, null, """
            DELETE FROM workmate_sync_retention WHERE scope=$scope AND folder=$folder AND validity=$validity
                AND uid IN (SELECT value FROM json_each($ids));
            """, ("$scope", scope), ("$folder", folder), ("$validity", (long)validity), ("$ids", JsonSerializer.Serialize(uids)));
        await command.ExecuteNonQueryAsync(token);
    }
}
