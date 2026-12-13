using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Workmate.Plugin.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace Workmate;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.IsTerminating) ShutdownWatchdog.Arm();
        };
        var arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var importSwitch = arguments.FirstOrDefault()?.Equals("--import-emailknowledge", StringComparison.OrdinalIgnoreCase) == true;
        var importLauncher = string.Equals(Path.GetFileName(Environment.ProcessPath), "EmailKnowledgeImport.exe", StringComparison.OrdinalIgnoreCase);
        if (importSwitch || importLauncher)
        {
            Environment.ExitCode = LegacyDatabaseImportWindow.Run(importSwitch ? arguments[1..] : arguments);
            return;
        }
        var launch = LaunchOptions.Parse(arguments);
        if (arguments.Contains("--mcp-stdio", StringComparer.OrdinalIgnoreCase))
        {
            McpStdioBridge.RunAsync(launch, arguments.Contains("--mcp-read-only", StringComparer.OrdinalIgnoreCase))
                .GetAwaiter().GetResult();
            return;
        }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        ApplicationConfiguration.Initialize();
        LocalEndpoints.Port = launch.Port;
        var headless = Environment.GetEnvironmentVariable("WORKMATE_HEADLESS") == "1";
        using var singleInstance = headless ? null : new SingleInstanceCoordinator(launch.DataRoot);
        if (singleInstance is { IsPrimary: false })
        {
            singleInstance.ActivatePrimary();
            return;
        }
        var paths = new LocalPaths(launch.DataRoot ?? LauncherSettingsStore.Load()?.StorageRoot);
        FullSpeedOptions.UseDataRoot(paths.Root);
        var firstRun = !File.Exists(paths.DatabasePath);
        if (Environment.GetEnvironmentVariable("WORKMATE_MIGRATE_ONLY") == "1")
        {
            Directory.CreateDirectory(paths.Root);
            Directory.CreateDirectory(paths.AttachmentDirectory);
            Directory.CreateDirectory(paths.TempDirectory);
            new MailStore(paths).InitializeAsync().GetAwaiter().GetResult();
            return;
        }
        WindowsSessionState.StartMonitoring(paths.SessionStatePath);
        var runtime = InitializeAsync(paths, launch.DataRoot is not null).GetAwaiter().GetResult();

        try
        {
            if (headless)
            {
                Task.Delay(Timeout.Infinite).GetAwaiter().GetResult();
            }
            else
            {
                var mainForm = new MainForm(
                    runtime.Paths,
                    runtime.Store,
                    runtime.Scheduler,
                    runtime.Imports,
                    firstRun,
                    runtime.Website.StartError);
                _ = mainForm.Handle;
                singleInstance?.StartListening(mainForm.OpenHomeFromExternalLaunch);
                Application.Run(mainForm);
            }
        }
        finally
        {
            ShutdownWatchdog.Arm();
            // Application.Run必须始终位于最初的STA线程。消息循环结束后清除
            // WinForms同步上下文，防止异步停止操作尝试投递到已结束的消息循环。
            SynchronizationContext.SetSynchronizationContext(null);
            ShutdownAsync(runtime).GetAwaiter().GetResult();
            WindowsSessionState.StopMonitoring();
        }
    }

    private static async Task<AppRuntime> InitializeAsync(LocalPaths paths, bool fixedDataRoot)
    {
        Directory.CreateDirectory(paths.Root);
        Directory.CreateDirectory(paths.AttachmentDirectory);
        Directory.CreateDirectory(paths.TempDirectory);
        Directory.CreateDirectory(paths.PluginsDirectory);

        var store = new MailStore(paths);
        await store.InitializeAsync().ConfigureAwait(false);
        var secrets = new SecretStore(paths);
        var profiles = new ProtectedProfileStore(paths);
        var scheduler = new ImapScheduler(store, profiles);
        var workmate = new ImapWorkmateSync(paths, store, profiles);
        var conversionScheduler = new AttachmentConversionScheduler(paths, store);
        var ocrScheduler = new OcrScheduler(paths, store);
        var packageInstaller = new RuntimePackageInstaller(paths);
        var imports = new WorkspaceImports(paths, store, profiles, conversionScheduler, ocrScheduler);
        var services = new ModuleServiceProvider(new Dictionary<Type, object>
        {
            [typeof(LocalPaths)] = paths,
            [typeof(MailStore)] = store,
            [typeof(SecretStore)] = secrets,
            [typeof(ProtectedProfileStore)] = profiles
        });
        var modules = BuiltInModuleCatalog.Create(paths, store, secrets, profiles, scheduler, conversionScheduler, ocrScheduler, packageInstaller, services, workmate, imports, fixedDataRoot);
        await modules.Host.StartAsync().ConfigureAwait(false);
        workmate.Start();

        return new AppRuntime(paths, store, secrets, profiles, scheduler, modules.Host, modules.Website, workmate, imports);
    }

    private static async Task ShutdownAsync(AppRuntime runtime)
    {
        try
        {
            await runtime.Imports.StopAsync().ConfigureAwait(false);
            await runtime.Workmate.StopAsync().ConfigureAwait(false);
        }
        finally { await runtime.Modules.StopAsync().ConfigureAwait(false); }
    }

    private sealed record AppRuntime(
        LocalPaths Paths,
        MailStore Store,
        SecretStore Secrets,
        ProtectedProfileStore Profiles,
        ImapScheduler Scheduler,
        ModuleHost Modules,
        LocalWebsiteModule Website,
        ImapWorkmateSync Workmate,
        WorkspaceImports Imports);
}

internal sealed class SingleInstanceCoordinator : IDisposable
{
    private const string InstanceName = @"Local\Workmate.SingleInstance";
    private const string ActivationName = @"Local\Workmate.Activate";
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activation;
    private RegisteredWaitHandle? _listener;

    public SingleInstanceCoordinator(string? dataRoot = null)
    {
        // 数据目录不同则互斥量不同，允许同时运行一个以上隔离实例（--data-root）。
        var suffix = LocalEndpoints.InstanceSuffix(dataRoot);
        _mutex = new Mutex(true, InstanceName + suffix, out var createdNew);
        IsPrimary = createdNew;
        _activation = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationName + suffix);
    }

    public bool IsPrimary { get; }

    public void ActivatePrimary()
    {
        if (!IsPrimary) _activation.Set();
    }

    public void StartListening(Action activate)
    {
        if (!IsPrimary || _listener is not null) return;
        _listener = ThreadPool.RegisterWaitForSingleObject(_activation, (_, _) => activate(), null, Timeout.Infinite, false);
    }

    public void Dispose()
    {
        _listener?.Unregister(null);
        _activation.Dispose();
        if (IsPrimary)
        {
            try { _mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
        }
        _mutex.Dispose();
    }
}

internal sealed class LocalPaths
{
    public LocalPaths(string? root = null)
    {
        Root = root ?? LauncherSettingsStore.DefaultRoot;
    }

    public string Root { get; }
    public string DatabasePath => Path.Combine(Root, "Data", "mail_knowledge.db");
    public string AttachmentDirectory => Path.Combine(Root, "Attachment");
    public string TempDirectory => Path.Combine(Root, "Temp");
    public string OfficialComponentDirectory(string component) => Path.Combine(Root, "Runtime", "official", component);
    public string SharedPythonPath
    {
        get
        {
            var installed = Path.Combine(OfficialComponentDirectory(RuntimePackageInstaller.PythonComponent), "python", "python.exe");
            if (File.Exists(installed)) return installed;
            var portable = PortablePythonPath;
            return File.Exists(portable) ? portable : installed;
        }
    }
    private string PortablePythonPath
    {
        get
        {
            var directory = Path.Combine(Root, "Runtime", "python");
            var portable = Path.Combine(directory, "python.exe");
            return File.Exists(portable) ? portable : Path.Combine(directory, "Scripts", "python.exe");
        }
    }
    public string ComponentPackages(string component) => Path.Combine(OfficialComponentDirectory(component), "site-packages");
    public string PrivatePythonPath => ComponentPythonPath(RuntimePackageInstaller.MarkItDown);
    public string OcrPythonPath => ComponentPythonPath(RuntimePackageInstaller.Ocr);
    private string ComponentPythonPath(string component)
    {
        if (File.Exists(SharedPythonPath) && Directory.Exists(ComponentPackages(component))) return SharedPythonPath;
        var official = Path.Combine(OfficialComponentDirectory(component), "python", "python.exe");
        if (File.Exists(official)) return official;
        return PortablePythonPath;
    }
    public IReadOnlyList<string> PythonComponentArguments(string component, string interpreter, IReadOnlyList<string> arguments)
        => interpreter == SharedPythonPath && Directory.Exists(ComponentPackages(component))
            ? RuntimePackageInstaller.WithComponentPackages(ComponentPackages(component), arguments)
            : arguments;
    public string OfficialOcrModels => Path.Combine(OfficialComponentDirectory(RuntimePackageInstaller.Ocr), "models");
    public string OcrModelDirectory => Directory.Exists(OfficialOcrModels) ? OfficialOcrModels : Path.Combine(Root, "Runtime", "ocr-models");
    public string OcrScriptPath => Path.Combine(AppContext.BaseDirectory, "Runtime", "ocr", "paddle_ocr_worker.py");
    public string SecretPath => Path.Combine(Root, "Runtime", "mcp-token.bin");
    public string SessionStatePath => Path.Combine(Root, "Runtime", "windows-session-state.json");
    public string PluginsDirectory => Path.Combine(Root, "Plugins");
    public string AgentPackagesDirectory => Path.Combine(Root, "AgentPackages");
    public string ManualImportDirectory => Path.Combine(Root, "ManualImport");
}

internal sealed class SecretStore(LocalPaths paths)
{
    internal string? ReadMcpToken() => File.Exists(paths.SecretPath)
        ? Encoding.UTF8.GetString(ProtectedData.Unprotect(
            File.ReadAllBytes(paths.SecretPath), null, DataProtectionScope.CurrentUser))
        : null;

    public string GetOrCreateMcpToken()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(paths.SecretPath)!);
        if (ReadMcpToken() is { } existing) return existing;

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var protectedToken = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(paths.SecretPath, protectedToken);
        return token;
    }
}

internal sealed class LocalServer
{
    private readonly WebApplication _app;
    private LocalServer(WebApplication app) => _app = app;

