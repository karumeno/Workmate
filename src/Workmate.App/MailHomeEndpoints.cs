using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Workmate;

internal sealed record MailHomeEmail(long EmailId, string Level, string GroupTitle, string? Reason, string? Summary = null);
internal sealed record MailHomeEvent(string Key, string Date, string Title, string? StartTime,
    string? EndTime, long? SourceEmailId, string? Status);
internal sealed record MailHomeTask(string Key, string Title, string? DueDate, long? SourceEmailId, string? Status);
internal sealed record MailHomeRun(string Date, MailHomeEmail[] Emails, MailHomeEvent[]? Events, MailHomeTask[]? Tasks,
    long? PolicyVersion = null, string? Consumer = null);
internal sealed record MailHomeTaskDecision(string Key, string Status);

internal sealed class MailHomeTiming
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly List<string> _phases = [];
    private TimeSpan _last;

    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_started);
    public string Summary => string.Join(", ", _phases);

    public void Mark(string phase)
    {
        var elapsed = Elapsed;
        _phases.Add(FormattableString.Invariant($"{phase};dur={(elapsed - _last).TotalMilliseconds:F1}"));
        _last = elapsed;
    }
}

internal static class MailHomeEndpoints
{
    private static readonly object PerformanceLogGate = new();
    private static readonly Lazy<string> Html = new(() =>
    {
        using var resource = typeof(MailHomeEndpoints).Assembly.GetManifestResourceStream("Workmate.MailHome.html")!;
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    });

    private static readonly Lazy<string> AiTasksHtml = new(() =>
    {
        using var resource = typeof(MailHomeEndpoints).Assembly.GetManifestResourceStream("Workmate.AiTasks.html")!;
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    });

    internal static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static DateOnly Date(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var result)
            && result.Year is >= 1900 and <= 9998
            ? result : throw new ArgumentException("日期必须为 yyyy-MM-dd，年份范围为 1900–9998。");

