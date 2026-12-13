using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Workmate.Cloud;

namespace Workmate;

internal sealed record LocalCloudIdentity(CloudDevice Device, byte[] SigningPrivate, byte[]? EncryptionPrivate = null);
internal sealed record LocalCloudAccount(string Access, string Device, string? Room = null, byte[]? ContentKey = null,
    DateTimeOffset? VerifiedAt = null);

internal sealed class CloudWorkmateTransport(LocalPaths paths, MailStore store)
{
    private static Uri ApiBase(string? region) => new(CloudRegion.PublicBase(region), "v3/");
    internal static string AccountScope(string? region, string room) =>
        (CloudRegion.Resolve(region) == CloudRegion.China ? "cloud:cn:" : "cloud:") + room;
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(45) };
    private static readonly object KeysGate = new();

    private static string CanonicalMailbox(string mailbox) => mailbox.Trim().ToLowerInvariant();
    private string IdentityFile(string device) => Path.Combine(paths.Root, "Runtime", $"cloud-device-{device}.bin");
    internal string AccountFile(string mailbox, string? region)
    {
        var suffix = CloudRegion.Resolve(region) == CloudRegion.China ? "cn-" : "";
        return Path.Combine(paths.Root, "Runtime",
            $"cloud-account-{suffix}{CloudProtocol.Hash(Encoding.UTF8.GetBytes(CanonicalMailbox(mailbox)))}.bin");
    }

    internal LocalCloudAccount? Account(string mailbox, string? region) =>
        ReadProtected<LocalCloudAccount>(AccountFile(mailbox, region));

    internal async Task BeginVerificationAsync(string mailbox, string device, string region, CancellationToken token)
    {
        var identity = Identity(device);
        var access = CloudProtocol.RandomSecret();
        var initial = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportPkcs8PrivateKey(identity.EncryptionPrivate!, out _);
            var enroll = new CloudEnroll(mailbox, Environment.MachineName, identity.Device,
                Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo()),
                Convert.ToBase64String(rsa.Encrypt(initial, RSAEncryptionPadding.OaepSHA256)), access);
            using var signing = RSA.Create();
            signing.ImportPkcs8PrivateKey(identity.SigningPrivate, out _);
            enroll = enroll with { Signature = signing.SignData(CloudProtocol.EnrollmentProof(enroll),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pss) };
            using var request = Request(HttpMethod.Post, new Uri(ApiBase(region), "auth/request"), null);
            request.Content = JsonContent.Create(enroll, options: CloudProtocol.Json);
            using var response = await Http.SendAsync(request, token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new InvalidOperationException("验证请求过于频繁，请稍后重试。");
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("验证邮件暂时无法发送，请稍后重试。");
            WriteProtected(AccountFile(mailbox, region), new LocalCloudAccount(access, device));
        }
        finally { CryptographicOperations.ZeroMemory(initial); }
    }

    internal async Task<string> CheckVerificationAsync(string mailbox, string region, CancellationToken token)
    {
        var local = Account(mailbox, region);
        if (local is null) return "unverified";
        var response = await GetAuthAsync<CloudEnrollmentStatus>(region, "auth/status", local.Access, token);
        if (response.State != "ready")
        {
            if (response.State == "expired")
                WriteProtected(AccountFile(mailbox, region), local with { Room = null, ContentKey = null, VerifiedAt = null });
            return response.State;
        }
        if (local.Room == response.Room && local.ContentKey is { Length: 32 }) return "ready";
        if (!CloudProtocol.IsKeyId(response.Room) || !CloudProtocol.ValidWrappedKey(response.WrappedKey))
            throw new InvalidDataException("云同步授权响应无效。");
        using var encryption = RSA.Create();
        encryption.ImportPkcs8PrivateKey(Identity(local.Device).EncryptionPrivate!, out _);
        var key = encryption.Decrypt(Convert.FromBase64String(response.WrappedKey!), RSAEncryptionPadding.OaepSHA256);
        try
        {
            if (key.Length != 32) throw new InvalidDataException("云同步密钥长度无效。");
            WriteProtected(AccountFile(mailbox, region), local with
                { Room = response.Room, ContentKey = key, VerifiedAt = DateTimeOffset.UtcNow });
        }
        finally { CryptographicOperations.ZeroMemory(key); }
        return "ready";
    }

    internal Task<CloudPending[]> PendingAsync(string mailbox, string region, CancellationToken token) =>
        Account(mailbox, region) is { ContentKey.Length: 32 } local
            ? GetAuthAsync<CloudPending[]>(region, "auth/pending", local.Access, token) : Task.FromResult(Array.Empty<CloudPending>());

    internal async Task ApproveAsync(string mailbox, string id, string region, CancellationToken token)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("设备确认请求无效。");
        var local = Account(mailbox, region);
        if (local?.ContentKey is not { Length: 32 } key) throw new InvalidOperationException("请在已授权设备上批准。");
        try
        {
            var device = (await GetAuthAsync<CloudPending[]>(region, "auth/pending", local.Access, token)).SingleOrDefault(d => d.Id == id)
                ?? throw new InvalidOperationException("设备请求已失效。");
            using var rsa = CloudProtocol.PublicKey(device.EncryptionKey);
            using var request = Request(HttpMethod.Post, new Uri(ApiBase(region), "auth/pending/" + id + "/approve"), local.Access);
            request.Content = JsonContent.Create(new CloudApproval(Convert.ToBase64String(
                rsa.Encrypt(key, RSAEncryptionPadding.OaepSHA256))), options: CloudProtocol.Json);
            using var response = await Http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException("设备授权未成功，请刷新后重试。");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static async Task<T> GetAuthAsync<T>(string region, string route, string access, CancellationToken token)
    {
        var data = await DownloadAsync(new Uri(ApiBase(region), route), access, 128 * 1024, token);
        return JsonSerializer.Deserialize<T>(data, CloudProtocol.Json)
            ?? throw new InvalidDataException("云同步验证响应无效。");
    }

    private LocalCloudIdentity Identity(string device)
    {
        if (!WorkmatePackage.IsDevice(device)) throw new ArgumentException("设备 ID 无效。");
        lock (KeysGate)
        {
            var path = IdentityFile(device);
            var existing = ReadProtected<LocalCloudIdentity>(path);
            if (existing?.EncryptionPrivate is not null) return existing;
            using var encryption = RSA.Create(3072);
            using var signing = existing is null ? RSA.Create(3072) : null;
            var identity = new LocalCloudIdentity(
                existing?.Device ?? new(device, Convert.ToBase64String(signing!.ExportSubjectPublicKeyInfo())),
                existing?.SigningPrivate ?? signing!.ExportPkcs8PrivateKey(), encryption.ExportPkcs8PrivateKey());
            WriteProtected(path, identity);
            return identity;
        }
    }

    private static T? ReadProtected<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<T>(bytes, CloudProtocol.Json); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void WriteProtected<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, CloudProtocol.Json);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(temp, path, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            File.Delete(temp);
        }
    }

    internal static byte[] Seal(WorkmatePacket packet, LocalCloudIdentity owner, byte[] contentRoot, string room)
    {
        var zip = WorkmatePackage.CreateZip(packet);
        var salt = RandomNumberGenerator.GetBytes(16);
        var contentKey = PackageKey(contentRoot, salt);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[zip.Length];
        var tag = new byte[16];
        try
        {
            using var aes = new AesGcm(contentKey, tag.Length);
            aes.Encrypt(nonce, zip, ciphertext, tag, Associated(room, packet.Revision, CloudProtocol.KeyId(owner.Device)));
            var payload = new CloudPayload(CloudProtocol.Version, room, packet.Revision, owner.Device, salt, nonce, ciphertext, tag);
            using var signing = RSA.Create();
            signing.ImportPkcs8PrivateKey(owner.SigningPrivate, out _);
            var signature = signing.SignData(JsonSerializer.SerializeToUtf8Bytes(payload, CloudProtocol.Json),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            return JsonSerializer.SerializeToUtf8Bytes(new CloudEnvelope(payload, signature), CloudProtocol.Json);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(contentKey);
            CryptographicOperations.ZeroMemory(zip);
        }
    }

    internal static WorkmatePacket Open(byte[] encoded, WorkmateEnrollment settings, byte[] contentRoot, string keyId, string room)
    {
        var envelope = JsonSerializer.Deserialize<CloudEnvelope>(encoded, CloudProtocol.Json);
        if (!CloudProtocol.Verify(envelope, room, keyId))
            throw new CryptographicException("同步包签名验证失败。");
        var payload = envelope!.Payload;
        var key = PackageKey(contentRoot, payload.Salt);
        var zip = new byte[payload.Ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(payload.Nonce, payload.Ciphertext, payload.Tag, zip, Associated(room, payload.Revision, keyId));
            var packet = WorkmatePackage.Open(zip, settings);
            if (packet.Version != WorkmatePackage.PeerVersion || packet.Device != payload.Sender.Device || packet.Revision != payload.Revision)
                throw new CryptographicException("同步包设备或版本不匹配。");
            return packet;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(zip);
        }
    }

    private static byte[] PackageKey(byte[] root, byte[] salt) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, root, 32, salt, "workmate-cloud-v3-package"u8.ToArray());

    private static byte[] Associated(string room, long revision, string keyId) =>
        Encoding.UTF8.GetBytes(FormattableString.Invariant($"workmate-cloud-v3\n{room}\n{revision}\n{keyId}"));

    internal async Task<string> SyncAsync(WorkmateEnrollment settings, CancellationToken token)
    {
        var local = settings.CloudMailbox is { } mailbox ? Account(mailbox, settings.CloudRegion) : null;
        if (local is not { Room: not null, ContentKey.Length: 32 } || settings.Account != AccountScope(settings.CloudRegion, local.Room))
            throw new InvalidOperationException("请在同步设置完成邮箱验证。");
        try { return await SyncRoomAsync(settings, local.ContentKey, local.Access, local.Room, token); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        { throw new InvalidOperationException("云同步授权已过期。请重新验证邮箱。"); }
        finally { CryptographicOperations.ZeroMemory(local.ContentKey); }
    }

    private async Task<string> SyncRoomAsync(WorkmateEnrollment settings, byte[] root, string bearer, string room, CancellationToken token)
    {
        var service = new Uri(ApiBase(settings.CloudRegion), "sync/");
        var owner = Identity(settings.Device);
        var owned = CloudProtocol.KeyId(owner.Device);
        var items = JsonSerializer.Deserialize<CloudItem[]>(await DownloadAsync(service, bearer, 8192, token), CloudProtocol.Json)
            ?? throw new InvalidDataException("云同步设备列表无效。");
        if (items.Length > CloudProtocol.MaxDevices || items.Any(item => item is null || !CloudProtocol.IsKeyId(item.KeyId)))
            throw new InvalidDataException("云同步设备列表无效。");
        var rejected = 0;
        foreach (var item in items)
        {
            // The list only identifies signing keys. Use a separate cursor for each key.
            if (await store.CloudKeyRevisionAsync(settings.Scope, item.KeyId, token) >= item.Revision) continue;
            try
            {
                var data = await DownloadAsync(new Uri(service, item.KeyId), bearer, CloudProtocol.MaxEnvelopeBytes, token);
                var packet = Open(data, settings, root, item.KeyId, room);
                await store.MergeCloudWorkmatePacketAsync(settings, packet, token, item.KeyId);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
            catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidDataException)
            {
                rejected++;
            }
        }
        await store.ApplyPendingWorkmateDecisionsAsync(settings, token);
        var remote = items.FirstOrDefault(item => item.KeyId == owned);
        var (outgoing, digest) = await store.CreatePeerPacketAsync(settings, token);
        var existing = await store.PeerPublicationAsync(settings, token);
        if (existing.Digest != digest || remote is null || remote.Revision != existing.Revision)
        {
            if (store.CurrentWorkmate() != settings)
                throw new InvalidOperationException("邮箱或同步设置已变化，将在下一轮重新检查。");
            using var upload = Request(HttpMethod.Put, new Uri(service, owned), bearer);
            upload.Content = new ByteArrayContent(Seal(outgoing, owner, root, room));
            upload.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await Http.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await store.SavePeerPublicationAsync(outgoing, digest, token, owned);
        }
        return "云同步 · " + DateTime.Now.ToString("HH:mm:ss") +
            (rejected == 0 ? "" : $" · {rejected} 份同步包未通过校验");
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri uri, string? bearer) =>
        new(method, uri) { Headers = { Authorization = bearer is null ? null : new AuthenticationHeaderValue("Bearer", bearer) } };

    private static async Task<byte[]> DownloadAsync(Uri uri, string bearer, int limit, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        using var request = Request(HttpMethod.Get, uri, bearer);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("同步响应过大。");
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var bytes = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = await stream.ReadAsync(buffer, deadline.Token)) > 0)
        {
            if (bytes.Length + read > limit) throw new InvalidDataException("同步响应过大。");
            bytes.Write(buffer, 0, read);
        }
        return bytes.ToArray();
    }
}
