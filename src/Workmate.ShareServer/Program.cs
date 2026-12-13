using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Workmate.Sharing;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
var config = builder.Configuration;
if (!ShareLimits.TryHttpsOrigin(config["Share:PublicBaseUrl"], out var publicUrl))
    throw new InvalidOperationException("Share:PublicBaseUrl must be an HTTPS origin, e.g. https://share.example.com.");
var key = config["Share:UploadToken"];
if (string.IsNullOrWhiteSpace(key) || key.Length < 32 || key.Any(x => x <= ' ' || x >= 127))
    throw new InvalidOperationException("Configure Share:UploadToken with a random ASCII token of at least 32 characters.");
var auth = SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + key));
var mysql = config.GetConnectionString("ShareMySql");
var sqlitePath = config["Share:SqlitePath"];
if (string.IsNullOrWhiteSpace(mysql) == string.IsNullOrWhiteSpace(sqlitePath))
    throw new InvalidOperationException("Specify exactly one of ConnectionStrings:ShareMySql or Share:SqlitePath.");
var connection = mysql;
if (string.IsNullOrWhiteSpace(connection))
{
    var path = Path.GetFullPath(sqlitePath!);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    connection = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true }.ToString();
}
var store = new ShareStore(connection, !string.IsNullOrWhiteSpace(mysql), TimeProvider.System);
await store.InitializeAsync();
builder.Services.AddSingleton(store);
builder.Services.AddHostedService<ExpiredShareWorker>();
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = ShareLimits.MaxRequestBytes);
builder.Services.Configure<IISServerOptions>(options => options.MaxRequestBodySize = ShareLimits.MaxRequestBytes);
builder.Services.Configure<FormOptions>(options =>
{
    options.ValueCountLimit = ShareLimits.MaxFiles + 1;
    options.ValueLengthLimit = ShareLimits.MaxManifestBytes;
    options.MultipartBodyLengthLimit = ShareLimits.MaxFileBytes;
});
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var uploads = new SemaphoreSlim(2);
var app = builder.Build();
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.CacheControl = "no-store, private";
    headers["Referrer-Policy"] = "no-referrer";
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
    headers.ContentSecurityPolicy = SharePage.SecurityPolicy;
    await next();
});
app.MapGet("/health", () => Results.Ok(new
{
    status = "ok", version = Workmate.PreviewVersions.Application, shareProtocol = ShareLimits.ProtocolVersion,
    shareProtocolVersion = Workmate.PreviewVersions.ForRevision(ShareLimits.ProtocolVersion)
}));
app.MapPost("/api/shares", async (HttpRequest request, CancellationToken token) =>
{
    var header = request.Headers.Authorization.ToString();
    if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(header)), auth))
        return Results.Unauthorized();
    if (request.ContentType?.StartsWith("multipart/form-data;", StringComparison.OrdinalIgnoreCase) != true)
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    if (!await uploads.WaitAsync(0, token)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    try
    {
        IFormCollection form;
        ShareManifest? manifest;
        try
        {
            form = await request.ReadFormAsync(token);
            if (form.Count != 1 || !form.TryGetValue("manifest", out var field) || field.Count != 1 ||
                field[0] is not { } value || Encoding.UTF8.GetByteCount(value) > ShareLimits.MaxManifestBytes)
                return Results.BadRequest(new { error = "Missing or oversized manifest." });
            manifest = JsonSerializer.Deserialize<ShareManifest>(value, json);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return Results.BadRequest(new { error = "Invalid share upload." });
        }
        if (!ValidShare(manifest, form.Files))
            return Results.BadRequest(new { error = "Mail or attachment limits exceeded, or file metadata does not match." });

        var saved = await store.SaveAsync(JsonSerializer.Serialize(manifest, json), form.Files,
            manifest?.ExpiresInMinutes ?? ShareLimits.DefaultExpirationMinutes, token);
        var url = new Uri(publicUrl, "/s/" + saved.Key).AbsoluteUri;
        return Results.Json(new ShareCreated(url, saved.ExpiresAt), statusCode: StatusCodes.Status201Created);
    }
    finally { uploads.Release(); }
});
app.MapGet("/s/{key}", async (string key, CancellationToken token) =>
{
    if (!ShareLimits.IsToken(key) || await store.ReadManifestAsync(key, token) is not { } entry)
        return Missing();
    var manifest = JsonSerializer.Deserialize<ShareManifest>(entry.Manifest, json)!;
    return Results.Content(SharePage.Render(manifest, key, entry.ExpiresAt), "text/html; charset=utf-8");
});
app.MapGet("/s/{key}/files/{index:int}", async (string key, int index, CancellationToken token) =>
{
    if (!ShareLimits.IsToken(key) || index is < 0 or >= ShareLimits.MaxFiles ||
        await store.ReadManifestAsync(key, token) is not { } entry)
        return Missing();
    var manifest = JsonSerializer.Deserialize<ShareManifest>(entry.Manifest, json)!;
    if (index >= manifest.Files.Length || await store.ReadFileAsync(key, index, token) is not { } bytes)
        return Missing();
    return Results.File(bytes, "application/octet-stream", manifest.Files[index].Name);
});
app.MapGet("/s/{key}/inline/{index:int}", async (string key, int index, CancellationToken token) =>
{
    if (!ShareLimits.IsToken(key) || index is < 0 or >= ShareLimits.MaxFiles ||
        await store.ReadManifestAsync(key, token) is not { } entry)
        return Missing();
    var manifest = JsonSerializer.Deserialize<ShareManifest>(entry.Manifest, json)!;
    if (index >= manifest.Files.Length || string.IsNullOrWhiteSpace(manifest.Files[index].ContentId) ||
        await store.ReadFileAsync(key, index, token) is not { } bytes ||
        SharePage.InlineImageContentType(bytes) is not { } type)
        return Missing();
    return Results.File(bytes, type);
});
await app.RunAsync();

static IResult Missing() => Results.Text("分享链接无效、已过期，或文件不存在。", statusCode: StatusCodes.Status404NotFound);

static bool ValidShare(ShareManifest? manifest, IFormFileCollection uploads)
{
    if (manifest?.Emails is not { Length: >= 1 and <= ShareLimits.MaxEmails } emails ||
        manifest.ExpiresInMinutes is < 1 or > ShareLimits.MaxExpirationMinutes ||
        manifest.Files is not { Length: <= ShareLimits.MaxFiles } files || files.Length != uploads.Count)
        return false;
    if (emails.Any(mail => mail is null || mail.Subject is not { Length: <= 2000 } ||
        mail.Sender is not { Length: <= 2000 } || mail.Body is not { Length: <= ShareLimits.MaxBodyChars } ||
        mail.Html is { Length: > ShareLimits.MaxBodyChars } ||
        mail.SentAtMs is < -62135596800000 or > 253402300799999))
        return false;
    long total = 0;
    for (var i = 0; i < files.Length; i++)
    {
        var file = files[i];
        if (file is null || file.EmailIndex < 0 || file.EmailIndex >= emails.Length || !ShareLimits.ValidFilename(file.Name) ||
            file.ContentId is { } cid && (cid.Length > 512 || cid.Any(char.IsControl)) ||
            file.SizeBytes is < 0 or > ShareLimits.MaxFileBytes || file.SizeBytes != uploads[i].Length ||
            uploads[i].Name != "file" || uploads[i].FileName != $"part-{i}") return false;
        total += file.SizeBytes;
    }
    return total <= ShareLimits.MaxTotalFileBytes;
}

