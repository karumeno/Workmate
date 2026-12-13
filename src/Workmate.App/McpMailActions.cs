using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Utils;

namespace Workmate;

internal sealed record DraftAttachmentInput(
    long? SourceEmailId,
    int? AttachmentIndex,
    string? Filename,
    string? ContentType,
    string? ContentBase64);

internal sealed record CreateDraftRequest(
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    string? BodyText,
    string? BodyHtml,
    IReadOnlyList<DraftAttachmentInput> Attachments);

internal sealed record UpdateDraftRequest(string Account, string Folder, string MessageId,
    uint? Uid, uint? UidValidity, IReadOnlyList<string>? To, IReadOnlyList<string>? Cc,
    IReadOnlyList<string>? Bcc, string? Subject, string? BodyText, string? BodyHtml,
    IReadOnlyList<DraftAttachmentInput>? Attachments);

internal sealed record ImapMessageLocation(string Account, string Folder, uint UidValidity, uint Uid);

internal sealed partial class MailStore
{
    public async Task<IReadOnlyList<ImapMessageLocation>> GetImapLocationsAsync(long emailId, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT source_key FROM email_sources WHERE email_id=$id AND source_type='imap' ORDER BY id;";
        command.Parameters.AddWithValue("$id", emailId);
        var locations = new List<ImapMessageLocation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (TryParseImapSourceKey(reader.GetString(0), out var location)) locations.Add(location!);
        return locations;
    }

    internal static bool TryParseImapSourceKey(string sourceKey, out ImapMessageLocation? location)
    {
        location = null;
        var first = sourceKey.IndexOf('|');
        var last = sourceKey.LastIndexOf('|');
        var previous = last > 0 ? sourceKey.LastIndexOf('|', last - 1) : -1;
        if (first <= 0 || previous <= first || last <= previous + 1 || last == sourceKey.Length - 1) return false;
        var account = sourceKey[..first];
        var folder = sourceKey[(first + 1)..previous];
        if (string.IsNullOrWhiteSpace(folder) ||
            !uint.TryParse(sourceKey[(previous + 1)..last], out var validity) || validity == 0 ||
            !uint.TryParse(sourceKey[(last + 1)..], out var uid) || uid == 0) return false;
        location = new(account, folder, validity, uid);
        return true;
    }
}

internal sealed class McpMailActions(LocalPaths paths, MailStore store, ProtectedProfileStore profiles)
{
    private const int MaxAttachmentCount = 20;
    private const long MaxAttachmentBytes = 25L * 1024 * 1024;
    private readonly SemaphoreSlim _draftUpdateGate = new(1);

