using System.IO.Compression;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Workmate;

internal sealed record WorkmateEnrollment(bool Enabled, string Account, string Device, bool AtRoot, string? Consumer = null,
    string? Mode = null, string? CloudMailbox = null, string? CloudRegion = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string SyncMode => Mode ?? (Enabled ? "mail" : "off");
    public static string ResolveConsumer(string? consumer) =>
        string.IsNullOrWhiteSpace(consumer) ? Environment.MachineName : consumer.Trim();

    public string Scope => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("workmate-zip-v2\n" + Account)));
    public static string ForAccount(ImapProfile profile) =>
        string.Join("|", profile.Host.Trim().ToLowerInvariant(), profile.Port, profile.EmailAddress.Trim().ToLowerInvariant());
}

internal sealed class WorkmateSettings(LocalPaths paths)
{
    private string FilePath => Path.Combine(paths.Root, "Runtime", "workmate-sync.json");

    public WorkmateEnrollment? Load() => File.Exists(FilePath)
        ? JsonSerializer.Deserialize<WorkmateEnrollment>(File.ReadAllBytes(FilePath))
        : null;

    public void Save(WorkmateEnrollment value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(value));
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

internal sealed record WorkmateAuthority(long Term, string Device, string Consumer);
internal sealed record WorkmateMailRef(string? MessageId, string BodyHash, long ReceivedAt);
internal sealed record WorkmateDecision(string Kind, string Target, string Value, long Clock, string Device, WorkmateMailRef? Mail);
internal sealed record WorkmateProjection(JsonElement Home, Dictionary<long, WorkmateMailRef> References,
    Dictionary<string, long> Updates, long Term, string Device, long Sequence);
internal sealed record WorkmatePacket(int Version, string Scope, string Device, WorkmateAuthority? Authority,
    WorkmateProjection? Projection, WorkmateDecision[] Decisions, long Revision = 0);

internal static class WorkmatePackage
{
    internal const string FolderName = "Workmate Synchronization";
    internal const int Version = 2;
    internal const int PeerVersion = 3;
    internal const string Subject = "Workmate Synchronization v2";
    private const string SubjectPrefix = "工作助手同步 · ";
    internal const string AttachmentName = "workmate-sync.zip";
    private const string AttachmentPrefix = "workmate-sync-";
    internal const int MaxZipBytes = 8 * 1024 * 1024;
    private const int MaxJsonBytes = 32 * 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 40 };

    internal static string SyncSubject(string machineName, DateTimeOffset timestamp) =>
        SubjectPrefix + machineName + " · " + timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    internal static bool IsSyncSubject(string? subject) =>
        subject == Subject || subject?.StartsWith(SubjectPrefix, StringComparison.Ordinal) == true;

    internal static string TimestampedAttachmentName(DateTimeOffset timestamp) =>
        AttachmentPrefix + timestamp.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".zip";

