using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Workmate.Cloud;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;

namespace Workmate;

internal sealed class ImapWorkmateSync(LocalPaths paths, MailStore store, ProtectedProfileStore profiles)
{
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _gate = new(1);
    private Task? _worker;
    private volatile string _status = "尚未运行邮箱主页同步。";
    private long _lastCheckedAt;
    private readonly CloudWorkmateTransport _cloud = new(paths, store);

    public string Status => _status;
    public long LastCheckedAt => Interlocked.Read(ref _lastCheckedAt);
    public WorkmateSettings Settings { get; } = new(paths);

    public void Start() => _worker ??= Task.Run(RunAsync);

    public void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    internal string ResolveCloudRegion(string? region) => CloudRegion.Resolve(region ?? Settings.Load()?.CloudRegion);

    public async Task SaveSettingsAsync(string mode, bool atRoot, string? consumer, CancellationToken token, string? region = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        await _gate.WaitAsync(linked.Token);
        try
        {
            var previous = Settings.Load();
            var device = WorkmatePackage.IsDevice(previous?.Device) ? previous!.Device : Guid.NewGuid().ToString("N");
            var name = WorkmateEnrollment.ResolveConsumer(consumer);
            if (name.Length > 160) throw new ArgumentException("consumer 名称不能超过 160 个字符。");
            var cloudRegion = CloudRegion.Resolve(region ?? previous?.CloudRegion);
            var settings = new WorkmateEnrollment(mode != "off", previous?.Account ?? "", device, atRoot, name, mode,
                CloudRegion: cloudRegion);
            switch (mode)
            {
                case "mail":
                    if (profiles.Load() is not { ServerType: "IMAP" } profile)
                        throw new ArgumentException("请先配置 IMAP 邮箱。");
                    settings = settings with { Account = WorkmateEnrollment.ForAccount(profile) };
                    break;
                case "cloud":
                    var mailbox = profiles.Load()?.EmailAddress;
                    if (string.IsNullOrWhiteSpace(mailbox)) throw new ArgumentException("请先配置邮箱账号。");
                    var cloud = _cloud.Account(mailbox, cloudRegion);
                    if (cloud is not { Room: not null, ContentKey.Length: 32, VerifiedAt: { } verifiedAt } ||
                        verifiedAt.AddDays(180) <= DateTimeOffset.UtcNow)
                        throw new ArgumentException("请先完成邮箱验证。");
                    settings = settings with
                    {
                        Account = CloudWorkmateTransport.AccountScope(cloudRegion, cloud.Room), Device = cloud.Device,
                        CloudMailbox = mailbox
                    };
                    break;
                case "off":
                    break;
                default:
                    throw new ArgumentException("未知的同步方式。");
            }
            if (previous is not null && settings.Scope != previous.Scope && profiles.Load() is { } current)
            {
                var sameMailbox = previous.SyncMode == "mail" && previous.Account == WorkmateEnrollment.ForAccount(current) ||
                    previous.SyncMode == "cloud" && string.Equals(previous.CloudMailbox?.Trim(), current.EmailAddress.Trim(),
                        StringComparison.OrdinalIgnoreCase);
                if (sameMailbox && mode is "mail" or "cloud")
                    await store.CopyOwnWorkmateOperationsAsync(previous, settings, linked.Token);
            }
            Settings.Save(settings);
        }
        finally { _gate.Release(); }
        Wake();
    }

    private string ConfiguredMailbox() => profiles.Load()?.EmailAddress is { Length: > 0 } address
        ? address : throw new ArgumentException("请先配置邮箱账号。");

    public string CloudVerificationState(string? mailbox, string? region = null) =>
        string.IsNullOrWhiteSpace(mailbox) || _cloud.Account(mailbox, region) is not { } local ? "unverified" :
        local.Room is not null && local.VerifiedAt?.AddDays(180) > DateTimeOffset.UtcNow ? "ready" :
        local.Room is not null ? "expired" : "pending";

    public async Task BeginCloudVerificationAsync(CancellationToken token, string? region = null)
    {
        await _gate.WaitAsync(token);
        try
        {
            var mailbox = ConfiguredMailbox();
            var previous = Settings.Load();
            var cloudRegion = CloudRegion.Resolve(region ?? previous?.CloudRegion);
            var device = _cloud.Account(mailbox, cloudRegion)?.Device ?? previous?.Device ?? Guid.NewGuid().ToString("N");
            await _cloud.BeginVerificationAsync(mailbox, device, cloudRegion, token);
        }
        finally { _gate.Release(); }
    }