    public static async Task<LocalServer> StartAsync(LocalPaths paths, MailStore store, SecretStore secrets, ProtectedProfileStore profiles,
        WorkspaceServices? workspace = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = paths.Root });
        builder.WebHost.UseUrls(LocalEndpoints.BaseUrl);
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 40L * 1024 * 1024);
        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(secrets);
        builder.Services.AddSingleton(profiles);
        builder.Services.AddSingleton(new McpMailActions(paths, store, profiles));
        builder.Services.AddSingleton<MailReadWorker>();
        builder.Services.AddHostedService(services => services.GetRequiredService<MailReadWorker>());

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (!IPAddress.IsLoopback(context.Connection.RemoteIpAddress ?? IPAddress.None))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next();
        });

        app.MapGet("/health", async (MailStore db, CancellationToken token) => Results.Json(new
        {
            status = "ok", service = "Workmate", version = PreviewVersions.Application,
            databaseVersion = await db.GetDatabaseVersionAsync(token),
            mailSyncProtocolVersion = PreviewVersions.ForRevision(WorkmatePackage.PeerVersion),
            cloudSyncProtocolVersion = PreviewVersions.ForRevision(Cloud.CloudProtocol.Version)
        }));
        app.MapGet("/status", async (MailStore db) => Results.Json(await db.GetStatusAsync()));
        app.MapGet("/api/modules", async (MailStore db) => Results.Json(await db.GetRegisteredModulesAsync()));
        MailHomeEndpoints.Map(app, workspace?.WorkBuddy is { } workBuddy ? new(store, workBuddy) : null);
        WorkspacePages.Map(app, paths, store, secrets, profiles, workspace);
        app.MapGet("/agent-help", () => Results.Redirect("/mcp-docs"));
        app.MapGet("/mail-viewer", () => Results.Content(ViewerHtml.Page, "text/html; charset=utf-8"));
        app.MapGet("/api/emails", async (HttpContext ctx, MailStore db, string? ids, int page = 1) =>
        {
            var parsed = ParseIds(ids, 100);
            if (parsed.Count > 0) return Results.Json(await db.GetEmailsAsync(parsed));
            var folder = ctx.Request.Query["folder"].FirstOrDefault();
            try { return Results.Json(await db.SearchViewerPageAsync(new(), page,
                folder, defaultRecentWindow: string.IsNullOrWhiteSpace(folder), includeFullContent: false)); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        app.MapGet("/api/emails/{emailId:long}", async (MailStore db, long emailId) =>
        {
            var rows = await db.GetEmailsAsync([emailId]);
            return rows.Count == 0 ? Results.NotFound() : Results.Json(rows[0]);
        });
        app.MapGet("/api/search", async (MailStore db, string? q) =>
        {
            return Results.Json(await db.SearchAsync(q ?? string.Empty));
        });
        app.MapGet("/api/search-advanced", async (HttpContext ctx, MailStore db) =>
        {
            static string? Value(HttpContext context, string name)
            {
                var value = context.Request.Query[name].FirstOrDefault()?.Trim();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
            static long? Milliseconds(HttpContext context, string name)
                => long.TryParse(context.Request.Query[name].FirstOrDefault(), out var value) ? value : null;
            var query = new ViewerSearchQuery(
                Value(ctx, "subject"), Value(ctx, "from"), Value(ctx, "to"), Value(ctx, "cc"),
                Value(ctx, "body"), Value(ctx, "attachmentName"), Value(ctx, "attachmentBody"),
                Milliseconds(ctx, "sinceMs"), Milliseconds(ctx, "beforeMs"), Value(ctx, "filter"));
            var page = int.TryParse(ctx.Request.Query["page"].FirstOrDefault(), out var value) ? value : 1;
            try { return Results.Json(await db.SearchViewerPageAsync(query, page, Value(ctx, "folder"), includeFullContent: false)); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        app.MapGet("/api/folders", async (HttpContext context, MailStore db) =>
        {
            var (folders, receivedCount) = await db.GetMailboxFoldersAsync();
            context.Response.Headers["X-Workmate-Received-Count"] = receivedCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(folders);
        });
        app.MapGet("/api/emails/{emailId:long}/attachments", async (MailStore db, long emailId) =>
        {
            return Results.Json(await db.GetEmailAttachmentsAsync(emailId));
        });
        app.MapGet("/api/attachment-preview/capabilities", (LocalPaths localPaths) =>
            Results.Json(new { libreOfficeAvailable = AttachmentPreviewService.FindLibreOffice(localPaths) is not null }));
        app.MapGet("/api/emails/{emailId:long}/attachments/{fileId:long}/content", async (MailStore db, LocalPaths localPaths, long emailId, long fileId, bool download = false) =>
        {
            var attachment = await db.GetEmailAttachmentAsync(emailId, fileId);
            if (attachment is null) return Results.NotFound();
            var fullPath = AttachmentPreviewService.ResolveAttachmentPath(localPaths, attachment);
            if (fullPath is null) return Results.NotFound();
            var mimeType = Regex.IsMatch(attachment.MimeType ?? string.Empty, @"^[A-Za-z0-9!#$&^_.+-]+/[A-Za-z0-9!#$&^_.+-]+$")
                ? attachment.MimeType!
                : "application/octet-stream";
            return download
                ? Results.File(fullPath, mimeType, attachment.EffectiveFilename, enableRangeProcessing: true)
                : Results.File(fullPath, mimeType, enableRangeProcessing: true);
        });
        app.MapGet("/api/emails/{emailId:long}/attachments/{fileId:long}/preview", async (
            HttpContext ctx, MailStore db, LocalPaths localPaths, long emailId, long fileId, CancellationToken token) =>
        {
            var attachment = await db.GetEmailAttachmentAsync(emailId, fileId);
            if (attachment is null) return Results.NotFound();
            var fullPath = AttachmentPreviewService.ResolveAttachmentPath(localPaths, attachment);
            if (fullPath is null) return Results.NotFound();
            ctx.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; style-src 'unsafe-inline'";
            var kind = AttachmentPreviewService.Classify(attachment.EffectiveFilename);
            if (kind == AttachmentPreviewKind.Browser)
                return Results.File(fullPath, AttachmentPreviewService.BrowserMimeType(attachment.EffectiveFilename, attachment.MimeType), enableRangeProcessing: true);
            if (kind != AttachmentPreviewKind.Office || AttachmentPreviewService.FindLibreOffice(localPaths) is null)
                return Results.BadRequest(new { error = "该附件不能在浏览器中预览，请在资源管理器中打开。" });
            try
            {
                var pdf = await AttachmentPreviewService.ConvertOfficeToPdfAsync(localPaths, attachment, fullPath, token);
                return Results.File(pdf, "application/pdf", enableRangeProcessing: true);
            }
            catch (OperationCanceledException) { return Results.StatusCode(StatusCodes.Status408RequestTimeout); }
            catch (Exception ex) { return Results.Problem("无法生成在线预览：" + ex.Message, statusCode: 500); }
        });
        app.MapPost("/api/emails/{emailId:long}/attachments/{fileId:long}/reveal", async (
            HttpContext ctx, MailStore db, LocalPaths localPaths, long emailId, long fileId) =>
        {
            if (ctx.Request.Headers["X-Workmate"] != "1") return Results.BadRequest();
            var attachment = await db.GetEmailAttachmentAsync(emailId, fileId);
            if (attachment is null) return Results.NotFound();
            var fullPath = AttachmentPreviewService.ResolveAttachmentPath(localPaths, attachment);
            if (fullPath is null) return Results.NotFound();
            AttachmentPreviewService.RevealInExplorer(fullPath);
            return Results.Ok(new { opened = true });
        });
        McpEndpoint.Map(app);

        await app.StartAsync();
        return new LocalServer(app);
    }

    public Task StopAsync() => _app.StopAsync();
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static IReadOnlyList<long> ParseIds(string? input, int max)
        => string.IsNullOrWhiteSpace(input) ? [] : input.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => long.TryParse(x, out var id) ? id : 0).Where(x => x > 0).Distinct().Take(max).ToArray();
}

internal sealed record DashboardStatus(
    long EmailCount,
    long ParsedEmailCount,
    long IndexedEmailCount,
    long AttachmentFileCount,
    long IndexedAttachmentCount,
    long WaitingAttachmentCount,
    long FailedAttachmentCount,
    long OcrTotalCount,
    long OcrCompletedCount,
    long OcrWaitingCount,
    long OcrFailedCount,
    long? LatestEmailAtMs,
    long? LastSuccessfulSyncAtMs,
    long LocalOcrPagesTotal,
    long LocalOcrPagesCompleted,
    long LocalOcrPagesFailed)
{
    public long AttachmentCount => AttachmentFileCount;
}

internal sealed partial class MailStore(LocalPaths paths)
{
    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(paths.DatabasePath)!);
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        var sql = """
            PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;
            CREATE TABLE IF NOT EXISTS company_conversion_jobs(file_id INTEGER NOT NULL,kind TEXT NOT NULL,request_id TEXT NOT NULL,task_id TEXT,PRIMARY KEY(file_id,kind));
            CREATE TABLE IF NOT EXISTS company_ocr_pages(file_id INTEGER NOT NULL,page_number INTEGER NOT NULL,request_id TEXT NOT NULL,task_id TEXT,status TEXT NOT NULL DEFAULT 'pending',text TEXT,error_code TEXT,attempts INTEGER NOT NULL DEFAULT 0,next_at INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(file_id,page_number));
            CREATE TABLE IF NOT EXISTS schema_migrations(version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at_ms INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS emails(
              id INTEGER PRIMARY KEY, public_id TEXT NOT NULL UNIQUE, message_id TEXT, subject TEXT NOT NULL,
              normalized_subject TEXT NOT NULL, from_name TEXT, from_address TEXT, to_recipients TEXT,
              cc_recipients TEXT, bcc_recipients TEXT, sent_at_ms INTEGER, email_size_bytes INTEGER,
              received_at_ms INTEGER NOT NULL, body_text TEXT, body_html_sanitized TEXT, body_clean TEXT,
              body_sha256 TEXT NOT NULL, has_attachments INTEGER NOT NULL DEFAULT 0, attachment_count INTEGER NOT NULL DEFAULT 0,
              parse_status TEXT NOT NULL DEFAULT 'completed', created_at_ms INTEGER NOT NULL, updated_at_ms INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_emails_message_id ON emails(message_id);
            CREATE INDEX IF NOT EXISTS ix_emails_received ON emails(received_at_ms DESC);
            CREATE TABLE IF NOT EXISTS email_sources(
              id INTEGER PRIMARY KEY, email_id INTEGER NOT NULL REFERENCES emails(id) ON DELETE CASCADE,
              source_type TEXT NOT NULL, source_key TEXT NOT NULL, folder_name TEXT, last_verified_at_ms INTEGER NOT NULL,
              UNIQUE(source_type, source_key));
            CREATE TABLE IF NOT EXISTS attachment_files(
              id INTEGER PRIMARY KEY, sha256 TEXT NOT NULL UNIQUE, size_bytes INTEGER NOT NULL, detected_mime_type TEXT,
              relative_path TEXT NOT NULL UNIQUE, storage_status TEXT NOT NULL, created_at_ms INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS email_attachments(
              id INTEGER PRIMARY KEY, email_id INTEGER NOT NULL REFERENCES emails(id) ON DELETE CASCADE,
              attachment_file_id INTEGER NOT NULL REFERENCES attachment_files(id), attachment_index INTEGER NOT NULL,
              original_filename TEXT NOT NULL, declared_mime_type TEXT, is_inline INTEGER NOT NULL DEFAULT 0,
              extract_status TEXT NOT NULL, content_id TEXT, created_at_ms INTEGER NOT NULL, UNIQUE(email_id, attachment_index));
            CREATE TABLE IF NOT EXISTS sync_runs(
              id INTEGER PRIMARY KEY, started_at_ms INTEGER NOT NULL, finished_at_ms INTEGER, status TEXT NOT NULL,
              trigger_type TEXT NOT NULL, messages_added INTEGER NOT NULL DEFAULT 0, messages_merged INTEGER NOT NULL DEFAULT 0,
              failed_count INTEGER NOT NULL DEFAULT 0, error_summary TEXT);
            CREATE TABLE IF NOT EXISTS mcp_audit_log(
              id INTEGER PRIMARY KEY, tool_name TEXT NOT NULL, result_count INTEGER, status TEXT NOT NULL,
              duration_ms INTEGER NOT NULL, created_at_ms INTEGER NOT NULL, error_code TEXT);
            CREATE VIRTUAL TABLE IF NOT EXISTS emails_fts USING fts5(subject, sender, body, content='');
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms) VALUES(1,'initial_mvp',unixepoch('subsec') * 1000);
            """;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
        await ApplyMigrationsAsync(connection);
    }

    public async Task<ImportResult> ImportEmlAsync(string filePath, string sourceType = "eml", string? sourceKey = null,
        string? folderName = null, CancellationToken token = default)
    {
        await using var stream = File.OpenRead(filePath);
        var message = await MimeMessage.LoadAsync(stream, token);
        var received = message.Date == DateTimeOffset.MinValue ? DateTimeOffset.UtcNow : message.Date.ToUniversalTime();
        var messageId = NormalizeMessageId(message.MessageId);
        var subject = LegacyChineseEncoding.Repair(message.Subject) ?? "(无主题)";
        var textBody = LegacyChineseEncoding.Repair(message.TextBody);
        var htmlBody = LegacyChineseEncoding.Repair(message.HtmlBody);
        var bodyText = textBody ?? HtmlToText(htmlBody ?? string.Empty);
        var bodyHash = HashText(bodyText);
        var from = message.From.Mailboxes.FirstOrDefault();
        var fromName = LegacyChineseEncoding.Repair(from?.Name);
        var toRecipients = FormatAddresses(message.To);
        var ccRecipients = FormatAddresses(message.Cc);
        var bccRecipients = FormatAddresses(message.Bcc);
        var emailSizeBytes = new FileInfo(filePath).Length;
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var effectiveSourceKey = sourceKey ?? Path.GetFullPath(filePath) + "|" + File.GetLastWriteTimeUtc(filePath).Ticks;
        var effectiveFolderName = folderName ?? "Imported EML";
        var existing = await FindExistingAsync(connection, transaction, messageId, bodyHash);
        if (existing is not null)
        {
            await UpdateEmailEnvelopeAsync(connection, transaction, existing.Value, fromName, from?.Address, toRecipients, ccRecipients, bccRecipients, received.ToUnixTimeMilliseconds(), emailSizeBytes, now);
            await EnsureSourceInTransactionAsync(connection, transaction, existing.Value, sourceType, effectiveSourceKey, effectiveFolderName, now);
            await SaveRetrievalMetadataAsync(connection, transaction, existing.Value, message, sourceType, effectiveSourceKey);
            var addedAttachments = await ImportAttachmentsByHashAsync(connection, transaction, existing.Value, message, now);
            await UpdateAttachmentSummaryAsync(connection, transaction, existing.Value, now);
            await transaction.CommitAsync(token);
            var resultMessage = addedAttachments > 0
                ? $"邮件已存在，已补充来源映射和 {addedAttachments} 个新附件。"
                : "邮件已存在，已补充来源映射；附件哈希均已存在。";
            return new ImportResult(existing.Value, false, addedAttachments, resultMessage);
        }

        var publicId = Guid.NewGuid().ToString("N");
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO emails(public_id,message_id,subject,normalized_subject,from_name,from_address,to_recipients,cc_recipients,bcc_recipients,sent_at_ms,received_at_ms,email_size_bytes,body_text,body_html_sanitized,body_clean,body_sha256,has_attachments,attachment_count,created_at_ms,updated_at_ms)
            VALUES($public,$messageId,$subject,$normalized,$fromName,$fromAddress,$to,$cc,$bcc,$sent,$received,$size,$text,$html,$clean,$hash,$has,$count,$now,$now);
            SELECT last_insert_rowid();
            """;
        insert.Parameters.AddWithValue("$public", publicId);
        insert.Parameters.AddWithValue("$messageId", (object?)messageId ?? DBNull.Value);
        insert.Parameters.AddWithValue("$subject", subject);
        insert.Parameters.AddWithValue("$normalized", NormalizeSubject(subject));
        insert.Parameters.AddWithValue("$fromName", (object?)fromName ?? DBNull.Value);
        insert.Parameters.AddWithValue("$fromAddress", (object?)from?.Address ?? DBNull.Value);
        insert.Parameters.AddWithValue("$to", (object?)toRecipients ?? DBNull.Value);
        insert.Parameters.AddWithValue("$cc", (object?)ccRecipients ?? DBNull.Value);
        insert.Parameters.AddWithValue("$bcc", (object?)bccRecipients ?? DBNull.Value);
        insert.Parameters.AddWithValue("$sent", received.ToUnixTimeMilliseconds());
        insert.Parameters.AddWithValue("$received", received.ToUnixTimeMilliseconds());
        insert.Parameters.AddWithValue("$size", emailSizeBytes);
        insert.Parameters.AddWithValue("$text", (object?)textBody ?? DBNull.Value);
        insert.Parameters.AddWithValue("$html", (object?)SanitizeHtml(htmlBody) ?? DBNull.Value);
        insert.Parameters.AddWithValue("$clean", bodyText);
        insert.Parameters.AddWithValue("$hash", bodyHash);
        insert.Parameters.AddWithValue("$has", message.Attachments.Any() ? 1 : 0);
        insert.Parameters.AddWithValue("$count", message.Attachments.Count());
        insert.Parameters.AddWithValue("$now", now);
        var emailId = Convert.ToInt64(await insert.ExecuteScalarAsync(token));
        await UpsertEmailFtsAsync(connection, transaction, emailId, subject, ((fromName ?? "") + " " + (from?.Address ?? "")).Trim(), bodyText);

        await using var source = connection.CreateCommand();
        source.Transaction = transaction;
        source.CommandText = "INSERT INTO email_sources(email_id,source_type,source_key,folder_name,last_verified_at_ms) VALUES($email,$type,$key,$folder,$now);";
        source.Parameters.AddWithValue("$email", emailId);
        source.Parameters.AddWithValue("$type", sourceType);
        source.Parameters.AddWithValue("$key", effectiveSourceKey);
        source.Parameters.AddWithValue("$folder", effectiveFolderName);
        source.Parameters.AddWithValue("$now", now);
        await source.ExecuteNonQueryAsync(token);

        await SaveRetrievalMetadataAsync(connection, transaction, emailId, message, sourceType, effectiveSourceKey);

        var addedAttachmentCount = await ImportAttachmentsByHashAsync(connection, transaction, emailId, message, now);
        await UpdateAttachmentSummaryAsync(connection, transaction, emailId, now);
        await transaction.CommitAsync(token);
        return new ImportResult(emailId, true, addedAttachmentCount, "导入完成。");
    }

    public async Task<IReadOnlyList<EmailRow>> GetEmailsAsync(IReadOnlyList<long> ids, string? folder = null)
    {
        await using var connection = new SqliteConnection(ConnectionString); await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        if (ids.Count == 0 && string.IsNullOrWhiteSpace(folder)) command.CommandText = "SELECT id,subject,from_name,from_address,sent_at_ms,received_at_ms,to_recipients,cc_recipients,bcc_recipients,email_size_bytes,body_text,body_html_sanitized,body_clean,attachment_count FROM emails ORDER BY received_at_ms DESC LIMIT 50;";
        else if (ids.Count == 0)
        {
            var aliases = MailboxFolderPath.ViewerAliases(folder);
            var folderParameters = aliases.Select((_, index) => "$folder" + index).ToArray();
            command.CommandText = """
                SELECT e.id,e.subject,e.from_name,e.from_address,e.sent_at_ms,e.received_at_ms,e.to_recipients,e.cc_recipients,e.bcc_recipients,e.email_size_bytes,e.body_text,e.body_html_sanitized,e.body_clean,e.attachment_count
                FROM emails AS e
                WHERE EXISTS(SELECT 1 FROM email_sources AS s WHERE s.email_id=e.id AND COALESCE(NULLIF(trim(s.folder_name),''),'根目录') IN (FOLDER_PARAMETERS))
                ORDER BY e.received_at_ms DESC LIMIT 50;
                """.Replace("FOLDER_PARAMETERS", string.Join(',', folderParameters));
            for (var index = 0; index < aliases.Count; index++)
                command.Parameters.AddWithValue(folderParameters[index], aliases[index]);
        }
        else
        {
            var cases = new StringBuilder("CASE id ");
            var names = new List<string>();
            for (var i = 0; i < ids.Count; i++) { var p = "$id" + i; names.Add(p); command.Parameters.AddWithValue(p, ids[i]); cases.Append($"WHEN {p} THEN {i} "); }
            cases.Append("END");
            command.CommandText = $"SELECT id,subject,from_name,from_address,sent_at_ms,received_at_ms,to_recipients,cc_recipients,bcc_recipients,email_size_bytes,body_text,body_html_sanitized,body_clean,attachment_count FROM emails WHERE id IN ({string.Join(',', names)}) ORDER BY {cases};";
        }
        return await ReadEmailsAsync(command);
    }

    public async Task<IReadOnlyList<EmailRow>> SearchAsync(string query)
    {
        return await SearchIndexedAsync(query.Trim());
    }

    internal async Task<string> GetDatabaseVersionAsync(CancellationToken token)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT version FROM schema_version;";
        return (string)(await command.ExecuteScalarAsync(token))!;
    }

    public async Task<object> GetStatusAsync()
    {
        await using var connection = new SqliteConnection(ConnectionString); await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM emails),
                (SELECT COUNT(*) FROM email_attachments WHERE is_inline=0),
                (SELECT MAX(finished_at_ms) FROM sync_runs),
                (SELECT COUNT(DISTINCT attachment_file_id) FROM email_attachments WHERE is_inline=0),
                (SELECT COUNT(DISTINCT c.attachment_file_id) FROM attachment_conversions c JOIN email_attachments a ON a.attachment_file_id=c.attachment_file_id WHERE c.status='completed' AND a.is_inline=0),
                (SELECT COUNT(DISTINCT attachment_file_id) FROM email_attachments WHERE extract_status='pending' AND is_inline=0),
                (SELECT COUNT(DISTINCT attachment_file_id) FROM email_attachments WHERE extract_status='failed' AND is_inline=0);
            """;
        await using var reader = await command.ExecuteReaderAsync(); await reader.ReadAsync();
        return new
        {
            email_count = reader.GetInt64(0),
            attachment_count = reader.GetInt64(1),
            last_sync_at_ms = reader.IsDBNull(2) ? (long?)null : reader.GetInt64(2),
            unique_attachment_files = reader.GetInt64(3),
            converted_attachment_files = reader.GetInt64(4),
            pending_attachment_files = reader.GetInt64(5),
            failed_attachment_files = reader.GetInt64(6),
            display_timezone = "Asia/Shanghai"
        };
    }

    public async Task<DashboardStatus> GetDashboardStatusAsync()
    {
        var queue = await ReadAttachmentProcessingAsync(ProcessingSettings.Load(paths), CancellationToken.None);
        var ocrWaiting = queue.Count(row => row.Kind == "ocr");
        var textWaiting = queue.Count - ocrWaiting;
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM emails),
                (SELECT COUNT(*) FROM emails WHERE parse_status='completed'),
                (SELECT COUNT(*) FROM emails_fts),
                (SELECT COUNT(DISTINCT attachment_file_id) FROM email_attachments WHERE is_inline=0),
                (SELECT COUNT(DISTINCT c.attachment_file_id) FROM attachment_conversions c JOIN email_attachments a ON a.attachment_file_id=c.attachment_file_id WHERE c.status='completed' AND a.is_inline=0),
                (SELECT COUNT(DISTINCT attachment_file_id) FROM email_attachments WHERE extract_status IN ('failed','ocr_failed') AND is_inline=0),
                (SELECT COUNT(DISTINCT a.attachment_file_id) FROM email_attachments a
                    WHERE a.is_inline=0 AND (a.extract_status LIKE 'ocr_%' OR EXISTS(
                        SELECT 1 FROM attachment_conversions c WHERE c.attachment_file_id=a.attachment_file_id AND c.conversion_type='ocr'))),
                (SELECT COUNT(DISTINCT c.attachment_file_id) FROM attachment_conversions c JOIN email_attachments a ON a.attachment_file_id=c.attachment_file_id
                    WHERE c.conversion_type='ocr' AND c.status='completed' AND a.is_inline=0),
                (SELECT COUNT(DISTINCT attachment_file_id) FROM email_attachments WHERE extract_status='ocr_failed' AND is_inline=0),
                (SELECT MAX(received_at_ms) FROM emails),
                (SELECT MAX(finished_at_ms) FROM sync_runs WHERE status='completed'),
                COUNT(*),
                COUNT(CASE WHEN status='completed' THEN 1 END),
                COUNT(CASE WHEN status='failed' THEN 1 END)
            FROM local_ocr_pages;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new DashboardStatus(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            textWaiting,
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            ocrWaiting,
            reader.GetInt64(8),
            reader.IsDBNull(9) ? null : reader.GetInt64(9),
            reader.IsDBNull(10) ? null : reader.GetInt64(10),
            reader.GetInt64(11), reader.GetInt64(12), reader.GetInt64(13));
    }

    private static async Task<IReadOnlyList<EmailRow>> ReadEmailsAsync(SqliteCommand command)
    {
        var results = new List<EmailRow>(); await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var subject = LegacyChineseEncoding.Repair(reader.GetString(1)) ?? reader.GetString(1);
            var fromName = reader.IsDBNull(2) ? null : LegacyChineseEncoding.Repair(reader.GetString(2));
            var bodyText = reader.IsDBNull(10) ? null : LegacyChineseEncoding.Repair(reader.GetString(10));
            var bodyHtml = reader.IsDBNull(11) ? null : LegacyChineseEncoding.Repair(reader.GetString(11));
            var bodyClean = reader.IsDBNull(12) ? null : LegacyChineseEncoding.Repair(reader.GetString(12));
            if (string.IsNullOrWhiteSpace(bodyText) && !string.IsNullOrWhiteSpace(bodyHtml))
                bodyClean = HtmlToText(bodyHtml);
            results.Add(new EmailRow(
                reader.GetInt64(0), subject, fromName, reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? reader.GetInt64(5) : reader.GetInt64(4), reader.GetInt64(5),
                reader.IsDBNull(6) ? null : LegacyChineseEncoding.Repair(reader.GetString(6)),
                reader.IsDBNull(7) ? null : LegacyChineseEncoding.Repair(reader.GetString(7)),
                reader.IsDBNull(8) ? null : LegacyChineseEncoding.Repair(reader.GetString(8)),
                reader.IsDBNull(9) ? null : reader.GetInt64(9), bodyText, bodyHtml, bodyClean, reader.GetInt32(13)));
        }
        return results;
    }

    private async Task<int> ImportAttachmentsByHashAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long emailId,
        MimeMessage message,
        long now)
    {
        await using var indexQuery = connection.CreateCommand();
        indexQuery.Transaction = transaction;
        indexQuery.CommandText = "SELECT COALESCE(MAX(attachment_index),0) FROM email_attachments WHERE email_id=$email;";
        indexQuery.Parameters.AddWithValue("$email", emailId);
        var attachmentIndex = Convert.ToInt32(await indexQuery.ExecuteScalarAsync());
        var addedAttachments = 0;

        foreach (var part in message.BodyParts.OfType<MimePart>()
                     .Where(x => x.IsAttachment || !string.IsNullOrWhiteSpace(x.ContentId)))
        {
            if (part.Content is null) continue;
            var contentId = string.IsNullOrWhiteSpace(part.ContentId) ? null : part.ContentId.Trim().Trim('<', '>');
            var isInline = !part.IsAttachment && contentId is not null;
            var temp = Path.Combine(paths.TempDirectory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(paths.TempDirectory);
            await using (var output = File.Create(temp)) part.Content.DecodeTo(output);
            var attachmentName = LegacyChineseEncoding.Repair(part.FileName) ?? part.FileName ?? "attachment";
            if (AttachmentFileValidation.IsCorruptOrEmpty(temp, attachmentName))
            {
                File.Delete(temp);
                continue;
            }
            var hash = await HashFileAsync(temp);
            var size = new FileInfo(temp).Length;
            long fileId;
            try
            {
                fileId = await StoreAttachmentFileAsync(connection, transaction, hash, size,
                    part.ContentType.MimeType, attachmentName, temp, now);
            }
            finally { File.Delete(temp); }
            await using var exists = connection.CreateCommand();
            exists.Transaction = transaction;
            exists.CommandText = "SELECT id FROM email_attachments WHERE email_id=$email AND attachment_file_id=$file LIMIT 1;";
            exists.Parameters.AddWithValue("$email", emailId);
            exists.Parameters.AddWithValue("$file", fileId);
            var existingAttachmentId = await exists.ExecuteScalarAsync();
            if (existingAttachmentId is not null)
            {
                if (contentId is not null)
                {
                    await using var update = connection.CreateCommand();
                    update.Transaction = transaction;
                    update.CommandText = "UPDATE email_attachments SET content_id=COALESCE(content_id,$cid),is_inline=CASE WHEN $inline=1 THEN 1 ELSE is_inline END WHERE id=$id;";
                    update.Parameters.AddWithValue("$cid", contentId);
                    update.Parameters.AddWithValue("$inline", isInline ? 1 : 0);
                    update.Parameters.AddWithValue("$id", Convert.ToInt64(existingAttachmentId));
                    await update.ExecuteNonQueryAsync();
                }
                continue;
            }

            attachmentIndex++;
            await using var attachment = connection.CreateCommand();
            attachment.Transaction = transaction;
            attachment.CommandText = """
                INSERT INTO email_attachments(
                    email_id,attachment_file_id,attachment_index,original_filename,
                    declared_mime_type,is_inline,extract_status,content_id,created_at_ms)
                VALUES($email,$file,$index,$name,$mime,$inline,'pending',$cid,$now);
                """;
            attachment.Parameters.AddWithValue("$email", emailId);
            attachment.Parameters.AddWithValue("$file", fileId);
            attachment.Parameters.AddWithValue("$index", attachmentIndex);
            attachment.Parameters.AddWithValue("$name", attachmentName);
            attachment.Parameters.AddWithValue("$mime", part.ContentType.MimeType);
            attachment.Parameters.AddWithValue("$inline", isInline ? 1 : 0);
            attachment.Parameters.AddWithValue("$cid", (object?)contentId ?? DBNull.Value);
            attachment.Parameters.AddWithValue("$now", now);
            await attachment.ExecuteNonQueryAsync();
            addedAttachments++;
            await UpsertAttachmentFtsAsync(connection, transaction, fileId);
        }

        return addedAttachments;
    }

    private static async Task UpdateAttachmentSummaryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long emailId,
        long now)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE emails
            SET attachment_count=(SELECT COUNT(*) FROM email_attachments WHERE email_id=$email AND is_inline=0),
                has_attachments=CASE
                    WHEN EXISTS(SELECT 1 FROM email_attachments WHERE email_id=$email AND is_inline=0) THEN 1
                    ELSE 0
                END,
                updated_at_ms=$now
            WHERE id=$email;
            """;
        command.Parameters.AddWithValue("$email", emailId);
        command.Parameters.AddWithValue("$now", now);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long?> FindExistingAsync(SqliteConnection c, SqliteTransaction t, string? messageId, string bodyHash)
    {
        await using var command = c.CreateCommand(); command.Transaction = t;
        command.CommandText = string.IsNullOrEmpty(messageId) ? "SELECT id FROM emails WHERE body_sha256=$hash LIMIT 1;" : "SELECT id FROM emails WHERE message_id=$messageId OR (message_id IS NULL AND body_sha256=$hash) LIMIT 1;";
        command.Parameters.AddWithValue("$hash", bodyHash); if (!string.IsNullOrEmpty(messageId)) command.Parameters.AddWithValue("$messageId", messageId);
        var value = await command.ExecuteScalarAsync(); return value is null ? null : Convert.ToInt64(value);
    }

    private static async Task UpdateEmailEnvelopeAsync(
        SqliteConnection connection, SqliteTransaction transaction, long emailId,
        string? fromName, string? fromAddress, string? toRecipients, string? ccRecipients,
        string? bccRecipients, long sentAtMs, long emailSizeBytes, long now)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE emails SET from_name=$fromName,from_address=$fromAddress,to_recipients=$to,
                cc_recipients=$cc,bcc_recipients=$bcc,sent_at_ms=$sent,email_size_bytes=$size,updated_at_ms=$now
            WHERE id=$id;
            """;
        command.Parameters.AddWithValue("$fromName", (object?)fromName ?? DBNull.Value);
        command.Parameters.AddWithValue("$fromAddress", (object?)fromAddress ?? DBNull.Value);
        command.Parameters.AddWithValue("$to", (object?)toRecipients ?? DBNull.Value);
        command.Parameters.AddWithValue("$cc", (object?)ccRecipients ?? DBNull.Value);
        command.Parameters.AddWithValue("$bcc", (object?)bccRecipients ?? DBNull.Value);
        command.Parameters.AddWithValue("$sent", sentAtMs);
        command.Parameters.AddWithValue("$size", emailSizeBytes);
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$id", emailId);
        await command.ExecuteNonQueryAsync();
    }

    private static string NormalizeMessageId(string? value) => string.IsNullOrWhiteSpace(value) ? null! : value.Trim().Trim('<', '>').ToLowerInvariant();
    private static string? FormatAddresses(InternetAddressList addresses)
    {
        var values = addresses.Mailboxes.Select(mailbox =>
        {
            var name = LegacyChineseEncoding.Repair(mailbox.Name);
            return string.IsNullOrWhiteSpace(name) ? mailbox.Address : $"{name} <{mailbox.Address}>";
        }).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        return values.Length == 0 ? null : string.Join("; ", values);
    }
    private static string NormalizeSubject(string? value) => Regex.Replace(value ?? "", "^(?:(?:re|fw|fwd)\\s*:\\s*)+", "", RegexOptions.IgnoreCase).Trim();
    private static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static async Task<string> HashFileAsync(string path) { await using var s = File.OpenRead(path); return Convert.ToHexString(await SHA256.HashDataAsync(s)); }
    private static string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = Regex.Replace(html, @"<!--[\s\S]*?-->", "", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<(head|script|style|title|noscript|svg|object)[^>]*>[\s\S]*?</\1\s*>", "", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<(?:br|/p|/div|/tr|/li|/h[1-6])\b[^>]*>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text).Replace('\u00A0', ' ').Replace("\u200B", "");
        text = Regex.Replace(text, @"[ \t\f\v]+", " ");
        text = Regex.Replace(text, @" *\r?\n *", "\n");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }
    private static string? SanitizeHtml(string? html) => string.IsNullOrWhiteSpace(html) ? null : Regex.Replace(Regex.Replace(Regex.Replace(html, "<script[\\s\\S]*?</script>", "", RegexOptions.IgnoreCase), "\\son\\w+\\s*=\\s*(['\"]).*?\\1", "", RegexOptions.IgnoreCase), "(<img[^>]*?)\\ssrc\\s*=\\s*(['\"])(?:https?:)?//.*?\\2", "$1", RegexOptions.IgnoreCase);
}