    public async Task<object> CreateDraftAsync(CreateDraftRequest request, CancellationToken cancellationToken)
    {
        var profile = RequireImapProfile();
        var message = await BuildDraftMessageAsync(profile, request, cancellationToken);
        using var client = await ConnectAsync(profile, cancellationToken);
        var drafts = await FindDraftsFolderAsync(client, cancellationToken)
            ?? throw new InvalidOperationException("邮箱服务器没有公布草稿箱，也未找到名为 Drafts、草稿或草稿箱的目录。");
        var uid = await drafts.AppendAsync(new AppendRequest(message, MessageFlags.Draft), cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
        return new
        {
            created = true,
            sent = false,
            account = profile.EmailAddress,
            folder = drafts.FullName,
            uid = uid?.Id,
            uidValidity = uid is { Validity: > 0 } result ? (uint?)result.Validity : null,
            messageId = message.MessageId,
            attachmentCount = request.Attachments.Count
        };
    }

    public async Task<object> UpdateDraftAsync(UpdateDraftRequest request, CancellationToken cancellationToken)
    {
        if (request is { To: null, Cc: null, Bcc: null, Subject: null, BodyText: null, BodyHtml: null, Attachments: null })
            throw new ArgumentException("至少提供一个需要修改的字段。");
        var expectedId = request.MessageId.Trim().Trim('<', '>');
        if (expectedId.Length is 0 or > 998 || expectedId.Any(char.IsWhiteSpace))
            throw new ArgumentException("message_id 不是有效的草稿 Message-ID。");
        var profile = RequireImapProfile();
        if (!string.Equals(profile.EmailAddress, request.Account, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("草稿账号与当前配置的 IMAP 账号不一致。");
        await _draftUpdateGate.WaitAsync(cancellationToken);
        try
        {
            using var client = await ConnectAsync(profile, cancellationToken);
            var drafts = await FindDraftsFolderAsync(client, cancellationToken)
                ?? throw new InvalidOperationException("找不到服务器草稿箱。");
            if (!string.Equals(drafts.FullName, request.Folder, StringComparison.Ordinal))
                throw new ArgumentException("目标目录必须是当前服务器草稿箱。");
            var atomic = client.Capabilities.HasFlag(ImapCapabilities.Replace);
            if (!atomic && !client.Capabilities.HasFlag(ImapCapabilities.UidPlus))
                throw new InvalidOperationException("服务器需要支持 IMAP REPLACE 或 UIDPLUS 才能修改草稿。");
            await drafts.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
            if (request.UidValidity is uint expected && drafts.UidValidity != expected)
                throw new InvalidOperationException("草稿箱 UIDVALIDITY 已变化，请重新确定草稿位置。");
            IList<UniqueId> candidates = request.Uid is uint uid
                ? [new UniqueId(uid)]
                : await drafts.SearchAsync(SearchQuery.HeaderContains("Message-ID", expectedId), cancellationToken);
            if (candidates.Count == 0 || candidates.Count > 100)
                throw new InvalidOperationException("找不到唯一的目标草稿。");
            var matches = (await drafts.FetchAsync(candidates, MessageSummaryItems.Envelope | MessageSummaryItems.Flags, cancellationToken))
                .Where(x => string.Equals(x.Envelope?.MessageId?.Trim('<', '>'), expectedId, StringComparison.Ordinal))
                .Where(x => x.Flags is MessageFlags flags && flags.HasFlag(MessageFlags.Draft) && !flags.HasFlag(MessageFlags.Deleted))
                .ToArray();
            if (matches.Length != 1)
                throw new InvalidOperationException("目标草稿不存在、不唯一、已删除或已被更新。请核对最新草稿标识。");

            var original = matches[0];
            var message = await drafts.GetMessageAsync(original.UniqueId, cancellationToken);
            if (!string.Equals(message.MessageId?.Trim('<', '>'), expectedId, StringComparison.Ordinal))
                throw new InvalidOperationException("草稿标识与服务器记录不符。");
            await ApplyDraftUpdateAsync(message, request, cancellationToken);
            message.MessageId = MimeUtils.GenerateMessageId();
            message.Date = DateTimeOffset.Now;
            var flags = MessageFlags.Draft | (original.Flags.GetValueOrDefault() &
                (MessageFlags.Seen | MessageFlags.Answered | MessageFlags.Flagged));
            UniqueId? newUid;
            if (atomic)
                newUid = await drafts.ReplaceAsync(original.UniqueId, new ReplaceRequest(message, flags), cancellationToken);
            else
            {
                newUid = await drafts.AppendAsync(new AppendRequest(message, flags), cancellationToken);
                if (newUid is not { IsValid: true } || newUid.Value.Id == original.UniqueId.Id ||
                    (newUid.Value.Validity != 0 && newUid.Value.Validity != drafts.UidValidity))
                    throw new InvalidOperationException($"新版本未取得有效 UID，旧草稿已保留。请先到草稿箱核对新版本 {message.MessageId}。");
                try
                {
                    await drafts.AddFlagsAsync(original.UniqueId, MessageFlags.Deleted, true, cancellationToken);
                    await drafts.ExpungeAsync([original.UniqueId], cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new InvalidOperationException($"新草稿已保存（UID {newUid.Value.Id}，Message-ID {message.MessageId}），旧版本清理未确认。请先检查草稿箱再重试。", ex);
                }
            }
            // Disposing closes the connection without issuing a broad EXPUNGE.
            return new { updated = true, sent = false, account = profile.EmailAddress, folder = drafts.FullName,
                uid = newUid?.Id, uidValidity = drafts.UidValidity, messageId = message.MessageId,
                attachmentCount = message.Attachments.Count() };
        }
        finally { _draftUpdateGate.Release(); }
    }

    internal async Task ApplyDraftUpdateAsync(MimeMessage message, UpdateDraftRequest request, CancellationToken cancellationToken)
    {
        static void ReplaceAddresses(InternetAddressList addresses, IReadOnlyList<string>? values, string field)
        {
            if (values is null) return;
            addresses.Clear();
            AddAddresses(addresses, values, field);
        }
        ReplaceAddresses(message.To, request.To, "to");
        ReplaceAddresses(message.Cc, request.Cc, "cc");
        ReplaceAddresses(message.Bcc, request.Bcc, "bcc");
        if (message.To.Mailboxes.Count() + message.Cc.Mailboxes.Count() + message.Bcc.Mailboxes.Count() > 100)
            throw new ArgumentException("收件人总数不能超过100个。");
        if (request.Subject is { Length: > 998 }) throw new ArgumentException("subject 不能超过998个字符。");
        if (request.Subject is not null) message.Subject = request.Subject;
        var replaceBody = request.BodyText is not null || request.BodyHtml is not null;
        if (!replaceBody && request.Attachments is null) return;

        var builder = new BodyBuilder { TextBody = request.BodyText, HtmlBody = request.BodyHtml };
        if ((request.BodyText?.Length ?? 0) + (request.BodyHtml?.Length ?? 0) > 2_000_000)
            throw new ArgumentException("草稿正文不能超过2,000,000个字符。");
        var attachments = request.Attachments is null ? message.Attachments.ToArray() : [];
        if (request.Attachments is not null)
            await AddDraftAttachmentsAsync(builder.Attachments, request.Attachments, cancellationToken);
        if (replaceBody)
        {
            if (request.Attachments is null)
                foreach (var attachment in attachments) builder.Attachments.Add(attachment);
            message.Body = builder.ToMessageBody();
            return;
        }
        var originalBody = RemoveDraftAttachments(message.Body) ?? new TextPart("plain") { Text = "" };
        if (builder.Attachments.Count == 0) { message.Body = originalBody; return; }
        var mixed = new Multipart("mixed") { originalBody };
        foreach (var attachment in builder.Attachments) mixed.Add(attachment);
        message.Body = mixed;
    }

    private static MimeEntity? RemoveDraftAttachments(MimeEntity? part)
    {
        if (part is null || part.IsAttachment) return null;
        if (part is MultipartSigned or MultipartEncrypted)
            throw new ArgumentException("无法在保留签名或加密结构的同时替换附件。");
        if (part is Multipart multipart)
            for (var i = multipart.Count - 1; i >= 0; i--)
                if (RemoveDraftAttachments(multipart[i]) is null) multipart.RemoveAt(i);
        if (part is Multipart { Count: 0 }) return null;
        return part;
    }

    public async Task<object> SetFlaggedAsync(long emailId, bool flagged, string? folder, CancellationToken cancellationToken)
    {
        if (emailId <= 0) throw new ArgumentException("email_id 必须为正整数。");
        var profile = RequireImapProfile();
        var locations = (await store.GetImapLocationsAsync(emailId, cancellationToken))
            .Where(x => string.Equals(x.Account, profile.EmailAddress, StringComparison.OrdinalIgnoreCase))
            .Where(x => string.IsNullOrWhiteSpace(folder) || string.Equals(MailboxFolderPath.Normalize(x.Folder), MailboxFolderPath.Normalize(folder), StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToArray();
        if (locations.Length == 0)
            throw new InvalidOperationException("该数据库邮件没有当前IMAP账号对应的服务器UID；PST、Foxmail、Coremail、EML和POP3来源不能设置服务器星标。");
        var locationFolders = locations.Select(x => x.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (locationFolders.Length > 1 && string.IsNullOrWhiteSpace(folder))
            throw new InvalidOperationException("该邮件对应多个IMAP服务器位置，请根据 read_email 返回的来源指定 folder：" + string.Join("、", locations.Select(x => x.Folder).Distinct(StringComparer.OrdinalIgnoreCase)));

        using var client = await ConnectAsync(profile, cancellationToken);
        foreach (var group in locations.GroupBy(x => x.Folder, StringComparer.OrdinalIgnoreCase))
        {
            var remoteFolder = await client.GetFolderAsync(group.Key, cancellationToken);
            await remoteFolder.OpenAsync(FolderAccess.ReadWrite, cancellationToken);
            if (group.Any(x => remoteFolder.UidValidity != x.UidValidity))
                throw new InvalidOperationException("服务器目录的UIDVALIDITY已经变化，请先执行一次邮件同步后重试。");
            foreach (var location in group)
            {
                var uid = new UniqueId(location.Uid);
                if (flagged) await remoteFolder.AddFlagsAsync(uid, MessageFlags.Flagged, true, cancellationToken);
                else await remoteFolder.RemoveFlagsAsync(uid, MessageFlags.Flagged, true, cancellationToken);
            }
            await remoteFolder.CloseAsync(false, cancellationToken);
        }
        await client.DisconnectAsync(true, cancellationToken);
        return new { updated = true, emailId, flagged, account = profile.EmailAddress, folders = locationFolders, uids = locations.Select(x => x.Uid).ToArray(), updatedCount = locations.Length };
    }

    internal async Task<HashSet<long>> MarkSeenAsync(IReadOnlyList<ProcessMailTarget> targets, CancellationToken token)
    {
        var profile = RequireImapProfile();
        var byFolder = targets.SelectMany(target => target.Locations
                .Where(location => string.Equals(location.Account, profile.EmailAddress, StringComparison.OrdinalIgnoreCase))
                .Select(location => (target.EmailId, Location: location)))
            .GroupBy(item => item.Location.Folder, StringComparer.Ordinal)
            .ToArray();
        var confirmed = new HashSet<long>();
        if (byFolder.Length == 0) return confirmed;

        using var client = await ConnectAsync(profile, token);
        foreach (var group in byFolder)
        {
            IMailFolder folder;
            try { folder = await client.GetFolderAsync(group.Key, token); }
            catch (FolderNotFoundException) { continue; }
            if (!ImapSynchronizer.IsReceivedFolder(folder)) continue;
            await folder.OpenAsync(FolderAccess.ReadWrite, token);
            var byUid = group.Where(item => item.Location.UidValidity == folder.UidValidity)
                .ToLookup(item => item.Location.Uid, item => item.EmailId);
            if (folder.Access == FolderAccess.ReadWrite && folder.PermanentFlags.HasFlag(MessageFlags.Seen))
            {
                foreach (var batch in byUid.Select(grouping => new UniqueId(grouping.Key)).Chunk(500))
                {
                    var uids = await folder.SearchAsync(SearchQuery.Uids(batch).And(SearchQuery.NotDraft), token);
                    if (uids.Count == 0) continue;
                    await folder.AddFlagsAsync(uids, MessageFlags.Seen, true, token);
                    foreach (var uid in uids) confirmed.UnionWith(byUid[uid.Id]);
                }
            }
            await folder.CloseAsync(false, token);
        }
        await client.DisconnectAsync(true, token);
        return confirmed;
    }

    internal async Task<MimeMessage> BuildDraftMessageAsync(ImapProfile profile, CreateDraftRequest request, CancellationToken cancellationToken)
    {
        if (request.To.Count + request.Cc.Count + request.Bcc.Count == 0) throw new ArgumentException("to、cc、bcc 至少需要一个收件人。");
        if (request.To.Count + request.Cc.Count + request.Bcc.Count > 100) throw new ArgumentException("收件人总数不能超过100个。");
        if (request.Subject.Length > 998) throw new ArgumentException("subject 不能超过998个字符。");
        if ((request.BodyText?.Length ?? 0) + (request.BodyHtml?.Length ?? 0) > 2_000_000) throw new ArgumentException("草稿正文不能超过2,000,000个字符。");

        var message = new MimeMessage { Subject = request.Subject, Date = DateTimeOffset.Now, MessageId = MimeUtils.GenerateMessageId() };
        message.From.Add(ParseAddress(profile.EmailAddress, "发件账号"));
        AddAddresses(message.To, request.To, "to");
        AddAddresses(message.Cc, request.Cc, "cc");
        AddAddresses(message.Bcc, request.Bcc, "bcc");
        var body = new BodyBuilder { TextBody = request.BodyText, HtmlBody = request.BodyHtml };
        await AddDraftAttachmentsAsync(body.Attachments, request.Attachments, cancellationToken);
        body.TextBody ??= string.Empty;
        message.Body = body.ToMessageBody();
        return message;
    }

    private async Task AddDraftAttachmentsAsync(AttachmentCollection attachments, IReadOnlyList<DraftAttachmentInput> inputs,
        CancellationToken cancellationToken)
    {
        if (inputs.Count > MaxAttachmentCount) throw new ArgumentException($"附件不能超过{MaxAttachmentCount}个。");
        long totalBytes = 0;
        foreach (var input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes;
            string filename;
            string? contentType;
            var isReference = input.SourceEmailId.HasValue || input.AttachmentIndex.HasValue;
            var isInlineData = !string.IsNullOrWhiteSpace(input.ContentBase64);
            if (isReference == isInlineData) throw new ArgumentException("每个附件必须且只能使用 source_email_id+attachment_index 引用，或使用 filename+content_base64 上传。");
            if (isReference)
            {
                if (input.SourceEmailId is null or <= 0 || input.AttachmentIndex is null or < 0)
                    throw new ArgumentException("知识库附件引用需要有效的 source_email_id 和 attachment_index。");
                var attachment = (await store.GetEmailAttachmentsAsync(input.SourceEmailId.Value))
                    .FirstOrDefault(x => x.AttachmentIndex == input.AttachmentIndex.Value && !x.IsInline)
                    ?? throw new ArgumentException($"找不到邮件 {input.SourceEmailId} 的普通附件索引 {input.AttachmentIndex}。");
                var path = AttachmentPreviewService.ResolveAttachmentPath(paths, attachment)
                    ?? throw new InvalidOperationException($"附件 {attachment.OriginalFilename} 的本地文件不存在。");
                bytes = await File.ReadAllBytesAsync(path, cancellationToken);
                filename = attachment.OriginalFilename;
                contentType = input.ContentType ?? attachment.MimeType;
            }
            else
            {
                filename = SafeFilename(input.Filename);
                try { bytes = Convert.FromBase64String(input.ContentBase64!); }
                catch (FormatException) { throw new ArgumentException($"附件 {filename} 的 content_base64 不是有效Base64。 "); }
                contentType = input.ContentType;
            }
            totalBytes += bytes.LongLength;
            if (totalBytes > MaxAttachmentBytes) throw new ArgumentException("附件解码后的总大小不能超过25MB。");
            if (!string.IsNullOrWhiteSpace(contentType) && ContentType.TryParse(contentType, out var parsed)) attachments.Add(filename, bytes, parsed);
            else attachments.Add(filename, bytes);
        }
    }

    private ImapProfile RequireImapProfile()
    {
        ImapProfile profile;
        try { profile = profiles.Load() ?? throw new InvalidOperationException("尚未配置邮箱服务器。"); }
        catch (InvalidOperationException) { throw; }
        catch { throw new InvalidOperationException("无法读取当前邮箱服务器配置。"); }
        if (!profile.ServerType.Equals("IMAP", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("当前账号使用POP3；POP3不支持上传草稿或修改服务器邮件标记，请改用IMAP。");
        return profile;
    }

    internal static async Task<ImapClient> ConnectAsync(ImapProfile profile, CancellationToken cancellationToken)
    {
        var client = new ImapClient { Timeout = 90_000 };
        try
        {
            await client.ConnectAsync(profile.Host, profile.Port, SecureSocketOptions.SslOnConnect, cancellationToken);
            await client.AuthenticateAsync(profile.Username, profile.Password, cancellationToken);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static async Task<IMailFolder?> FindDraftsFolderAsync(ImapClient client, CancellationToken cancellationToken)
    {
        try
        {
            var special = client.GetFolder(SpecialFolder.Drafts);
            if (special is not null) return special;
        }
        catch (NotSupportedException) { }
        var folders = await ImapSynchronizer.GetAllFoldersForActionsAsync(client, cancellationToken);
        return folders.FirstOrDefault(x => x.Attributes.HasFlag(FolderAttributes.Drafts))
            ?? folders.FirstOrDefault(x => new[] { "drafts", "draft", "草稿", "草稿箱" }.Contains(x.Name, StringComparer.OrdinalIgnoreCase));
    }

    private static MailboxAddress ParseAddress(string value, string field)
        => MailboxAddress.TryParse(value, out var address) ? address : throw new ArgumentException($"{field}包含无效邮箱地址：{value}");

    private static void AddAddresses(InternetAddressList target, IEnumerable<string> values, string field)
    {
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"{field}不能包含空地址。");
            target.Add(ParseAddress(value, field));
        }
    }

    private static string SafeFilename(string? filename)
    {
        if (string.IsNullOrWhiteSpace(filename)) throw new ArgumentException("Base64附件必须提供filename。");
        var value = Path.GetFileName(filename.Trim());
        if (value.Length == 0 || value.Length > 255 || value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("附件filename无效或过长。");
        return value;
    }
}
