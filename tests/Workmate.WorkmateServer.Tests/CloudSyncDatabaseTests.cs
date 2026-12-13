using System.Text.Json;
using Workmate.Cloud;
using Microsoft.Data.Sqlite;
using Xunit;

public sealed class CloudSyncDatabaseTests
{
    [Fact]
    public void LegacyAuthorizationImportsOnceWithoutChangingItsRoom()
    {
        var root = Directory.CreateTempSubdirectory("workmate-registry-").FullName;
        try
        {
            var room = CloudProtocol.RandomSecret();
            var bearer = CloudProtocol.RandomSecret();
            var key = CloudProtocol.RandomSecret();
            var device = Guid.NewGuid().ToString("N");
            var accessHash = CloudProtocol.Hash(System.Text.Encoding.UTF8.GetBytes(bearer));
            var registry = new MailboxRegistry([new("mailbox-hash", room,
                [new(key, device, "public-key", accessHash, "wrapped", DateTimeOffset.UtcNow)])], []);
            var legacy = Path.Combine(root, "verified-mailboxes.json");
            File.WriteAllBytes(legacy, JsonSerializer.SerializeToUtf8Bytes(registry, CloudProtocol.Json));
            Assert.Equal(new VerifiedSession(room, device, key), new MailboxVerification(root).Session(bearer));
            File.WriteAllText(legacy, "invalid after the successful import");
            Assert.Equal(new VerifiedSession(room, device, key), new MailboxVerification(root).Session(bearer));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task HistoricalPackagesAndChecksRemainAfterReplacementAndExpiry()
    {
        var root = Directory.CreateTempSubdirectory("workmate-packages-").FullName;
        try
        {
            var database = new CloudSyncDatabase(root);
            var room = CloudProtocol.RandomSecret();
            var key = CloudProtocol.RandomSecret();
            var device = Guid.NewGuid().ToString("N");
            var directory = Directory.CreateDirectory(Path.Combine(root, "verified-v3", room)).FullName;
            var previous = Path.Combine(directory, key + ".1.json");
            var body = JsonSerializer.SerializeToUtf8Bytes(new { payload = new { sender = new { device } } });
            File.WriteAllBytes(previous, body);
            var packets = new CloudRoom(directory, root, room, 3, database);
            packets.RestoreIndex();
            Assert.Equal(1, database.ReadPackageRevisions(3, room)[key]);

            Assert.Equal(204, await packets.SaveAsync(key, device, 2, body, "192.0.2.10", default));
            Assert.True(File.Exists(previous));
            Assert.Equal(2, Assert.Single(await packets.ListAsync(default)).Revision);
            database.RecordEvent(3, room, device, key, "check", 1, "192.0.2.20", 200);
            database.RecordEvent(3, room, device, key, "check", 2, "192.0.2.21", 200);
            database.RecordEvent(3, room, device, key, "download", 3, "192.0.2.21", 200, key, 2);
            database.RecordEvent(3, room, device, key, "upload", 4, "192.0.2.10", 409, key, 1);
            using var db = new SqliteConnection($"Data Source={Path.Combine(root, "workmate-sync.db")};Pooling=False");
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT device_id,upload_ip,package_path,size_bytes FROM sync_packages";
            using (var rows = cmd.ExecuteReader())
            {
                Assert.True(rows.Read());
                Assert.Equal(device, rows.GetString(0));
                Assert.Equal("192.0.2.10", rows.GetString(1));
                Assert.Equal(Path.Combine("verified-v3", room, key + ".2.json"), rows.GetString(2));
                Assert.Equal(body.Length, rows.GetInt64(3));
            }
            cmd.CommandText = "SELECT last_check_ip FROM sync_device_activity";
            Assert.Equal("192.0.2.21", cmd.ExecuteScalar());
            cmd.CommandText = "SELECT COUNT(*) FROM sync_events";
            Assert.Equal(4L, cmd.ExecuteScalar());
            cmd.CommandText = "SELECT COUNT(*) FROM sync_package_history";
            Assert.Equal(2L, cmd.ExecuteScalar());

            var current = Path.Combine(directory, key + ".2.json");
            cmd.CommandText = "UPDATE sync_packages SET uploaded_at_ms=1";
            cmd.ExecuteNonQuery();
            Assert.Empty(await packets.ListAsync(default));
            Assert.Null(await packets.ReadAsync(key, default));
            packets.RestoreIndex();
            Assert.Equal(2, database.ReadPackageRevisions(3, room)[key]);
            Assert.Equal(2, database.ReadArchivedRevisions(3, room).Count);
            Assert.True(File.Exists(previous));
            Assert.True(File.Exists(current));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