    public async Task<string> CheckCloudVerificationAsync(CancellationToken token, string? region = null)
    {
        await _gate.WaitAsync(token);
        try { return await _cloud.CheckVerificationAsync(ConfiguredMailbox(), ResolveCloudRegion(region), token); }
        finally { _gate.Release(); }
    }

    public Task<CloudPending[]> PendingCloudDevicesAsync(CancellationToken token, string? region = null) =>
        _cloud.PendingAsync(ConfiguredMailbox(), ResolveCloudRegion(region), token);

    public Task ApproveCloudDeviceAsync(string id, CancellationToken token, string? region = null) =>
        _cloud.ApproveAsync(ConfiguredMailbox(), id, ResolveCloudRegion(region), token);

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        if (_worker is not null)
        {
            try { await _worker; }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }
    }

    private async Task RunAsync()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            await _gate.WaitAsync(token);
            try
            {
                var settings = store.CurrentWorkmate();
                if (settings is null)
                    _status = Settings.Load()?.SyncMode == "cloud" ? "请为当前邮箱完成云同步验证。" : "未启用同步。";
                else if (settings.SyncMode == "cloud")
                {
                    _status = "正在检查加密云同步…";
                    _status = await _cloud.SyncAsync(settings, token);
                    Interlocked.Exchange(ref _lastCheckedAt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                }
                else if (profiles.Load() is not { } profile)
                    _status = "请先配置 IMAP 邮箱。";
                else
                {
                    _status = "正在检查同步文件夹…";
                    await SyncAsync(settings, profile, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (InvalidOperationException ex) { _status = ex.Message; }
            catch (Exception ex) when (ex is HttpRequestException or CryptographicException)
            {
                _status = "云同步失败，请检查服务器和邮箱验证状态。";
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or System.Net.Sockets.SocketException ||
                ex is ImapCommandException or MailKit.Security.AuthenticationException)
            {
                _status = "邮件同步文件夹访问失败。请检查 IMAP 连接、文件夹权限及邮箱配额。";
            }
            catch { _status = "主页同步失败。请检查邮箱配置和本地数据库。"; }
            finally { _gate.Release(); }
            await _wake.WaitAsync(TimeSpan.FromMinutes(3), token);
        }
    }

    private async Task SyncAsync(WorkmateEnrollment settings, ImapProfile profile, CancellationToken token)
    {
        EnsureEnrollment(settings, profile);
        using var client = await McpMailActions.ConnectAsync(profile, token);
        var folder = await GetSyncFolderAsync(client, settings.AtRoot, token);
        await folder.OpenAsync(FolderAccess.ReadOnly, token);
        var state = await store.ReadWorkmateStateAsync(settings.Scope, token);
        var validity = folder.UidValidity;
        var folderChanged = state.Folder != folder.FullName || state.Validity != validity;
        var last = folderChanged ? 0 : state.Uid;
        var found = last == uint.MaxValue ? [] : await folder.SearchAsync(
            SearchQuery.Uids(new UniqueIdRange(new UniqueId(last + 1), UniqueId.MaxValue)), token);
        var unread = found.Where(uid => uid.Id > last).OrderBy(uid => uid.Id).Take(501).ToArray();
        var skipped = 0;
        foreach (var batch in unread.Take(500).Chunk(50))
        {
            EnsureEnrollment(settings, profile);
            var scores = (await folder.FetchAsync(batch,
                MessageSummaryItems.UniqueId | MessageSummaryItems.Size | MessageSummaryItems.InternalDate, token))
                .ToDictionary(summary => summary.UniqueId.Id);
            foreach (var uid in batch)
            {
                WorkmatePacket? packet = null;
                if (scores.TryGetValue(uid.Id, out var summary) && summary.Size is > 0 and <= 12 * 1024 * 1024)
                {
                    var message = await folder.GetMessageAsync(uid, token);
                    if (message is not null && WorkmatePackage.IsSyncSubject(message.Subject) &&
                        message.Attachments.OfType<MimePart>().FirstOrDefault(part => WorkmatePackage.IsAttachmentName(part.FileName))
                            is { Content: not null } part)
                    {
                        using var bytes = new MemoryStream();
                        await part.Content.DecodeToAsync(bytes, token);
                        try { packet = WorkmatePackage.Open(bytes.ToArray(), settings); }
                        catch (Exception ex) when (ex is InvalidDataException or JsonException)
                        {
                            skipped++;
                        }
                    }
                }
                await store.MergeWorkmatePacketAsync(settings, folder.FullName, validity, uid.Id, packet, token,
                    summary?.InternalDate);
            }
        }
        var own = await store.ReadOwnWorkmateMailAsync(settings, folder.FullName, validity, token);
        var ownUids = own.Select(p => new UniqueId(validity, p.Uid)).ToArray();
        var present = ownUids.Length == 0 ? [] : (await folder.FetchAsync(ownUids, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, token))
            .Where(summary => summary.Flags?.HasFlag(MessageFlags.Deleted) != true).Select(summary => summary.UniqueId.Id).ToHashSet();
        await folder.CloseAsync(false, token);
        Interlocked.Exchange(ref _lastCheckedAt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        EnsureEnrollment(settings, profile);
        await store.ApplyPendingWorkmateDecisionsAsync(settings, token);
        if (unread.Length > 500)
        {
            _status = "还有同步历史待读取，下一轮继续。";
            return;
        }

        var current = own.FirstOrDefault(p => p.Version == WorkmatePackage.PeerVersion && present.Contains(p.Uid));
        if (current is not null && !client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
        {
            _status = "邮箱不支持按 UID 安全替换同步包，已暂停上传，仍可接收其他设备的同步数据。";
            return;
        }
        var publication = await store.PeerPublicationAsync(settings, token);
        var now = DateTimeOffset.Now;
        uint? keepUid = current?.Uid;
        if (current is null || now.ToUnixTimeMilliseconds() - publication.Revision >= TimeSpan.FromMinutes(10).TotalMilliseconds)
        {
            var (packet, digest) = await store.CreatePeerPacketAsync(settings, token);
            if (current is null || publication.Digest != digest || current.StoredAt < now.AddDays(-7).ToUnixTimeMilliseconds())
            {
                using var mime = CreateSyncMessage(profile, packet, now);
                EnsureEnrollment(settings, profile);
                var appended = await folder.AppendAsync(new AppendRequest(mime, MessageFlags.Seen), token);
                // A UID returned by APPEND confirms that the replacement is already on the server.
                if (appended is { } uid && uid.Validity == validity)
                    keepUid = uid.Id;
                else
                {
                    // Servers without APPENDUID can confirm the copy on the next UID scan.
                    keepUid = null;
                }
                await store.SavePeerPublicationAsync(packet, digest, token);
            }
        }
        var cleanupStatus = keepUid is uint newest
            ? await RemoveOlderOwnMailAsync(client, folder, settings, profile, validity, own, newest, token)
            : null;
        await client.DisconnectAsync(true, token);
        _status = "邮箱同步 · " + DateTime.Now.ToString("HH:mm:ss");
        if (skipped > 0) _status += $" · 有 {skipped} 个 ZIP 未通过校验。";
        if (cleanupStatus is not null) _status += " · " + cleanupStatus;
    }

    private async Task<string?> RemoveOlderOwnMailAsync(ImapClient client, IMailFolder folder, WorkmateEnrollment settings,
        ImapProfile profile, uint validity, WorkmateRetentionPacket[] own, uint newest, CancellationToken token)
    {
        var obsolete = own.Where(p => p.Uid < newest).Select(p => p.Uid).ToArray();
        if (obsolete.Length == 0) return null;
        if (!client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
            return "邮箱不支持按 UID 安全清理。";

        EnsureEnrollment(settings, profile);
        try
        {
            await folder.OpenAsync(FolderAccess.ReadWrite, token);
            if (folder.UidValidity != validity || folder.Access != FolderAccess.ReadWrite ||
                !folder.PermanentFlags.HasFlag(MessageFlags.Deleted))
                return "同步文件夹当前无法安全清理。";
            var usable = (await folder.FetchAsync([new UniqueId(validity, newest)], MessageSummaryItems.Flags, token))
                .Any(summary => summary.Flags?.HasFlag(MessageFlags.Deleted) != true);
            if (!usable) return "新同步包尚未确认，旧包暂时保留。";
            foreach (var batch in obsolete.Chunk(100))
            {
                EnsureEnrollment(settings, profile);
                var uids = batch.Select(id => new UniqueId(validity, id)).ToArray();
                await folder.AddFlagsAsync(uids, MessageFlags.Deleted, true, token);
                await folder.ExpungeAsync(uids, token);
                await store.ForgetWorkmateRetentionAsync(settings.Scope, folder.FullName, validity, batch, token);
            }
            return null;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or TimeoutException or ImapCommandException or InvalidOperationException)
        {
            return "旧同步包清理未完成，将在下次检查时重试。";
        }
        finally
        {
            if (folder.IsOpen) await folder.CloseAsync(expunge: false, token);
        }
    }

    private void EnsureEnrollment(WorkmateEnrollment settings, ImapProfile profile)
    {
        if (WorkmateEnrollment.ForAccount(profile) != settings.Account || !profile.ServerType.Equals("IMAP", StringComparison.OrdinalIgnoreCase) ||
            store.CurrentWorkmate() != settings)
            throw new InvalidOperationException("邮箱或同步设置已经变化，等待下一轮重新检查。");
    }

    private static async Task<IMailFolder> GetSyncFolderAsync(ImapClient client, bool atRoot, CancellationToken token)
    {
        var parent = atRoot
            ? client.PersonalNamespaces.Count == 0
                ? throw new InvalidOperationException("邮箱未提供可创建子文件夹的个人根目录。")
                : client.GetFolder(client.PersonalNamespaces[0])
            : await McpMailActions.FindDraftsFolderAsync(client, token)
                ?? throw new InvalidOperationException("未找到草稿箱。可在设置中明确选择邮箱根目录。");
        try { return await parent.GetSubfolderAsync(WorkmatePackage.FolderName, token); }
        catch (FolderNotFoundException)
        {
            try
            {
                return await parent.CreateAsync(WorkmatePackage.FolderName, isMessageFolder: true, token)
                    ?? throw new InvalidOperationException("无法创建同步文件夹。");
            }
            catch (ImapCommandException)
            {
                try { return await parent.GetSubfolderAsync(WorkmatePackage.FolderName, token); }
                catch (FolderNotFoundException)
                {
                    throw new InvalidOperationException("邮箱不允许在当前位置创建同步文件夹。请检查权限或在设置中选择邮箱根目录。");
                }
            }
        }
    }

    internal static MimeMessage CreateSyncMessage(ImapProfile profile, WorkmatePacket packet, DateTimeOffset timestamp)
    {
        const string timeFormat = "yyyy-MM-dd HH:mm:ss zzz";
        var machine = Environment.MachineName;
        var generatedAt = timestamp.ToString(timeFormat, CultureInfo.InvariantCulture);
        var detail = "本邮件记录本机的人工操作，例如收藏和标记已处理。";
        var detailEn = "This email records manual actions on this computer, such as saving messages or marking them processed.";
        if (packet.Projection is { } projection)
        {
            var analysisMs = projection.Home.TryGetProperty("updatedAtMs", out var updated) &&
                updated.ValueKind == JsonValueKind.Number && updated.TryGetInt64(out var ms) ? ms : 0;
            var latestMs = projection.Updates.Values.Append(analysisMs).Max();
            var consumer = WorkmateEnrollment.ResolveConsumer(packet.Authority?.Consumer);
            var analyzedAt = latestMs > 0
                ? TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(latestMs), TimeZoneInfo.Local)
                    .ToString(timeFormat, CultureInfo.InvariantCulture)
                : null;
            detail = $"本邮件同步 AI 邮件分析记录（consumer：{consumer}）。最近整理时间：{analyzedAt ?? "暂无记录"}。";
            detailEn = $"This email syncs AI mail analysis records (consumer: {consumer}). Latest analysis: {analyzedAt ?? "no recorded run"}.";
        }
        var label = packet.Version == WorkmatePackage.PeerVersion ? $"{machine} [{packet.Device}]" : machine;
        var message = new MimeMessage { Subject = WorkmatePackage.SyncSubject(label, timestamp), Date = timestamp,
            MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId() };
        if (packet.Version == WorkmatePackage.PeerVersion)
            message.Headers.Add("X-Workmate-Device", packet.Device);
        var own = MailboxAddress.Parse(profile.EmailAddress);
        message.From.Add(own);
        message.To.Add(own);
        var body = new BodyBuilder { TextBody = $"""
            这封工作助手同步邮件由计算机 {machine} 于 {generatedAt} 生成。
            {detail}
            设备标识：{packet.Device}

            请不要手工删除这封邮件。程序确认本设备的新同步包已保存后，会自动清理本设备的旧同步记录。
            这封邮件仅用于在你的设备之间同步工作助手中的 AI 分类、摘要和处理状态。
            本同步功能仅将数据写入你已配置的邮箱服务器，不向任何额外的第三方服务器传输同步数据。

            This Workmate sync email was generated by {machine} at {generatedAt}.
            {detailEn}
            Device ID: {packet.Device}

            Please do not delete this email manually. The app removes older records for this device after verifying that its replacement has been stored.
            This email is used only to sync AI categorization, summaries, and processing status in Workmate across your devices.
            This sync feature stores its data only on your configured mail server and does not send sync data to any additional third-party servers.
            """ };
        body.Attachments.Add(WorkmatePackage.TimestampedAttachmentName(timestamp), WorkmatePackage.CreateZip(packet), new ContentType("application", "zip"));
        message.Body = body.ToMessageBody();
        return message;
    }
}