    internal static (long Start, long End) DayBounds(DateOnly day)
    {
        static long Midnight(DateOnly value) =>
            new DateTimeOffset(value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local)).ToUnixTimeMilliseconds();
        return (Midnight(day), Midnight(day.AddDays(1)));
    }

    internal static (long Start, long End)? RangeBounds(string? range, DateOnly today, DateTimeOffset now)
    {
        var end = now.ToUnixTimeMilliseconds() + 1;
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        return range switch
        {
            null or "" => null,
            "today" => DayBounds(today),
            "24h" => (now.AddHours(-24).ToUnixTimeMilliseconds(), end),
            "48h" => (now.AddHours(-48).ToUnixTimeMilliseconds(), end),
            "week" => (DayBounds(monday).Start, DayBounds(monday.AddDays(6)).End),
            _ => throw new ArgumentException("未知邮件筛选范围。")
        };
    }

    public static void Map(WebApplication app, AiWorkBuddyDispatch? workBuddy = null)
    {
        var paths = app.Services.GetService<LocalPaths>();
        app.MapGet("/", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return WorkspacePages.WithNavigation(Html.Value, "/");
        });
        app.MapGet("/workmate-logo.svg", () => Results.Stream(
            typeof(MailHomeEndpoints).Assembly.GetManifestResourceStream("Workmate.WorkmateLogo.svg")!,
            "image/svg+xml"));
        app.MapGet("/ai-tasks", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return WorkspacePages.WithNavigation(AiTasksHtml.Value, "/ai-tasks");
        });
        var routes = app.MapGroup("/api/mail-home");
        routes.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var host = http.Request.Host.Host;
            if (!string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) &&
                !(IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address)))
                return Results.Json(new { error = "请通过本机 localhost 或 127.0.0.1 打开 Workmate。" }, statusCode: 403);
            http.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (FocusConflict ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                return Results.BadRequest(new { error = "来源邮件不存在，或记录违反数据库约束。" });
            }
            catch (SqliteException ex)
            {
                var diagnostic = RecordError(app.Logger, paths, ex);
                var (status, error) = ex.SqliteErrorCode switch
                {
                    5 or 6 => (503, "邮件数据库暂时被占用，请稍后重试。"),
                    8 or 14 => (503, "无法打开或写入邮件数据库，请检查程序的数据目录和访问权限。"),
                    1 when ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
                           ex.Message.Contains("no such column", StringComparison.OrdinalIgnoreCase)
                        => (500, "邮件主页所需的数据库结构不完整。请退出所有 Workmate 实例后，用最新版启动。"),
                    _ => (500, $"邮件数据库操作失败（SQLite {ex.SqliteErrorCode}）。")
                };
                return Results.Json(new { error, diagnostic }, statusCode: status);
            }
            catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested)
            {
                var diagnostic = RecordError(app.Logger, paths, ex);
                return Results.Json(new { error = "邮件主页读取失败。请检查数据目录内的 mail-home-error.log。", diagnostic },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        routes.MapGet("", async (HttpContext http, string? date, string? month, string? range, MailStore db,
            CancellationToken token) =>
        {
            var timing = new MailHomeTiming();
            var now = DateTimeOffset.Now;
            var today = DateOnly.FromDateTime(now.LocalDateTime);
            var day = date is null ? today : Date(date);
            var first = month is null ? new DateOnly(day.Year, day.Month, 1) : Date(month + "-01");
            var data = await db.ReadMailHomeAsync(day, first, today, token, RangeBounds(range, today, now),
                rangeName: range, defaultDay: date is null, defaultMonth: month is null, timing: timing);
            var readTime = timing.Elapsed;
            http.Response.Headers["Server-Timing"] =
                FormattableString.Invariant($"{timing.Summary}, data;dur={readTime.TotalMilliseconds:F1}");
            var requestedRange = range is "today" or "24h" or "48h" or "week" ? range : "date";
            http.Response.OnCompleted(() =>
            {
                var total = timing.Elapsed;
                if (paths is not null && total >= TimeSpan.FromSeconds(1))
                    RecordSlowHome(app.Logger, paths, requestedRange, total, readTime, timing.Summary);
                return Task.CompletedTask;
            });
            return Results.Json(data);
        });

        routes.MapPost("/task-decision", async (HttpContext context, MailStore db, CancellationToken token) =>
        {
            // Browser writes are same-origin and require a custom header so other sites cannot submit a form here.
            var origin = context.Request.Headers.Origin.ToString();
            var expected = $"{context.Request.Scheme}://{context.Request.Host}";
            if (context.Request.Headers["X-Workmate-Task-Action"] != "1" ||
                !string.Equals(origin, expected, StringComparison.OrdinalIgnoreCase))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                size.MaxRequestBodySize = 4096;
            MailHomeTaskDecision? decision;
            try { decision = await context.Request.ReadFromJsonAsync<MailHomeTaskDecision>(cancellationToken: token); }
            catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "无效的任务操作。" }); }
            if (decision is null || string.IsNullOrWhiteSpace(decision.Key) || decision.Key.Length > 160 ||
                decision.Status is not ("completed" or "ignored"))
                return Results.BadRequest(new { error = "无效的任务或状态。" });
            return await db.SaveMailHomeTaskDecisionAsync(decision, token)
                ? Results.Ok(new { saved = true }) : Results.NotFound();
        });

        routes.MapGet("/capabilities", (HttpContext context, SecretStore secrets) =>
            Authorized(context, secrets)
                ? Results.Ok(new { personalizationVersion = 2, dynamicPolicy = true, incremental = true, aiTasks = true })
                : Results.Unauthorized());
        routes.MapGet("/ai-tasks", async (long? before, MailStore db, CancellationToken token) =>
        {
            var rows = await db.ReadAiTasksAsync(before, token);
            var items = new List<object>();
            foreach (var row in rows.Take(20))
                items.Add(workBuddy is null ? AiWorkBuddyDispatch.BuildView(row) : await workBuddy.ViewAsync(row));
            return Results.Ok(new { items, nextBefore = rows.Count > 20 ? (long?)rows[19].Id : null });
        });
        routes.MapGet("/ai-tasks/{id:long}", async (long id, MailStore db, CancellationToken token) =>
        {
            var row = (await db.ReadAiTasksAsync(null, token, id)).SingleOrDefault();
            return row is null ? Results.NotFound() : Results.Ok(workBuddy is null
                ? AiWorkBuddyDispatch.BuildView(row) : await workBuddy.ViewAsync(row));
        });
        routes.MapPost("/ai-tasks", async (HttpContext context, MailStore db, CancellationToken token) =>
        {
            if (!AiTaskAction(context)) return Results.StatusCode(403);
            var request = await ReadFocusBodyAsync<AiTaskRequest>(context, 32768, token);
            var id = await db.EnqueueAiTaskAsync(request, token, dispatch: workBuddy is not null);
            return Results.Ok(workBuddy is null ? new AiTaskDispatchResult(id, "pending") :
                await workBuddy.DispatchAsync(id) ?? new(id, "dispatch_pending"));
        });
        routes.MapPost("/ai-tasks/{id:long}/dispatch", async (long id, HttpContext context) =>
        {
            if (!AiTaskAction(context)) return Results.StatusCode(403);
            if (workBuddy is null) return Results.StatusCode(503);
            var dispatched = await workBuddy.DispatchAsync(id);
            return dispatched is null ? Results.Conflict(new { error = "任务已领取、已完成或不存在。" }) : Results.Ok(dispatched);
        });
        routes.MapGet("/ai-tasks/{id:long}/file", async (long id, string name, HttpContext context, MailStore db, CancellationToken token) =>
        {
            var row = (await db.ReadAiTasksAsync(null, token, id)).SingleOrDefault();
            if (workBuddy is null || row is null) return Results.NotFound();
            try
            {
                if (workBuddy.OpenFile(row, name) is not { } stream) return Results.NotFound();
                context.Response.Headers.XContentTypeOptions = "nosniff";
                return Results.File(stream, "application/octet-stream", Path.GetFileName(name), enableRangeProcessing: true);
            }
            catch (Exception ex) when (AiWorkBuddyDispatch.PluginError(ex) is { } error)
            { return Results.Json(new { error }, statusCode: 503); }
        });
        routes.MapPost("/ai-tasks/claim", async (HttpContext context, SecretStore secrets, MailStore db, CancellationToken token) =>
        {
            if (!Authorized(context, secrets)) return Results.Unauthorized();
            var request = await ReadFocusBodyAsync<AiTaskClaim>(context, 4096, token);
            var task = await db.ClaimAiTaskAsync(request, token);
            return task is null ? Results.NoContent() : Results.Ok(task);
        });
        routes.MapPut("/ai-tasks/{id:long}/result", async (long id, HttpContext context, SecretStore secrets,
            MailStore db, CancellationToken token) =>
        {
            if (!Authorized(context, secrets)) return Results.Unauthorized();
            var result = await ReadFocusBodyAsync<AiTaskFinish>(context, 8 * 1024 * 1024, token);
            return await db.FinishAiTaskAsync(id, result, token) ? Results.Ok() :
                Results.Conflict(new { error = "任务已交由其他 Agent、领取已过期，或任务结果已保存。" });
        });
        routes.MapGet("/policy", ReadPolicyAsync);
        routes.MapGet("/context", async (HttpContext context, SecretStore secrets, MailStore db, string? consumer,
            CancellationToken token) => !Authorized(context, secrets) ? Results.Unauthorized() :
            Results.Ok(await db.ReadFocusContextAsync(consumer ?? "workbuddy", token)));
        routes.MapGet("/changes", async (HttpContext context, SecretStore secrets, MailStore db, string? consumer,
            int? limit, CancellationToken token) => !Authorized(context, secrets) ? Results.Unauthorized() :
            Results.Ok(await db.ReadFocusChangesAsync(consumer ?? "workbuddy", limit ?? 100, token)));
        routes.MapPost("/updates", async (HttpContext context, SecretStore secrets, MailStore db, CancellationToken token) =>
        {
            if (!Authorized(context, secrets)) return Results.Unauthorized();
            var update = await ReadFocusBodyAsync<FocusUpdate>(context, 4 * 1024 * 1024, token);
            return Results.Ok(await db.SaveFocusUpdateAsync(update, token));
        });
        routes.MapPost("/focus-decision", async (HttpContext context, MailStore db, CancellationToken token) =>
        {
            if (context.Request.Headers["X-Workmate-Task-Action"] != "1" ||
                !string.Equals(context.Request.Headers.Origin, $"{context.Request.Scheme}://{context.Request.Host}",
                    StringComparison.OrdinalIgnoreCase))
                return Results.StatusCode(403);
            var decision = await ReadFocusBodyAsync<FocusDecision>(context, 4096, token);
            await db.SaveFocusDecisionAsync(decision, token);
            return Results.Ok();
        });

        routes.MapPost("/processed", async (HttpContext context,
            [FromServices] MailReadWorker reader, CancellationToken token) =>
        {
            if (context.Request.Headers["X-Workmate-Task-Action"] != "1" ||
                !string.Equals(context.Request.Headers.Origin, $"{context.Request.Scheme}://{context.Request.Host}",
                    StringComparison.OrdinalIgnoreCase))
                return Results.StatusCode(403);
            var request = await ReadFocusBodyAsync<ProcessMailRequest>(context, 1024 * 1024, token);
            if (request.EmailIds is not { Length: >= 1 and <= 50_000 } || request.EmailIds.Any(id => id <= 0))
                return Results.BadRequest(new { error = "邮件 ID 必须为正整数，每次最多 50000 封。" });
            return Results.Ok(await reader.MarkAsync(request.EmailIds.Distinct().ToArray(), token));
        });

        routes.MapGet("/input", async (HttpContext context, SecretStore secrets, MailStore db,
            string date, long? afterId, int? limit, CancellationToken token) =>
        {
            if (!Authorized(context, secrets)) return Results.Unauthorized();
            if ((afterId ?? 0) < 0 || (limit ?? 100) is < 1 or > 200)
                return Results.BadRequest(new { error = "afterId 必须非负，limit 必须在 1–200 之间。" });
            return Results.Json(await db.ReadMailHomeInputAsync(Date(date), afterId ?? 0, limit ?? 100, token));
        });

        routes.MapPut("/runs", async (HttpContext context, SecretStore secrets, MailStore db, CancellationToken token) =>
        {
            if (!Authorized(context, secrets)) return Results.Unauthorized();
            if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                size.MaxRequestBodySize = 4 * 1024 * 1024;
            if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            MailHomeRun? run;
            try { run = await context.Request.ReadFromJsonAsync<MailHomeRun>(cancellationToken: token); }
            catch (System.Text.Json.JsonException)
            {
                return Results.BadRequest(new { error = "无效的整理结果 JSON。" });
            }
            if (run is null) return Results.BadRequest(new { error = "缺少整理结果。" });
            return Results.Ok(await db.SaveMailHomeAsync(run, token));
        });
    }

    private static bool AiTaskAction(HttpContext context) => context.Request.Headers["X-Workmate-Task-Action"] == "1" &&
        string.Equals(context.Request.Headers.Origin, $"{context.Request.Scheme}://{context.Request.Host}", StringComparison.OrdinalIgnoreCase);

    private static async Task<T> ReadFocusBodyAsync<T>(HttpContext context, long limit, CancellationToken token) where T : class
    {
        if (!context.Request.HasJsonContentType()) throw new ArgumentException("请求必须为 JSON。");
        if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = limit;
        try
        {
            return await context.Request.ReadFromJsonAsync<T>(cancellationToken: token)
                ?? throw new ArgumentException("缺少请求内容。");
        }
        catch (System.Text.Json.JsonException) { throw new ArgumentException("无效的请求 JSON。"); }
    }

    private static async Task<IResult> ReadPolicyAsync(HttpContext context, SecretStore secrets, MailStore db, string? consumer,
        CancellationToken token)
    {
        if (!Authorized(context, secrets)) return Results.Unauthorized();
        var policy = await db.ReadMailAgentPolicyForConsumerAsync(consumer, token);
        return Results.Ok(new { policy.PolicyVersion, policy.Instructions });
    }

    private static void RecordSlowHome(ILogger logger, LocalPaths paths, string range, TimeSpan total, TimeSpan read,
        string phases)
    {
        var line = FormattableString.Invariant(
            $"{DateTimeOffset.Now:O} range={range} total_ms={total.TotalMilliseconds:F1} data_ms={read.TotalMilliseconds:F1} response_ms={(total - read).TotalMilliseconds:F1} {phases}");
        try
        {
            var file = Path.Combine(paths.Root, "mail-home-performance.log");
            lock (PerformanceLogGate)
            {
                if (new FileInfo(file) is { Exists: true, Length: >= 262144 })
                    File.Move(file, file + ".previous", overwrite: true);
                File.AppendAllText(file, line + Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not write the mail home performance log.");
        }
    }

    private static string RecordError(ILogger logger, LocalPaths? paths, Exception exception)
    {
        var id = Guid.NewGuid().ToString("N");
        logger.LogError(exception, "Mail home operation failed. Diagnostic ID: {DiagnosticId}", id);
        if (paths is null) return id;
        try
        {
            File.WriteAllText(Path.Combine(paths.Root, "mail-home-error.log"),
                $"{DateTimeOffset.Now:O}  {id}{Environment.NewLine}{exception}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not write the mail home diagnostic file.");
        }
        return id;
    }

    private static bool Authorized(HttpContext context, SecretStore secrets)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(header[7..]), Encoding.UTF8.GetBytes(secrets.GetOrCreateMcpToken()));
    }
}
