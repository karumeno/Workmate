using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Workmate.Cloud;

internal sealed record CloudDevice(string Device, string SigningKey);
internal sealed record CloudPayload(int Version, string Room, long Revision, CloudDevice Sender, byte[] Salt, byte[] Nonce,
    byte[] Ciphertext, byte[] Tag);
internal sealed record CloudEnvelope(CloudPayload Payload, byte[] Signature);
internal sealed record CloudItem(string KeyId, long Revision);
internal sealed record CloudEnroll(string Mailbox, string Name, CloudDevice Device, string EncryptionKey, string RecoveryBox,
    string Access, byte[]? Signature = null);
internal sealed record CloudVerification(string Code);
internal sealed record CloudEnrollmentStatus(string State, string? Room = null, string? WrappedKey = null);
internal sealed record CloudPending(string Id, string Name, string Device, string EncryptionKey);
internal sealed record CloudApproval(string WrappedKey);

internal static class CloudRegion
{
    public const string China = "cn";
    public const string UnitedStates = "us";

    public static string Resolve(string? region) => region switch
    {
        null or UnitedStates => UnitedStates,
        China => China,
        _ => throw new ArgumentException("未知的云同步服务器地区。", nameof(region))
    };

    public static Uri PublicBase(string? region)
    {
        var china = Resolve(region) == China;
        var variable = china ? "WORKMATE_CLOUD_CN_URL" : "WORKMATE_CLOUD_US_URL";
        var configured = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(configured))
            return new Uri(china ? "https://my1ai.cn/workmate/" : "https://myai-worker.com/workmate/");
        if (!Uri.TryCreate(configured.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var address) ||
            address.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length != 0 ||
            address.Query.Length != 0 || address.Fragment.Length != 0)
            throw new ArgumentException($"请为 {variable} 配置有效的 HTTPS 服务地址。");
        return address;
    }
}

internal static class CloudProtocol
{
    internal const int Version = 3;
    internal const int MaxZipBytes = 8 * 1024 * 1024;
    internal const int MaxEnvelopeBytes = 12 * 1024 * 1024;
    internal const int MaxDevices = 16;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 12 };

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static string RoomId(string token) => Hash(Encoding.UTF8.GetBytes(token));
    internal static string KeyId(CloudDevice device) => Hash(Convert.FromBase64String(device.SigningKey));
    internal static bool IsKeyId(string? id) => id is { Length: 64 } && id.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    internal static bool ValidBearer(string? value) => IsHex(value, 64);
    internal static string RandomSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal static byte[] EnrollmentProof(CloudEnroll request) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            purpose = "workmate-cloud-v3-enrollment", request.Mailbox, request.Name, request.Device,
            request.EncryptionKey, request.RecoveryBox, request.Access
        }, Json);
    internal static bool ValidWrappedKey(string? value)
    {
        if (value is not { Length: 512 }) return false;
        Span<byte> decoded = stackalloc byte[384];
        return Convert.TryFromBase64String(value, decoded, out var count) && count == decoded.Length;
    }
    private static bool IsHex(string? value, int length) => value?.Length == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f');

    internal static RSA PublicKey(string encoded)
    {
        var bytes = Convert.FromBase64String(encoded);
        var key = RSA.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read != bytes.Length || key.KeySize != 3072 ||
                !key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(bytes))
                throw new CryptographicException("Unsupported RSA public key.");
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    internal static bool Verify(CloudEnvelope? envelope, string room, string keyId, int version = Version)
    {
        if (envelope?.Payload is not { Salt.Length: 16, Nonce.Length: 12, Tag.Length: 16,
            Ciphertext.Length: > 0 and <= MaxZipBytes } payload ||
            payload.Version != version ||
            envelope.Signature is not { Length: 384 } || payload.Room != room ||
            payload.Revision <= 0 || payload.Revision > DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds() ||
            payload.Sender is not { SigningKey.Length: <= 900 } ||
            !Guid.TryParseExact(payload.Sender.Device, "N", out _))
            return false;
        try
        {
            if (KeyId(payload.Sender) != keyId) return false;
            using var key = PublicKey(payload.Sender.SigningKey);
            return key.VerifyData(JsonSerializer.SerializeToUtf8Bytes(payload, Json), envelope.Signature,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException) { return false; }
    }
}
