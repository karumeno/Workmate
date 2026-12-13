using System.Security.Cryptography;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Win32;

namespace Workmate;

internal sealed record ImapProfile(
    string EmailAddress,
    string Host,
    int Port,
    string Username,
    string Password,
    int SyncIntervalSeconds = 300,
    string ServerType = "IMAP", string[]? SyncFolders = null)
{
    public ImapProfile WithoutPassword() => this with { Password = string.Empty };
}

internal enum MailConnectionFailureKind
{
    Authentication,
    Network,
    Certificate,
    Unknown
}

internal sealed record MailConnectionTestResult(bool Success, MailConnectionFailureKind? FailureKind = null, string? Error = null);

internal static class MailConnectionValidator
{
    public static async Task<MailConnectionTestResult> ValidateAsync(ImapProfile profile, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            if (profile.ServerType.Equals("POP3", StringComparison.OrdinalIgnoreCase))
            {
                using var client = new Pop3Client { Timeout = 30_000 };
                await client.ConnectAsync(profile.Host, profile.Port, SecureSocketOptions.SslOnConnect, timeout.Token);
                await client.AuthenticateAsync(profile.Username, profile.Password, timeout.Token);
                await client.DisconnectAsync(true, timeout.Token);
            }
            else
            {
                using var client = new ImapClient { Timeout = 30_000 };
                await client.ConnectAsync(profile.Host, profile.Port, SecureSocketOptions.SslOnConnect, timeout.Token);
                await client.AuthenticateAsync(profile.Username, profile.Password, timeout.Token);
                await client.DisconnectAsync(true, timeout.Token);
            }
            return new MailConnectionTestResult(true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new MailConnectionTestResult(false, MailConnectionFailureKind.Network, "连接服务器超时，请检查网络和服务器地址。");
        }
        catch (Exception ex)
        {
            return new MailConnectionTestResult(false, Classify(ex), SafeError(ex));
        }
    }

    public static MailConnectionFailureKind Classify(Exception ex)
    {
        if (ex is MailKit.Security.AuthenticationException) return MailConnectionFailureKind.Authentication;
        if (ex is SslHandshakeException or System.Security.Authentication.AuthenticationException)
            return MailConnectionFailureKind.Certificate;
        if (ex is SocketException or IOException or TimeoutException) return MailConnectionFailureKind.Network;
        return MailConnectionFailureKind.Unknown;
    }

    public static string SafeError(Exception ex) => Classify(ex) switch
    {
        MailConnectionFailureKind.Authentication => "用户名或密码错误，或者邮箱服务器拒绝登录。",
        MailConnectionFailureKind.Certificate => "服务器 SSL 证书验证失败，请检查服务器地址或联系管理员。",
        MailConnectionFailureKind.Network => "无法连接邮箱服务器，请检查网络、服务器地址和端口。",
        _ => string.IsNullOrWhiteSpace(ex.Message) ? "邮箱服务器验证失败。" : ex.Message
    };
}

internal sealed class ProtectedProfileStore(LocalPaths paths)
{
    private string PathName => Path.Combine(paths.Root, "Runtime", "imap-profile.bin");

    public ImapProfile? Load()
    {
        if (!File.Exists(PathName)) return null;
        var encrypted = File.ReadAllBytes(PathName);
        var json = Encoding.UTF8.GetString(ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser));
        return JsonSerializer.Deserialize<ImapProfile>(json);
    }

    public bool IsConfigured()
    {
        try
        {
            var profile = Load();
            return profile is not null &&
                   !string.IsNullOrWhiteSpace(profile.Host) &&
                   !string.IsNullOrWhiteSpace(profile.Username) &&
                   !string.IsNullOrWhiteSpace(profile.Password) &&
                   profile.Port is > 0 and <= 65535;
        }
        catch
        {
            return false;
        }
    }

    public void Save(ImapProfile profile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(profile)), null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(PathName, encrypted);
    }
}

