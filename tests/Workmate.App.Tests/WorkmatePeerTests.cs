using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Workmate.Cloud;
using Xunit;

namespace Workmate;

public sealed class WorkmatePeerTests
{
    [Fact]
    public void CloudContentKeyIsIndependentOfDeviceSessionAndRejectsTampering()
    {
        var first = Identity();
        var root = RandomNumberGenerator.GetBytes(32);
        var bearer = CloudProtocol.RandomSecret();
        var settings = new WorkmateEnrollment(true, "cloud-test", first.Device.Device, false);
        var room = CloudProtocol.RandomSecret();
        var day = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var packet = Packet(settings, first.Device.Device, day, "First device");
        var encoded = CloudWorkmateTransport.Seal(packet, first, root, room);
        var keyId = CloudProtocol.KeyId(first.Device);
        Assert.Equal(packet.Revision, CloudWorkmateTransport.Open(encoded, settings, root, keyId, room).Revision);
        Assert.ThrowsAny<CryptographicException>(() => CloudWorkmateTransport.Open(encoded, settings, Convert.FromHexString(bearer), keyId, room));
        Assert.ThrowsAny<CryptographicException>(() => CloudWorkmateTransport.Open(encoded, settings, root, keyId,
            CloudProtocol.RandomSecret()));
        var envelope = JsonSerializer.Deserialize<CloudEnvelope>(encoded, CloudProtocol.Json)!;
        envelope.Payload.Ciphertext[0] ^= 1;
        Assert.False(CloudProtocol.Verify(envelope, room, keyId));
        Assert.Throws<CryptographicException>(() => CloudWorkmateTransport.Open(
            JsonSerializer.SerializeToUtf8Bytes(envelope, CloudProtocol.Json), settings, root, keyId, room));
    }

