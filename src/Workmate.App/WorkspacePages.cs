using System.Net;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using Workmate.Cloud;
using Workmate.Plugin.Abstractions;
using MailKit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Routing;
using Workmate.Plugin.WorkBuddy;

namespace Workmate;

internal sealed record WorkspaceServices(ImapScheduler Mail, ImapWorkmateSync? Sync,
    AttachmentConversionScheduler MarkItDown, OcrScheduler Ocr, AgentIntegrationModule Agent,
    WorkBuddyModule? WorkBuddy = null, WorkspaceImports? Imports = null, bool FixedDataRoot = false,
    RuntimePackageInstaller? Packages = null);

internal static class WorkspacePages
{
    private const string DocumentationPrefix = "WorkspaceDocs/";
    private static readonly Lazy<string> Page = new(() => Resource("Workmate.Workspace.html"));
    private static readonly Lazy<string> Styles = new(() => Resource("Workmate.WorkspaceNav.css"));
    private static readonly Lazy<string> WorkBuddyPage = new(() => Resource("Workmate.WorkBuddy.html"));
    private const string WorkBuddyPath = "/workbuddy";
    private static readonly (string Path, string Name, string Icon)[] Navigation =
    [
        ("/", "首页", "M3 10l9-7 9 7v10H3z M9 20v-6h6v6"),
        ("/my-mail", "我的邮件", "M3 5h18v14H3z M3 6l9 7 9-7"),
        ("/agent-policy", "Agent 提示词", "M5 3h10l4 4v14H5z M14 3v5h5 M8 12h8 M8 16h8"),
        ("/ai-tasks", "AI 工作清单", "M8 5H5v16h14V5h-3 M8 3h8v5H8z M8 14l2 2 5-5"),
        (WorkBuddyPath, "WorkBuddy 任务", "M4 5h16v11H9l-5 4z M8 9h8 M8 12h6"),
        ("/settings", "系统设置", "M12 3v3 M12 18v3 M3 12h3 M18 12h3 M6 6l2 2 M16 16l2 2 M18 6l-2 2 M8 16l-2 2 M18 12a6 6 0 1 1-12 0 6 6 0 0 1 12 0z M14 12a2 2 0 1 1-4 0 2 2 0 0 1 4 0z"),
        ("/mcp-docs", "MCP 与文档", "M3 4h7l2 2 2-2h7v15h-7l-2 2-2-2H3z M12 6v15"),
        ("/skill-market", "SKILL市场", "M3 9h18l-2-5H5z M4 9v11h16V9 M9 20v-6h6v6"),
        ("/help", "帮助", "M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0z M9 9a3 3 0 1 1 4 3c-1 .5-1 1-1 2 M12 17h.01")
    ];
    private static readonly (string Path, string Name)[] Settings =
    [
        ("/settings/plugins", "插件下载"),
        ("/settings/ocr", "OCR 设置"), ("/settings/markitdown", "MarkItDown 设置"),
        ("/settings/sync", "同步设置"), ("/settings/mail", "邮箱设置"), ("/settings/import", "历史邮件导入")
    ];
    private static readonly string[] ConnectorTargets = ["Workbuddy", "DoubaoWork", "QwenOffice", "DeepSeekHarness", "Codex", "OpenAiAgent"];
    private static readonly System.Reflection.Assembly Assembly = typeof(WorkspacePages).Assembly;
    private static readonly HttpClient Loopback = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(10) };

    private static string Resource(string name)
    {
        using var stream = Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException("缺少工作助手资源。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static IResult WithNavigation(string html, string path)
    {
        var settings = path == "/settings" || path.StartsWith("/settings/", StringComparison.Ordinal);
        var links = string.Concat(Navigation.Select(item =>
        {
            var active = path == item.Path || item.Path == "/settings" && settings;
            var href = item.Path == "/settings" ? Settings[0].Path : item.Path;
            var selected = active ? " aria-current=\"page\"" : "";
            return $"""
                <a class="wa-nav-link" href="{href}" title="{item.Name}" aria-label="{item.Name}"{selected}>
                  <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="{item.Icon}"/></svg>
                </a>
                """;
        }));
        var sub = settings ? "<nav class=\"wa-settings-nav\" aria-label=\"系统设置\">" +
            string.Concat(Settings.Append(("/settings", "通用设置")).Select(item =>
                $"<a href=\"{item.Item1}\"{(path == item.Item1 ? " aria-current=\"page\"" : "")}>{item.Item2}</a>")) + "</nav>" : "";
        const string body = "<body>";
        var index = html.IndexOf(body, StringComparison.OrdinalIgnoreCase);
        if (index < 0) throw new InvalidOperationException("工作助手页面缺少 body。");
        html = html.Remove(index, body.Length).Insert(index,
            $"<body class=\"wa-layout{(settings ? " wa-with-settings" : "")}\"><nav class=\"wa-nav\" aria-label=\"工作助手导航\">{links}</nav>{sub}");
        var headEnd = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (headEnd < 0) throw new InvalidOperationException("工作助手页面缺少 head。");
        return Results.Content(html.Insert(headEnd, "<style>" + Styles.Value + "</style>"), "text/html; charset=utf-8");
    }

    internal static void Map(WebApplication app, LocalPaths paths, MailStore store, SecretStore secrets,
        ProtectedProfileStore profiles, WorkspaceServices? services)
    {
        app.MapGet("/my-mail", (HttpContext ctx) =>
        {
            ProtectPage(ctx);
            var html = ViewerHtml.Page.Replace("<title>Workmate 邮件阅读器</title>", "<title>我的邮件 · Workmate</title>")
                .Replace("<div class=\"search-title\">Workmate 邮件阅读器</div>", """
                    <div class="search-title">我的邮件</div>
                    <div class="wa-mail-filters" aria-label="邮件筛选">
                      <button type="button" data-filter="" aria-pressed="true">全部</button><button type="button" data-filter="inbox">收件</button>
                      <button type="button" data-filter="sent">已发送</button><button type="button" data-filter="saved">收藏</button>
                      <button type="button" data-filter="processed">已处理</button>
                    </div>
                    """);
            return WithNavigation(html, "/my-mail");
        });
        foreach (var (path, name) in Navigation.Skip(2).Where(item => item.Path is not ("/ai-tasks" or WorkBuddyPath)).Select(item => (item.Path, item.Name)).Concat(Settings))
        {
            app.MapGet(path, (HttpContext ctx) =>
            {
                ProtectPage(ctx);
                var html = Page.Value.Replace("{{TITLE}}", HtmlEncoder.Default.Encode(name))
                    .Replace("{{ROUTE}}", path);
                return WithNavigation(html, path);
            });
        }

        var api = app.MapGroup("/api/workspace");
        api.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var host = http.Request.Host.Host.Trim('[', ']');
            var source = http.Request.Headers.Origin.ToString();
            if (!(host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address)) ||
                http.Request.Headers["X-Workmate"] != "1" ||
                (http.Request.Headers.TryGetValue("Sec-Fetch-Site", out var site) && site != "same-origin") ||
                (source.Length > 0 && !string.Equals(source, http.Request.Scheme + "://" + http.Request.Host,
                    StringComparison.OrdinalIgnoreCase)))
                return Results.StatusCode(403);
            http.Response.Headers.CacheControl = "no-store";
            try { return await next(ctx); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapGet(WorkBuddyPath, (HttpContext ctx) =>
        {
            ProtectPage(ctx);
            return WithNavigation(WorkBuddyPage.Value, WorkBuddyPath);
        });
        MapWorkBuddy(api.MapGroup(WorkBuddyPath), services?.WorkBuddy);

        api.MapPost("/mail/{emailId:long}/seen", async (long emailId, MailReadWorker reader, CancellationToken token) =>
        {
            await reader.MarkAsync([emailId], token);
            return Results.NoContent();
        });

        api.MapGet("/policy", (CancellationToken token) => store.ReadWorkspacePolicyAsync(token));
        api.MapPut("/policy", async (PolicyChange change, CancellationToken token) =>
        {
            if (!await store.SaveMailAgentPolicyAsync(change.Version, change.Supplement ?? "", change.Consumer, change.RestoreVersion, token))
                return Results.Conflict(new { error = "提示词已在另一处更新，请刷新后再提交。" });
            return Results.Ok(await store.ReadWorkspacePolicyAsync(token));
        });

        var storageGate = new object();
        object Storage() => new
        {
            active = paths.Root,
            next = services?.FixedDataRoot == true ? paths.Root : LauncherSettingsStore.Load()?.StorageRoot ?? paths.Root,
            editable = services is { FixedDataRoot: false }
        };
        api.MapGet("/storage", () => Results.Ok(Storage()));
        api.MapPut("/storage", (StorageChange change) =>
        {
            if (services is not { FixedDataRoot: false })
                throw new InvalidOperationException("当前实例的数据目录由启动参数指定。");
            lock (storageGate)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(change.Root) || !Path.IsPathFullyQualified(change.Root) ||
                        change.Root.StartsWith(@"\\", StringComparison.Ordinal) || change.Root.Contains('/'))
                        throw new ArgumentException("请输入本机磁盘上的完整目录，例如 D:\\Workmate。");
                    var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(change.Root));
                    if (root == Path.GetPathRoot(root)) throw new ArgumentException("请选择磁盘内的专用目录。");
                    Directory.CreateDirectory(root);
                    var probe = Path.Combine(root, ".write-test-" + Guid.NewGuid().ToString("N"));
                    using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
                    LauncherSettingsStore.Save(root);
                    return Results.Ok(Storage());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    throw new ArgumentException("无法写入该数据目录，请检查路径和权限。", ex);
                }
            }
        });
        WorkspaceImports Imports() => services?.Imports ?? throw new InvalidOperationException("导入服务未启动。");
        api.MapGet("/imports/sources", async (bool? refresh, string? foxmailRoot) => Results.Ok(await Imports().SourcesAsync(refresh == true, foxmailRoot)));
        api.MapGet("/imports", () => Results.Ok(Imports().Status));
        api.MapPost("/imports", (WorkspaceImportRequest request) =>
        {
            Imports().Start(request);
            return Results.Accepted();
        });
        api.MapPost("/imports/cancel", () =>
        {
            Imports().Cancel();
            return Results.Accepted();
        });
        api.MapPost("/queue/retry", async () =>
        {
            if (services?.Imports?.Status.Running == true)
                throw new InvalidOperationException("请等待当前历史邮件导入结束。");
            return Results.Ok(await store.ResetFailedAttachmentTextConversionsAsync());
        });

        var processingGate = new object();
        api.MapGet("/plugins", () => services?.Packages is { } packages
            ? Results.Ok(packages.ReadPackages()) : Results.StatusCode(503));
        api.MapPost("/plugins/{component}", (string component) =>
        {
            if (services?.Packages is not { } packages) return Results.StatusCode(503);
            packages.RequestInstall(component);
            return Results.Accepted();
        });
        api.MapGet("/processing", () => Processing(paths));
        api.MapPut("/processing", (ProcessingChange change) =>
        {
            if (change.Mode is not null && change.Mode is not ("local" or "disabled") ||
                change.Speed is not null && change.Speed is not ("idle" or "half" or "full") ||
                change.OcrLanguage is not null && change.OcrLanguage is not ("ch" or "en") ||
                change.OcrTimeoutSeconds is < 30 or > 180 || change.Kind is not ("ocr" or "markitdown" or "general"))
                throw new ArgumentException("附件处理设置无效。");
            if (change.OcrLanguage == "en" && !ProcessingSettings.HasEnglishOcrModel(paths))
                throw new ArgumentException("本机尚未安装英文 OCR 模型。");
            lock (processingGate)
            {
                var current = ProcessingSettings.Load(paths);
                (current with
                {
                    LocalSpeed = change.Kind == "general" ? change.Speed ?? current.LocalSpeed : current.LocalSpeed,
                    OcrMode = change.Kind == "ocr" ? change.Mode ?? current.OcrMode : current.OcrMode,
                    AttachmentMode = change.Kind == "markitdown" ? change.Mode ?? current.AttachmentMode : current.AttachmentMode,
                    OcrLanguage = change.Kind == "ocr" ? change.OcrLanguage ?? current.OcrLanguage : current.OcrLanguage,
                    OcrTimeoutSeconds = change.Kind == "ocr" ? change.OcrTimeoutSeconds ?? current.OcrTimeoutSeconds : current.OcrTimeoutSeconds
                }).Save(paths);
            }
            services?.MarkItDown.RequestCheck();
            services?.Ocr.RequestCheck();
            return Processing(paths);
        });
        api.MapGet("/queue/{kind}", async (string kind, CancellationToken token) =>
        {
            if (kind is not ("ocr" or "markitdown")) return Results.BadRequest();
            var rows = await store.ReadAttachmentProcessingAsync(ProcessingSettings.Load(paths), token);
            return Results.Ok(rows.Where(row => row.Kind == kind).Select(row => new
            {
                row.EmailId, row.FileId, row.Name, row.Pages, row.DonePages,
                status = AttachmentProcessingStatus.Describe(row, AttachmentProcessingActivity.Get(row.FileId, row.Kind))
            }));
        });

        api.MapGet("/sync", async (CancellationToken token) =>
        {
            var profile = profiles.Load();
            var settings = services?.Sync?.Settings.Load();
            var cloudRegion = CloudRegion.Resolve(settings?.CloudRegion);
            var state = settings is null ? null : await store.ReadWorkmateStateAsync(settings.Scope, token);
            var appliedAt = settings is null ? null : await store.PeerAppliedAtAsync(settings.Scope, token);
            return Results.Ok(new
            {
                supported = profile?.ServerType == "IMAP", profile?.EmailAddress, mode = settings?.SyncMode ?? "off",
                atRoot = settings?.AtRoot ?? false, consumer = WorkmateEnrollment.ResolveConsumer(settings?.Consumer),
                folder = state?.Folder, device = settings?.Device, client = Environment.MachineName,
                cloudRegion,
                cloudVerification = services?.Sync?.CloudVerificationState(profile?.EmailAddress, cloudRegion) ?? "unverified",
                cloudVerifications = new
                {
                    cn = services?.Sync?.CloudVerificationState(profile?.EmailAddress, CloudRegion.China) ?? "unverified",
                    us = services?.Sync?.CloudVerificationState(profile?.EmailAddress, CloudRegion.UnitedStates) ?? "unverified"
                },
                checkedAt = services?.Sync?.LastCheckedAt, appliedAt = appliedAt ?? state?.ProjectionAppliedAt,
                status = services?.Sync?.Status
            });
        });
        api.MapPut("/sync", async (SyncChange change, CancellationToken token) =>
        {
            var sync = services?.Sync ?? throw new InvalidOperationException("同步服务未启动。");
            await sync.SaveSettingsAsync(change.Mode, change.AtRoot, change.Consumer, token, change.CloudRegion);
            return Results.Ok(new { message = "同步设置已保存。" });
        });
        api.MapPost("/sync/verify", async (string? region, CancellationToken token) =>
        {
            var sync = services?.Sync ?? throw new InvalidOperationException("同步服务未启动。");
            await sync.BeginCloudVerificationAsync(token, region);
            return Results.Ok(new { message = "验证邮件已发送。请打开邮件中的链接。" });
        });
        api.MapPost("/sync/verification", async (string? region, CancellationToken token) =>
        {
            var sync = services?.Sync ?? throw new InvalidOperationException("同步服务未启动。");
            return Results.Ok(new { state = await sync.CheckCloudVerificationAsync(token, region) });
        });
        api.MapGet("/sync/devices", async (string? region, CancellationToken token) =>
        {
            var sync = services?.Sync ?? throw new InvalidOperationException("同步服务未启动。");
            var pending = await sync.PendingCloudDevicesAsync(token, region);
            return Results.Ok(pending.Select(device => new { device.Id, device.Name, device.Device }));
        });
        api.MapPost("/sync/devices/{id}/approve", async (string id, string? region, CancellationToken token) =>
        {
            var sync = services?.Sync ?? throw new InvalidOperationException("同步服务未启动。");
            await sync.ApproveCloudDeviceAsync(id, token, region);
            return Results.Ok(new { message = "已批准设备加入云同步。" });
        });
        api.MapGet("/sync/history", async (long? before, string? device, CancellationToken token) =>
            Results.Ok(store.CurrentWorkmate() is { } settings ? await store.ReadWorkmateOperationsAsync(settings, token, before, device) : []));
        api.MapPost("/sync/check", () =>
        {
            (services?.Sync ?? throw new InvalidOperationException("同步服务未启动。")).Wake();
            return Results.Ok(new { message = "已请求检查同步文件夹。" });
        });

        api.MapGet("/mail", () =>
        {
            var profile = profiles.Load();
            return Results.Ok(profile?.WithoutPassword());
        });
        api.MapGet("/mail/outlook-accounts", async () =>
        {
            var detected = await OutlookEnvironment.GetAccountEmailAddressesAsync(TimeSpan.FromSeconds(8));
            var accounts = detected.Where(address => !string.IsNullOrWhiteSpace(address))
                .Select(address => address.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return Results.Ok(new { accounts, defaultAddress = OutlookEnvironment.SelectDefaultEmailAddress(accounts) });
        });
        api.MapGet("/mail/folders", async (CancellationToken token) =>
        {
            var profile = profiles.Load();
            if (profile?.ServerType != "IMAP") return Results.BadRequest(new { error = "请先保存 IMAP 邮箱设置。" });
            try
            {
                using var client = await McpMailActions.ConnectAsync(profile, token);
                var folders = await ImapSynchronizer.GetAllFoldersForActionsAsync(client, token);
                return Results.Ok(folders.Where(folder => !folder.Attributes.HasFlag(FolderAttributes.NoSelect) &&
                    !folder.Name.Equals(WorkmatePackage.FolderName, StringComparison.OrdinalIgnoreCase))
                    .Select(folder => folder.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray());
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                return Results.BadRequest(new { error = MailConnectionValidator.SafeError(ex) });
            }
        });
        api.MapPost("/mail/{command}", async (string command, MailChange change, CancellationToken token) =>
        {
            if (command is not ("test" or "save")) return Results.NotFound();
            var existing = profiles.Load();
            var protocol = change.ServerType;
            if (protocol is not ("IMAP" or "POP3") || change.Port is < 1 or > 65535 ||
                change.SyncIntervalSeconds is < 60 or > 86400 || string.IsNullOrWhiteSpace(change.Host) ||
                string.IsNullOrWhiteSpace(change.Username) || string.IsNullOrWhiteSpace(change.EmailAddress) ||
                change.SyncFolders is { } folders && (folders.Length is 0 or > 1000 || folders.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > 2048)))
                throw new ArgumentException("请填写有效的邮箱、服务器、端口、账号和检查频率。");
            var password = change.Password;
            var sameAccount = existing is not null && existing.Username == change.Username.Trim() &&
                existing.Host.Equals(change.Host.Trim(), StringComparison.OrdinalIgnoreCase) && existing.Port == change.Port &&
                existing.ServerType == protocol;
            if (string.IsNullOrEmpty(password) && sameAccount) password = existing!.Password;
            if (string.IsNullOrEmpty(password)) throw new ArgumentException("请输入邮箱密码或授权码。");
            var profile = new ImapProfile(change.EmailAddress.Trim(), change.Host.Trim(), change.Port, change.Username.Trim(),
                password, change.SyncIntervalSeconds, protocol,
                sameAccount && protocol == "IMAP" ? change.SyncFolders?.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : null);
            var result = await MailConnectionValidator.ValidateAsync(profile, token);
            if (!result.Success) return Results.BadRequest(new { error = result.Error });
            if (command == "save")
            {
                profiles.Save(profile);
                services?.Mail.ResumeAndSyncNow();
                services?.Sync?.Wake();
            }
            return Results.Ok(new { message = command == "save" ? "邮箱设置已保存，正在同步。" : "连接成功。" });
        });
        api.MapGet("/mail/sync-status", () => services is null
            ? Results.NotFound() : Results.Ok(services.Mail.Progress));
        api.MapPost("/mail/check", () =>
        {
            (services?.Mail ?? throw new InvalidOperationException("收信服务未启动。")).ResumeAndSyncNow();
            return Results.Ok(new { message = "已请求检查邮件。" });
        });

        api.MapGet("/mcp", () => Results.Ok(new
        {
            address = LocalEndpoints.BaseUrl + "/mcp", readOnlyAddress = LocalEndpoints.BaseUrl + "/mcp/chatgpt",
            tools = McpEndpoint.ListTools(false), readOnlyTools = McpEndpoint.ListTools(true)
        }));
        api.MapGet("/mcp/config/{target}", (string target) => Results.Ok(new
        {
            config = Connector(target, LocalEndpoints.BaseUrl + "/mcp", secrets, services?.Agent ?? new(paths))
        }));
        api.MapPost("/mcp/package/{target}", async (string target, CancellationToken token) =>
        {
            if (!ConnectorTargets.Contains(target) || !Enum.TryParse<AgentTarget>(target, out var kind))
                return Results.BadRequest(new { error = "未知的 MCP 客户端。" });
            var agent = services?.Agent ?? new(paths);
            var result = await agent.GenerateAsync(new(kind, paths.AgentPackagesDirectory,
                LocalEndpoints.BaseUrl + "/mcp", McpToken(secrets), "Workmate"), token);
            return result.Success ? Results.Ok(new { files = result.Files }) :
                Results.BadRequest(new { error = result.Error });
        });
        api.MapPost("/mcp/test", async (McpTest test, CancellationToken token) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, LocalEndpoints.BaseUrl + (test.ReadOnly ? "/mcp/chatgpt" : "/mcp"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", McpToken(secrets));
            request.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""",
                System.Text.Encoding.UTF8, "application/json");
            try
            {
                using var response = await Loopback.SendAsync(request, token);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                if (!json.RootElement.TryGetProperty("result", out var result) || !result.TryGetProperty("tools", out var tools))
                    return Results.BadRequest(new { error = "MCP 未返回工具清单。" });
                return Results.Ok(new { count = tools.GetArrayLength() });
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                return Results.BadRequest(new { error = "无法连接本机 MCP 服务，请检查端口和运行状态。" });
            }
        });
        api.MapGet("/docs", () => Results.Ok(Documents(paths).Select(doc => doc.Id)));
        api.MapGet("/docs/{**id}", (string id) =>
        {
            var document = Documents(paths).FirstOrDefault(doc => doc.Id == id);
            if (document.Id is null) return Results.NotFound();
            return Results.Content(document.File is null ? Resource(document.Resource!) : File.ReadAllText(document.File),
                "text/plain; charset=utf-8");
        });
    }

    private static void MapWorkBuddy(RouteGroupBuilder api, WorkBuddyModule? plugin)
    {
        api.AddEndpointFilter(async (ctx, next) =>
        {
            if (plugin is null) return Results.StatusCode(503);
            var request = ctx.HttpContext.Request;
            if (HttpMethods.IsPost(request.Method) &&
                !string.Equals(request.Headers.Origin, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase))
                return Results.StatusCode(403);
            try { return await next(ctx); }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                return Results.Json(new { error = $"WorkBuddy 数据库操作失败（SQLite {ex.SqliteErrorCode}）。请检查数据库状态及当前用户权限。" },
                    statusCode: 503);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Json(new { error = "无法访问 WorkBuddy 任务文件，请检查当前用户权限。" }, statusCode: 503);
            }
        });
        api.MapGet("/status", () =>
        {
            var (path, available, message, owners) = plugin!.Discover();
            return Results.Ok(new { path, available, message, owners });
        });
        api.MapGet("/tasks", (string owner) => Results.Ok(plugin!.Tasks(owner)));
        api.MapPost("/tasks", (TaskSubmission task) => Results.Ok(plugin!.Submit(task)));
        api.MapPost("/tasks/{id:guid}/pause", (string owner, Guid id) =>
            plugin!.Pause(owner, id) ? Results.NoContent() : Results.NotFound());
        api.MapGet("/tasks/{id:guid}", (string owner, Guid id) =>
            plugin!.Result(owner, id.ToString("D")) is { } result
                ? Results.Ok(new { result.Task, result.Runs, result.Files }) : Results.NotFound());
        api.MapGet("/tasks/{id:guid}/file", (string owner, Guid id, string name, HttpContext ctx) =>
        {
            var stream = plugin!.OpenFile(owner, id, name);
            if (stream is null) return Results.NotFound();
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(stream, "application/octet-stream", name);
        });
    }

    private static void ProtectPage(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'; base-uri 'none'";
    }

    private static object Processing(LocalPaths paths)
    {
        var settings = ProcessingSettings.Load(paths);
        return new
        {
            settings.AttachmentMode, settings.OcrMode, speed = settings.ResolvedLocalSpeed,
            settings.OcrLanguage, settings.OcrTimeoutSeconds, englishAvailable = ProcessingSettings.HasEnglishOcrModel(paths),
            ocrStatus = ProcessingSettings.Describe(settings.OcrMode, paths, true),
            markItDownStatus = ProcessingSettings.Describe(settings.AttachmentMode, paths, false)
        };
    }

    private static string Connector(string target, string url, SecretStore secrets, AgentIntegrationModule agent)
    {
        if (!ConnectorTargets.Contains(target)) throw new ArgumentException("未知的 MCP 客户端。");
        if (target == "Codex") return agent.BuildCodexConfig(url);
        if (target == "OpenAiAgent") return agent.BuildChatGptInstructions(url);
        var bearer = "Bearer " + McpToken(secrets);
        return target switch
        {
            "DoubaoWork" => $"传输类型：HTTP\n服务器 URL：{url}\n请求头 Authorization：{bearer}",
            "DeepSeekHarness" => $"""
                - id: mcp-workmate
                  name: '@deepseek-ai/dsh-mcp-client'
                  config:
                    serverName: workmate
                    transport: streamable-http
                    url: {url}
                    headers:
                      Authorization: {bearer}
                    toolCallTimeoutMs: 60000
                    failOnStartupError: false
                """,
            _ => JsonSerializer.Serialize(new
            {
                mcpServers = new { workmate = new
                {
                    type = "streamableHttp", url, headers = new { Authorization = bearer }, timeout = 30000, disabled = false
                } }
            }, new JsonSerializerOptions { WriteIndented = true })
        };
    }

    private static string McpToken(SecretStore secrets)
    {
        lock (secrets) return secrets.GetOrCreateMcpToken();
    }

    private static IEnumerable<(string Id, string? Resource, string? File)> Documents(LocalPaths paths)
    {
        foreach (var name in Assembly.GetManifestResourceNames().Where(name => name.StartsWith(DocumentationPrefix, StringComparison.Ordinal)).Order())
            yield return (name[DocumentationPrefix.Length..].Replace('\\', '/'), name, null);
        yield return ("项目文档/MailAgentPolicy.md", "Workmate.MailAgentPolicy.md", null);
        foreach (var target in Enum.GetNames<AgentTarget>())
        {
            var dir = Path.Combine(paths.AgentPackagesDirectory, target);
            foreach (var name in new[] { "SKILL.md", $"README-{target}.md" })
            {
                var file = Path.Combine(dir, name);
                if (File.Exists(file)) yield return ($"本机已生成/{target}/{name}", null, file);
            }
        }
    }

    private sealed record PolicyChange(long Version, string? Supplement, string? Consumer, long? RestoreVersion);
    private sealed record ProcessingChange(string Kind, string? Mode, string? Speed, string? OcrLanguage, int? OcrTimeoutSeconds);
    private sealed record SyncChange(string Mode, bool AtRoot, string? Consumer, string? CloudRegion = null);
    private sealed record StorageChange(string Root);
    private sealed record MailChange(string? EmailAddress, string? Host, int Port, string? Username,
        string? Password, int SyncIntervalSeconds, string? ServerType, string[]? SyncFolders);
    private sealed record McpTest(bool ReadOnly);
}
