using System.Text.Json;
using System.Net;
using Workmate;
using Workmate.Cloud;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseKestrelHttpsConfiguration();
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = CloudProtocol.MaxEnvelopeBytes);
builder.WebHost.UseIIS();
var region = CloudRegion.Resolve(builder.Configuration["WORKMATE_CLOUD_REGION"]);
var storage = Path.GetFullPath(builder.Configuration["WORKMATE_STORE"] ?? "workmate-store");
var database = new CloudSyncDatabase(storage);
var rooms = new CloudRooms(storage, "verified-v3", CloudProtocol.Version, database);
var legacy = new CloudRooms(storage, "token-v2", 2, database);
var verification = new MailboxVerification(storage, region: region, database: database);
using var uploads = new SemaphoreSlim(8);
var app = builder.Build();
if (builder.Configuration["WORKMATE_TRUSTED_PROXY"] is { Length: > 0 } proxy)
{
    if (!IPAddress.TryParse(proxy, out var address)) throw new InvalidOperationException("Invalid WORKMATE_TRUSTED_PROXY.");
    var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = 1 };
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
    options.KnownProxies.Add(address);
    app.UseForwardedHeaders(options);
}
app.MapGet("/health", () => Results.Ok(new
{
    status = "ok", version = PreviewVersions.Application,
    protocol = PreviewVersions.ForRevision(CloudProtocol.Version), protocolId = CloudProtocol.Version, region
}));

MailboxVerification.Map(app, verification, builder.Configuration);
MapSync(app.MapGroup("/v3/sync"), rooms, verification, CloudProtocol.Version, uploads, database);
MapSync(app.MapGroup("/v2/sync"), legacy, null, 2, uploads, database);
await app.RunAsync();

static void MapSync(RouteGroupBuilder sync, CloudRooms rooms, MailboxVerification? verification, int version,
    SemaphoreSlim uploads, CloudSyncDatabase database)
{
    sync.AddEndpointFilter(async (context, next) =>
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        var access = MailboxVerification.ReadAccess(http);
        if (!CloudProtocol.ValidBearer(access)) return Results.Unauthorized();
        if (verification is not null)
        {
            var session = verification.Session(access);
            if (session is null) return Results.Unauthorized();
            http.Items[typeof(VerifiedSession)] = session;
            http.Items[typeof(CloudRoom)] = session.Room;
        }
        else
        {
            var room = CloudProtocol.RoomId(access!.ToUpperInvariant());
            if (rooms.Find(room) is not { } legacyRoom || (await legacyRoom.ListAsync(http.RequestAborted)).Length == 0)
                return Results.Unauthorized();
            http.Items[typeof(CloudRoom)] = room;
        }
        var result = await next(context);
        var target = http.Request.RouteValues["id"] as string;
        var kind = HttpMethods.IsPut(http.Request.Method) ? "upload" : target is null ? "check" : "download";
        var sessionInfo = http.Items[typeof(VerifiedSession)] as VerifiedSession;
        var transfer = http.Items[typeof(CloudTransfer)] as CloudTransfer;
        database.RecordEvent(version, RoomId(http), sessionInfo?.Device ?? (kind == "upload" ? transfer?.Device : null),
            sessionInfo?.KeyId, kind, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), RemoteIp(http),
            (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK,
            CloudProtocol.IsKeyId(target) ? target : null, transfer?.Revision);
        return result;
    });
    static string RoomId(HttpContext http) => (string)http.Items[typeof(CloudRoom)]!;
    static string? RemoteIp(HttpContext http) => http.Connection.RemoteIpAddress is { IsIPv4MappedToIPv6: true } mapped
        ? mapped.MapToIPv4().ToString() : http.Connection.RemoteIpAddress?.ToString();
    sync.MapGet("/", async (HttpContext http, CancellationToken token) =>
    {
        var items = rooms.Find(RoomId(http)) is { } room ? await room.ListAsync(token) : [];
        return Results.Ok(items);
    });
    sync.MapGet("/{id}", async (string id, HttpContext http, CancellationToken token) =>
    {
        if (!CloudProtocol.IsKeyId(id)) return Results.NotFound();
        var data = rooms.Find(RoomId(http)) is { } room ? await room.ReadAsync(id, token) : null;
        if (data is not { } download) return Results.NotFound();
        http.Items[typeof(CloudTransfer)] = new CloudTransfer(download.Revision);
        return Results.Bytes(download.Content, "application/json");
    });
    sync.MapPut("/{id}", async (string id, HttpContext http, CancellationToken token) =>
    {
        if (!CloudProtocol.IsKeyId(id)) return Results.NotFound();
        var session = http.Items[typeof(VerifiedSession)] as VerifiedSession;
        if (session is not null && session.KeyId != id) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (!uploads.Wait(0)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        try
        {
            using var body = new MemoryStream();
            await http.Request.Body.CopyToAsync(body, token);
            var envelope = JsonSerializer.Deserialize<CloudEnvelope>(
                body.GetBuffer().AsSpan(0, checked((int)body.Length)), CloudProtocol.Json);
            var room = RoomId(http);
            if (!CloudProtocol.Verify(envelope, room, id, version) ||
                session is not null && envelope!.Payload.Sender.Device != session.Device) return Results.BadRequest();
            http.Items[typeof(CloudTransfer)] = new CloudTransfer(envelope!.Payload.Revision, envelope.Payload.Sender.Device);
            return Results.StatusCode(await rooms.SaveAsync(room, id, envelope!.Payload.Sender.Device,
                envelope.Payload.Revision, body.ToArray(), RemoteIp(http), token));
        }
        catch (JsonException) { return Results.BadRequest(); }
        finally { uploads.Release(); }
    });
}