    [Fact]
    public async Task CloudSettingsRequireVerifiedMailboxBeforeEnabling()
    {
        var root = Path.Combine(Path.GetTempPath(), "workmate-token-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new LocalPaths(root);
            var store = new MailStore(paths);
            var profiles = new ProtectedProfileStore(paths);
            var sync = new ImapWorkmateSync(paths, store, profiles);
            var account = new ImapProfile("first@example.test", "imap.example.test", 993, "demo", Guid.NewGuid().ToString("N"));
            await Assert.ThrowsAsync<ArgumentException>(() => sync.SaveSettingsAsync("cloud", true, null, default));
            profiles.Save(account);
            Assert.Equal("unverified", sync.CloudVerificationState(account.EmailAddress));
            await Assert.ThrowsAsync<ArgumentException>(() => sync.SaveSettingsAsync("cloud", true, null, default));
            Assert.Null(sync.Settings.Load());
            var cloud = new CloudWorkmateTransport(paths, store);
            var room = CloudProtocol.RandomSecret();
            var device = Guid.NewGuid().ToString("N");
            var usFile = cloud.AccountFile(account.EmailAddress, null);
            Assert.Equal(usFile, cloud.AccountFile(account.EmailAddress, CloudRegion.UnitedStates));
            Assert.NotEqual(usFile, cloud.AccountFile(account.EmailAddress, CloudRegion.China));
            Directory.CreateDirectory(Path.GetDirectoryName(usFile)!);
            var verified = new LocalCloudAccount(CloudProtocol.RandomSecret(), device, room,
                RandomNumberGenerator.GetBytes(32), DateTimeOffset.UtcNow);
            File.WriteAllBytes(usFile, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(verified, CloudProtocol.Json),
                null, DataProtectionScope.CurrentUser));
            await sync.SaveSettingsAsync("cloud", true, null, default);
            Assert.Equal("cloud:" + room, sync.Settings.Load()?.Account);
            Assert.Equal("ready", sync.CloudVerificationState(account.EmailAddress, CloudRegion.UnitedStates));
            Assert.Equal("unverified", sync.CloudVerificationState(account.EmailAddress, CloudRegion.China));
            await Assert.ThrowsAsync<ArgumentException>(() => sync.SaveSettingsAsync("cloud", true, null, default, CloudRegion.China));
            Assert.Equal(CloudRegion.UnitedStates, sync.Settings.Load()?.CloudRegion);
            Assert.NotEqual(CloudWorkmateTransport.AccountScope(CloudRegion.China, room), sync.Settings.Load()?.Account);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task MailAndCloudPeersPreserveOperationsAndRejectAnOlderProjection()
    {
        var root = Path.Combine(Path.GetTempPath(), "workmate-peer-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new LocalPaths(root);
            Directory.CreateDirectory(Path.GetDirectoryName(paths.DatabasePath)!);
            var store = new MailStore(paths);
            await store.InitializeAsync();
            var profile = new ImapProfile("test@example.test", "example.test", 993, "test", Guid.NewGuid().ToString("N"));
            new ProtectedProfileStore(paths).Save(profile);
            var settings = new WorkmateEnrollment(true, WorkmateEnrollment.ForAccount(profile),
                Guid.NewGuid().ToString("N"), true);
            new WorkmateSettings(paths).Save(settings);

            var first = Guid.NewGuid().ToString("N");
            var second = Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var firstPacket = Packet(settings, first, now, "First device");
            var secondPacket = Packet(settings, second, now + 1, "Second device");
            var mail = firstPacket.Projection!.References[1];
            var key = MailStore.WorkmateMailKey(mail);
            firstPacket = firstPacket with { Decisions =
            [
                new("saved", key, "yes", now * 1000, first, mail),
                new("saved", key, "no", now * 1000 + 1, first, mail)
            ] };
            secondPacket = secondPacket with { Decisions = [new("processed", key, "yes", now * 1000, second, mail)] };
            Assert.Equal(first, WorkmatePackage.Open(WorkmatePackage.CreateZip(firstPacket), settings).Device);
            await store.MergeWorkmatePacketAsync(settings, "Workmate Synchronization", 20, 1, firstPacket, default, DateTimeOffset.Now);
            await store.MergeCloudWorkmatePacketAsync(settings, secondPacket, default);
            await store.MergeCloudWorkmatePacketAsync(settings, firstPacket, default);
            await store.MergeCloudWorkmatePacketAsync(settings, Packet(settings, second, now - 1, "Older snapshot"), default);
            var today = DateOnly.FromDateTime(DateTime.Now);
            var home = JsonSerializer.SerializeToElement(await store.ReadMailHomeAsync(today, new(today.Year, today.Month, 1), today, default));
            Assert.Equal(2, home.GetProperty("emails").GetArrayLength());
            var email = home.GetProperty("emails").EnumerateArray().Single(e => e.GetProperty("subject").GetString() == "First device");
            Assert.True(email.GetProperty("processed").GetBoolean());
            Assert.False(email.GetProperty("saved").GetBoolean());
            Assert.Equal(3, (await store.ReadWorkmateOperationsAsync(settings, default)).Length);
            Assert.Equal(now + 1, await store.PeerRevisionAsync(settings.Scope, second, default));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static LocalCloudIdentity Identity()
    {
        using var signing = RSA.Create(3072);
        return new(new(Guid.NewGuid().ToString("N"), Convert.ToBase64String(signing.ExportSubjectPublicKeyInfo())),
            signing.ExportPkcs8PrivateKey());
    }

    private static WorkmatePacket Packet(WorkmateEnrollment settings, string device, long revision, string subject)
    {
        var home = JsonSerializer.SerializeToElement(new
        {
            timeZone = TimeZoneInfo.Local.Id,
            updatedAtMs = revision,
            emails = new[] { new { emailId = 1, level = "strong", groupTitle = "测试", subject,
                receivedAtMs = revision, receivedMail = true, topics = Array.Empty<string>(), issueKeys = Array.Empty<string>(),
                actionTags = Array.Empty<string>(), saved = true, processed = false } },
            events = Array.Empty<object>(), tasks = Array.Empty<object>(),
            focus = new { sentTopics = Array.Empty<object>(), trackedIssues = Array.Empty<object>(),
                trackingSuggestions = Array.Empty<object>(), trackingHistory = Array.Empty<object>(), autoTracking = false }
        });
        return new(WorkmatePackage.PeerVersion, settings.Scope, device, new(1, device, "Same name"),
            new(home, new() { [1] = new($"<{device}@example.test>", device, revision) }, [], 1, device, revision), [], revision);
    }
}
