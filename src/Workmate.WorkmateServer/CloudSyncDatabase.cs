using System.Text.Json;
using Workmate.Cloud;
using Microsoft.Data.Sqlite;

internal sealed record SyncPackageMetadata(string Device, long Revision, long UploadedAt, string? Ip,
    string RelativePath, long SizeBytes);

internal sealed class CloudSyncDatabase
{
    private readonly string _root;
    private readonly string _connectionString;

    internal CloudSyncDatabase(string root)
    {
        _root = root;
        Directory.CreateDirectory(root);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "workmate-sync.db"), ForeignKeys = true, Pooling = false
        }.ToString();
        using var db = Open();
        using var command = Sql(db, null, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS server_metadata (
                key TEXT PRIMARY KEY, value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS mailbox_accounts (
                mailbox_hash TEXT PRIMARY KEY, room_id TEXT NOT NULL UNIQUE
            );
            CREATE TABLE IF NOT EXISTS mailbox_devices (
                room_id TEXT NOT NULL REFERENCES mailbox_accounts(room_id),
                key_id TEXT NOT NULL, device_id TEXT NOT NULL, device_name TEXT,
                encryption_key TEXT NOT NULL, access_hash TEXT NOT NULL,
                wrapped_key TEXT NOT NULL, verified_at_ms INTEGER NOT NULL,
                PRIMARY KEY(room_id,key_id)
            );
            CREATE TABLE IF NOT EXISTS mailbox_challenges (
                id TEXT PRIMARY KEY, payload_json TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS sync_packages (
                protocol INTEGER NOT NULL, room_id TEXT NOT NULL, key_id TEXT NOT NULL,
                device_id TEXT NOT NULL, revision INTEGER NOT NULL, uploaded_at_ms INTEGER NOT NULL,
                upload_ip TEXT, package_path TEXT NOT NULL, size_bytes INTEGER NOT NULL,
                PRIMARY KEY(protocol,room_id,key_id)
            );
            CREATE TABLE IF NOT EXISTS sync_device_activity (
                room_id TEXT NOT NULL, key_id TEXT NOT NULL, device_id TEXT NOT NULL,
                last_check_at_ms INTEGER NOT NULL, last_check_ip TEXT,
                PRIMARY KEY(room_id,key_id)
            );
            CREATE TABLE IF NOT EXISTS sync_package_history (
                protocol INTEGER NOT NULL, room_id TEXT NOT NULL, key_id TEXT NOT NULL,
                device_id TEXT NOT NULL, revision INTEGER NOT NULL, uploaded_at_ms INTEGER NOT NULL,
                upload_ip TEXT, package_path TEXT NOT NULL, size_bytes INTEGER NOT NULL,
                PRIMARY KEY(protocol,room_id,key_id,revision)
            );
            INSERT OR IGNORE INTO sync_package_history SELECT * FROM sync_packages;
            CREATE TABLE IF NOT EXISTS sync_events (
                id INTEGER PRIMARY KEY, protocol INTEGER NOT NULL, room_id TEXT NOT NULL,
                device_id TEXT, key_id TEXT, event TEXT NOT NULL, occurred_at_ms INTEGER NOT NULL,
                remote_ip TEXT, status_code INTEGER NOT NULL, target_key_id TEXT, revision INTEGER
            );
            CREATE INDEX IF NOT EXISTS ix_sync_events_room_time
                ON sync_events(protocol,room_id,occurred_at_ms,id);
            """);
        command.ExecuteNonQuery();
        ImportLegacyRegistry(db);
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private static SqliteCommand Sql(SqliteConnection db, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private void ImportLegacyRegistry(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        using var check = Sql(db, tx, "SELECT 1 FROM server_metadata WHERE key='legacy_registry_imported'");
        if (check.ExecuteScalar() is not null) return;
        var file = Path.Combine(_root, "verified-mailboxes.json");
        if (File.Exists(file))
        {
            var registry = JsonSerializer.Deserialize<MailboxRegistry>(File.ReadAllBytes(file), CloudProtocol.Json)
                ?? throw new InvalidDataException("Invalid legacy mailbox registry.");
            UpdateRegistry(db, tx, new([], []), registry);
        }
        using var mark = Sql(db, tx, "INSERT INTO server_metadata VALUES('legacy_registry_imported','1')");
        mark.ExecuteNonQuery();
        tx.Commit();
    }

    internal MailboxRegistry LoadRegistry()
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var devices = new Dictionary<string, List<VerifiedDevice>>(StringComparer.Ordinal);
        using (var cmd = Sql(db, tx, """
            SELECT room_id,key_id,device_id,encryption_key,access_hash,wrapped_key,verified_at_ms,device_name
            FROM mailbox_devices
            """))
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
            {
                var room = rows.GetString(0);
                if (!devices.TryGetValue(room, out var list)) devices.Add(room, list = []);
                list.Add(new(rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.GetString(4),
                    rows.GetString(5), DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(6)),
                    rows.IsDBNull(7) ? null : rows.GetString(7)));
            }
        var accounts = new List<MailboxAccount>();
        using (var cmd = Sql(db, tx, "SELECT mailbox_hash,room_id FROM mailbox_accounts"))
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
                accounts.Add(new(rows.GetString(0), rows.GetString(1), devices.GetValueOrDefault(rows.GetString(1))?.ToArray() ?? []));
        var challenges = new List<MailboxChallenge>();
        using (var cmd = Sql(db, tx, "SELECT payload_json FROM mailbox_challenges ORDER BY rowid"))
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
                challenges.Add(JsonSerializer.Deserialize<MailboxChallenge>(rows.GetString(0), CloudProtocol.Json)
                    ?? throw new InvalidDataException("Invalid stored mailbox challenge."));
        return new(accounts.ToArray(), challenges.ToArray());
    }

    internal void SaveRegistry(MailboxRegistry previous, MailboxRegistry next)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        UpdateRegistry(db, tx, previous, next);
        tx.Commit();
    }

    private static void UpdateRegistry(SqliteConnection db, SqliteTransaction tx, MailboxRegistry previous, MailboxRegistry next)
    {
        foreach (var account in next.Accounts.Except(previous.Accounts))
        {
            using var insert = Sql(db, tx, """
                INSERT INTO mailbox_accounts(mailbox_hash,room_id) VALUES($hash,$room) ON CONFLICT(mailbox_hash) DO NOTHING
                """, ("$hash", account.MailboxHash), ("$room", account.Room));
            insert.ExecuteNonQuery();
            foreach (var device in account.Devices)
            {
                using var command = Sql(db, tx, """
                    INSERT INTO mailbox_devices VALUES($room,$key,$device,$name,$encryption,$access,$wrapped,$verified)
                    ON CONFLICT(room_id,key_id) DO UPDATE SET device_id=excluded.device_id,
                        device_name=excluded.device_name, encryption_key=excluded.encryption_key,
                        access_hash=excluded.access_hash, wrapped_key=excluded.wrapped_key,
                        verified_at_ms=excluded.verified_at_ms
                    """, ("$room", account.Room), ("$key", device.KeyId), ("$device", device.Device),
                    ("$name", device.Name), ("$encryption", device.EncryptionKey), ("$access", device.AccessHash),
                    ("$wrapped", device.WrappedKey), ("$verified", device.VerifiedAt.ToUnixTimeMilliseconds()));
                command.ExecuteNonQuery();
            }
        }
        var retained = next.Challenges.Select(challenge => challenge.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var challenge in previous.Challenges.Where(challenge => !retained.Contains(challenge.Id)))
        {
            using var command = Sql(db, tx, "DELETE FROM mailbox_challenges WHERE id=$id", ("$id", challenge.Id));
            command.ExecuteNonQuery();
        }
        foreach (var challenge in next.Challenges.Except(previous.Challenges))
        {
            using var command = Sql(db, tx, """
                INSERT INTO mailbox_challenges VALUES($id,$payload)
                ON CONFLICT(id) DO UPDATE SET payload_json=excluded.payload_json
                """, ("$id", challenge.Id), ("$payload", JsonSerializer.Serialize(challenge, CloudProtocol.Json)));
            command.ExecuteNonQuery();
        }
    }

    internal Dictionary<string, long> ReadPackageRevisions(int protocol, string room)
    {
        using var db = Open();
        using var command = Sql(db, null, "SELECT key_id,revision FROM sync_packages WHERE protocol=$protocol AND room_id=$room",
            ("$protocol", protocol), ("$room", room));
        using var rows = command.ExecuteReader();
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        while (rows.Read()) result.Add(rows.GetString(0), rows.GetInt64(1));
        return result;
    }

    internal void SavePackage(int protocol, string room, string key, SyncPackageMetadata package)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var command = Sql(db, tx, """
            INSERT OR IGNORE INTO sync_package_history VALUES($protocol,$room,$key,$device,$revision,$uploaded,$ip,$path,$size);
            INSERT INTO sync_packages VALUES($protocol,$room,$key,$device,$revision,$uploaded,$ip,$path,$size)
            ON CONFLICT(protocol,room_id,key_id) DO UPDATE SET device_id=excluded.device_id,revision=excluded.revision,
                uploaded_at_ms=excluded.uploaded_at_ms,upload_ip=excluded.upload_ip,
                package_path=excluded.package_path,size_bytes=excluded.size_bytes
            WHERE excluded.revision>sync_packages.revision
            """, ("$protocol", protocol), ("$room", room), ("$key", key), ("$device", package.Device),
            ("$revision", package.Revision), ("$uploaded", package.UploadedAt), ("$ip", package.Ip),
            ("$path", package.RelativePath), ("$size", package.SizeBytes));
        command.ExecuteNonQuery();
        tx.Commit();
    }

    internal HashSet<(string Key, long Revision)> ReadArchivedRevisions(int protocol, string room)
    {
        using var db = Open();
        using var command = Sql(db, null, """
            SELECT key_id,revision FROM sync_package_history WHERE protocol=$protocol AND room_id=$room
            """, ("$protocol", protocol), ("$room", room));
        using var rows = command.ExecuteReader();
        var result = new HashSet<(string, long)>();
        while (rows.Read()) result.Add((rows.GetString(0), rows.GetInt64(1)));
        return result;
    }

    internal (string Key, SyncPackageMetadata Package)[] ReadLatestPackages(int protocol, string room)
    {
        using var db = Open();
        using var command = Sql(db, null, """
            SELECT key_id,device_id,revision,uploaded_at_ms,upload_ip,package_path,size_bytes
            FROM sync_packages WHERE protocol=$protocol AND room_id=$room
            """, ("$protocol", protocol), ("$room", room));
        using var rows = command.ExecuteReader();
        var result = new List<(string, SyncPackageMetadata)>();
        while (rows.Read())
            result.Add((rows.GetString(0), new(rows.GetString(1), rows.GetInt64(2), rows.GetInt64(3),
                rows.IsDBNull(4) ? null : rows.GetString(4), rows.GetString(5), rows.GetInt64(6))));
        return result.ToArray();
    }

    internal void RecordEvent(int protocol, string room, string? device, string? key, string kind, long now,
        string? ip, int status, string? target = null, long? revision = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var command = Sql(db, tx, """
            INSERT INTO sync_events(protocol,room_id,device_id,key_id,event,occurred_at_ms,remote_ip,status_code,target_key_id,revision)
            VALUES($protocol,$room,$device,$key,$event,$now,$ip,$status,$target,$revision)
            """, ("$protocol", protocol), ("$room", room), ("$device", device), ("$key", key),
            ("$event", kind), ("$now", now), ("$ip", ip), ("$status", status), ("$target", target), ("$revision", revision));
        command.ExecuteNonQuery();
        if (kind == "check" && status == 200 && device is not null && key is not null)
        {
            using var check = Sql(db, tx, """
            INSERT INTO sync_device_activity VALUES($room,$key,$device,$now,$ip)
            ON CONFLICT(room_id,key_id) DO UPDATE SET last_check_at_ms=excluded.last_check_at_ms, last_check_ip=excluded.last_check_ip
            WHERE excluded.last_check_at_ms>=sync_device_activity.last_check_at_ms
            """, ("$room", room), ("$key", key), ("$device", device),
            ("$now", now), ("$ip", ip));
            check.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