internal sealed record EmailRow(long Id, string Subject, string? FromName, string? FromAddress, long SentAtMs, long ReceivedAtMs, string? ToRecipients, string? CcRecipients, string? BccRecipients, long? EmailSizeBytes, string? BodyText, string? BodyHtmlSanitized, string? BodyClean, int AttachmentCount);
internal sealed record ImportResult(long EmailId, bool Inserted, int AttachmentCount, string Message);

internal static class McpEndpoint
{
    internal static void Map(WebApplication app)
    {
        app.MapPost("/mcp", (HttpContext ctx, MailStore db, SecretStore secrets, McpMailActions actions) =>
            HandleAuthenticatedAsync(ctx, db, secrets, actions, readOnly: false));
        app.MapPost("/mcp/chatgpt", (HttpContext ctx, MailStore db, SecretStore secrets) =>
            HandleAuthenticatedAsync(ctx, db, secrets, null, readOnly: true));
    }

    private static Task<IResult> HandleAuthenticatedAsync(HttpContext ctx, MailStore db, SecretStore secrets,
        McpMailActions? actions, bool readOnly)
    {
        var expected = "Bearer " + secrets.GetOrCreateMcpToken();
        return string.Equals(ctx.Request.Headers.Authorization, expected, StringComparison.Ordinal)
            ? HandleAsync(ctx, db, actions, readOnly)
            : Task.FromResult(Results.Unauthorized());
    }

