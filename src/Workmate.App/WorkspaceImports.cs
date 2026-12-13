namespace Workmate;

internal sealed record WorkspaceImportStatus(bool Running, string Message);
internal sealed record WorkspaceImportRequest(string Kind, string[] Sources, bool CloseOutlook = false, string? FoxmailRoot = null);

internal sealed class WorkspaceImports(LocalPaths paths, MailStore store, ProtectedProfileStore profiles,
    AttachmentConversionScheduler markItDown, OcrScheduler ocr)
{
    private readonly object _gate = new();
    private WorkspaceImportStatus _status = new(false, "");
    private CancellationTokenSource? _cancellation;
    private Task? _task;

    public WorkspaceImportStatus Status
    {
        get { lock (_gate) return _status; }
    }

    public Task<MailClientDiscovery> DiscoverAsync() => MailClientDiscoveryCacheStore.GetOrDiscoverAsync(
        path: Path.Combine(paths.Root, "mail-client-discovery.json"));

    public async Task<object> SourcesAsync(bool refresh, string? foxmailRoot)
    {
        var discovery = refresh ? await MailClientDiscoveryService.DiscoverAsync() : await DiscoverAsync();
        if (refresh)
            MailClientDiscoveryCacheStore.Save(discovery, Path.Combine(paths.Root, "mail-client-discovery.json"));
        var root = ResolveFoxmailRoot(discovery, foxmailRoot);
        var storage = root is null ? null : Path.Combine(root, "Storage");
        var foxmail = Directory.Exists(storage) ? FoxmailImportService.DiscoverAccounts(storage!) : [];
        var profile = profiles.Load();
        return new
        {
            Outlook = discovery.OutlookDataFiles,
            FoxmailRoot = root,
            Foxmail = foxmail.Select(account => account.Name).ToArray(),
            Coremail = discovery.CoremailAccounts,
            EmlDirectory = profile is null ? null : new ManualEmlImportService(paths, store).GetImportDirectory(profile)
        };
    }

    public void Start(WorkspaceImportRequest request)
    {
        if (request.Kind is not ("outlook" or "foxmail" or "coremail" or "eml") ||
            request.Kind != "eml" && request.Sources is not { Length: > 0 })
            throw new ArgumentException("请选择要导入的邮件来源。");
        lock (_gate)
        {
            if (_status.Running) throw new InvalidOperationException("已有导入任务正在运行。");
            _status = new(true, "正在准备导入…");
            var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            _task = Task.Run(() => RunAsync(request, cancellation));
        }
    }

    public void Cancel()
    {
        lock (_gate) _cancellation?.Cancel();
    }

    public async Task StopAsync()
    {
        Task? task;
        lock (_gate)
        {
            _cancellation?.Cancel();
            task = _task;
        }
        if (task is not null) await task;
    }

    private async Task RunAsync(WorkspaceImportRequest request, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var imported = 0;
        var merged = 0;
        var failed = 0;
        var errors = new List<string>();
        var message = "";
        void Report(string text)
        {
            lock (_gate) _status = new(true, text);
        }
        void Count(int newImported, int newMerged, int newFailed)
        {
            imported += newImported;
            merged += newMerged;
            failed += newFailed;
        }
        string Totals() => $"导入 {imported} 封，合并 {merged} 封，失败 {failed} 封。";

        try
        {
            var discovery = await DiscoverAsync();
            var selected = (request.Sources ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            token.ThrowIfCancellationRequested();
            switch (request.Kind)
            {
                case "outlook":
                    if (selected.Any(source => !discovery.OutlookDataFiles.Contains(source, StringComparer.OrdinalIgnoreCase)))
                        throw new ArgumentException("请选择已检测到的 Outlook 数据文件。");
                    var files = MailClientDiscoveryService.FilterUsableOutlookFiles(selected);
                    if (files.Count != selected.Length) throw new InvalidOperationException("有选中的 Outlook 文件已不可用，请重新检测。");
                    var processes = OutlookEnvironment.RunningProcesses();
                    try
                    {
                        if (processes.Length > 0 && !request.CloseOutlook)
                            throw new InvalidOperationException("请先关闭 Outlook，或授权 Workmate 请求正常关闭 Outlook。");
                        if (processes.Length > 0 && !await OutlookEnvironment.RequestCloseAsync(processes, TimeSpan.FromSeconds(30)))
                            throw new InvalidOperationException("Outlook 尚未关闭，请手工关闭后重试。");
                    }
                    finally { foreach (var process in processes) process.Dispose(); }
                    var pst = new PstImportService(paths, store);
                    foreach (var file in files)
                    {
                        token.ThrowIfCancellationRequested();
                        var result = await pst.ImportAsync(file, new InlineProgress<PstImportProgress>(p =>
                            Report($"{Path.GetFileName(file)} · {p.Stage} · {p.Current}/{p.Total}")), token);
                        Count(result.Imported, result.Merged, result.Failed);
                        if (result.Error is { Length: > 0 } error) errors.Add(error);
                    }
                    break;
                case "foxmail":
                    if (ResolveFoxmailRoot(discovery, request.FoxmailRoot) is not { } root) throw new InvalidOperationException("未检测到 Foxmail。");
                    var foxmail = new FoxmailImportService(paths, store);
                    var installation = foxmail.OpenInstallation(root);
                    var accounts = installation.Accounts.Where(a => selected.Contains(a.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
                    if (accounts.Length != selected.Length) throw new ArgumentException("请选择已检测到的 Foxmail 账号。");
                    var fox = await foxmail.ImportAsync(installation, accounts,
                        new InlineProgress<FoxmailImportProgress>(p => Report($"{p.Stage} · {p.Processed}/{p.Total}")), token);
                    Count(fox.Imported, fox.Merged, fox.Failed);
                    break;
                case "coremail":
                    if (selected.Any(source => !IsLocalDirectory(source) || !MailClientDiscoveryService.IsCoremailAccount(source)))
                        throw new ArgumentException("请选择已检测到的 Coremail 账号。");
                    var coremail = new CoremailImportService(paths, store);
                    foreach (var account in selected)
                    {
                        token.ThrowIfCancellationRequested();
                        var result = await coremail.ImportAsync(account, new InlineProgress<string>(Report), token);
                        Count(result.Imported, result.Merged, result.Failed + result.Missing);
                    }
                    break;
                case "eml":
                    var profile = profiles.Load() ?? throw new InvalidOperationException("请先保存邮箱设置。");
                    var eml = await new ManualEmlImportService(paths, store).ImportAsync(profile,
                        new InlineProgress<ManualEmlImportProgress>(p => Report($"{p.Stage} · {p.Processed}/{p.Total}")), token);
                    Count(eml.Imported, eml.Merged, eml.Failed);
                    break;
            }
            token.ThrowIfCancellationRequested();
            message = Totals() + (errors.Count == 0 ? "" : " " + string.Join("；", errors));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { message = "已取消导入。"; }
        catch (Exception ex) { message = "导入失败：" + ex.Message; }
        finally
        {
            markItDown.RequestCheck();
            ocr.RequestCheck();
            lock (_gate)
            {
                _status = new(false, message);
                _cancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private static string? ResolveFoxmailRoot(MailClientDiscovery discovery, string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return discovery.FoxmailRoot;
        if (!IsLocalDirectory(directory) || !MailClientDiscoveryService.IsFoxmailRoot(directory))
            throw new ArgumentException("请选择包含 Foxmail.exe 和 Storage 的本机 Foxmail 主目录。");
        return directory;
    }

    private static bool IsLocalDirectory(string directory) =>
        !string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(directory) &&
        !Path.GetFullPath(directory).StartsWith(@"\\", StringComparison.Ordinal);

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