internal sealed record MailSyncProgress(string Stage, DateTimeOffset StartedAt, long? RunId = null,
    string? Folder = null, uint? Uid = null, int Added = 0, int Merged = 0, string? Error = null);

internal sealed class ImapScheduler(MailStore store, ProtectedProfileStore profiles)
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private Task? _worker;
    private MailSyncProgress _progress = new("等待启动", DateTimeOffset.UtcNow);
    internal MailSyncProgress Progress => Volatile.Read(ref _progress);
    private void ReportProgress(MailSyncProgress progress) => Volatile.Write(ref _progress, progress);
    private int _authenticationFailures;
    private bool _authenticationPaused;
    private string? _profileFingerprint;

    public event EventHandler<MailSyncNotificationEventArgs>? Notification;
    internal event Action? MailboxChecked;

    public void Start()
    {
        if (_worker is not null) return;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        _worker = Task.Run(RunAsync);
    }

    public async Task StopAsync()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        await _shutdown.CancelAsync();
        if (_worker is not null)
        {
            try { await _worker; } catch (OperationCanceledException) { }
        }
    }

    public void ResumeAndSyncNow()
    {
        _authenticationFailures = 0;
        _authenticationPaused = false;
        _profileFingerprint = null;
        Wake();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Resume) Wake();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs args)
    {
        if (args.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.RemoteConnect) Wake();
    }

    private void Wake()
    {
        // Several Windows events can arrive together. Keep at most one wake-up pending.
        try { _wakeSignal.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task RunAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            ReportProgress(new("读取邮箱配置", DateTimeOffset.UtcNow));
            ImapProfile? profile = null;
            try { profile = profiles.Load(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
            {
                ReportProgress(new("读取邮箱配置失败", DateTimeOffset.UtcNow, Error: ex.GetType().Name));
            }
            if (profile is not null)
            {
                var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(profile))));
                if (!string.Equals(fingerprint, _profileFingerprint, StringComparison.Ordinal))
                {
                    _profileFingerprint = fingerprint;
                    _authenticationFailures = 0;
                    _authenticationPaused = false;
                }
                try
                {
                    if (!_authenticationPaused)
                    {
                        var result = profile.ServerType.Equals("POP3", StringComparison.OrdinalIgnoreCase)
                            ? await new Pop3Synchronizer(store).SyncAsync(profile, _shutdown.Token)
                            : await new ImapSynchronizer(store, ReportProgress).SyncAsync(profile, _shutdown.Token);
                        HandleResult(result);
                    }
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    var progress = Progress;
                    ReportProgress(progress with { Error = MailConnectionValidator.SafeError(ex) });
                }
            }
            var interval = Math.Max(60, profile?.SyncIntervalSeconds ?? 300);
            await _wakeSignal.WaitAsync(TimeSpan.FromSeconds(interval), _shutdown.Token);
        }
    }

    internal bool IsAuthenticationPaused => _authenticationPaused;

    internal void HandleResult(ImapSyncResult result)
    {
        if (result.Failed == 0 || result.Added > 0 || result.Merged > 0)
            MailboxChecked?.Invoke();

        if (result.Failed == 0)
        {
            _authenticationFailures = 0;
            return;
        }
        if (result.FailureKind != MailConnectionFailureKind.Authentication)
        {
            _authenticationFailures = 0;
            return;
        }

        _authenticationFailures++;
        if (_authenticationFailures < 3) return;
        _authenticationPaused = true;
        Notification?.Invoke(this, new MailSyncNotificationEventArgs(
            "邮箱同步已暂停",
            "邮箱连续3次认证失败，可能是密码已更换。请打开“配置向导”重新输入密码。",
            true));
    }
}

internal sealed record MailSyncNotificationEventArgs(string Title, string Message, bool RequiresConfiguration);

