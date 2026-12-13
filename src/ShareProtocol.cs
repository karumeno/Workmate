namespace Workmate.Sharing;

internal static class ShareLimits
{
    public const int MaxEmails = 10;
    public const int MaxFiles = 50;
    public const int MaxFileBytes = 10 * 1024 * 1024;
    public const int MaxTotalFileBytes = 32 * 1024 * 1024;
    public const int MaxManifestBytes = 4 * 1024 * 1024;
    public const int MaxBodyChars = 200_000;
    public const int DefaultExpirationMinutes = 60;
    public const int MaxExpirationMinutes = 1440;
    public const int ProtocolVersion = 2;
    public const int MaxRequestBytes = MaxTotalFileBytes + MaxManifestBytes + 1024 * 1024;

    public static bool TryHttpsOrigin(string? text, out Uri origin)
    {
        origin = null!;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrEmpty(url.Host) || url.AbsolutePath != "/" || url.UserInfo.Length != 0 ||
            url.Query.Length != 0 || url.Fragment.Length != 0) return false;
        origin = url;
        return true;
    }

    public static bool IsShortToken(string value) => value.Length == 16 &&
        value.All(x => x is >= '0' and <= '9' or >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '-' or '_');

    public static bool IsToken(string value) => IsShortToken(value) || value.Length == 64 &&
        value.All(x => x is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static bool ValidFilename(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 255 && !value.Any(c => char.IsControl(c) || c is '/' or '\\');
}

internal sealed record ShareManifest(ShareMail[] Emails, ShareFile[] Files,
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.Strict)]
    int? ExpiresInMinutes = null);
internal sealed record ShareMail(string Subject, string Sender, long SentAtMs, string Body, string? Html = null);
internal sealed record ShareFile(int EmailIndex, string Name, long SizeBytes, string? ContentId = null, bool IsInline = false);
internal sealed record ShareCreated(string Url, DateTimeOffset ExpiresAtUtc);
internal sealed record ShareHealth(int ShareProtocol);