internal sealed record CloudTransfer(long Revision, string? Device = null);

internal sealed class CloudRooms
{
    private readonly string _root;
    private readonly string _storage;
    private readonly int _protocol;
    private readonly CloudSyncDatabase _database;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CloudRoom> _rooms = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _registry = new(1);

    public CloudRooms(string storage, string directory, int protocol, CloudSyncDatabase database)
    {
        _storage = storage;
        _root = Path.Combine(storage, directory);
        _protocol = protocol;
        _database = database;
        Directory.CreateDirectory(_root);
        foreach (var roomDirectory in Directory.EnumerateDirectories(_root))
        {
            var id = Path.GetFileName(roomDirectory);
            if (!CloudProtocol.IsKeyId(id)) continue;
            var room = OpenRoom(id);
            room.RestoreIndex();
            _rooms[id] = room;
        }
    }

    public CloudRoom? Find(string id) => _rooms.GetValueOrDefault(id);

    private CloudRoom OpenRoom(string id) => new(Path.Combine(_root,id), _storage, id, _protocol, _database);

    public async Task<int> SaveAsync(string roomId, string keyId, string device, long revision, byte[] body, string? ip,
        CancellationToken token)
    {
        await _registry.WaitAsync(token);
        try
        {
            if (Find(roomId) is { } room) return await room.SaveAsync(keyId, device, revision, body, ip, token);
            var created = OpenRoom(roomId);
            var result = await created.SaveAsync(keyId, device, revision, body, ip, token);
            if (result == StatusCodes.Status204NoContent) _rooms[roomId] = created;
            return result;
        }
        finally { _registry.Release(); }
    }

}

internal sealed class CloudRoom(string directory, string storage, string room, int protocol, CloudSyncDatabase database)
{
    private sealed record Stored(string Id, long Revision, string Path);
    private readonly SemaphoreSlim _gate = new(1);

    private Stored[] ActivePackages((string Key, SyncPackageMetadata Package)[] latest)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds();
        return latest.Where(item => item.Package.UploadedAt >= cutoff)
            .Select(item => new Stored(item.Key, item.Package.Revision, Path.Combine(storage, item.Package.RelativePath)))
            .Where(item => File.Exists(item.Path)).ToArray();
    }

    public async Task<CloudItem[]> ListAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try { return ActivePackages(database.ReadLatestPackages(protocol, room))
            .Select(item => new CloudItem(item.Id, item.Revision)).ToArray(); }
        finally { _gate.Release(); }
    }

    public async Task<(byte[] Content, long Revision)?> ReadAsync(string keyId, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var item = ActivePackages(database.ReadLatestPackages(protocol, room)).FirstOrDefault(item => item.Id == keyId);
            return item is null ? null : (await File.ReadAllBytesAsync(item.Path, token), item.Revision);
        }
        finally { _gate.Release(); }
    }

    internal void RestoreIndex()
    {
        var indexed = database.ReadArchivedRevisions(protocol, room);
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            var parts = Path.GetFileNameWithoutExtension(file).Split('.');
            if (parts.Length != 2 || !CloudProtocol.IsKeyId(parts[0]) ||
                !long.TryParse(parts[1], out var revision) || indexed.Contains((parts[0], revision))) continue;
            try
            {
                using var stream = File.OpenRead(file);
                using var envelope = JsonDocument.Parse(stream);
                var device = envelope.RootElement.GetProperty("payload").GetProperty("sender").GetProperty("device").GetString();
                if (device is not null && Guid.TryParseExact(device, "N", out _))
                    RecordPackage(file, parts[0], device, revision, stream.Length, ip: null);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FileNotFoundException)
            {
                // Damaged or externally removed legacy files cannot supply metadata.
            }
        }
    }

    private void RecordPackage(string path, string keyId, string device, long revision, long length, string? ip) =>
        database.SavePackage(protocol, room, keyId, new(device, revision,
            new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds(), ip,
            Path.GetRelativePath(storage, path), length));

    public async Task<int> SaveAsync(string keyId, string device, long revision, byte[] body, string? ip,
        CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var latest = database.ReadLatestPackages(protocol, room);
            var active = ActivePackages(latest);
            var existing = latest.FirstOrDefault(item => item.Key == keyId).Package;
            if (active.All(item => item.Id != keyId) && active.Length >= CloudProtocol.MaxDevices)
                return StatusCodes.Status429TooManyRequests;
            if (existing?.Revision > revision) return StatusCodes.Status409Conflict;
            if (existing?.Revision == revision)
            {
                var previous = await File.ReadAllBytesAsync(Path.Combine(storage, existing.RelativePath), token);
                return previous.AsSpan().SequenceEqual(body) ? StatusCodes.Status204NoContent : StatusCodes.Status409Conflict;
            }
            var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            var path = Path.Combine(directory, FormattableString.Invariant($"{keyId}.{revision}.json"));
            Directory.CreateDirectory(directory);
            try
            {
                await File.WriteAllBytesAsync(temp, body, token);
                File.Move(temp, path);
                try { RecordPackage(path, keyId, device, revision, body.Length, ip); }
                catch
                {
                    File.Delete(path);
                    throw;
                }
            }
            finally { File.Delete(temp); }
            return StatusCodes.Status204NoContent;
        }
        finally { _gate.Release(); }
    }
}