internal sealed class Pop3Synchronizer(MailStore store)
{
    public async Task<ImapSyncResult> SyncAsync(ImapProfile profile, CancellationToken cancellationToken)
    {
        using var backgroundActivity = BackgroundWorkCoordinator.EnterMailImport();
        var runId = await store.StartSyncRunAsync("pop3", "manual_or_schedule");
        var added = 0;
        var merged = 0;
        try
        {
            using var client = new Pop3Client { Timeout = 90_000 };
            await client.ConnectAsync(profile.Host, profile.Port, SecureSocketOptions.SslOnConnect, cancellationToken);
            await client.AuthenticateAsync(profile.Username, profile.Password, cancellationToken);
            var uids = await client.GetMessageUidsAsync(cancellationToken);
            for (var index = 0; index < uids.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourceKey = $"{profile.EmailAddress.ToLowerInvariant()}|POP3|{uids[index]}";
                if (await store.SourceExistsAsync("pop3", sourceKey, cancellationToken)) continue;
                var message = await client.GetMessageAsync(index, cancellationToken);
                var result = await store.ImportMimeMessageAsync(message, "pop3", sourceKey, "Inbox", cancellationToken);
                if (result.Inserted) added++; else merged++;
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
            }
            await client.DisconnectAsync(true, cancellationToken);
            await store.FinishSyncRunAsync(runId, "completed", added, merged, 0, null);
            return new ImapSyncResult(added, merged, 0, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await store.FinishSyncRunAsync(runId, "cancelled", added, merged, 0, null);
            throw;
        }
        catch (Exception ex)
        {
            var safeError = MailConnectionValidator.SafeError(ex);
            await store.FinishSyncRunAsync(runId, "failed", added, merged, 1, safeError);
            return new ImapSyncResult(added, merged, 1, safeError, MailConnectionValidator.Classify(ex));
        }
    }
}

internal sealed class ImapSynchronizer(MailStore store, Action<MailSyncProgress>? report = null,
    Func<ImapClient>? createClient = null, TimeSpan? downloadTimeout = null, TimeProvider? timeProvider = null)
{
    internal static SearchQuery? NewMessagesQuery(uint lastUid, UniqueId? uidNext)
    {
        if (lastUid == uint.MaxValue) return null;
        if (lastUid == 0 || uidNext is not { } next || !next.IsValid) return SearchQuery.All;
        if (next.Id <= lastUid + 1) return null;
        return SearchQuery.Uids(new UniqueIdRange(new UniqueId(lastUid + 1), new UniqueId(next.Id - 1)));
    }

    public async Task<ImapSyncResult> SyncAsync(ImapProfile profile, CancellationToken cancellationToken)
    {
        using var backgroundActivity = BackgroundWorkCoordinator.EnterMailImport();
        report?.Invoke(new("登记同步任务", DateTimeOffset.UtcNow));
        var runId = await store.StartSyncRunAsync("imap", "manual_or_schedule");
        var added = 0;
        var merged = 0;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = operation.Token;
        string? folderName = null;
        var deferredFolders = new List<DeferredFolder>();
        var failures = new List<(string Folder, DownloadFailure Failure)>();
        var pendingRetries = 0;
        var clock = timeProvider ?? TimeProvider.System;
        using var firstDownload = new DownloadSession();
        using var secondDownload = new DownloadSession();
        DownloadSession[] sessions = [firstDownload, secondDownload];
        var progressLock = new object();
        var stage = "连接服务器";
        void StartStage(string name)
        {
            token.ThrowIfCancellationRequested();
            stage = name;
            report?.Invoke(new(stage, DateTimeOffset.UtcNow, runId, folderName, Added: added, Merged: merged));
            operation.CancelAfter(TimeSpan.FromSeconds(90));
        }
        try
        {
            using var client = createClient?.Invoke() ?? new ImapClient();
            client.Timeout = 90_000;
            StartStage("连接服务器");
            await client.ConnectAsync(profile.Host, profile.Port, SecureSocketOptions.SslOnConnect, token);
            StartStage("认证");
            await client.AuthenticateAsync(profile.Username, profile.Password, token);

            async Task SyncFolderAsync(IMailFolder folder, DeferredFolder? retry = null)
            {
                if ((folder.Attributes & FolderAttributes.NoSelect) != 0 ||
                    folder.Name.Equals(WorkmatePackage.FolderName, StringComparison.OrdinalIgnoreCase)) return;
                folderName = folder.FullName;
                StartStage("识别文件夹类型");
                var received = IsReceivedFolder(folder);
                StartStage("打开文件夹");
                await folder.OpenAsync(FolderAccess.ReadOnly, token);
                var validity = folder.UidValidity;
                if (retry is not null && retry.UidValidity != validity)
                    throw new InvalidOperationException("文件夹 UIDVALIDITY 已变更，下一轮将重新检查邮件。");

                uint lastUid = 0;
                IReadOnlyList<UniqueId> pending;
                if (retry is null)
                {
                    StartStage("读取本地同步进度");
                    var checkpoint = await store.GetImapCheckpointAsync(profile.EmailAddress, folder.FullName, token);
                    var previousLastUid = checkpoint is not null && checkpoint.UidValidity == validity ? checkpoint.LastUid : 0;
                    StartStage("查询邮件 UID");
                    var query = NewMessagesQuery(previousLastUid, folder.UidNext);
                    var uids = query is null ? Array.Empty<UniqueId>() : await folder.SearchAsync(query, token);
                    pending = uids.Where(uid => uid.Id > previousLastUid).OrderBy(uid => uid.Id).ToArray();
                    lastUid = pending.Count == 0 ? previousLastUid : pending[^1].Id;
                }
                else
                {
                    StartStage("核对待重试邮件");
                    var retryUids = retry.Uids.Select(uid => new UniqueId(validity, uid)).ToArray();
                    var existing = await folder.SearchAsync(SearchQuery.Uids(retryUids), token);
                    var retrySet = retry.Uids.ToHashSet();
                    pending = existing.Where(uid => retrySet.Contains(uid.Id)).ToArray();
                }

                StartStage(retry is null ? "并行下载邮件" : "重试暂缓邮件");
                operation.CancelAfter(Timeout.InfiniteTimeSpan);
                var failed = await DownloadMessagesAsync(profile, folder, pending, sessions, uid =>
                {
                    lock (progressLock)
                        report?.Invoke(new(stage, DateTimeOffset.UtcNow, runId, folder.FullName, uid.Id,
                            Volatile.Read(ref added), Volatile.Read(ref merged)));
                }, result =>
                {
                    if (result.Inserted) Interlocked.Increment(ref added);
                    else Interlocked.Increment(ref merged);
                }, token);
                var failedUids = failed.Select(item => item.Uid.Id).ToArray();

                if (retry is null)
                {
                    StartStage("保存文件夹同步进度和待重试邮件");
                    var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
                    await store.UpsertImapFolderStateAsync(profile.EmailAddress, folder.FullName, validity,
                        lastUid, folder.Count, token, failedUids, now);
                    var backlog = await store.ReadImapRetriesAsync(profile.EmailAddress, folder.FullName,
                        validity, now, 16, token);
                    pendingRetries += backlog.Count;
                    if (backlog.Due.Length > 0)
                        deferredFolders.Add(new(folder.FullName, validity, backlog.Due));
                }
                else
                {
                    StartStage("保存重试结果");
                    var nextAttempt = clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds();
                    await store.SaveImapRetryResultsAsync(profile.EmailAddress, folder.FullName, validity,
                        retry.Uids, failedUids, nextAttempt, token);
                    pendingRetries -= retry.Uids.Length - failed.Length;
                    failures.AddRange(failed.Select(item => (folder.FullName, item)));
                }

                if (received)
                {
                    StartStage("查询服务器已读状态");
                    var seen = await folder.SearchAsync(SearchQuery.Seen.And(SearchQuery.NotDraft), token);
                    StartStage("查询服务器草稿状态");
                    var drafts = await folder.SearchAsync(SearchQuery.Draft, token);
                    StartStage("保存本地邮件状态");
                    await store.SaveImapFolderFlagsAsync(profile.EmailAddress, folder.FullName, validity, true,
                        seen.Select(uid => uid.Id), token, drafts.Select(uid => uid.Id));
                }
                else
                {
                    StartStage("保存本地邮件状态");
                    await store.SaveImapFolderFlagsAsync(profile.EmailAddress, folder.FullName, 0, false, [], token);
                }
                StartStage("关闭文件夹");
                await folder.CloseAsync(false, token);
            }

            // INBOX is available after authentication, even if the server stalls on LIST.
            var selected = profile.SyncFolders;
            if (selected is null || selected.Contains(client.Inbox.FullName, StringComparer.OrdinalIgnoreCase))
                await SyncFolderAsync(client.Inbox);

            folderName = null;
            if (selected is null)
            {
                StartStage("列出文件夹");
                var folders = await GetAllFoldersAsync(client, token).WaitAsync(token);
                foreach (var folder in folders)
                    if (!folder.FullName.Equals(client.Inbox.FullName, StringComparison.OrdinalIgnoreCase))
                        await SyncFolderAsync(folder);
            }
            else
            {
                foreach (var name in selected.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (name.Equals(client.Inbox.FullName, StringComparison.OrdinalIgnoreCase)) continue;
                    folderName = name;
                    StartStage("查找选定文件夹");
                    IMailFolder folder;
                    try { folder = await client.GetFolderAsync(name, token).WaitAsync(token); }
                    catch (FolderNotFoundException) { continue; }
                    await SyncFolderAsync(folder);
                }
            }
            foreach (var retry in deferredFolders)
            {
                folderName = retry.Folder;
                StartStage("重新打开待重试文件夹");
                var folder = retry.Folder.Equals(client.Inbox.FullName, StringComparison.OrdinalIgnoreCase)
                    ? client.Inbox : await client.GetFolderAsync(retry.Folder, token);
                await SyncFolderAsync(folder, retry);
            }

            folderName = null;
            StartStage("断开服务器连接");
            await client.DisconnectAsync(true, token);
            StartStage("保存同步结果");
            if (pendingRetries > 0)
            {
                var error = $"仍有 {pendingRetries} 封邮件等待后台补收。";
                var (failedFolder, firstFailure) = failures.FirstOrDefault();
                if (firstFailure is not null)
                    error += $"{failedFolder} UID {firstFailure.Uid.Id}：{firstFailure.Error}";
                await store.FinishSyncRunAsync(runId, "failed", added, merged, pendingRetries, error);
                report?.Invoke(new("部分同步完成", DateTimeOffset.UtcNow, runId, failedFolder,
                    firstFailure?.Uid.Id, added, merged, error));
                return new ImapSyncResult(added, merged, pendingRetries, error);
            }
            await store.FinishSyncRunAsync(runId, "completed", added, merged, 0, null);
            report?.Invoke(new("同步完成", DateTimeOffset.UtcNow, runId, Added: added, Merged: merged));
            return new ImapSyncResult(added, merged, 0, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await store.FinishSyncRunAsync(runId, "cancelled", added, merged, 0, null);
            throw;
        }
        catch (Exception ex)
        {
            var location = folderName is null ? stage : $"{stage}（{folderName}）";
            var detail = operation.IsCancellationRequested ? "操作超时。" : MailConnectionValidator.SafeError(ex);
            var safeError = $"{location}：{detail}";
            report?.Invoke(new(stage, DateTimeOffset.UtcNow, runId, folderName, Added: added, Merged: merged, Error: safeError));
            await store.FinishSyncRunAsync(runId, "failed", added, merged, 1, safeError);
            return new ImapSyncResult(added, merged, 1, safeError, MailConnectionValidator.Classify(ex));
        }
    }

    private sealed record DeferredFolder(string Folder, uint UidValidity, uint[] Uids);

    private sealed class DownloadSession : IDisposable
    {
        public ImapClient? Client { get; set; }
        public IMailFolder? Folder { get; set; }

        public void Dispose()
        {
            Client?.Dispose();
            Client = null;
            Folder = null;
        }
    }

    // The timeout measures inactivity. A large attachment can take longer while bytes keep arriving.
    private sealed class DownloadDeadline : ITransferProgress, IDisposable
    {
        private readonly CancellationTokenSource _source;
        private readonly TimeSpan _timeout;
        private long _received;
        private bool _disposed;

        public DownloadDeadline(CancellationToken parent, TimeSpan timeout)
        {
            _timeout = timeout;
            _source = CancellationTokenSource.CreateLinkedTokenSource(parent);
            Token = _source.Token;
            _source.CancelAfter(timeout);
        }

        public CancellationToken Token { get; }

        public void Report(long bytesTransferred, long totalSize) => Report(bytesTransferred);

        public void Report(long bytesTransferred)
        {
            lock (_source)
            {
                if (_disposed || bytesTransferred <= _received) return;
                _received = bytesTransferred;
                _source.CancelAfter(_timeout);
            }
        }

        public void Dispose()
        {
            lock (_source)
            {
                _disposed = true;
                _source.Dispose();
            }
        }
    }

    private sealed record DownloadFailure(UniqueId Uid, string Error);

    private async Task<DownloadFailure[]> DownloadMessagesAsync(ImapProfile profile, IMailFolder folder,
        IReadOnlyList<UniqueId> pending, IReadOnlyList<DownloadSession> sessions,
        Action<UniqueId> downloading, Action<ImportResult> imported, CancellationToken token)
    {
        if (pending.Count == 0) return [];
        var queue = new System.Collections.Concurrent.ConcurrentQueue<UniqueId>(pending);
        var failures = new System.Collections.Concurrent.ConcurrentQueue<DownloadFailure>();
        using var importGate = new SemaphoreSlim(1);
        using var batch = CancellationTokenSource.CreateLinkedTokenSource(token);
        var batchToken = batch.Token;
        var timeout = downloadTimeout ?? TimeSpan.FromSeconds(90);
        var prefix = $"{profile.EmailAddress.ToLowerInvariant()}|{folder.FullName}|{folder.UidValidity}|";
        var folderPath = MailboxFolderPath.Normalize(folder.FullName, folder.DirectorySeparator);

        async Task DownloadWorkerAsync(DownloadSession session)
        {
            try
            {
                while (queue.TryDequeue(out var uid))
                {
                    batchToken.ThrowIfCancellationRequested();
                    var sourceKey = prefix + uid.Id;
                    if (await store.SourceExistsAsync("imap", sourceKey, batchToken) &&
                        !await store.NeedsInlineResourceRefreshAsync("imap", sourceKey, batchToken) &&
                        !await store.NeedsMessageMetadataRefreshAsync("imap", sourceKey, batchToken)) continue;

                    downloading(uid);
                    if (session.Client is { IsConnected: false }) session.Dispose();
                    if (session.Folder is not { IsOpen: true } openFolder ||
                        !openFolder.FullName.Equals(folder.FullName, StringComparison.OrdinalIgnoreCase))
                    {
                        using var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(batchToken);
                        connectDeadline.CancelAfter(TimeSpan.FromSeconds(90));
                        var connectToken = connectDeadline.Token;
                        if (session.Client is null)
                        {
                            session.Client = createClient?.Invoke() ?? new ImapClient();
                            session.Client.Timeout = 90_000;
                            await session.Client.ConnectAsync(profile.Host, profile.Port, SecureSocketOptions.SslOnConnect, connectToken);
                            await session.Client.AuthenticateAsync(profile.Username, profile.Password, connectToken);
                        }
                        var client = session.Client;
                        session.Folder = folder.FullName.Equals(client.Inbox.FullName, StringComparison.OrdinalIgnoreCase)
                            ? client.Inbox : await client.GetFolderAsync(folder.FullName, connectToken);
                        await session.Folder.OpenAsync(FolderAccess.ReadOnly, connectToken);
                    }
                    if (session.Folder.UidValidity != folder.UidValidity)
                        throw new InvalidOperationException("文件夹 UIDVALIDITY 已变更，下一轮将重新检查邮件。");

                    MimeKit.MimeMessage message;
                    using var download = new DownloadDeadline(batchToken, timeout);
                    try
                    {
                        message = await session.Folder.GetMessageAsync(uid, download.Token, download).WaitAsync(download.Token);
                    }
                    catch (Exception ex) when (!batchToken.IsCancellationRequested &&
                        (download.Token.IsCancellationRequested || ex is TimeoutException or IOException or SocketException
                            or ImapCommandException or MessageNotFoundException))
                    {
                        var error = download.Token.IsCancellationRequested ? "下载超时" : MailConnectionValidator.SafeError(ex);
                        failures.Enqueue(new(uid, error));
                        session.Dispose();
                        continue;
                    }
                    if ((WorkmatePackage.IsSyncSubject(message.Subject) &&
                            message.Attachments.OfType<MimeKit.MimePart>().Any(part => WorkmatePackage.IsAttachmentName(part.FileName))) ||
                        (message.Subject == "Workmate Synchronization v1" &&
                            message.Attachments.OfType<MimeKit.MimePart>().Any(part => part.FileName == "workmate-sync.wms"))) continue;

                    await importGate.WaitAsync(batchToken);
                    try
                    {
                        var result = await store.ImportMimeMessageAsync(message, "imap", sourceKey, folderPath, batchToken);
                        imported(result);
                    }
                    finally { importGate.Release(); }
                }
            }
            catch
            {
                // Connection or database failures stop this batch. Only individual download failures are deferred.
                await batch.CancelAsync();
                throw;
            }
        }

        var workers = sessions.Take(pending.Count)
            .Select(session => Task.Run(() => DownloadWorkerAsync(session))).ToArray();
        await Task.WhenAll(workers);
        return failures.OrderBy(failure => failure.Uid.Id).ToArray();
    }

    internal static bool IsReceivedFolder(IMailFolder folder)
    {
        const FolderAttributes excluded = FolderAttributes.Drafts | FolderAttributes.Sent | FolderAttributes.Junk |
            FolderAttributes.Trash | FolderAttributes.All | FolderAttributes.Flagged | FolderAttributes.Important;
        // Some namespace roots can appear in their own parent chain.
        var visited = new HashSet<IMailFolder>(ReferenceEqualityComparer.Instance);
        for (var current = folder; current is not null && visited.Add(current); current = current.ParentFolder)
            if ((current.Attributes & excluded) != 0) return false;
        return MailboxFolderPath.IsReceived(MailboxFolderPath.Normalize(folder.FullName, folder.DirectorySeparator));
    }

    private static async Task<IReadOnlyList<IMailFolder>> GetAllFoldersAsync(ImapClient client, CancellationToken cancellationToken)
    {
        var results = new List<IMailFolder>();
        foreach (var root in client.PersonalNamespaces)
        {
            var folders = await client.GetFoldersAsync(root, StatusItems.None, false, cancellationToken);
            results.AddRange(folders);
        }
        return results.DistinctBy(folder => folder.FullName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static Task<IReadOnlyList<IMailFolder>> GetAllFoldersForActionsAsync(ImapClient client, CancellationToken cancellationToken)
        => GetAllFoldersAsync(client, cancellationToken);
}

internal sealed record ImapSyncResult(int Added, int Merged, int Failed, string? Error, MailConnectionFailureKind? FailureKind = null);