    public static async Task<IResult> HandleAsync(HttpContext ctx, MailStore db, McpMailActions? mailActions = null,
        bool readOnly = false)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(ctx.Request.Body);
        }
        catch (JsonException)
        {
            return JsonRpcError(default, -32700, "Parse error", StatusCodes.Status400BadRequest);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return JsonRpcError(default, -32600, "Invalid Request", StatusCodes.Status400BadRequest);

            var hasId = root.TryGetProperty("id", out var idValue);
            var id = hasId ? idValue.Clone() : default;
            var method = root.TryGetProperty("method", out var methodValue) ? methodValue.GetString() : null;

            // Streamable HTTP要求已接受的通知返回202且没有响应正文。
            // WorkBuddy会在initialize之后立即发送notifications/initialized。
            if (!hasId)
                return method?.StartsWith("notifications/", StringComparison.Ordinal) == true
                    ? Results.StatusCode(StatusCodes.Status202Accepted)
                    : JsonRpcError(default, -32600, "Invalid Request", StatusCodes.Status400BadRequest);

            object result;
            switch (method)
            {
                case "initialize":
                    var requestedVersion = root.TryGetProperty("params", out var initializeParams) &&
                        initializeParams.TryGetProperty("protocolVersion", out var versionValue)
                        ? versionValue.GetString() : null;
                    var protocolVersion = requestedVersion is "2024-11-05" or "2025-03-26" or "2025-06-18"
                        ? requestedVersion : "2025-06-18";
                    result = new
                    {
                        protocolVersion,
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "workmate", version = PreviewVersions.Application }
                    };
                    break;
                case "ping":
                    result = new { };
                    break;
                case "tools/list":
                    result = new { tools = ListTools(readOnly) };
                    break;
                case "tools/call":
                    if (readOnly && (!root.TryGetProperty("params", out var call) || call.ValueKind != JsonValueKind.Object ||
                        !call.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                        !IsReadOnlyTool(name.GetString())))
                        return JsonRpcError(id, -32602, "This MCP connection only supports read-only mail tools.", StatusCodes.Status200OK);
                    result = await CallToolAsync(root, db, mailActions, ctx.RequestAborted);
                    break;
                default:
                    return JsonRpcError(id, -32601, "Method not found", StatusCodes.Status200OK);
            }

            return Results.Json(new { jsonrpc = "2.0", id, result });
        }
    }

    private static IResult JsonRpcError(JsonElement id, int code, string message, int statusCode)
        => Results.Json(
            new
            {
                jsonrpc = "2.0",
                id = id.ValueKind == JsonValueKind.Undefined ? (object?)null : id,
                error = new { code, message }
            },
            statusCode: statusCode);

    private static readonly object[] Tools =
    [
        new { name = "get_sync_status", description = "只读获取邮件总数、普通附件数量、去重附件处理状态、最近同步时间和显示时区。", inputSchema = new { type = "object", properties = new { } } },
        new { name = "get_mail_viewer_link", description = "为最多100个内部邮件ID生成可直接打开的本机阅读链接；阅读器不要求ticket或Cookie，工具不会返回邮件正文。", inputSchema = new { type = "object", properties = new { ids = new { type = "array", maxItems = 100, items = new { type = "integer" }, description = "需要用户核验原文的内部邮件ID列表。" } }, required = new[] { "ids" } } },
    ];

    private static bool IsReadOnlyTool(string? name) => name is "get_sync_status" or "get_mail_viewer_link" or
        "list_mail_topics" or "list_mail_sources" or "search_emails" or "read_email" or "get_thread" or "search_attachments" or "read_attachment";

    private static readonly Lazy<object[]> ReadOnlyTools = new(() => Tools.Concat(AgentTools.Definitions)
        .Select(tool => System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(tool))!.AsObject())
        .Where(tool => IsReadOnlyTool(tool["name"]?.GetValue<string>()))
        .Select(tool =>
        {
            tool["annotations"] = new System.Text.Json.Nodes.JsonObject { ["readOnlyHint"] = true };
            return (object)tool;
        }).ToArray());

    internal static object[] ListTools(bool readOnly) =>
        readOnly ? ReadOnlyTools.Value : Tools.Concat(AgentTools.Definitions).ToArray();

    private static async Task<object> CallToolAsync(JsonElement root, MailStore db, McpMailActions? mailActions, CancellationToken cancellationToken)
    {
        var args = root.TryGetProperty("params", out var parameters) && parameters.TryGetProperty("arguments", out var a) ? a : default;
        var tool = root.TryGetProperty("params", out parameters) && parameters.TryGetProperty("name", out var n) ? n.GetString() : "";
        if (AgentTools.Handles(tool)) return await AgentTools.CallAsync(tool!, args, db, mailActions, cancellationToken);
        object payload = tool switch
        {
            "get_sync_status" => await db.GetStatusAsync(),
            "get_mail_viewer_link" => CreateViewerLink(args),
            _ => new { error = "未知工具" }
        };
        return new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(payload) } } };
    }

    private static object CreateViewerLink(JsonElement args)
    {
        var ids = args.TryGetProperty("ids", out var idsElement) && idsElement.ValueKind == JsonValueKind.Array
            ? idsElement.EnumerateArray().Where(x => x.TryGetInt64(out _)).Select(x => x.GetInt64()).Distinct().Take(100).ToArray() : [];
        return new { url = $"{LocalEndpoints.BaseUrl}/mail-viewer?ids={string.Join(',', ids)}", count = ids.Length };
    }
}

