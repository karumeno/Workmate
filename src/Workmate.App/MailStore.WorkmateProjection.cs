using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed partial class MailStore
{
    internal async Task<WorkmateProjection> CaptureWorkmateProjectionAsync(WorkmateAuthority authority,
        DateOnly today, CancellationToken token, bool includeHandoff = true)
    {
        var first = today.AddDays(-6);
        var month = new DateOnly(today.Year, today.Month, 1);
        var content = await ReadMailHomeAsync(today, month, today, token,
            (MailHomeEndpoints.DayBounds(first).Start, MailHomeEndpoints.DayBounds(today).End), workmateExport: true);
        var view = JsonSerializer.SerializeToNode(content, WorkmatePackage.Json)!.AsObject();
        view["consumer"] = authority.Consumer;
        var focus = view["focus"]!.AsObject();
        focus.Remove("saved");
        focus.Remove("hiddenTopics");
        foreach (var email in view["emails"]!.AsArray().OfType<JsonObject>())
            if (email["fromName"] is JsonValue sender && !string.IsNullOrWhiteSpace(sender.GetValue<string>()))
                email.Remove("fromAddress");
        var ids = CollectWorkmateIds(view);
        // Duplicate historical daily rows may have described the same email on multiple days.
        var seen = new HashSet<long>();
        var emails = view["emails"]!.AsArray();
        for (var index = 0; index < emails.Count;)
        {
            var id = WorkmateId(emails[index]?["emailId"]);
            if (id.HasValue && seen.Add(id.Value)) index++;
            else emails.RemoveAt(index);
        }

        using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync(token);
        using var tx = db.BeginTransaction(deferred: true);
        var rows = await ReadHomeRowsAsync(db, tx, """
            SELECT e.id,e.message_id,e.body_sha256,e.received_at_ms FROM json_each($ids) j JOIN emails e ON e.id=j.value ORDER BY e.id;
            """, token, row => (Id: row.GetInt64(0), Ref: new WorkmateMailRef(NullableText(row, 1), row.GetString(2), row.GetInt64(3))),
            ("$ids", SerializeWorkmate(ids.Order())));
        var dates = await ReadHomeRowsAsync(db, tx, """
            SELECT day,updated_at_ms FROM mail_home_runs WHERE day BETWEEN $first AND $last ORDER BY day;
            """, token, row => (Day: row.GetString(0), Time: row.GetInt64(1)), ("$first", MailHomeEndpoints.Iso(first)),
            ("$last", MailHomeEndpoints.Iso(today)));
        var references = rows.ToDictionary(row => row.Id, row => row.Ref);
        var updates = dates.ToDictionary(row => row.Day, row => row.Time);
        if (includeHandoff && CurrentWorkmate() is { } settings)
            await MergeInheritedWorkmateAsync(db, tx, settings, authority, view, references, updates, first, token);
        return new(JsonSerializer.SerializeToElement(view, WorkmatePackage.Json), references, updates,
            authority.Term, authority.Device, 0);
    }

    private static async Task MergeInheritedWorkmateAsync(SqliteConnection db, SqliteTransaction tx, WorkmateEnrollment settings,
        WorkmateAuthority authority, JsonObject view, Dictionary<long, WorkmateMailRef> references,
        Dictionary<string, long> updates, DateOnly first, CancellationToken token)
    {
        WorkmateProjection? baseline;
        long since;
        using (var cmd = HomeCommand(db, tx, """
            SELECT since,projection FROM workmate_sync_handoff WHERE scope=$scope AND term=$term;
            """, ("$scope", settings.Scope), ("$term", authority.Term)))
        using (var row = await cmd.ExecuteReaderAsync(token))
        {
            if (!await row.ReadAsync(token)) return;
            since = row.GetInt64(0);
            baseline = ReadWorkmateJson<WorkmateProjection>(row, 1);
        }
        if (baseline is null) return;
        var changes = (await ReadHomeRowsAsync(db, tx, """
            SELECT kind,target FROM workmate_sync_revisions WHERE changed_at >= $since;
            """, token, r => (r.GetString(0), r.GetString(1)), ("$since", since))).ToHashSet();
        var inherited = JsonNode.Parse(baseline.Home.GetRawText())!.AsObject();
        var remapped = new Dictionary<long, long>();
        long nextId = 0;
        foreach (var (id, reference) in baseline.References.OrderBy(pair => pair.Key))
        {
            var synthetic = --nextId;
            remapped[id] = synthetic;
            references[synthetic] = reference;
        }
        RemapWorkmateLinks(inherited, remapped, baseline.References);

        var minimum = MailHomeEndpoints.DayBounds(first).Start;
        var localEmails = view["emails"]!.AsArray();
        var oldEmails = inherited["emails"]!.AsArray();
        KeepWorkmateItems(oldEmails, item => WorkmateId(item["receivedAtMs"]) >= minimum);
        string MailKey(JsonObject item) =>
            WorkmateId(item["emailId"]) is long id && references.TryGetValue(id, out var mail) ? WorkmateMailKey(mail) : "";
        string ReceivedDay(JsonObject item) => MailHomeEndpoints.Iso(DateOnly.FromDateTime(
            DateTimeOffset.FromUnixTimeMilliseconds(WorkmateId(item["receivedAtMs"])!.Value).LocalDateTime));
        bool FreshMail(JsonObject item) =>
            changes.Contains(("mail", WorkmateId(item["emailId"])?.ToString(CultureInfo.InvariantCulture) ?? "")) ||
            changes.Contains(("day", ReceivedDay(item)));
        var classified = localEmails.OfType<JsonObject>().Where(FreshMail).Select(MailKey).ToHashSet();
        KeepWorkmateItems(oldEmails, item => !classified.Contains(MailKey(item)) && !changes.Contains(("day", ReceivedDay(item))));
        var mails = oldEmails.OfType<JsonObject>().Concat(localEmails.OfType<JsonObject>().Where(FreshMail))
            .OrderByDescending(item => item["displayScore"]?.GetValue<double>())
            .ThenByDescending(item => WorkmateId(item["receivedAtMs"])).ToArray();
        view["emails"] = new JsonArray(mails.Select(item => item.DeepClone()).ToArray());

        view["events"] = MergeWorkmateItems(inherited["events"]!.AsArray(), view["events"]!.AsArray(), "event", changes, ItemKey);
        view["tasks"] = MergeWorkmateItems(inherited["tasks"]!.AsArray(), view["tasks"]!.AsArray(), "task", changes, ItemKey);
        var oldFocus = inherited["focus"]!.AsObject();
        var focus = view["focus"]!.AsObject();
        focus["sentTopics"] = MergeWorkmateItems(oldFocus["sentTopics"]!.AsArray(), focus["sentTopics"]!.AsArray(),
            "topic", changes, ItemKey);
        var trackingLists = new[] { "trackedIssues", "trackingSuggestions", "trackingHistory" };
        var changedIssues = trackingLists.SelectMany(list => focus[list]!.AsArray().OfType<JsonObject>())
            .Where(item => changes.Contains(("issue", ItemKey(item)))).Select(IssueKey).ToHashSet();
        foreach (var list in trackingLists)
        {
            var oldIssues = oldFocus[list]!.AsArray();
            KeepWorkmateItems(oldIssues, item => !changedIssues.Contains(IssueKey(item)) &&
                !changes.Contains(("issue", ItemKey(item))));
            focus[list] = new JsonArray(oldIssues.OfType<JsonObject>()
                .Concat(focus[list]!.AsArray().OfType<JsonObject>().Where(item => changedIssues.Contains(IssueKey(item))))
                .Select(item => item.DeepClone()).ToArray());
        }
        foreach (var (day, stamp) in baseline.Updates)
            if (string.CompareOrdinal(day, MailHomeEndpoints.Iso(first)) >= 0 && !changes.Contains(("day", day)))
                updates[day] = stamp;
        var used = CollectWorkmateIds(view);
        foreach (var id in references.Keys.Where(id => !used.Contains(id)).ToArray()) references.Remove(id);

        string IssueKey(JsonObject item) => WorkmateManualKey(item["key"]) is long id &&
            references.TryGetValue(id, out var reference) ? WorkmateMailKey(reference) : ItemKey(item);
    }

    private static string ItemKey(JsonObject obj) => obj["key"]!.GetValue<string>();

    private static JsonArray MergeWorkmateItems(JsonArray inherited, JsonArray current, string kind,
        HashSet<(string, string)> touched, Func<JsonObject, string> key)
    {
        var unchanged = inherited.OfType<JsonObject>().Where(item => !touched.Contains((kind, key(item))));
        var changed = current.OfType<JsonObject>().Where(item => touched.Contains((kind, key(item))));
        return new JsonArray(unchanged.Concat(changed).Select(item => item.DeepClone()).ToArray());
    }

    private static async Task<bool> WorkmateSnapshotHasTaskAsync(SqliteConnection db, SqliteTransaction tx,
        string scope, string key, CancellationToken token)
    {
        using var cmd = HomeCommand(db, tx, """
            SELECT EXISTS (
                SELECT 1 FROM workmate_sync_state s, json_each(s.projection,'$.home.tasks') t
                WHERE s.scope=$scope AND json_extract(t.value,'$.key')=$key
                UNION ALL
                SELECT 1 FROM workmate_peer_projections p, json_each(p.projection,'$.home.tasks') t
                WHERE p.scope=$scope AND json_extract(t.value,'$.key')=$key);
            """, ("$scope", scope), ("$key", key));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<JsonObject> ReadSyncedWorkmateHomeAsync(SqliteConnection db, SqliteTransaction tx,
        WorkmateEnrollment settings, WorkmateProjection snapshot, WorkmateAuthority? authority,
        DateOnly day, DateOnly month, (long Start, long End)? range, string? rangeName,
        bool defaultDay, bool defaultMonth, CancellationToken token, MailHomeTiming? timing = null)
    {
        var view = JsonNode.Parse(snapshot.Home.GetRawText())!.AsObject();
        var zoneName = view["timeZone"]!.GetValue<string>();
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(zoneName, out var found) ? found : TimeZoneInfo.Local;
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        if (defaultDay || !string.IsNullOrEmpty(rangeName)) day = today;
        if (defaultMonth) month = new DateOnly(day.Year, day.Month, 1);
        var firstWeek = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var bounds = rangeName switch
        {
            "today" => (WorkmateMidnight(today, zone), WorkmateMidnight(today.AddDays(1), zone)),
            "24h" => (now.AddHours(-24).ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds() + 1),
            "48h" => (now.AddHours(-48).ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds() + 1),
            "week" => (WorkmateMidnight(firstWeek, zone), WorkmateMidnight(firstWeek.AddDays(7), zone)),
            _ => range ?? (WorkmateMidnight(day, zone), WorkmateMidnight(day.AddDays(1), zone))
        };
        var retention = WorkmateMidnight(today.AddDays(-6), zone);
        var emails = view["emails"]!.AsArray();
        KeepWorkmateItems(emails, item => WorkmateId(item["receivedAtMs"]) is long received &&
            received >= Math.Max(bounds.Item1, retention) && received < bounds.Item2);
        var firstDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(bounds.Item1), zone).DateTime);
        var lastDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(bounds.Item2 - 1), zone).DateTime);
        var update = snapshot.Updates.Where(pair => string.CompareOrdinal(pair.Key, MailHomeEndpoints.Iso(firstDay)) >= 0 &&
                string.CompareOrdinal(pair.Key, MailHomeEndpoints.Iso(lastDay)) <= 0 &&
                string.CompareOrdinal(pair.Key, MailHomeEndpoints.Iso(today.AddDays(-6))) >= 0)
            .Select(pair => (long?)pair.Value).Concat(emails.Select(item => WorkmateId(item?["analysisUpdatedAtMs"])))
            .DefaultIfEmpty().Max();
        var events = view["events"]!.AsArray();
        var monthStart = MailHomeEndpoints.Iso(month);
        var monthEnd = MailHomeEndpoints.Iso(month.AddMonths(1));
        KeepWorkmateItems(events, item => item["date"] is JsonValue date &&
            string.CompareOrdinal(date.GetValue<string>(), monthStart) >= 0 &&
            string.CompareOrdinal(date.GetValue<string>(), monthEnd) < 0);

        var changes = await ReadHomeRowsAsync(db, tx, """
            SELECT kind,target,value,clock,device,mail FROM workmate_sync_decisions WHERE scope=$scope;
            """, token, ReadWorkmateDecision, ("$scope", settings.Scope));
        var decisions = changes.ToDictionary(change => (change.Kind, change.Target), change => change.Value);
        OverlayWorkmateDecisions(view, snapshot.References, decisions);

        timing?.Mark("view_filter");
        var localIds = await MatchWorkmateHomeMailAsync(db, tx, CollectWorkmateIds(view), snapshot.References, token);
        timing?.Mark("mail_match");
        var localMail = (await ReadHomeRowsAsync(db, tx, $"""
            SELECT e.id,({ReadEmail("e")}) FROM json_each($ids) j JOIN emails e ON e.id=j.value
            WHERE {ReceivedEmail("e")};
            """, token, row => (Id: row.GetInt64(0), Read: row.GetBoolean(1)),
            ("$ids", SerializeWorkmate(localIds.Values.Distinct())))).ToDictionary(row => row.Id, row => row.Read);
        timing?.Mark("local_status_query");
        bool KeepReceived(JsonObject item, bool allowRemote = false)
        {
            if (WorkmateId(item["emailId"]) is not long remote) return false;
            if (!localIds.TryGetValue(remote, out var local))
                return allowRemote && item["receivedMail"] is JsonValue flag &&
                    flag.TryGetValue<bool>(out var received) && received;
            if (!localMail.TryGetValue(local, out var read)) return false;
            if (read) item["processed"] = true;
            return true;
        }
        KeepWorkmateItems(emails, item => KeepReceived(item, allowRemote: true));
        var focus = view["focus"]!.AsObject();
        foreach (var topic in focus["sentTopics"]!.AsArray().OfType<JsonObject>())
        {
            var evidence = topic["evidenceEmails"]!.AsArray();
            KeepWorkmateItems(evidence, item => KeepReceived(item));
            topic["sentEvidenceEmailIds"] = new JsonArray(evidence.Select(item => item?["emailId"]?.DeepClone()).ToArray());
        }
        if (focus["saved"] is JsonArray saved)
            KeepWorkmateItems(saved, item => KeepReceived(item));
        foreach (var (remote, local) in localIds.ToArray())
            if (!localMail.ContainsKey(local)) localIds.Remove(remote);
        RemapWorkmateLinks(view, localIds, snapshot.References);
        view["date"] = MailHomeEndpoints.Iso(day);
        view["today"] = MailHomeEndpoints.Iso(today);
        view["timeZone"] = zone.Id;
        view["displayTimeZone"] = TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : zone.Id;
        view["updatedAtMs"] = update;
        view["consumer"] = WorkmateEnrollment.ResolveConsumer(authority?.Consumer ?? settings.Consumer);
        view["workmateEnabled"] = true;
        timing?.Mark("status_overlay");
        return view;
    }

    internal static async Task<Dictionary<long, long>> MatchWorkmateHomeMailAsync(SqliteConnection db, SqliteTransaction tx,
        IEnumerable<long> visibleIds, IReadOnlyDictionary<long, WorkmateMailRef> references, CancellationToken token)
    {
        var requested = visibleIds.Distinct().Where(references.ContainsKey).Select(id =>
        {
            var mail = references[id];
            return new object?[] { id, mail.MessageId, mail.BodyHash, mail.ReceivedAt };
        }).ToArray();
        if (requested.Length == 0) return [];

        // Unique Message-IDs need only the covering index. Read body hashes for duplicates
        // and missing Message-IDs, using the same ambiguity rules as MatchWorkmateMailAsync.
        var matches = await ReadHomeRowsAsync(db, tx, """
            WITH refs AS MATERIALIZED (
                SELECT json_extract(value,'$[0]') AS remote,
                       json_extract(value,'$[1]') AS message_id,
                       json_extract(value,'$[2]') AS body_hash,
                       json_extract(value,'$[3]') AS received_at_ms
                FROM json_each($refs)
            ), message_matches AS MATERIALIZED (
                SELECT r.remote,COUNT(*) AS total,MIN(e.id) AS local
                FROM refs r CROSS JOIN emails e ON e.message_id=r.message_id
                GROUP BY r.remote
            )
            SELECT remote,local FROM message_matches WHERE total=1
            UNION ALL
            SELECT r.remote,MIN(e.id)
            FROM refs r JOIN message_matches m ON m.remote=r.remote AND m.total BETWEEN 2 AND 15
            CROSS JOIN emails e ON e.message_id=r.message_id AND e.body_sha256=r.body_hash
            GROUP BY r.remote HAVING COUNT(*)=1
            UNION ALL
            SELECT r.remote,MIN(e.id)
            FROM refs r LEFT JOIN message_matches m ON m.remote=r.remote
            CROSS JOIN emails e ON e.body_sha256=r.body_hash
            WHERE m.remote IS NULL AND (e.message_id IS NULL OR r.message_id IS NULL)
              AND e.received_at_ms BETWEEN r.received_at_ms-1000 AND r.received_at_ms+1000
            GROUP BY r.remote HAVING COUNT(*)=1;
            """, token, row => (Remote: row.GetInt64(0), Local: row.GetInt64(1)),
            ("$refs", SerializeWorkmate(requested)));
        return matches.ToDictionary(match => match.Remote, match => match.Local);
    }

    private static void OverlayWorkmateDecisions(JsonObject view, Dictionary<long, WorkmateMailRef> references,
        Dictionary<(string, string), string> decisions)
    {
        var focus = view["focus"]!.AsObject();
        foreach (var email in view["emails"]!.AsArray().OfType<JsonObject>())
        {
            var reference = WorkmateId(email["emailId"]);
            if (!reference.HasValue || !references.TryGetValue(reference.Value, out var mail)) continue;
            var key = WorkmateMailKey(mail);
            if (decisions.TryGetValue(("level", key), out var level))
            {
                email["manualLevel"] = level == "default" ? null : level;
                email["level"] = level == "default" ? email["agentLevel"]?.DeepClone() : JsonValue.Create(level);
            }
            if (decisions.TryGetValue(("saved", key), out var saved)) email["saved"] = saved == "yes";
            if (decisions.ContainsKey(("processed", key))) email["processed"] = true;
        }
        var topics = focus["sentTopics"]!.AsArray();
        foreach (var topic in topics.OfType<JsonObject>())
        {
            if (decisions.TryGetValue(("topic", topic["key"]!.GetValue<string>()), out var decision))
                topic["decision"] = decision;
            foreach (var evidence in topic["evidenceEmails"]!.AsArray().OfType<JsonObject>())
                if (WorkmateId(evidence["emailId"]) is long id && references.TryGetValue(id, out var mail) &&
                    decisions.ContainsKey(("processed", WorkmateMailKey(mail))))
                    evidence["processed"] = true;
        }
        KeepWorkmateItems(topics, item => item["decision"]?.GetValue<string>() != "hide");
        KeepWorkmateItems(view["tasks"]!.AsArray(),
            item => !decisions.ContainsKey(("task", item["key"]!.GetValue<string>())));
        var lists = new[] { "trackedIssues", "trackingSuggestions", "trackingHistory" };
        var issues = lists.SelectMany(list => focus[list]!.AsArray().OfType<JsonObject>()).ToArray();
        if (decisions.TryGetValue(("trackingMode", "local"), out var mode))
            focus["autoTracking"] = mode == "auto";
        var auto = focus["autoTracking"]?.GetValue<bool>() == true;
        foreach (var issue in issues)
        {
            var rawKey = ItemKey(issue);
            var key = WorkmateManualKey(issue["key"]) is long id && references.TryGetValue(id, out var reference)
                ? WorkmateMailKey(reference) : rawKey;
            if (!decisions.TryGetValue(("track", key), out var choice) && mode is null) continue;
            choice ??= issue["decision"]?.GetValue<string>() ?? "default";
            issue["decision"] = choice;
            var enabled = choice == "enabled" || (choice == "default" && auto);
            var fulfilled = WorkmateId(issue["fulfilled"]);
            var total = WorkmateId(issue["total"]);
            var done = choice == "closed" || issue["latest"]?["status"]?.GetValue<string>() != "active" ||
                (issue["scopeKnown"]?.GetValue<bool>() == true && fulfilled == total);
            issue["enabled"] = enabled;
            issue["done"] = done;
            var from = (JsonArray)issue.Parent!;
            var to = focus[done ? "trackingHistory" : enabled ? "trackedIssues" : "trackingSuggestions"]!.AsArray();
            if (ReferenceEquals(from, to)) continue;
            from.Remove(issue);
            to.Add(issue);
        }
    }

    private static HashSet<long> CollectWorkmateIds(JsonNode view)
    {
        var ids = new HashSet<long>();
        VisitWorkmateObjects(view, obj =>
        {
            foreach (var property in obj)
            {
                if (IsWorkmateEmailField(property.Key) && WorkmateId(property.Value) is long id) ids.Add(id);
                if (property.Key == "sentEvidenceEmailIds" && property.Value is JsonArray evidence)
                    foreach (var value in evidence)
                        if (WorkmateId(value) is long item) ids.Add(item);
                if (property.Key == "key" && WorkmateManualKey(property.Value) is long manual) ids.Add(manual);
            }
        });
        return ids;
    }

    private static void RemapWorkmateLinks(JsonNode view, Dictionary<long, long> ids,
        Dictionary<long, WorkmateMailRef> references, bool repairSubjects = true)
    {
        VisitWorkmateObjects(view, obj =>
        {
            if (repairSubjects && WorkmateId(obj["emailId"]) is not null &&
                obj["subject"] is JsonValue subject && subject.TryGetValue<string>(out var text))
            {
                var repaired = LegacyChineseEncoding.Repair(text);
                if (repaired != text) obj["subject"] = repaired;
            }
            foreach (var (name, value) in obj.ToArray())
            {
                if (IsWorkmateEmailField(name) && WorkmateId(value) is long remote)
                    obj[name] = ids.TryGetValue(remote, out var local) ? JsonValue.Create(local) : null;
                else if (name == "sentEvidenceEmailIds" && value is JsonArray list)
                    obj[name] = new JsonArray(list.Select(WorkmateId).OfType<long>().Where(ids.ContainsKey)
                        .Select(id => (JsonNode?)JsonValue.Create(ids[id])).ToArray());
                else if (name == "key" && WorkmateManualKey(value) is long manual)
                    obj[name] = RemapManualKey(manual);
                else if (name == "issueKeys" && value is JsonArray issues)
                    obj[name] = new JsonArray(issues.Select(item => WorkmateManualKey(item) is long key
                        ? JsonValue.Create(RemapManualKey(key)) : item?.DeepClone()).ToArray());
            }
        });
        string RemapManualKey(long id) => ids.TryGetValue(id, out var local) ? $"manual-email-{local}" :
            references.TryGetValue(id, out var mail) ? "workmate-pending-" + WorkmateMailKey(mail) : "workmate-pending-" + id;
    }

    private static long WorkmateMidnight(DateOnly day, TimeZoneInfo zone)
    {
        var instant = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(instant, zone.GetUtcOffset(instant)).ToUnixTimeMilliseconds();
    }

    private static bool IsWorkmateEmailField(string property) =>
        property is "emailId" or "sourceEmailId" or "evidenceEmailId";

    private static long? WorkmateId(JsonNode? value) => value is JsonValue number && number.TryGetValue<long>(out var id) ? id : null;

    private static long? WorkmateManualKey(JsonNode? value) =>
        value is JsonValue node && node.TryGetValue<string>(out var key) &&
        key.StartsWith("manual-email-", StringComparison.Ordinal) &&
        long.TryParse(key["manual-email-".Length..], out var result) ? result : null;

    private static void KeepWorkmateItems(JsonArray array, Func<JsonObject, bool> keep)
    {
        for (var index = array.Count - 1; index >= 0; index--)
            if (array[index] is not JsonObject obj || !keep(obj)) array.RemoveAt(index);
    }

    private static void VisitWorkmateObjects(JsonNode? node, Action<JsonObject> visit)
    {
        if (node is JsonObject obj)
        {
            visit(obj);
            foreach (var property in obj) VisitWorkmateObjects(property.Value, visit);
        }
        else if (node is JsonArray array)
            foreach (var item in array) VisitWorkmateObjects(item, visit);
    }
}
