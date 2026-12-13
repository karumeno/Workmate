using System.Security.Cryptography;
using System.Text;
using System.Net.Http.Headers;
using Workmate.Cloud;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

internal sealed record VerifiedDevice(string KeyId, string Device, string EncryptionKey, string AccessHash,
    string WrappedKey, DateTimeOffset VerifiedAt, string? Name = null);
internal sealed record MailboxAccount(string MailboxHash, string Room, VerifiedDevice[] Devices);
internal sealed record MailboxChallenge(string Id, string MailboxHash, string Name, CloudDevice Device, string EncryptionKey,
    string InitialBox, string AccessHash, string CodeHash, DateTimeOffset CreatedAt, DateTimeOffset? VerifiedAt = null);
internal sealed record MailboxRegistry(MailboxAccount[] Accounts, MailboxChallenge[] Challenges);
internal sealed record VerifiedSession(string Room, string Device, string KeyId);

internal sealed class MailboxVerification
{
    private readonly Uri _publicBase;
    private readonly CloudSyncDatabase _database;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private MailboxRegistry _registry;

    internal MailboxVerification(string root, TimeProvider? clock = null, string? region = null,
        CloudSyncDatabase? database = null)
    {
        _database = database ?? new CloudSyncDatabase(root);
        _publicBase = CloudRegion.PublicBase(region);
        _clock = clock ?? TimeProvider.System;
        _registry = _database.LoadRegistry();
    }

    private static string Digest(string value) => CloudProtocol.Hash(Encoding.UTF8.GetBytes(value));
    private static string? AccessHash(string? access) => CloudProtocol.ValidBearer(access) ? Digest(access!.ToUpperInvariant()) : null;
    private static bool Active(MailboxChallenge challenge, DateTimeOffset now) => challenge.VerifiedAt is { } verified
        ? verified.AddHours(24) > now : challenge.CreatedAt.AddMinutes(15) > now;

    private void Commit(MailboxRegistry next)
    {
        _database.SaveRegistry(_registry, next);
        _registry = next;
    }