internal sealed class MainForm : Form
{
    private readonly LocalPaths _paths;
    private readonly MailStore _store;
    private readonly ImapScheduler _scheduler;
    private readonly WorkspaceImports _imports;
    private readonly LinkLabel _progressText = new() { AutoSize = true, Text = "正在读取邮件库信息……", Font = new Font("Microsoft YaHei UI", 10F), LinkBehavior = LinkBehavior.HoverUnderline };
    private readonly Label _historyTask = CreateTaskStatusLabel();
    private readonly Label _parseTask = CreateTaskStatusLabel();
    private readonly Label _indexTask = CreateTaskStatusLabel();
    private readonly Label _attachmentTask = CreateTaskStatusLabel();
    private readonly Label _ocrTask = CreateTaskStatusLabel();
    private readonly System.Windows.Forms.Timer _dashboardTimer = new() { Interval = 3000 };
    private readonly NotifyIcon _trayIcon;
    private bool _allowExit;
    private bool _trayHintShown;
    private bool _exitRequestInProgress;
    private int _dashboardRefreshActive;
    private Action _requestResponsiveLayout = () => { };

    public MainForm(LocalPaths paths, MailStore store, ImapScheduler scheduler, WorkspaceImports imports,
        bool firstRun = false, string? startupWarning = null)
    {
        _paths = paths;
        _store = store;
        _scheduler = scheduler;
        _imports = imports;

        Text = "Workmate";
        Icon = AppIcon.Create(32);
        ShowInTaskbar = false;
        ClientSize = new Size(820, 590);
        MinimumSize = Size.Empty;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10F);
        _requestResponsiveLayout = ResponsiveFormLayout.Enable(this, contentCanScroll: false);