    internal static bool IsAttachmentName(string? name) => name == AttachmentName ||
        name is not null && name.Length == AttachmentPrefix.Length + 14 + ".zip".Length &&
        name.StartsWith(AttachmentPrefix, StringComparison.Ordinal) &&
        name.EndsWith(".zip", StringComparison.Ordinal) &&
        DateTime.TryParseExact(name.AsSpan(AttachmentPrefix.Length, 14), "yyyyMMddHHmmss",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    public static byte[] CreateZip(WorkmatePacket packet)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(packet, Json);
        if (json.Length > MaxJsonBytes) throw new InvalidDataException("同步 JSON 超过大小限制。");
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("snapshot.json").Open())
            entry.Write(json);
        if (buffer.Length > MaxZipBytes) throw new InvalidDataException("同步包超过大小限制。");
        return buffer.ToArray();
    }

    public static WorkmatePacket Open(byte[] bytes, WorkmateEnrollment settings)
    {
        if (bytes.Length is <= 0 or > MaxZipBytes || !bytes.AsSpan().StartsWith("PK\u0003\u0004"u8))
            throw new InvalidDataException("不是支持的 Workmate 同步包。");
        using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        if (archive.Entries.Count != 1 || archive.Entries[0].FullName != "snapshot.json" ||
            archive.Entries[0].Length > MaxJsonBytes)
            throw new InvalidDataException("同步包结构或大小无效。");
        using var data = archive.Entries[0].Open();
        using var json = new MemoryStream();
        var chunk = new byte[81920];
        int count;
        while ((count = data.Read(chunk)) > 0)
        {
            if (json.Length + count > MaxJsonBytes) throw new InvalidDataException("同步 JSON 超过大小限制。");
            json.Write(chunk, 0, count);
        }
        json.Position = 0;
        var packet = JsonSerializer.Deserialize<WorkmatePacket>(json, Json);
        if (packet is not { Decisions.Length: <= 100_000 } || packet.Version is not (Version or PeerVersion) ||
            packet.Version == PeerVersion && (packet.Revision <= 0 || packet.Revision > DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds() ||
                packet.Authority?.Device != packet.Device || packet.Projection?.Sequence != packet.Revision) ||
            packet.Scope != settings.Scope || !IsDevice(packet.Device) ||
            (packet.Authority is { } authority && (authority.Term is <= 0 or >= long.MaxValue || !IsDevice(authority.Device) ||
                string.IsNullOrWhiteSpace(authority.Consumer) || authority.Consumer.Length > 160)) ||
            (packet.Projection is { } projection && (packet.Authority?.Device != packet.Device ||
                projection.Term != packet.Authority?.Term || projection.Device != packet.Device ||
                projection.Sequence is <= 0 or >= long.MaxValue ||
                projection.References is null || projection.References.Values.Any(reference =>
                    reference is null || reference.BodyHash is not { Length: > 0 and <= 128 }) ||
                projection.Updates is null || !HasHomeStructure(projection.Home))))
            throw new InvalidDataException("同步包版本、邮箱或主页结构无效。");
        return packet;
    }

    internal static bool IsDevice(string? device) => Guid.TryParseExact(device, "N", out _);

    private static bool HasHomeStructure(JsonElement home)
    {
        if (home.ValueKind != JsonValueKind.Object ||
            !home.TryGetProperty("timeZone", out var zone) || zone.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(zone.GetString()) ||
            !home.TryGetProperty("focus", out var focus) || focus.ValueKind != JsonValueKind.Object)
            return false;
        return HasObjectArray(home, "emails", IsHomeEmail) &&
            HasObjectArray(home, "events", item => IsString(item, "key") && IsString(item, "date")) &&
            HasObjectArray(home, "tasks", item => IsString(item, "key")) &&
            HasObjectArray(focus, "sentTopics", item => IsString(item, "key") &&
                IsString(item, "decision") && HasObjectArray(item, "evidenceEmails")) &&
            HasObjectArray(focus, "trackedIssues", IsIssue) && HasObjectArray(focus, "trackingSuggestions", IsIssue) &&
            HasObjectArray(focus, "trackingHistory", IsIssue) &&
            focus.TryGetProperty("autoTracking", out var auto) && auto.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    private static bool IsHomeEmail(JsonElement mail) =>
        IsString(mail, "groupTitle") && IsString(mail, "level") && IsString(mail, "subject") &&
        mail.TryGetProperty("receivedAtMs", out var received) && received.ValueKind == JsonValueKind.Number &&
        received.TryGetInt64(out var ms) && ms is >= 0 and <= 253402300799999 &&
        IsOptionalString(mail, "summary") && IsOptionalString(mail, "reason") &&
        IsStringArray(mail, "topics") && IsStringArray(mail, "issueKeys") && IsStringArray(mail, "actionTags");

    private static bool IsIssue(JsonElement issue) =>
        IsString(issue, "key") && IsString(issue, "decision") &&
        issue.TryGetProperty("scopeKnown", out var scope) && scope.ValueKind is JsonValueKind.True or JsonValueKind.False &&
        issue.TryGetProperty("latest", out var latest) && latest.ValueKind == JsonValueKind.Object &&
        IsString(latest, "status") && IsStringArray(issue, "outstanding") &&
        HasObjectArray(issue, "requirements", requirement => requirement.TryGetProperty("item", out var item) &&
            item.ValueKind == JsonValueKind.Object && HasObjectArray(requirement, "progress"));

    private static bool IsString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String;

    private static bool IsOptionalString(JsonElement obj, string name) =>
        !obj.TryGetProperty(name, out var item) || item.ValueKind is JsonValueKind.Null or JsonValueKind.String;

    private static bool IsStringArray(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array &&
        list.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String);

    private static bool HasObjectArray(JsonElement obj, string name, Func<JsonElement, bool>? check = null) =>
        obj.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array &&
        list.EnumerateArray().All(item => item.ValueKind == JsonValueKind.Object && (check is null || check(item)));
}