    internal (int Status, MailboxChallenge? Challenge, string? Link) Begin(CloudEnroll request, string mailbox)
    {
        var access = AccessHash(request.Access);
        if (access is null || request.Device is not { SigningKey.Length: <= 900 } ||
            !Guid.TryParseExact(request.Device.Device, "N", out _) ||
            request.EncryptionKey is not { Length: > 0 and <= 900 } || !CloudProtocol.ValidWrappedKey(request.RecoveryBox) ||
            request.Signature is not { Length: 384 } ||
            string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 120 || request.Name.Any(char.IsControl))
            return (400, null, null);
        try
        {
            using var signing = CloudProtocol.PublicKey(request.Device.SigningKey);
            using var encryption = CloudProtocol.PublicKey(request.EncryptionKey);
            if (!signing.VerifyData(CloudProtocol.EnrollmentProof(request), request.Signature,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pss)) return (400, null, null);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return (400, null, null); }

        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var mailboxHash = Digest(mailbox.ToLowerInvariant());
            var recent = _registry.Challenges.Where(c => Active(c, now) || c.CreatedAt.AddHours(1) > now).ToArray();
            if (recent.Count(c => c.CreatedAt.AddHours(1) > now) >= 120 || recent.Length >= 512 ||
                recent.Any(c => c.MailboxHash == mailboxHash && c.CreatedAt.AddMinutes(1) > now) ||
                recent.Count(c => c.MailboxHash == mailboxHash && c.CreatedAt.AddHours(1) > now) >= 5)
                return (429, null, null);
            var code = CloudProtocol.RandomSecret();
            var challenge = new MailboxChallenge(Guid.NewGuid().ToString("N"), mailboxHash, request.Name, request.Device,
                request.EncryptionKey, request.RecoveryBox, access, Digest(code), now);
            var prior = recent.Select(c => c.MailboxHash == mailboxHash && c.Device.SigningKey == request.Device.SigningKey
                ? c with { CodeHash = "", VerifiedAt = null } : c);
            Commit(_registry with { Challenges = [.. prior, challenge] });
            return (202, challenge, new Uri(_publicBase, "verify#" + code).AbsoluteUri);
        }
    }

    internal void Cancel(string id)
    {
        lock (_gate)
            Commit(_registry with { Challenges = _registry.Challenges.Select(c => c.Id == id ? c with { CodeHash = "" } : c).ToArray() });
    }

    internal bool Verify(string code)
    {
        if (!CloudProtocol.ValidBearer(code)) return false;
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var hash = Digest(code.ToUpperInvariant());
            var challenge = _registry.Challenges.FirstOrDefault(c => c.CodeHash == hash && c.CreatedAt.AddMinutes(15) > now);
            if (challenge is null) return false;
            var next = _registry with { Challenges = _registry.Challenges
                .Select(c => c.Id == challenge.Id ? c with { VerifiedAt = now, CodeHash = "" } : c).ToArray() };
            var account = next.Accounts.FirstOrDefault(a => a.MailboxHash == challenge.MailboxHash);
            if (account is null)
            {
                next = next with { Accounts = [.. next.Accounts,
                    new(challenge.MailboxHash, CloudProtocol.RandomSecret(), [Device(challenge, challenge.InitialBox, now)])] };
            }
            else if (account.Devices.FirstOrDefault(d => d.KeyId == CloudProtocol.KeyId(challenge.Device) &&
                         d.Device == challenge.Device.Device && d.EncryptionKey == challenge.EncryptionKey) is { } existing)
                next = Replace(next, account, [.. account.Devices.Where(d => d.KeyId != existing.KeyId),
                    Device(challenge, existing.WrappedKey, now)]);
            Commit(next);
            return true;
        }
    }

    private static VerifiedDevice Device(MailboxChallenge request, string wrapped, DateTimeOffset now) =>
        new(CloudProtocol.KeyId(request.Device), request.Device.Device, request.EncryptionKey,
            request.AccessHash, wrapped, now, request.Name);

    private static MailboxRegistry Replace(MailboxRegistry registry, MailboxAccount account, VerifiedDevice[] devices) =>
        registry with { Accounts = registry.Accounts.Select(a => a == account ? a with { Devices = devices } : a).ToArray() };

    internal CloudEnrollmentStatus Status(string? access)
    {
        var hash = AccessHash(access);
        if (hash is null) return new("expired");
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var account in _registry.Accounts)
                if (account.Devices.FirstOrDefault(d => d.AccessHash == hash && d.VerifiedAt.AddDays(180) > now) is { } registered)
                    return new("ready", account.Room, registered.WrappedKey);
            var challenge = _registry.Challenges.LastOrDefault(c => c.AccessHash == hash && Active(c, now) &&
                (c.CodeHash.Length != 0 || c.VerifiedAt is not null));
            return new(challenge is null ? "expired" : challenge.VerifiedAt is null ? "verify" : "approve");
        }
    }

    internal VerifiedSession? Session(string? access)
    {
        var hash = AccessHash(access);
        if (hash is null) return null;
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var account in _registry.Accounts)
                if (account.Devices.FirstOrDefault(d => d.AccessHash == hash && d.VerifiedAt.AddDays(180) > now) is { } device)
                    return new(account.Room, device.Device, device.KeyId);
            return null;
        }
    }

    internal CloudPending[] Pending(VerifiedSession session)
    {
        lock (_gate)
        {
            var account = _registry.Accounts.FirstOrDefault(a => a.Room == session.Room);
            var now = _clock.GetUtcNow();
            return account is null ? [] : _registry.Challenges.Where(c => c.MailboxHash == account.MailboxHash &&
                c.VerifiedAt is not null && Active(c, now) &&
                !account.Devices.Any(d => d.KeyId == CloudProtocol.KeyId(c.Device)))
                .Select(c => new CloudPending(c.Id, c.Name, c.Device.Device, c.EncryptionKey)).ToArray();
        }
    }

    internal bool Approve(VerifiedSession session, string id, string wrapped)
    {
        if (!CloudProtocol.ValidWrappedKey(wrapped)) return false;
        lock (_gate)
        {
            var account = _registry.Accounts.FirstOrDefault(a => a.Room == session.Room);
            var now = _clock.GetUtcNow();
            if (account is null || !account.Devices.Any(d => d.KeyId == session.KeyId && d.VerifiedAt.AddDays(180) > now) ||
                account.Devices.Length >= CloudProtocol.MaxDevices) return false;
            var pending = _registry.Challenges.FirstOrDefault(c =>
                c.Id == id && c.MailboxHash == account.MailboxHash && c.VerifiedAt is not null && Active(c, now));
            if (pending is null || account.Devices.Any(d => d.Device == pending.Device.Device || d.KeyId == CloudProtocol.KeyId(pending.Device)))
                return false;
            Commit(Replace(_registry, account, [.. account.Devices, Device(pending, wrapped, now)]));
            return true;
        }
    }

    internal static string? ReadAccess(HttpContext http) =>
        AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization, out var header) &&
        header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? header.Parameter : null;

    internal static void Map(WebApplication app, MailboxVerification verification, IConfiguration settings)
    {
        var auth = app.MapGroup("/v3/auth");
        auth.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        auth.MapPost("/request", async (CloudEnroll request, CancellationToken token) =>
        {
            if (request.Mailbox is not { Length: > 0 and <= 254 } || !MailboxAddress.TryParse(request.Mailbox, out var address) ||
                !address.Address.Equals(request.Mailbox.Trim(), StringComparison.OrdinalIgnoreCase) || !address.Address.Contains('@'))
                return Results.BadRequest();
            if (string.IsNullOrWhiteSpace(settings["WORKMATE_SMTP_PASSWORD"])) return Results.StatusCode(503);
            var (status, challenge, link) = verification.Begin(request, address.Address);
            if (challenge is null || link is null) return Results.StatusCode(status);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                await SendAsync(settings, address, challenge.Name, link, deadline.Token);
                return Results.Accepted();
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or MailKit.Security.AuthenticationException or
                MailKit.Net.Smtp.SmtpCommandException or MailKit.Net.Smtp.SmtpProtocolException or
                MailKit.Security.SslHandshakeException or OperationCanceledException or InvalidOperationException)
            {
                verification.Cancel(challenge.Id);
                app.Logger.LogWarning("SMTP verification message failed ({FailureType}).", ex.GetType().Name);
                return Results.StatusCode(503);
            }
        });
        auth.MapPost("/confirm", (CloudVerification request) =>
            verification.Verify(request.Code) ? Results.NoContent() : Results.BadRequest());
        auth.MapGet("/status", (HttpContext http) => Results.Ok(verification.Status(ReadAccess(http))));
        auth.MapGet("/pending", (HttpContext http) => verification.Session(ReadAccess(http)) is { } session
            ? Results.Ok(verification.Pending(session)) : Results.Unauthorized());
        auth.MapPost("/pending/{id}/approve", (string id, CloudApproval payload, HttpContext http) =>
        {
            if (verification.Session(ReadAccess(http)) is not { } session) return Results.Unauthorized();
            return verification.Approve(session, id, payload.WrappedKey) ? Results.NoContent() : Results.Conflict();
        });
        app.MapGet("/verify", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'";
            return Results.Content(ConfirmationPage, "text/html; charset=utf-8");
        });
    }

    private static async Task SendAsync(IConfiguration settings, MailboxAddress address, string name, string link, CancellationToken token)
    {
        var sender = settings["WORKMATE_SMTP_SENDER"] ?? "verify@us-sync.example.com";
        var host = settings["WORKMATE_SMTP_HOST"] ?? "smtpdm.aliyun.com";
        var port = settings.GetValue("WORKMATE_SMTP_PORT", 465);
        if (port is not (25 or 80 or 465)) throw new InvalidOperationException("Invalid SMTP port.");
        var message = new MimeMessage { Subject = "工作助手云同步邮箱验证" };
        message.From.Add(new MailboxAddress("工作助手", sender));
        message.To.Add(address);
        message.Body = new TextPart("plain") { Text = $"设备「{name}」请求开启工作助手云同步。若由你发起，请打开下方链接，页面将自动验证。\n{link}\n链接有效期为 15 分钟。" };
        using var client = new SmtpClient();
        await client.ConnectAsync(host, port, port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, token);
        await client.AuthenticateAsync(sender, settings["WORKMATE_SMTP_PASSWORD"]!, token);
        await client.SendAsync(message, token);
    }

    private const string ConfirmationPage = """
        <!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Workmate 邮箱验证</title><h1>邮箱验证</h1>
        <p id="message" role="status">正在验证邮箱…</p>
        <noscript>请启用 JavaScript 后重新打开验证链接。</noscript>
        <script>
        const code = location.hash.slice(1);
        const message = document.getElementById('message');
        async function verifyWhenVisible() {
          if (document.visibilityState !== 'visible' || document.prerendering) return;
          document.removeEventListener('visibilitychange', verifyWhenVisible);
          document.removeEventListener('prerenderingchange', verifyWhenVisible);
          if (!/^[A-Fa-f0-9]{64}$/.test(code)) {
            message.textContent = '请从验证邮件重新打开链接。';
            return;
          }
          try {
            const response = await fetch(new URL('v3/auth/confirm', location.href), {
              method: 'POST', redirect: 'error',
              headers: {'Content-Type': 'application/json'}, body: JSON.stringify({code})
            });
            if (response.status === 204) {
              history.replaceState(null, '', location.pathname);
              message.textContent = '邮箱验证成功。请返回 Workmate。';
            } else {
              message.textContent = response.status === 400
                ? '链接已使用或过期。请返回 Workmate 重新发起验证。'
                : '验证服务暂时不可用，请刷新页面重试。';
            }
          } catch { message.textContent = '网络连接失败，请刷新页面重试。'; }
        }
        document.addEventListener('visibilitychange', verifyWhenVisible);
        document.addEventListener('prerenderingchange', verifyWhenVisible);
        verifyWhenVisible();
        </script></html>
        """;
}