        var menu = new MenuStrip { Dock = DockStyle.Top };
        var home = new ToolStripMenuItem("打开 Workmate");
        home.Click += (_, _) => OpenHome();
        menu.Items.Add(home);

        var content = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14, 14, 14, 2),
            ColumnCount = 1,
            RowCount = 3
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 58F));
        content.RowStyles.Add(new RowStyle(SizeType.Absolute, 250F));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var heading = new Label { Text = "任务中心", Dock = DockStyle.Fill, Font = new Font("Microsoft YaHei UI", 19F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, AutoSize = false, AutoEllipsis = false, Padding = new Padding(8, 0, 0, 0) };
        content.Controls.Add(heading, 0, 0);
        var tasks = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, CellBorderStyle = TableLayoutPanelCellBorderStyle.Single };
        tasks.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (var row = 0; row < 5; row++) tasks.RowStyles.Add(new RowStyle(SizeType.Absolute, 48F));
        tasks.Controls.Add(_historyTask, 0, 0);
        tasks.Controls.Add(_parseTask, 0, 1);
        tasks.Controls.Add(_indexTask, 0, 2);
        tasks.Controls.Add(_attachmentTask, 0, 3);
        tasks.Controls.Add(_ocrTask, 0, 4);
        content.Controls.Add(tasks, 0, 1);

        _progressText.Dock = DockStyle.Fill;
        _progressText.Margin = new Padding(4, 4, 4, 0);
        _progressText.AutoEllipsis = false;
        _progressText.LinkClicked += (_, _) =>
        {
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            start.ArgumentList.Add(_paths.Root);
            Process.Start(start);
        };
        _progressText.TextChanged += (_, _) =>
        {
            _progressText.Links.Clear();
            const string prefix = "邮件库位置：";
            if (_progressText.Text.StartsWith(prefix, StringComparison.Ordinal))
            {
                var lineEnd = _progressText.Text.IndexOfAny(['\r', '\n']);
                var length = (lineEnd < 0 ? _progressText.Text.Length : lineEnd) - prefix.Length;
                if (length > 0) _progressText.Links.Add(prefix.Length, length);
            }
        };
        content.Controls.Add(_progressText, 0, 2);

        var taskLabels = new[] { _historyTask, _parseTask, _indexTask, _attachmentTask, _ocrTask };
        var fittingContent = false;
        void FitMainContent()
        {
            if (IsDisposed || content.ClientSize.Width <= 0 || fittingContent) return;
            fittingContent = true;
            content.SuspendLayout();
            try
            {
            var innerWidth = Math.Max(220, content.ClientSize.Width - content.Padding.Horizontal - 6);
            static int TextHeight(Control control, int width, int padding, int minimum)
            {
                var measured = TextRenderer.MeasureText(control.Text, control.Font,
                    new Size(Math.Max(80, width), int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
                return Math.Max(minimum, measured.Height + padding);
            }

            content.RowStyles[0].Height = TextHeight(heading, innerWidth - heading.Padding.Horizontal, 12, 46);
            var taskHeight = tasks.RowCount + 3;
            for (var row = 0; row < taskLabels.Length; row++)
            {
                var height = TextHeight(taskLabels[row], innerWidth - taskLabels[row].Padding.Horizontal, 14, 42);
                tasks.RowStyles[row].Height = height;
                taskHeight += height;
            }
            content.RowStyles[1].Height = taskHeight + 6;

            _progressText.MaximumSize = new Size(Math.Max(120, innerWidth - _progressText.Margin.Horizontal), 0);
            var statusHeight = TextHeight(_progressText, _progressText.MaximumSize.Width, 8,
                TextRenderer.MeasureText("邮件库状态", _progressText.Font, Size.Empty,
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Height + 8);
            var statusRowHeight = statusHeight + _progressText.Margin.Vertical;
            content.RowStyles[2].SizeType = SizeType.Absolute;
            content.RowStyles[2].Height = statusRowHeight;
            var desiredHeight = menu.Height + content.Padding.Vertical +
                (int)Math.Ceiling(content.RowStyles[0].Height + content.RowStyles[1].Height + content.RowStyles[2].Height) +
                heading.Margin.Vertical + tasks.Margin.Vertical +
                2;
            var workArea = Screen.FromControl(this).WorkingArea;
            var nonClientHeight = Height - ClientSize.Height;
            var availableHeight = Math.Max(200, workArea.Height - nonClientHeight - 32);
            ClientSize = new Size(ClientSize.Width, Math.Min(desiredHeight, availableHeight));
            // Only exceptionally small screens need to scroll the content.
            content.AutoScroll = desiredHeight > availableHeight;
            }
            finally
            {
                content.ResumeLayout(true);
                fittingContent = false;
            }
        }

        content.SizeChanged += (_, _) => FitMainContent();
        heading.TextChanged += (_, _) => FitMainContent();
        foreach (var label in taskLabels) label.TextChanged += (_, _) => FitMainContent();
        _progressText.TextChanged += (_, _) => FitMainContent();
        content.HandleCreated += (_, _) => BeginInvoke(FitMainContent);
        DpiChanged += (_, _) => BeginInvoke(FitMainContent);

        Controls.Add(content);
        Controls.Add(menu);
        MainMenuStrip = menu;

        var trayMenu = new ContextMenuStrip();
        var openHome = new ToolStripMenuItem("打开 Workmate");
        var showWindow = new ToolStripMenuItem("打开任务中心");
        var exitProgram = new ToolStripMenuItem("退出");
        openHome.Click += (_, _) => OpenHome();
        showWindow.Click += (_, _) => RestoreFromTray();
        exitProgram.Click += (_, _) => RequestExit();
        trayMenu.Items.AddRange([openHome, showWindow, exitProgram]);
        _trayIcon = new NotifyIcon
        {
            Icon = AppIcon.Create(16),
            Text = "Workmate（后台运行中）",
            ContextMenuStrip = trayMenu,
            Visible = true,
        };
        _trayIcon.DoubleClick += (_, _) => OpenHome();
        _scheduler.Notification += HandleMailSyncNotification;
        FormClosing += HandleFormClosing;
        Shown += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(startupWarning))
                MessageBox.Show(this, startupWarning, "本地网站暂不可用", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else
            {
                Hide();
                OpenHome(firstRun ? "/settings" : "/");
            }
            await RefreshDashboardAsync();
        };
        _dashboardTimer.Tick += async (_, _) => await RefreshDashboardAsync();
        _dashboardTimer.Start();
        FormClosed += (_, _) =>
        {
            _scheduler.Notification -= HandleMailSyncNotification;
            _dashboardTimer.Stop();
            _dashboardTimer.Dispose();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            trayMenu.Dispose();
        };
    }

    private static Label CreateTaskStatusLabel() => new()
    {
        AutoSize = false,
        Dock = DockStyle.Fill,
        Padding = new Padding(16, 0, 12, 0),
        TextAlign = ContentAlignment.MiddleLeft,
        Font = new Font("Microsoft YaHei UI", 11F),
        Text = "正在读取任务状态……",
        AutoEllipsis = false
    };

    private void HandleFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_allowExit) return;
        if (e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing)
        {
            ShutdownWatchdog.Arm();
            return;
        }
        e.Cancel = true;
        HideToTray();
    }

    private void HideToTray()
    {
        Hide();
        ShowInTaskbar = false;
        if (_trayHintShown) return;
        _trayHintShown = true;
        _trayIcon.ShowBalloonTip(3000, "Workmate 仍在运行", "Workmate 后台服务会继续运行。", ToolTipIcon.Info);
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        _requestResponsiveLayout();
        _ = RefreshDashboardAsync();
    }

    internal void OpenHomeFromExternalLaunch()
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke((Action)OpenHomeFromExternalLaunch); }
            catch (InvalidOperationException) { }
            return;
        }
        OpenHome();
    }

    private void RequestExit()
    {
        if (_exitRequestInProgress) return;
        _exitRequestInProgress = true;
        try
        {
            if (_imports.Status.Running)
            {
                if (MessageBox.Show(this, "退出会取消当前邮件导入。继续退出？", "Workmate",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }
            ExitApplication();
        }
        finally
        {
            _exitRequestInProgress = false;
        }
    }

    private void ExitApplication()
    {
        ShutdownWatchdog.Arm();
        _allowExit = true;
        _trayIcon.Visible = false;
        Application.Exit();
    }

    private void HandleMailSyncNotification(object? sender, MailSyncNotificationEventArgs e)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => HandleMailSyncNotification(sender, e));
            return;
        }

        _progressText.Text = e.Message;
        _trayIcon.ShowBalloonTip(8000, e.Title, e.Message, ToolTipIcon.Warning);
    }

    private void OpenHome(string route = "/")
    {
        try { Process.Start(new ProcessStartInfo(LocalEndpoints.BaseUrl + route) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception)
        {
            MessageBox.Show("无法打开默认浏览器，请手动打开 " + LocalEndpoints.BaseUrl + route + "。", "Workmate");
        }
    }

    private async Task RefreshDashboardAsync()
    {
        if (IsDisposed || !Visible || WindowState == FormWindowState.Minimized ||
            Interlocked.Exchange(ref _dashboardRefreshActive, 1) != 0) return;
        try
        {
            var status = await Task.Run(_store.GetDashboardStatusAsync);
            static string DisplayTime(long value) => DateTimeOffset.FromUnixTimeMilliseconds(value)
                .ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss");
            var latestEmail = status.LatestEmailAtMs is long emailAt ? DisplayTime(emailAt) : "暂无邮件";
            var updateLine = status.LastSuccessfulSyncAtMs is long syncAt
                ? $"上次成功同步 {DisplayTime(syncAt)}（最新邮件时间 {latestEmail}）"
                : $"尚无成功同步记录（最新邮件时间 {latestEmail}）";
            var backgroundState = WindowsSessionState.CanRunHeavyWork
                ? (FullSpeedOptions.Current.Enabled ? "全速处理中" : "正在处理")
                : "电脑空闲时处理";
            var processing = ProcessingSettings.Load(_paths);
            var import = _imports.Status;
            _historyTask.Text = import.Running ? "历史邮件导入　" + import.Message : $"历史邮件导入　已入库 {status.EmailCount:N0} 封";
            _parseTask.Text = $"邮件内容解析　{status.ParsedEmailCount:N0} / {status.EmailCount:N0} 封　{(status.ParsedEmailCount >= status.EmailCount ? "已完成" : "处理中")}";
            _indexTask.Text = $"邮件搜索索引　{status.IndexedEmailCount:N0} / {status.EmailCount:N0} 封　{(status.IndexedEmailCount >= status.EmailCount ? "已完成" : backgroundState)}";
            _attachmentTask.Text = $"附件文字解析　{status.IndexedAttachmentCount:N0} / {status.AttachmentFileCount:N0} 个　等待 {status.WaitingAttachmentCount:N0}　失败 {status.FailedAttachmentCount:N0}　{ProcessingSettings.Describe(processing.AttachmentMode, _paths, false)}";
            _ocrTask.Text = $"OCR识别　{status.OcrCompletedCount:N0} / {status.OcrTotalCount:N0} 个附件　等待 {status.OcrWaitingCount:N0}　失败 {status.OcrFailedCount:N0}　{ProcessingSettings.Describe(processing.OcrMode, _paths, true)}";
            if (processing.OcrMode == "local" && status.LocalOcrPagesTotal > 0)
                _ocrTask.Text += $"　单页 {status.LocalOcrPagesCompleted:N0}/{status.LocalOcrPagesTotal:N0}　失败 {status.LocalOcrPagesFailed:N0} 页";
            _progressText.Text = $"邮件库位置：{_paths.Root}\r\n{updateLine}";
        }
        catch (Exception ex)
        {
            _progressText.Text = "暂时无法读取邮件库统计信息：" + ex.Message;
        }
        finally { Volatile.Write(ref _dashboardRefreshActive, 0); }
    }
}

