using System.Security.Cryptography;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Workmate.Cloud;
using Microsoft.AspNetCore.Builder;
using Xunit;

public sealed class MailboxVerificationTests
{
    [Fact]
    public async Task RegistersAndStoresAnAccountBeyondTheFormerRoomLimit()
    {
        var root = Directory.CreateTempSubdirectory("workmate-rooms-").FullName;
        try
        {
            var accounts = Enumerable.Range(0, 128)
                .Select(_ => new MailboxAccount(CloudProtocol.RandomSecret(), CloudProtocol.RandomSecret(), []))
                .ToArray();
            var database = new CloudSyncDatabase(root);
            database.SaveRegistry(new([], []), new(accounts, []));
            foreach (var account in accounts) Directory.CreateDirectory(Path.Combine(root, "verified-v3", account.Room));

            var verification = new MailboxVerification(root, database: database);
            var enrollment = Enrollment("new-account@example.test");
            MarkVerified(verification, enrollment);
            var session = Assert.IsType<VerifiedSession>(verification.Session(enrollment.Access));
            Assert.Equal(129, database.LoadRegistry().Accounts.Length);

            var rooms = new CloudRooms(root, "verified-v3", CloudProtocol.Version, database);
            Assert.Equal(204, await rooms.SaveAsync(session.Room, session.KeyId, session.Device, 1, [1], null, default));
            Assert.Equal(1, database.ReadPackageRevisions(CloudProtocol.Version, session.Room)[session.KeyId]);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("cn", "https://cn-sync.example.com/workmate/verify")]
    [InlineData("us", "https://us-sync.example.com/workmate/verify")]
    public async Task RegionLinkOpensPageAndConfirmsWithOnePost(string region, string expectedUrl)
    {
        var root = Path.Combine(Path.GetTempPath(), "workmate-verify-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var service = new MailboxVerification(root, region: region);
            var request = Enrollment("owner@example.test");
            var link = new Uri(service.Begin(request, request.Mailbox).Link!);
            Assert.Equal(expectedUrl, link.GetLeftPart(UriPartial.Path));
            var builder = WebApplication.CreateSlimBuilder();
            await using var app = builder.Build();
            app.Urls.Add("http://127.0.0.1:0");
            MailboxVerification.Map(app, service, builder.Configuration);
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var page = await client.GetStringAsync("/verify");
            Assert.Contains("verifyWhenVisible();", page);
            Assert.DoesNotContain("<button", page);
            Assert.Equal("verify", service.Status(request.Access).State);
            using var confirmed = await client.PostAsJsonAsync("/v3/auth/confirm", new CloudVerification(link.Fragment[1..]));
            Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
            Assert.Equal("ready", service.Status(request.Access).State);
            using var replay = await client.PostAsJsonAsync("/v3/auth/confirm", new CloudVerification(link.Fragment[1..]));
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void UnverifiedAndUnapprovedDevicesCannotAccessSyncRooms()
    {
        var root = Path.Combine(Path.GetTempPath(), "workmate-verify-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new TestClock();
            var service = new MailboxVerification(root, clock);
            var first = Enrollment("owner@example.test");
            var requested = service.Begin(first, first.Mailbox);
            Assert.Equal(202, requested.Status);
            Assert.Equal("verify", service.Status(first.Access).State);
            Assert.Null(service.Session(first.Access));
            Assert.False(service.Verify(CloudProtocol.RandomSecret()));
            Assert.True(service.Verify(new Uri(requested.Link!).Fragment[1..]));
            Assert.False(service.Verify(new Uri(requested.Link!).Fragment[1..]));
            var authorized = Assert.IsType<VerifiedSession>(service.Session(first.Access));
            Assert.Equal(first.RecoveryBox, service.Status(first.Access).WrappedKey);

            clock.Advance(TimeSpan.FromMinutes(2));
            var second = Enrollment(first.Mailbox);
            Assert.Equal(400, service.Begin(second with { EncryptionKey = first.EncryptionKey }, second.Mailbox).Status);
            MarkVerified(service, second);
            Assert.Equal("approve", service.Status(second.Access).State);
            Assert.Null(service.Session(second.Access));
            var pending = Assert.Single(service.Pending(authorized));

            var different = Enrollment("other@example.test");
            MarkVerified(service, different);
            var foreign = Assert.IsType<VerifiedSession>(service.Session(different.Access));
            Assert.NotEqual(authorized.Room, foreign.Room);
            Assert.False(service.Approve(foreign, pending.Id, second.RecoveryBox));
            Assert.True(service.Approve(authorized, pending.Id, second.RecoveryBox));
            Assert.Equal(authorized.Room, service.Session(second.Access)?.Room);

            var restored = new MailboxVerification(root);
            Assert.Equal("ready", restored.Status(second.Access).State);
            Assert.Empty(restored.Pending(authorized));
            var persisted = JsonSerializer.Serialize(new CloudSyncDatabase(root).LoadRegistry());
            Assert.DoesNotContain(first.Access, persisted);
            Assert.DoesNotContain(first.Mailbox, persisted);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void FailedDeliveryAndReusedLinksCannotVerifyADevice()
    {
        var root = Path.Combine(Path.GetTempPath(), "workmate-verify-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var service = new MailboxVerification(root);
            var request = Enrollment("owner@example.test");
            var pending = service.Begin(request, request.Mailbox);
            service.Cancel(pending.Challenge!.Id);
            Assert.False(service.Verify(new Uri(pending.Link!).Fragment[1..]));
            Assert.Null(service.Session(request.Access));
            Assert.Equal(429, service.Begin(request, request.Mailbox).Status);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static void MarkVerified(MailboxVerification service, CloudEnroll request)
    {
        var announced = service.Begin(request, request.Mailbox);
        Assert.Equal(202, announced.Status);
        Assert.True(service.Verify(new Uri(announced.Link!).Fragment[1..]));
    }

    private static CloudEnroll Enrollment(string mailbox)
    {
        using var signing = RSA.Create(3072);
        using var encryption = RSA.Create(3072);
        var request = new CloudEnroll(mailbox, "Demo device", new(Guid.NewGuid().ToString("N"),
                Convert.ToBase64String(signing.ExportSubjectPublicKeyInfo())),
            Convert.ToBase64String(encryption.ExportSubjectPublicKeyInfo()),
            Convert.ToBase64String(encryption.Encrypt(RandomNumberGenerator.GetBytes(32), RSAEncryptionPadding.OaepSHA256)),
            CloudProtocol.RandomSecret());
        return request with { Signature = signing.SignData(CloudProtocol.EnrollmentProof(request),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pss) };
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan offset) => _now += offset;
    }
}