internal static class ViewerHtml
{
    public const string Page = """
<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Workmate 邮件阅读器</title><style>
*{box-sizing:border-box}html,body{height:100%}body{margin:0;font:14px Segoe UI,Microsoft YaHei,sans-serif;color:#182230;display:flex;flex-direction:column}.search-header{padding:10px 14px;border-bottom:1px solid #d9e0e8;background:#fbfcfe}.search-title{font-size:17px;font-weight:700;margin-bottom:8px}.search-grid{display:flex;flex-direction:column;gap:7px}.search-row{display:grid;gap:7px 12px;align-items:center}.search-primary{grid-template-columns:repeat(4,minmax(160px,1fr))}.search-secondary{grid-template-columns:repeat(3,minmax(160px,1fr)) max-content max-content}.search-field{display:grid;grid-template-columns:max-content minmax(80px,1fr);align-items:center;gap:6px;white-space:nowrap}.search-field input{width:100%;min-width:0;padding:6px 7px;border:1px solid #b8c4d1;border-radius:5px}.date-field{grid-template-columns:max-content 125px max-content 125px}.date-field input{width:125px}.search-button{padding:7px 24px;min-width:90px}main{display:grid;grid-template-columns:12% 24% minmax(0,64%);flex:1;min-height:0}#folders{overflow:auto;border-right:1px solid #d9e0e8;padding:10px 6px;background:#f8fafc}#listPane{display:flex;flex-direction:column;min-width:0;min-height:0;border-right:1px solid #d9e0e8}#list{flex:1;min-height:0;overflow:auto}.pager{flex:0 0 auto;display:flex;align-items:center;justify-content:center;gap:5px;flex-wrap:wrap;padding:8px 5px;border-top:1px solid #d9e0e8;background:#f8fafc}.pager button{min-width:29px;height:29px;border:1px solid #b8c4d1;border-radius:4px;background:white;cursor:pointer}.pager button.active{background:#075fac;color:white;border-color:#075fac}.pager button:disabled{opacity:.45;cursor:default}.pager-info{font-size:12px;color:#56687a;margin-left:5px}.folder-title{font-weight:600;padding:7px 9px;color:#4b5c6d}.folder-row{display:flex;width:100%;box-sizing:border-box;align-items:center;gap:4px;border:0;background:transparent;text-align:left;padding:7px 7px;border-radius:5px;color:#26384a;cursor:pointer;white-space:nowrap}.folder-row:hover,.folder-row.active{background:#e3efff;color:#0757a6}.folder-name{overflow:hidden;text-overflow:ellipsis}.folder-count{margin-left:auto;color:#75879a;font-size:11px}.item{padding:13px 16px;border-bottom:1px solid #edf1f5;cursor:pointer}.item:hover,.item.active{background:#eaf3ff}.subject{font-weight:600}.sender{color:#34495e;margin-top:5px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}.meta{font-size:12px;color:#68788a;margin-top:5px}.summary{color:#556575;margin-top:7px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}article{overflow:hidden;padding:0;display:flex;flex-direction:column}.mail-head{padding:20px 24px 14px;border-bottom:1px solid #e4e9ef}.mail-head h1{font-size:20px;margin:0 0 10px}.envelope{display:grid;grid-template-columns:max-content minmax(0,1fr);gap:5px 10px;font-size:13px;color:#526273}.envelope-label{font-weight:600;color:#34495e}.attachment-links{display:inline-flex;gap:10px;flex-wrap:wrap}.attachment-entry{display:inline-flex;gap:5px;align-items:center}.attachment-links a{color:#075fac;text-decoration:none;cursor:pointer}.attachment-links a:hover{text-decoration:underline}.attachment-links .download-link{font-size:12px;color:#66788a}.mail-content{flex:1;min-height:0}.text-body{height:100%;box-sizing:border-box;overflow:auto;padding:24px;line-height:1.65;white-space:pre-wrap}.mail-frame{display:block;width:100%;height:100%;border:0;background:#fff}@media(max-width:1250px){.search-primary{grid-template-columns:repeat(2,minmax(180px,1fr))}.search-secondary{grid-template-columns:repeat(2,minmax(180px,1fr))}.date-field{grid-template-columns:max-content 125px max-content 125px}.search-button{justify-self:start}}@media(max-width:800px){.search-primary,.search-secondary{grid-template-columns:1fr}.date-field{grid-template-columns:max-content minmax(105px,1fr) max-content minmax(105px,1fr)}.date-field input{width:100%}main{grid-template-columns:1fr;grid-template-rows:24vh 34vh minmax(0,1fr)}#folders,#listPane{border-right:0;border-bottom:1px solid #d9e0e8}}
</style></head><body><header class="search-header"><div class="search-title">Workmate 邮件阅读器</div><form id="searchForm" class="search-grid"><div class="search-row search-primary"><label class="search-field"><span>发件人</span><input id="from"></label><label class="search-field"><span>收件人</span><input id="to"></label><label class="search-field"><span>抄送</span><input id="cc"></label><label class="search-field"><span>主题</span><input id="subject"></label></div><div class="search-row search-secondary"><label class="search-field"><span>正文</span><input id="body"></label><label class="search-field"><span>附件名</span><input id="attachmentName"></label><label class="search-field"><span>附件内容</span><input id="attachmentBody"></label><label class="search-field date-field"><span>邮件时间</span><input type="date" id="since"><span>至</span><input type="date" id="before"></label><button class="search-button" type="submit">搜索</button></div></form></header><main><nav id="folders"><div class="folder-title">邮箱目录</div></nav><section id="listPane"><div id="list"></div><nav id="pager" class="pager" hidden></nav></section><article id="detail"><p>正在加载邮件…</p></article></main><script>
let items=[],renderVersion=0,currentFolder='';const esc=s=>String(s??'').replace(/[&<>'"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;',"'":'&#39;','"':'&quot;'}[c]));const date=x=>new Date(Number(x)).toLocaleString('zh-CN',{timeZone:'Asia/Shanghai',hour12:false});
const size=x=>{x=Number(x)||0;if(!x)return '未知';let u=['B','KB','MB','GB'],i=0;while(x>=1024&&i<u.length-1){x/=1024;i++}return (i?x.toFixed(x>=10?1:2):x.toFixed(0))+' '+u[i]};
function setActiveFolder(button){document.querySelectorAll('.folder-row').forEach(x=>x.classList.toggle('active',x===button))}
function addFolderButton(parent,label,path,count,depth){let b=document.createElement('button');b.className='folder-row';b.style.paddingLeft=(7+depth*13)+'px';let name=document.createElement('span');name.className='folder-name';name.textContent=label;let badge=document.createElement('span');badge.className='folder-count';badge.textContent=count||'';b.append(name,badge);b.onclick=()=>{currentFolder=path;setActiveFolder(b);load(path?'/api/emails?folder='+encodeURIComponent(path):'/api/emails')};parent.appendChild(b);return b}
async function loadFolders(){let r=await fetch('/api/folders');if(!r.ok)return;let rows=await r.json(),host=document.getElementById('folders'),tree={children:new Map(),count:0,path:''};let title=host.querySelector('.folder-title');host.replaceChildren(title);for(let row of rows){let node=tree,parts=String(row.path||'根目录').split('/').filter(Boolean),path=[];for(let part of parts){path.push(part);if(!node.children.has(part))node.children.set(part,{children:new Map(),count:0,path:path.join('/')});node=node.children.get(part)}node.count+=Number(row.messageCount)||0}function total(n){for(let child of n.children.values())n.count+=total(child);return n.count}total(tree);let all=addFolderButton(host,'全部邮件','',Number(r.headers.get('X-Workmate-Received-Count')),0);all.classList.add('active');function render(n,depth){for(let [name,child] of n.children){addFolderButton(host,name,child.path,child.count,depth);render(child,depth+1)}}render(tree,0)}
function pageUrl(url,page){let u=new URL(url,location.origin);u.searchParams.set('page',page);return u.pathname+u.search}
function renderPager(data,url){let host=document.getElementById('pager');if(!data||data.totalPages<=1){host.hidden=true;host.replaceChildren();return}host.hidden=false;host.replaceChildren();let add=(text,page,disabled=false,active=false)=>{let b=document.createElement('button');b.textContent=text;b.disabled=disabled;b.classList.toggle('active',active);if(!disabled)b.onclick=()=>load(pageUrl(url,page));host.appendChild(b)};add('‹',data.page-1,data.page<=1);let first=Math.max(1,data.page-3),last=Math.min(data.totalPages,first+6);first=Math.max(1,last-6);if(first>1){add('1',1);if(first>2)host.append('…')}for(let p=first;p<=last;p++)add(String(p),p,false,p===data.page);if(last<data.totalPages){if(last<data.totalPages-1)host.append('…');add(String(data.totalPages),data.totalPages)}add('›',data.page+1,data.page>=data.totalPages);let info=document.createElement('span');info.className='pager-info';info.textContent=`第 ${data.page}/${data.totalPages} 页，共 ${Number(data.total).toLocaleString()} 封`;host.appendChild(info)}
async function load(url='/api/emails'+location.search){let r=await fetch(url);if(!r.ok){detail.innerHTML='<p>无法读取邮件。请从桌面程序或Agent生成的链接打开。</p>';return}let data=await r.json();items=Array.isArray(data)?data:data.items;renderPager(Array.isArray(data)?null:data,url);list.scrollTop=0;list.innerHTML=items.map((m,i)=>`<div class="item ${i?'':'active'}" onclick="show(${i})"><div class="subject">${esc('['+m.id+'] '+m.subject)}</div><div class="sender">${esc(m.fromName||m.fromAddress||'未知发件人')}</div><div class="meta">${date(m.receivedAtMs)} · 附件 ${m.attachmentCount}</div><div class="summary">${esc((m.bodyClean||m.bodyText||'').slice(0,140))}</div></div>`).join('');if(items.length){const route=new URL(url,location.origin);const requested=route.searchParams.get('ids')?.split(',')??[];show(0,route.pathname==='/api/emails'&&requested.some(id=>id.trim()===String(items[0].id)))}else detail.innerHTML='<p>没有符合条件的邮件。</p>'}
function rewriteInlineImages(html,attachments,m){let url=a=>`/api/emails/${m.id}/attachments/${a.fileId}/content`,map=new Map(attachments.filter(a=>a.contentId).map(a=>[String(a.contentId).replace(/^<|>$/g,'').toLowerCase(),url(a)])),byName=new Map(attachments.map(a=>[String(a.originalFilename||'').toLowerCase(),url(a)]));let doc=new DOMParser().parseFromString(html,'text/html');doc.querySelectorAll('img[src]').forEach(img=>{let src=img.getAttribute('src')||'';if(!src.toLowerCase().startsWith('cid:'))return;let key=src.slice(4);try{key=decodeURIComponent(key)}catch{}key=key.replace(/^<|>$/g,'').toLowerCase();let resolved=map.get(key)||byName.get(key)||byName.get(key.split('@')[0]);if(resolved)img.setAttribute('src',resolved);else{img.removeAttribute('src');img.setAttribute('alt',img.getAttribute('alt')||'图片无法显示')}});return doc.body.innerHTML}
const readChannel = typeof BroadcastChannel === 'function' ? new BroadcastChannel('workmate-mail-read') : null;
async function markOpenedMail(id,version){
  let error;
  try {
    const response=await fetch('/api/workspace/mail/'+id+'/seen',{method:'POST',headers:{'X-Workmate':'1'}});
    if(response.ok){
      readChannel?.postMessage([id]);
      return;
    }
    if(version!==renderVersion)return;
    const problem=await response.json().catch(()=>null);
    error=problem?.error;
  } catch {}
  if(version!==renderVersion)return;
  const notice=document.createElement('p');
  notice.setAttribute('role','status');
  notice.className='text-body';
  notice.textContent=error||'暂时无法标记为已读，请重新打开邮件。';
  detail.prepend(notice);
}
async function show(i,markRead=true){let version=++renderVersion;document.querySelectorAll('.item').forEach((x,n)=>x.classList.toggle('active',n===i));let summary=items[i];detail.innerHTML='<p class="text-body">正在读取邮件正文…</p>';let m=summary;let loaded=false;try{let r=await fetch(`/api/emails/${summary.id}`);if(r.ok){m=await r.json();loaded=true}}catch{}if(version!==renderVersion)return;let from=[m.fromName,m.fromAddress?'<'+m.fromAddress+'>':''].filter(Boolean).join(' ');detail.innerHTML=`<div class="mail-head"><h1>${esc(m.subject)}</h1><div class="envelope"><span class="envelope-label">发件人</span><span>${esc(from||'未知')}</span><span class="envelope-label">收件人</span><span>${esc(m.toRecipients||'—')}</span><span class="envelope-label">抄送</span><span>${esc(m.ccRecipients||'—')}</span><span class="envelope-label">密送</span><span>${esc(m.bccRecipients||'—')}</span><span class="envelope-label">发件时间</span><span>${date(m.sentAtMs)}</span><span class="envelope-label">邮件大小</span><span>${size(m.emailSizeBytes)}</span>${m.attachmentCount>0?`<span class="envelope-label">附件</span><span id="attachments">${m.attachmentCount}</span>`:''}</div></div><div id="messageBody" class="mail-content"></div>`;let attachments=[];try{let response=await fetch('/api/emails/'+m.id+'/attachments');if(response.ok)attachments=await response.json()}catch{}if(version!==renderVersion)return;let regular=attachments.filter(a=>!a.isInline),attachmentHost=document.getElementById('attachments');if(attachmentHost&&regular.length){let links=document.createElement('span');links.className='attachment-links';for(let a of regular){let entry=document.createElement('span');entry.className='attachment-entry';entry.dataset.fileId=String(a.fileId);const link=document.createElement('a'),name=String(a.originalFilename||'附件');const filename=/\.[^./\\]+$/.test(name)?name:name+(a.storageExtension||'');const base='/api/emails/'+m.id+'/attachments/'+a.fileId;link.href='#';link.textContent=filename;link.title='在资源管理器中定位文件';link.onclick=async e=>{e.preventDefault();try{const response=await fetch(base+'/reveal',{method:'POST',headers:{'X-Workmate':'1'}});if(!response.ok)throw new Error()}catch{alert('无法在资源管理器中定位该附件。')}};const download=document.createElement('a');download.className='download-link';download.textContent='下载';download.href=base+'/content?download=true';download.download=filename;entry.append(link,' ',download);links.appendChild(entry)}attachmentHost.append('　',links);let params=new URLSearchParams(location.search),requested=params.get('attachment');if(requested&&params.get('ids')===String(m.id)){let target=Array.from(links.children).find(entry=>entry.dataset.fileId===requested);if(target){target.style.outline='2px solid #2563eb';target.style.outlineOffset='2px';target.scrollIntoView({block:'nearest'});target.querySelector('a').focus({preventScroll:true})}}}let host=document.getElementById('messageBody');if(m.bodyHtmlSanitized){let frame=document.createElement('iframe');frame.className='mail-frame';frame.setAttribute('sandbox','allow-same-origin');frame.referrerPolicy='no-referrer';let policy=`<meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src 'self' data:; style-src 'unsafe-inline'; font-src data:; base-uri 'none'; form-action 'none'">`;frame.srcdoc='<!doctype html><html><head>'+policy+'<style>body{font:14px Segoe UI,Microsoft YaHei,sans-serif;line-height:1.6;color:#182230;padding:18px;overflow-wrap:anywhere}img{max-width:100%;height:auto}table{max-width:100%}</style></head><body>'+rewriteInlineImages(m.bodyHtmlSanitized,attachments,m)+'</body></html>';host.appendChild(frame)}else{let body=document.createElement('div');body.className='text-body';body.textContent=m.bodyText||m.bodyClean||'';host.appendChild(body)}if(markRead&&loaded)void markOpenedMail(m.id,version)}
const filters=document.querySelector('.wa-mail-filters');
function search(){
  if(!filters){currentFolder='';document.querySelectorAll('.folder-row').forEach((x,i)=>x.classList.toggle('active',i===0))}
  const p=new URLSearchParams();
  for(const id of ['subject','from','to','cc','body','attachmentName','attachmentBody']){
    const value=document.getElementById(id).value.trim();
    if(value)p.set(id,value);
  }
  const filter=filters?.querySelector('[aria-pressed=true]')?.dataset.filter;
  if(filter)p.set('filter',filter);
  if(currentFolder)p.set('folder',currentFolder);
  const since=document.getElementById('since').value,before=document.getElementById('before').value;
  if(since)p.set('sinceMs',String(new Date(since+'T00:00:00+08:00').getTime()));
  if(before)p.set('beforeMs',String(new Date(before+'T00:00:00+08:00').getTime()+86400000));
  load('/api/search-advanced?'+p.toString());
}
const resetFilter=()=>filters?.querySelectorAll('button').forEach((button,i)=>button.setAttribute('aria-pressed',String(i===0)));
filters?.addEventListener('click',e=>{
  const button=e.target.closest('button[data-filter]');
  if(!button)return;
  filters.querySelectorAll('button').forEach(item=>item.setAttribute('aria-pressed',String(item===button)));
  currentFolder='';
  document.querySelectorAll('.folder-row').forEach((item,i)=>item.classList.toggle('active',i===0));
  if(!button.dataset.filter&&!Array.from(document.querySelectorAll('#searchForm input')).some(input=>input.value))load('/api/emails');
  else search();
});
document.getElementById('folders').addEventListener('click',e=>{if(e.target.closest('.folder-row'))resetFilter()},true);
document.getElementById('searchForm').addEventListener('submit',e=>{e.preventDefault();search()});loadFolders();load();
</script></body></html>
""";
}
