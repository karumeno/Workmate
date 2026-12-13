using Xunit;
using Microsoft.Data.Sqlite;
using MimeKit;
using Workmate.Plugin.Abstractions;
using System.Diagnostics;
using System.Drawing;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Workmate;

public sealed class MailStoreTests : IDisposable
{
    private static readonly string TestValue = Guid.NewGuid().ToString("N");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "workmate-tests", Guid.NewGuid().ToString("N"));
    private readonly LocalPaths _paths;

    public MailStoreTests()
    {
        _paths = new LocalPaths(_root);
        Directory.CreateDirectory(_paths.AttachmentDirectory);
        Directory.CreateDirectory(_paths.TempDirectory);
    }

    [Fact]
    public void ImapIncrementalSearchSkipsEmptyRangesAndHandlesMissingUidNext()
    {
        Assert.Null(ImapSynchronizer.NewMessagesQuery(100, new MailKit.UniqueId(101)));
        Assert.Null(ImapSynchronizer.NewMessagesQuery(uint.MaxValue, null));
        Assert.Same(MailKit.Search.SearchQuery.All, ImapSynchronizer.NewMessagesQuery(0, new MailKit.UniqueId(103)));
        Assert.Same(MailKit.Search.SearchQuery.All, ImapSynchronizer.NewMessagesQuery(100, null));
        var query = Assert.IsType<MailKit.Search.UidSearchQuery>(
            ImapSynchronizer.NewMessagesQuery(100, new MailKit.UniqueId(103)));
        Assert.Equal(new uint[] { 101, 102 }, query.Uids.Select(uid => uid.Id));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(null, false)]
    [InlineData("INBOX", false)]
    public async Task ImapCommitsInboxBeforeDiscoveryAndSyncsNestedFolders(string? selected, bool rejectDiscovery)
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var processed = new List<MailSyncProgress>();
        using var stream = new ImapTestStream(rejectDiscovery);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var connections = 0;
        var synchronizer = new ImapSynchronizer(store, processed.Add,
            () => new ScriptedImapClient(Interlocked.Increment(ref connections) == 1 ? stream : new ImapTestStream(rejectDiscovery)));
        var result = await synchronizer.SyncAsync(new("test@example.test", "localhost", 143,
            "user", TestValue, SyncFolders: selected is null ? null : [selected]), timeout.Token);

        Assert.True(result.Added > 0, $"{result.Error}; commands: {string.Join(", ", stream.Commands)}");
        Assert.Equal(rejectDiscovery ? 1 : 0, result.Failed);
        Assert.Equal(selected is null && !rejectDiscovery ? 2 : 1, result.Added);
        Assert.Equal(2, connections);
        var discovery = processed.Where(p => p.Stage == "列出文件夹" && p.Error is null);
        if (selected is null) Assert.Equal(1, Assert.Single(discovery).Added);
        else Assert.Empty(discovery);
        Assert.Equal(1u, (await store.GetImapCheckpointAsync("test@example.test", "INBOX", timeout.Token))?.LastUid);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImapTimeoutDoesNotBlockOtherMessagesAndRetriesAfterOtherFolders(bool failAgain)
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var fetches = new System.Collections.Concurrent.ConcurrentQueue<(string Folder, uint Uid)>();
        var failedAttempts = 0;
        var parallelDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTimedOut = false;
        bool HoldDownload(string folder, uint uid)
        {
            fetches.Enqueue((folder, uid));
            if (folder == "INBOX" && uid == 2)
            {
                parallelDownload.TrySetResult();
                return false;
            }
            return folder == "INBOX" && uid == 1 &&
                (Interlocked.Increment(ref failedAttempts) == 1 || failAgain);
        }
        void ObserveTimeout()
        {
            firstTimedOut = parallelDownload.Task.IsCompleted;
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var profile = new ImapProfile("test@example.test", "localhost", 143, "user", TestValue);
        var clock = new ImapTestClock();
        var sync = new ImapSynchronizer(store, createClient: () => new ScriptedImapClient(
            new ImapTestStream(false, 2, HoldDownload, ObserveTimeout)),
            downloadTimeout: TimeSpan.FromSeconds(1), timeProvider: clock);
        var result = await sync.SyncAsync(profile, deadline.Token);
        var order = fetches.ToArray();

        Assert.True(firstTimedOut, "The next UID must be fetched while the first UID is still waiting.");
        Assert.True(failedAttempts == 2, result.Error);
        Assert.Equal(("INBOX", 1u), order[^1]);
        Assert.Contains(("INBOX/Project", 1u), order[..^1]);
        Assert.Equal(failAgain ? 1 : 0, result.Failed);
        Assert.Equal(failAgain ? 2 : 3, result.Added);
        Assert.Equal(2u, (await store.GetImapCheckpointAsync(profile.EmailAddress, "INBOX", deadline.Token))?.LastUid);
        var backlog = await store.ReadImapRetriesAsync(profile.EmailAddress, "INBOX", 1,
            clock.GetUtcNow().ToUnixTimeMilliseconds(), 16, deadline.Token);
        Assert.Equal(failAgain ? 1 : 0, backlog.Count);
        Assert.Empty(backlog.Due);

        if (failAgain)
        {
            var reopenedStore = new MailStore(_paths);
            var recoveredFetches = new List<(string, uint)>();
            bool RecordFetch(string folder, uint uid)
            {
                lock (recoveredFetches) recoveredFetches.Add((folder, uid));
                return false;
            }
            var nextRound = new ImapSynchronizer(reopenedStore, createClient: () => new ScriptedImapClient(
                new ImapTestStream(false, 3, RecordFetch)), timeProvider: clock);
            var duringBackoff = await nextRound.SyncAsync(profile, deadline.Token);
            Assert.Equal(1, duringBackoff.Added);
            Assert.Equal(("INBOX", 3u), Assert.Single(recoveredFetches));
            Assert.Equal(3u, (await reopenedStore.GetImapCheckpointAsync(profile.EmailAddress, "INBOX", deadline.Token))?.LastUid);
            recoveredFetches.Clear();
            clock.Now = clock.Now.AddMinutes(6);
            var recovered = await nextRound.SyncAsync(profile, deadline.Token);
            Assert.Equal(1, recovered.Added);
            Assert.Equal(0, recovered.Failed);
            Assert.Equal(("INBOX", 1u), Assert.Single(recoveredFetches));
            Assert.Equal(3u, (await reopenedStore.GetImapCheckpointAsync(profile.EmailAddress, "INBOX", deadline.Token))?.LastUid);
        }
    }

    [Fact]
    public async Task ImapSlowDownloadCanFinishWhileBytesKeepArriving()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var sync = new ImapSynchronizer(store, createClient: () => new ScriptedImapClient(
            new ImapTestStream(false, fetchChunkDelay: TimeSpan.FromMilliseconds(120))),
            downloadTimeout: TimeSpan.FromMilliseconds(750));

        var elapsed = Stopwatch.StartNew();
        var result = await sync.SyncAsync(new("test@example.test", "localhost", 143, "user", TestValue,
            SyncFolders: ["INBOX"]), deadline.Token);
        Assert.True(result.Failed == 0, result.Error);
        Assert.Equal(1, result.Added);
        Assert.True(elapsed.Elapsed > TimeSpan.FromMilliseconds(750));
    }

    private sealed class ImapTestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ScriptedImapClient(Stream stream) : MailKit.Net.Imap.ImapClient
    {
        public override Task ConnectAsync(string host, int port, MailKit.Security.SecureSocketOptions options,
            CancellationToken cancellationToken = default)
            => base.ConnectAsync(stream, host, port, MailKit.Security.SecureSocketOptions.None, cancellationToken);
    }

    private sealed class ImapTestStream(bool rejectDiscovery, int inboxMessages = 1,
        Func<string, uint, bool>? holdDownload = null, Action? timedOut = null, TimeSpan? fetchChunkDelay = null) : Stream
    {
        private readonly Queue<byte> _response = new("* OK [CAPABILITY IMAP4rev1] test server\r\n"u8.ToArray());
        private readonly List<byte> _request = [];
        private string _folder = "INBOX";
        private bool _holdResponse;
        private bool _slowResponse;
        public List<string> Commands { get; } = [];

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = Math.Min(count, _response.Count);
            for (var index = 0; index < read; index++) buffer[offset + index] = _response.Dequeue();
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            if (!_holdResponse)
            {
                if (!_slowResponse) return Read(buffer, offset, count);
                await Task.Delay(fetchChunkDelay!.Value, token);
                var size = Read(buffer, offset, Math.Min(count, 256));
                _slowResponse = _response.Count > 0;
                return size;
            }

            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { timedOut?.Invoke(); throw; }
            return 0;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            foreach (var value in buffer.AsSpan(offset, count))
            {
                _request.Add(value);
                if (value != (byte)'\n') continue;
                var line = System.Text.Encoding.UTF8.GetString(_request.ToArray()).TrimEnd('\r', '\n');
                _request.Clear();
                var split = line.IndexOf(' ');
                var tag = line[..split];
                var command = line[(split + 1)..];
                Commands.Add(command);
                var response = Reply(tag, command);
                foreach (var responseByte in System.Text.Encoding.UTF8.GetBytes(response)) _response.Enqueue(responseByte);
            }
        }

        private string Reply(string tag, string command)
        {
            var ok = $"{tag} OK completed\r\n";
            if (command == "CAPABILITY") return "* CAPABILITY IMAP4rev1\r\n" + ok;
            if (command.StartsWith("LOGIN ", StringComparison.Ordinal))
                return $"{tag} OK [CAPABILITY IMAP4rev1] authenticated\r\n";
            if (command.StartsWith("LIST ", StringComparison.Ordinal))
            {
                if (command.Contains('*') || command.Contains('%'))
                    return rejectDiscovery ? $"{tag} NO folder enumeration unavailable\r\n"
                        : "* LIST (\\HasNoChildren) \"/\" INBOX\r\n* LIST (\\HasNoChildren) \"/\" INBOX/Project\r\n" + ok;
                if (command.Contains("INBOX/Project", StringComparison.OrdinalIgnoreCase))
                    return "* LIST (\\HasNoChildren) \"/\" INBOX/Project\r\n" + ok;
                return command.Contains("INBOX", StringComparison.OrdinalIgnoreCase)
                    ? "* LIST (\\HasNoChildren) \"/\" INBOX\r\n" + ok
                    : "* LIST (\\Noselect) \"/\" \"\"\r\n" + ok;
            }
            if (command.StartsWith("EXAMINE ", StringComparison.Ordinal))
            {
                _folder = command[8..].Trim('"');
                var count = _folder == "INBOX" ? inboxMessages : 1;
                return $"* FLAGS (\\Seen \\Draft)\r\n* {count} EXISTS\r\n* 0 RECENT\r\n* OK [UIDVALIDITY 1] validity\r\n"
                    + $"* OK [UIDNEXT {count + 1}] next\r\n{tag} OK [READ-ONLY] examined\r\n";
            }
            if (command.StartsWith("UID SEARCH ", StringComparison.Ordinal))
            {
                var count = _folder == "INBOX" ? inboxMessages : 1;
                var ids = Enumerable.Range(1, count);
                if (command.EndsWith(" ALL", StringComparison.Ordinal))
                    return $"* SEARCH {string.Join(" ", ids)}\r\n" + ok;
                if (command.StartsWith("UID SEARCH UID ", StringComparison.Ordinal))
                {
                    var requested = command["UID SEARCH UID ".Length..].Split(':');
                    var first = int.Parse(requested[0], System.Globalization.CultureInfo.InvariantCulture);
                    var last = int.Parse(requested[^1], System.Globalization.CultureInfo.InvariantCulture);
                    var matches = ids.Where(id => id >= first && id <= last);
                    return $"* SEARCH {string.Join(" ", matches)}\r\n" + ok;
                }
                return "* SEARCH\r\n" + ok;
            }
            if (command.StartsWith("UID FETCH ", StringComparison.Ordinal))
            {
                var uid = uint.Parse(command.Split(' ')[2], System.Globalization.CultureInfo.InvariantCulture);
                if (holdDownload?.Invoke(_folder, uid) == true)
                {
                    _holdResponse = true;
                    return "";
                }
                var id = _folder.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? $"inbox-{uid}" : "nested";
                var body = fetchChunkDelay is null ? $"{id} body" :
                    string.Join("\r\n", Enumerable.Repeat("This test message arrives a little at a time.", 60));
                _slowResponse = fetchChunkDelay is not null;
                var message = $"From: sender@example.test\r\nTo: test@example.test\r\nSubject: {id}\r\nMessage-ID: <{id}@example.test>\r\nDate: Tue, 8 Dec 2026 12:00:00 +0000\r\n\r\n{body}\r\n";
                return $"* {uid} FETCH (UID {uid} BODY[] {{{message.Length}}}\r\n{message})\r\n" + ok;
            }
            return command == "LOGOUT" ? "* BYE\r\n" + ok : $"{tag} BAD unexpected test command\r\n";
        }
    }

    [Fact]
    public async Task DeferredAttachmentRetryAndOcrHandoffHaveWakeups()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var eml = await CreateMessageWithAttachmentAsync("<queued-pdf@example.test>", "PDF", "正文", "scan.pdf", [1, 2, 3, 4]);
        await store.ImportEmlAsync(eml, "eml", "queued-pdf", "Imported");
        var token = CancellationToken.None;
        var pending = Assert.Single(await store.GetPendingAttachmentsAsync(10, token));
        var checkedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await store.SaveConversionAsync(pending, "failed", null, "test", "retry later", token);
        Assert.Empty(await store.GetPendingAttachmentsAsync(10, token));
        Assert.InRange(await store.GetAttachmentRetryDelayAsync("pending", checkedAt, token), 1, 120_000);

        Task<IReadOnlyList<PendingOcrAttachment>>? queued = null;
        store.OcrAttachmentQueued += () => queued = store.GetPendingOcrAttachmentsAsync(10, token);
        await store.SaveConversionAsync(pending, "ocr_pending", null, "requires_ocr", null, token);

        Assert.NotNull(queued);
        Assert.Equal(pending.FileId, Assert.Single(await queued).FileId);
        Assert.Equal(Timeout.Infinite, await store.GetAttachmentRetryDelayAsync("pending", checkedAt, token));
    }

    [Fact]
    public void MailboxCheckWakesAttachmentsIfTheMailboxWasRead()
    {
        var scheduler = new ImapScheduler(new MailStore(_paths), new ProtectedProfileStore(_paths));
        var checks = 0;
        scheduler.MailboxChecked += () => checks++;

        scheduler.HandleResult(new ImapSyncResult(0, 0, 1, "network", MailConnectionFailureKind.Network));
        Assert.Equal(0, checks);
        scheduler.HandleResult(new ImapSyncResult(0, 0, 0, null));
        scheduler.HandleResult(new ImapSyncResult(1, 0, 1, "network", MailConnectionFailureKind.Network));
        Assert.Equal(2, checks);
    }

    [Fact]
    public async Task LegacyMailCanBeFollowedTrackedAndReprioritizedWithoutAgentLabels()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var mail = await store.ImportEmlAsync(await CreateMessageAsync("review@example.test", "合同评审", "请审核", false));
        var date = DateOnly.FromDateTime(DateTime.Now);
        await store.SaveMailHomeAsync(new(MailHomeEndpoints.Iso(date), [new(mail.EmailId, "strong", "合同", "请审核")], [], []), default);
        await store.SaveFocusDecisionAsync(new("topic", "合同", "follow"), default);
        await store.SaveFocusDecisionAsync(new("trackEmail", mail.EmailId.ToString(), "enabled"), default);
        await store.SaveFocusDecisionAsync(new("trackEmail", mail.EmailId.ToString(), "enabled"), default);
        foreach (var level in new[] { "medium", "weak", "medium", "strong" })
        {
            await store.SaveFocusDecisionAsync(new("level", mail.EmailId.ToString(), level), default);
            var home = JsonSerializer.SerializeToElement(await store.ReadMailHomeAsync(date, new(date.Year,date.Month,1),date,default));
            var email = Assert.Single(home.GetProperty("emails").EnumerateArray());
            Assert.Equal(level,email.GetProperty("level").GetString());
            Assert.Equal("合同",Assert.Single(email.GetProperty("topics").EnumerateArray()).GetString());
            var focus = home.GetProperty("focus");
            Assert.Equal("follow",Assert.Single(focus.GetProperty("sentTopics").EnumerateArray()).GetProperty("decision").GetString());
            Assert.Equal($"manual-email-{mail.EmailId}",Assert.Single(focus.GetProperty("trackedIssues").EnumerateArray()).GetProperty("key").GetString());
        }
    }

    [Fact]
    public async Task FocusTracksPartialDeliveryAndReplaysIncrementalBatch()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var sent = await store.ImportEmlAsync(await CreateMessageAsync("focus-sent@example.test", "预算", "请交修订表", false),
            "imap", "sent-budget", "Sent Items");
        var context = JsonSerializer.SerializeToElement(await store.ReadFocusContextAsync("workbuddy", default));
        var policy = context.GetProperty("PolicyVersion").GetInt64();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var day = MailHomeEndpoints.Iso(today);
        var bootstrap = new FocusUpdate("workbuddy", "bootstrap", "seed", policy, null, null, true, null,
            [new("budget", "预算", "我向两部门索要修订表", MailHomeEndpoints.Iso(today.AddDays(-29)), day, [sent.EmailId])],
            [new("collect", "budget", "收齐修订表", "active", true, day, "汇总人", "两份修订表", null, [sent.EmailId])],
            [new("finance", "collect", sent.EmailId, "finance", "财务部", "table", "修订表", "waiting", null),
             new("procurement", "collect", sent.EmailId, "procurement", "采购部", "table", "修订表", "waiting", null)],
            null, null, null);
        await store.SaveFocusUpdateAsync(bootstrap, default);
        await store.SaveFocusDecisionAsync(new("track", "collect", "enabled"), default);
        var reply = await store.ImportEmlAsync(await CreateMessageAsync("focus-reply@example.test", "修订表", "财务部已交", false));
        var page = JsonSerializer.SerializeToElement(await store.ReadFocusChangesAsync("workbuddy", 100, default));
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        var update = new FocusUpdate("workbuddy", "changes", "reply", policy, page.GetProperty("fromCursor").GetInt64(),
            page.GetProperty("toCursor").GetInt64(), false,
            [new(reply.EmailId, item.GetProperty("revision").GetInt64(), "strong", 3, "预算", "财务部已交",
                ["budget"], ["review"], ["collect"])], null, null, null,
            [new("finance", "submitted", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "fulfilled", "财务部已交", reply.EmailId)],
            null, null);
        var first = await store.SaveFocusUpdateAsync(update, default);
        Assert.Equal(first.GetRawText(), (await store.SaveFocusUpdateAsync(update, default)).GetRawText());
        await Assert.ThrowsAsync<FocusConflict>(() => store.SaveFocusUpdateAsync(update with { BatchId = "other" }, default));
        await store.SaveFocusDecisionAsync(new("topic", "budget", "follow"), default);
        await store.SaveFocusDecisionAsync(new("open", reply.EmailId.ToString(), "yes"), default);
        await store.SaveFocusDecisionAsync(new("open", reply.EmailId.ToString(), "yes"), default);
        var home = JsonSerializer.SerializeToElement(await store.ReadMailHomeAsync(today, new(today.Year, today.Month, 1), today, default));
        var tracked = Assert.Single(home.GetProperty("focus").GetProperty("trackedIssues").EnumerateArray());
        Assert.Equal(1, tracked.GetProperty("fulfilled").GetInt32());
        Assert.Equal(2, tracked.GetProperty("total").GetInt32());
        var classified = Assert.Single(home.GetProperty("emails").EnumerateArray());
        Assert.InRange(classified.GetProperty("displayScore").GetDouble(), 3.549, 3.551);
        await store.SaveFocusDecisionAsync(new("track", "collect", "closed"), default);
        var closed = JsonSerializer.SerializeToElement(await store.ReadMailHomeAsync(today.AddDays(1),
            new(today.Year, today.Month, 1), today, default));
        Assert.Empty(closed.GetProperty("focus").GetProperty("trackedIssues").EnumerateArray());
        Assert.Single(closed.GetProperty("focus").GetProperty("trackingHistory").EnumerateArray());
    }

    [Fact]
    public void WorkmateMessageUsesLocalTimestampAndBilingualBody()
    {
        var stamp = new DateTimeOffset(2026, 11, 27, 15, 4, 5, TimeSpan.FromHours(8));
        var profile = new ImapProfile("test@example.test", "imap.example.test", 993, "test", TestValue);
        var enrollment = new WorkmateEnrollment(true, WorkmateEnrollment.ForAccount(profile), Guid.NewGuid().ToString("N"), false);
        var authority = new WorkmateAuthority(1, enrollment.Device, "desk-agent");
        var analyzedAt = stamp.AddMinutes(-7);
        var projection = new WorkmateProjection(JsonSerializer.SerializeToElement(new { updatedAtMs = analyzedAt.ToUnixTimeMilliseconds() }),
            [], [], 1, enrollment.Device, 1);
        var packet = new WorkmatePacket(WorkmatePackage.Version, enrollment.Scope, enrollment.Device, authority, projection, []);
        using var message = ImapWorkmateSync.CreateSyncMessage(profile, packet, stamp);
        Assert.Equal($"工作助手同步 · {Environment.MachineName} · 2026-11-27 15:04:05", message.Subject);
        Assert.True(WorkmatePackage.IsSyncSubject(message.Subject));
        Assert.True(WorkmatePackage.IsSyncSubject("Workmate Synchronization v2"));
        Assert.False(WorkmatePackage.IsSyncSubject("工作助手"));
        var part = Assert.IsType<MimePart>(Assert.Single(message.Attachments));
        Assert.Equal("workmate-sync-20261127150405.zip", part.FileName);
        Assert.Equal("application/zip", part.ContentType.MimeType);
        Assert.True(WorkmatePackage.IsAttachmentName(part.FileName));
        Assert.True(WorkmatePackage.IsAttachmentName("workmate-sync.zip"));
        Assert.False(WorkmatePackage.IsAttachmentName("workmate-sync-20261127250405.zip"));
        Assert.StartsWith($"这封工作助手同步邮件由计算机 {Environment.MachineName} 于 2026-11-27 15:04:05 +08:00 生成。", message.TextBody);
        Assert.Contains("最近整理时间：" +
            analyzedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture), message.TextBody);
        Assert.Contains("consumer: desk-agent", message.TextBody);
        Assert.Contains("请不要手工删除", message.TextBody);
        Assert.Contains("不向任何额外的第三方服务器", message.TextBody);
        Assert.Contains("Please do not delete this email manually", message.TextBody);
        Assert.Contains("does not send sync data to any additional third-party servers", message.TextBody);
        using var decisionMessage = ImapWorkmateSync.CreateSyncMessage(profile, packet with { Projection = null }, stamp);
        Assert.Contains("本机的人工操作", decisionMessage.TextBody);
        Assert.DoesNotContain("最近整理时间", decisionMessage.TextBody);
    }

    [Fact]
    public async Task WorkmateUpgradeReplaysSkippedSyncPacketsOnce()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var publisher = Guid.NewGuid().ToString("N");
        var settings = new WorkmateEnrollment(true, "imap.example.test|993|test@example.test", Guid.NewGuid().ToString("N"), true);
        var authority = new WorkmateAuthority(1, publisher, "agent");
        var oldProjection = new WorkmateProjection(JsonSerializer.SerializeToElement(new { }), [], [], 1, publisher, 1);
        var packet = new WorkmatePacket(WorkmatePackage.Version, settings.Scope, publisher, authority, oldProjection, []);
        const string folder = "Workmate Synchronization";
        await store.MergeWorkmatePacketAsync(settings, folder, 42, 1, packet, default);
        await store.MergeWorkmatePacketAsync(settings, folder, 42, 2, null, default);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _paths.DatabasePath }.ToString()))
        {
            await db.OpenAsync();
            using var command = db.CreateCommand();
            command.CommandText = "DELETE FROM schema_migrations WHERE version>=28";
            await command.ExecuteNonQueryAsync();
        }

        await new MailStore(_paths).InitializeAsync();
        var restored = await store.ReadWorkmateStateAsync(settings.Scope, default);
        Assert.Equal(0u, restored.Uid);
        Assert.Equal(authority, restored.Authority);
        Assert.Equal(1, restored.Projection?.Sequence);
        await store.MergeWorkmatePacketAsync(settings, folder, 42, 2,
            packet with { Projection = oldProjection with { Sequence = 2 } }, default);
        await new MailStore(_paths).InitializeAsync();
        var updated = await store.ReadWorkmateStateAsync(settings.Scope, default);
        Assert.Equal(2u, updated.Uid);
        Assert.Equal(2, updated.Projection?.Sequence);
    }

    [Fact]
    public async Task WorkmateCleanupKeepsPackagesThatStillContainUniqueState()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var source = Guid.NewGuid().ToString("N");
        var settings = new WorkmateEnrollment(true, "imap.example.test|993|test@example.test", source, false);
        var authority = new WorkmateAuthority(1, source, "workbuddy");
        var day = DateOnly.FromDateTime(DateTime.Now);
        var oldProjection = (await store.CaptureWorkmateProjectionAsync(authority, day, default)) with { Sequence = 1 };
        var common = new WorkmateDecision("task", "common", "ignored", 10, source, null);
        var unique = new WorkmateDecision("task", "unique", "completed", 11, source, null);
        var packet = new WorkmatePacket(WorkmatePackage.Version, settings.Scope, source, authority, oldProjection, [common]);
        const string folder = "Drafts/Workmate Synchronization";
        const uint validity = 12;
        var now = DateTimeOffset.UtcNow;
        var old = now.AddDays(-9);
        await store.MergeWorkmatePacketAsync(settings, folder, validity, 1, packet, default, old);
        await store.MergeWorkmatePacketAsync(settings, folder, validity, 2, packet with { Projection = null, Decisions = [unique] }, default, old);
        await store.MergeWorkmatePacketAsync(settings, folder, validity, 3, null, default, old);
        await store.MergeWorkmatePacketAsync(settings, folder, validity, 4, packet with
        {
            Projection = oldProjection with { Sequence = 2 },
            Decisions = [common with { Clock = 12 }]
        }, default, now.AddDays(-1));

        HashSet<uint> mailbox = [1, 2, 3, 4];
        var cutoff = now.AddDays(-7);
        Assert.Equal(new uint[] { 1 }, await store.FindObsoleteWorkmateUidsAsync(settings.Scope, folder, validity, mailbox, mailbox, cutoff, default));
        Assert.Empty(await store.FindObsoleteWorkmateUidsAsync(settings.Scope, folder, validity, mailbox, [1, 2, 3], cutoff, default));
        Assert.Empty(await store.FindObsoleteWorkmateUidsAsync(settings.Scope, folder, validity + 1, mailbox, mailbox, cutoff, default));
        await store.ForgetWorkmateRetentionAsync(settings.Scope, folder, validity, [1], default);
        Assert.Empty(await store.FindObsoleteWorkmateUidsAsync(settings.Scope, folder, validity, mailbox, mailbox, cutoff, default));
    }

    [Fact]
    public async Task MailHomeRepairsLegacySubjectsInLocalRowsAndExistingWorkmateSnapshots()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        const string normal = "Re: Fw: 【外部邮件】 LAST REMINDER";
        const string legacy = "Re: Fw: 【\u00cd\u00e2\u00b2\u00bf\u00d3\u00ca\u00bc\u00fe】 LAST REMINDER";
        var message = await CreateMessageAsync("legacy-home-subject@example.test", normal, "body", false);
        var email = await store.ImportEmlAsync(message, "imap", "legacy-subject", "Sent Items");
        await store.ImportEmlAsync(message, "imap", "legacy-subject-received", "Inbox");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _paths.DatabasePath }.ToString()))
        {
            await db.OpenAsync();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE emails SET subject=$subject WHERE id=$id;";
            command.Parameters.AddWithValue("$subject", legacy);
            command.Parameters.AddWithValue("$id", email.EmailId);
            await command.ExecuteNonQueryAsync();
        }
        var today = DateOnly.FromDateTime(DateTime.Now);
        var date = MailHomeEndpoints.Iso(today);
        var month = new DateOnly(today.Year, today.Month, 1);
        var policy = await store.ReadMailAgentPolicyAsync();
        await store.ReadFocusContextAsync("workbuddy", default);
        await store.SaveFocusUpdateAsync(new FocusUpdate("workbuddy", "bootstrap", "legacy-subject", policy.PolicyVersion,
            null, null, true, null, [new("delivery", "交付", "已发送交付提醒", date, date, [email.EmailId])],
            null, null, null, null, null), default);
        await store.SaveMailHomeAsync(new(date, [new(email.EmailId, "strong", "交付", null)], null, null), default);

        void CheckTitles(JsonElement view)
        {
            Assert.Equal(normal, Assert.Single(view.GetProperty("emails").EnumerateArray()).GetProperty("subject").GetString());
            var topic = Assert.Single(view.GetProperty("focus").GetProperty("sentTopics").EnumerateArray());
            Assert.Equal(normal, Assert.Single(topic.GetProperty("evidenceEmails").EnumerateArray()).GetProperty("subject").GetString());
        }
        CheckTitles(JsonSerializer.SerializeToElement(await store.ReadMailHomeAsync(today, month, today, default), WorkmatePackage.Json));

        var profile = new ImapProfile("test@example.test", "imap.example.test", 993, "test@example.test", TestValue);
        var settings = new WorkmateEnrollment(true, WorkmateEnrollment.ForAccount(profile), Guid.NewGuid().ToString("N"), false);
        var publisher = Guid.NewGuid().ToString("N");
        var authority = new WorkmateAuthority(1, publisher, "workbuddy");
        var snapshot = await store.CaptureWorkmateProjectionAsync(authority, today, default);
        var oldHome = JsonNode.Parse(snapshot.Home.GetRawText())!;
        oldHome["emails"]![0]!["subject"] = legacy;
        oldHome["focus"]!["sentTopics"]![0]!["evidenceEmails"]![0]!["subject"] = legacy;
        new ProtectedProfileStore(_paths).Save(profile);
        new WorkmateSettings(_paths).Save(settings);
        await store.MergeWorkmatePacketAsync(settings, "Workmate Synchronization", 42, 1,
            new(WorkmatePackage.Version, settings.Scope, publisher, authority,
                snapshot with { Home = JsonSerializer.SerializeToElement(oldHome), Sequence = 1 }, []), default);
        var synced = JsonSerializer.SerializeToElement(await store.ReadMailHomeAsync(today, month, today, default));
        CheckTitles(synced);
        Assert.Equal(email.EmailId, synced.GetProperty("emails")[0].GetProperty("emailId").GetInt64());
    }

    [Fact]
    public async Task WorkmateCopiesHomeAndMergesLocalActionsWithoutReusingEmailIds()
    {
        var a = new MailStore(_paths);
        var second = new LocalPaths(Path.Combine(_root, "second"));
        var b = new MailStore(second);
        await a.InitializeAsync();
        await b.InitializeAsync();
        var profile = new ImapProfile("test@example.test", "imap.example.test", 993, "test@example.test", TestValue);
        var enrollmentA = new WorkmateEnrollment(true, WorkmateEnrollment.ForAccount(profile), Guid.NewGuid().ToString("N"), false);
        Assert.Equal(Environment.MachineName, WorkmateEnrollment.ResolveConsumer(enrollmentA.Consumer));
        var enrollmentB = enrollmentA with { Device = Guid.NewGuid().ToString("N"), Consumer = "receiver" };
        const string folder = "Drafts/Workmate Synchronization";
        new ProtectedProfileStore(_paths).Save(profile);
        new ProtectedProfileStore(second).Save(profile);
        new WorkmateSettings(_paths).Save(enrollmentA);
        new WorkmateSettings(second).Save(enrollmentB);
        Assert.Equal("receiver", new WorkmateSettings(second).Load()?.Consumer);
        await a.ClaimWorkmatePublisherAsync(enrollmentA, "workbuddy", default);
        var mailFile = await CreateMessageAsync("workmate-test@example.test", "交付确认", "请确认周五交付安排。", false);
        var mailA = await a.ImportEmlAsync(mailFile);
        await b.ImportEmlAsync(await CreateMessageAsync("workmate-other@example.test", "不同邮件", "作为不同编号的测试数据", false));
        var day = DateOnly.FromDateTime(DateTime.Now);
        var month = new DateOnly(day.Year, day.Month, 1);
        var date = MailHomeEndpoints.Iso(day);
        var run = new MailHomeRun(date,
            [new(mailA.EmailId, "strong", "交付", "需要跟进", "交付已排到周五。")],
            [new("delivery", date, "确认交付时间", "14:00", null, mailA.EmailId, null),
             new("future", MailHomeEndpoints.Iso(month.AddMonths(2)), "下一工期协调", null, null, mailA.EmailId, null)],
            [new("check-delivery", "核对交付", date, mailA.EmailId, null)], Consumer: "workbuddy");
        await a.SaveMailHomeAsync(run with { Consumer = "codex" }, default);
        var authority = (await a.ReadWorkmateStateAsync(enrollmentA.Scope, default)).Authority!;
        await a.SaveMailHomeAsync(run with { Emails = [run.Emails[0] with { Summary = null }] }, default);
        var withoutSummary = await a.CaptureWorkmateProjectionAsync(authority, day, default);
        Assert.Equal(JsonValueKind.Null, withoutSummary.Home.GetProperty("emails")[0].GetProperty("summary").ValueKind);
        await a.SaveMailHomeAsync(run, default);
        var oldDay = day.AddDays(-12);
        var oldPath = await CreateMessageAsync("workmate-old@example.test", "早期邮件", "持续中的待办", false);
        var oldMessage = await MimeMessage.LoadAsync(oldPath);
        oldMessage.Date = DateTimeOffset.Now.AddDays(-12);
        await oldMessage.WriteToAsync(oldPath);
        var oldMail = await a.ImportEmlAsync(oldPath);
        await a.SaveMailHomeAsync(new(MailHomeEndpoints.Iso(oldDay),
            [new(oldMail.EmailId, "weak", "历史", null)], null,
            [new("still-open", "已超过七天的待办", null, oldMail.EmailId, null)], Consumer: "workbuddy"), default);
        var snapshot = (await a.CaptureWorkmateProjectionAsync(authority, day, default)) with { Sequence = 1 };
        var sameSnapshot = (await a.CaptureWorkmateProjectionAsync(authority, day, default)) with { Sequence = 1 };
        Assert.Equal(JsonSerializer.Serialize(snapshot, WorkmatePackage.Json), JsonSerializer.Serialize(sameSnapshot, WorkmatePackage.Json));
        var original = new WorkmatePacket(WorkmatePackage.Version, enrollmentA.Scope, enrollmentA.Device, authority, snapshot, []);
        var zip = WorkmatePackage.CreateZip(original);
        using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
        using (var file = Assert.Single(archive.Entries).Open())
        using (var json = await JsonDocument.ParseAsync(file))
            Assert.Equal("交付已排到周五。", json.RootElement.GetProperty("projection").GetProperty("home")
                .GetProperty("emails")[0].GetProperty("summary").GetString());
        var decoded = WorkmatePackage.Open(zip, enrollmentB);
        Assert.Throws<InvalidDataException>(() => WorkmatePackage.Open(zip, enrollmentB with { Account = "another-account" }));
        Assert.Throws<InvalidDataException>(() => WorkmatePackage.Open(new byte[] { 1, 2, 3 }, enrollmentB));
        var incompleteHome = snapshot with { Home = JsonSerializer.SerializeToElement(new { timeZone = "UTC" }) };
        Assert.Throws<InvalidDataException>(() => WorkmatePackage.Open(
            WorkmatePackage.CreateZip(original with { Projection = incompleteHome }), enrollmentB));
        await a.SavePublishedWorkmateAsync(enrollmentA, original, "one", default);
        await b.MergeWorkmatePacketAsync(enrollmentB, folder, 42, 1, decoded, default);

        async Task<JsonElement> View(MailStore store, DateOnly? calendarMonth = null) =>
            JsonSerializer.SerializeToElement(await store.ReadMailHomeAsync(day, calendarMonth ?? month, day, default));

        var beforeImport = await View(b);
        Assert.Equal("workbuddy", beforeImport.GetProperty("consumer").GetString());
        var pendingEmail = Assert.Single(beforeImport.GetProperty("emails").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, pendingEmail.GetProperty("emailId").ValueKind);
        Assert.Equal("交付已排到周五。", pendingEmail.GetProperty("summary").GetString());
        Assert.Equal("需要跟进", pendingEmail.GetProperty("reason").GetString());
        Assert.Single((await View(b, month.AddMonths(2))).GetProperty("events").EnumerateArray());
        var mailB = await b.ImportEmlAsync(mailFile);
        Assert.NotEqual(mailA.EmailId, mailB.EmailId);
        var remapped = await View(b);
        Assert.Equal(mailB.EmailId, remapped.GetProperty("emails")[0].GetProperty("emailId").GetInt64());
        Assert.Equal(mailB.EmailId, remapped.GetProperty("events")[0].GetProperty("sourceEmailId").GetInt64());
        await b.SaveMailHomeAsync(run with { Consumer = "codex" }, default);

        await a.SaveProcessedMailAsync([mailA.EmailId], default);
        await b.SaveFocusDecisionAsync(new("saved", mailB.EmailId.ToString(), "yes"), default);
        Assert.True(await b.SaveMailHomeTaskDecisionAsync(new("check-delivery", "ignored"), default));
        var start = MailHomeEndpoints.DayBounds(day.AddDays(-6)).Start;
        var aChanges = await a.ReadOwnWorkmateDecisionsAsync(enrollmentA, start, default);
        var bChanges = await b.ReadOwnWorkmateDecisionsAsync(enrollmentB, start, default);
        var followUp = new WorkmatePacket(WorkmatePackage.Version, enrollmentB.Scope, enrollmentB.Device, authority, null, bChanges);
        await a.MergeWorkmatePacketAsync(enrollmentA, folder, 42, 2, followUp, default);
        await b.MergeWorkmatePacketAsync(enrollmentB, folder, 42, 2, original with { Decisions = aChanges }, default);
        await a.ApplyPendingWorkmateDecisionsAsync(enrollmentA, default);
        await b.ApplyPendingWorkmateDecisionsAsync(enrollmentB, default);
        foreach (var device in new[] { a, b })
        {
            var view = await View(device);
            var item = Assert.Single(view.GetProperty("emails").EnumerateArray());
            Assert.True(item.GetProperty("processed").GetBoolean());
            Assert.True(item.GetProperty("saved").GetBoolean());
            Assert.Equal("still-open", Assert.Single(view.GetProperty("tasks").EnumerateArray()).GetProperty("key").GetString());
        }

        await b.SaveFocusDecisionAsync(new("saved", mailB.EmailId.ToString(), "no"), default);
        var cancel = await b.ReadOwnWorkmateDecisionsAsync(enrollmentB, start, default);
        await a.MergeWorkmatePacketAsync(enrollmentA, folder, 42, 3, followUp with { Decisions = cancel }, default);
        await a.MergeWorkmatePacketAsync(enrollmentA, folder, 42, 4, followUp, default);
        Assert.False((await View(a)).GetProperty("emails")[0].GetProperty("saved").GetBoolean());

        await b.ClaimWorkmatePublisherAsync(enrollmentB, "codex", default);
        var newAuthority = (await b.ReadWorkmateStateAsync(enrollmentB.Scope, default)).Authority!;
        var inherited = await b.CaptureWorkmateProjectionAsync(newAuthority, day, default);
        Assert.Equal("交付已排到周五。", inherited.Home.GetProperty("emails")[0].GetProperty("summary").GetString());
        Assert.Equal(2, inherited.Home.GetProperty("events").GetArrayLength());
        Assert.Contains(inherited.Home.GetProperty("tasks").EnumerateArray(),
            task => task.GetProperty("key").GetString() == "still-open");
        await b.SaveMailHomeAsync(run with
        {
            Consumer = "codex",
            Emails = [new(mailB.EmailId, "medium", "交付", "已收到回复", "排期已确认。")],
            Events = [new("delivery", date, "", null, null, null, "cancelled")],
            Tasks = null
        }, default);
        var takeover = (await b.CaptureWorkmateProjectionAsync(newAuthority, day, default)) with { Sequence = 2 };
        Assert.Equal("排期已确认。", takeover.Home.GetProperty("emails")[0].GetProperty("summary").GetString());
        Assert.Equal("future", Assert.Single(takeover.Home.GetProperty("events").EnumerateArray()).GetProperty("key").GetString());
        await a.MergeWorkmatePacketAsync(enrollmentA, folder, 42, 5,
            followUp with { Authority = newAuthority, Projection = takeover, Decisions = [] }, default);
        await a.MergeWorkmatePacketAsync(enrollmentA, folder, 43, 1, original, default);
        var state = await a.ReadWorkmateStateAsync(enrollmentA.Scope, default);
        Assert.Equal(newAuthority, state.Authority);
        Assert.Equal(2, state.Projection!.Sequence);
        Assert.Equal((uint)43, state.Validity);
    }

    [Fact]
    public async Task ProcessedMailPersistsAcrossClassificationEvenWithoutImap()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var local = await store.ImportEmlAsync(await CreateMessageAsync("handled-local@example.test", "本地邮件", "已处理", false),
            "eml", "handled-local", "Inbox");
        var remote = await store.ImportEmlAsync(await CreateMessageAsync("handled-imap@example.test", "服务器邮件", "等待", false),
            "imap", "account@example.test|INBOX|1|2", "Inbox");
        var received = (await store.GetEmailsAsync([local.EmailId]))[0].ReceivedAtMs;
        var day = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(received).LocalDateTime);
        var date = MailHomeEndpoints.Iso(day);
        var run = new MailHomeRun(date, [new(local.EmailId, "strong", "业务", null), new(remote.EmailId, "strong", "业务", null)], null, null);
        await store.SaveMailHomeAsync(run, default);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new SecretStore(_paths));
        builder.Services.AddSingleton(new McpMailActions(_paths, store, new ProtectedProfileStore(_paths)));
        builder.Services.AddSingleton<MailReadWorker>();
        builder.Services.AddHostedService(services => services.GetRequiredService<MailReadWorker>());
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        MailHomeEndpoints.Map(app);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string path = "/api/mail-home/processed";
        var request = new ProcessMailRequest([local.EmailId, remote.EmailId, local.EmailId]);
        using var denied = await client.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        client.DefaultRequestHeaders.Add("Origin", client.BaseAddress.GetLeftPart(UriPartial.Authority));
        client.DefaultRequestHeaders.Add("X-workmate-Task-Action", "1");

        using var submitted = await client.PostAsJsonAsync(path, request);
        submitted.EnsureSuccessStatusCode();
        var result = await submitted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(new[] { local.EmailId, remote.EmailId }, result.GetProperty("processedIds").EnumerateArray()
            .Select(value => value.GetInt64()).Order());
        Assert.Empty(result.GetProperty("failedIds").EnumerateArray());
        Assert.Equal(1, result.GetProperty("localOnlyCount").GetInt32());

        await store.SaveMailHomeAsync(run, default);
        await new MailStore(_paths).InitializeAsync();
        var home = await client.GetFromJsonAsync<JsonElement>($"/api/mail-home?date={date}");
        var emails = home.GetProperty("emails").EnumerateArray().ToDictionary(email => email.GetProperty("emailId").GetInt64());
        Assert.True(emails[local.EmailId].GetProperty("processed").GetBoolean());
        Assert.True(emails[remote.EmailId].GetProperty("processed").GetBoolean());

        using var repeated = await client.PostAsJsonAsync(path, new ProcessMailRequest([local.EmailId]));
        var retry = await repeated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(local.EmailId, Assert.Single(retry.GetProperty("processedIds").EnumerateArray()).GetInt64());
        Assert.Equal(0, retry.GetProperty("localOnlyCount").GetInt32());
    }

    [Fact]
    public async Task ViewerSeenEndpointPersistsLocalReadStateWithoutWaitingForImap()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var local = await store.ImportEmlAsync(await CreateMessageAsync("viewer-local@example.test", "本地邮件", "正文", false));
        var remote = await store.ImportEmlAsync(await CreateMessageAsync("viewer-imap@example.test", "服务器邮件", "正文", false),
            "imap", "account@example.test|INBOX|1|2", "Inbox");
        await store.SaveProcessedMailAsync([remote.EmailId], default);
        var received = Assert.Single(await store.GetEmailsAsync([local.EmailId])).ReceivedAtMs;
        var day = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(received).LocalDateTime);
        await store.SaveMailHomeAsync(new MailHomeRun(MailHomeEndpoints.Iso(day),
            [new(local.EmailId, "strong", "邮件", null)], null, null), default);
        var profiles = new ProtectedProfileStore(_paths);
        var secrets = new SecretStore(_paths);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new McpMailActions(_paths, store, profiles));
        builder.Services.AddSingleton<MailReadWorker>();
        builder.Services.AddHostedService(services => services.GetRequiredService<MailReadWorker>());
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        WorkspacePages.Map(app, _paths, store, secrets, profiles, null);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var localPath = $"/api/workspace/mail/{local.EmailId}/seen";
        using var blocked = await client.PostAsync(localPath, null);
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        client.DefaultRequestHeaders.Add("X-Workmate", "1");
        using var passive = await client.GetAsync(localPath);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, passive.StatusCode);
        using var localRead = await client.PostAsync(localPath, null);
        Assert.Equal(HttpStatusCode.NoContent, localRead.StatusCode);
        Assert.True(Assert.Single(await store.ReadProcessMailTargetsAsync([local.EmailId], default)).Processed);
        var homepage = JsonSerializer.SerializeToElement(await store.ReadMailHomeAsync(day,
            new DateOnly(day.Year, day.Month, 1), day, default), WorkmatePackage.Json);
        Assert.True(Assert.Single(homepage.GetProperty("emails").EnumerateArray()).GetProperty("processed").GetBoolean());

        // The IMAP copy is still considered for Seen even if the local workflow already processed it.
        using var remoteRead = await client.PostAsync($"/api/workspace/mail/{remote.EmailId}/seen", null);
        Assert.Equal(HttpStatusCode.NoContent, remoteRead.StatusCode);
        var target = Assert.Single(await store.ReadProcessMailTargetsAsync([remote.EmailId], default, includeProcessedLocations: true));
        Assert.True(target.Processed);
        Assert.Equal((uint)2, Assert.Single(target.Locations).Uid);
    }

    [Fact]
    public async Task HomeUsesCurrentImapFlagsAndExcludesSentAndDraftSources()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        const string account = "account@example.test";
        var received = await ImportAsync("Inbox/Projects", 1);
        var draft = await ImportAsync("Inbox/Projects", 2);
        var sent = await ImportAsync("Sent Items", 3);
        var special = await ImportAsync("Provider special", 4);
        var day = DateOnly.FromDateTime(DateTime.Now);
        await store.SaveMailHomeAsync(new MailHomeRun(MailHomeEndpoints.Iso(day),
            [new(received, "strong", "Project", null), new(draft, "strong", "Project", null),
             new(sent, "strong", "Project", null), new(special, "strong", "Project", null)], null, null), default);

        await store.SaveImapFolderFlagsAsync(account, "Provider special", 0, false, [], default);
        await store.SaveImapFolderFlagsAsync(account, "Inbox/Projects", 7, true, [1], default, [2]);
        Assert.True(await ReadHomeRowAsync());
        Assert.Equal(received, Assert.Single(await store.ReadProcessMailTargetsAsync([received, draft, sent, special], default)).EmailId);

        await store.SaveImapFolderFlagsAsync(account, "Inbox/Projects", 7, true, [], default, [2]);
        Assert.False(await ReadHomeRowAsync());

        async Task<long> ImportAsync(string folder, uint uid) => (await store.ImportEmlAsync(
            await CreateMessageAsync($"flags-{uid}@example.test", $"Mail {uid}", $"Body {uid}", false),
            "imap", $"{account}|{folder}|7|{uid}", folder)).EmailId;

        async Task<bool> ReadHomeRowAsync()
        {
            var home = JsonSerializer.SerializeToElement(await store.ReadMailHomeAsync(day,
                new(day.Year, day.Month, 1), day, default));
            var row = Assert.Single(home.GetProperty("emails").EnumerateArray());
            Assert.Equal(received, row.GetProperty("emailId").GetInt64());
            return row.GetProperty("processed").GetBoolean();
        }
    }

    [Fact]
    public async Task WorkspaceRoutesExposeNavigationAndKeepConsumerRulesVersioned()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(store);
        var secrets = new SecretStore(_paths);
        builder.Services.AddSingleton(secrets);
        builder.Services.AddSingleton(new McpMailActions(_paths, store, new ProtectedProfileStore(_paths)));
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        MailHomeEndpoints.Map(app);
        WorkspacePages.Map(app, _paths, store, secrets, new ProtectedProfileStore(_paths), null);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        foreach (var path in new[] { "/", "/my-mail", "/agent-policy", "/ai-tasks", "/settings", "/settings/ocr",
            "/settings/markitdown", "/settings/sync", "/settings/mail", "/mcp-docs", "/skill-market", "/help" })
        {
            var page = await client.GetStringAsync(path);
            Assert.Contains("aria-label=\"工作助手导航\"", page);
            Assert.Contains("href=\"/skill-market\"", page);
            if (path == "/my-mail")
                Assert.DoesNotContain("--wa-rail:", page[page.IndexOf("<script>", StringComparison.Ordinal)..]);
            if (path.StartsWith("/settings", StringComparison.Ordinal))
                Assert.Contains("href=\"/settings/markitdown\"", page);
        }
        using var denied = await client.GetAsync("/api/workspace/docs");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        client.DefaultRequestHeaders.Add("X-Workmate", "1");
        var docs = await client.GetFromJsonAsync<string[]>("/api/workspace/docs");
        Assert.Contains("项目文档/AI_AGENT_MAIL_CLASSIFICATION_API.md", docs!);
        var source = await client.GetStringAsync("/api/workspace/docs/" + Uri.EscapeDataString("项目文档") + "/AI_AGENT_MAIL_CLASSIFICATION_API.md");
        Assert.Contains("policy?consumer=workbuddy", source);
        var mcp = await client.GetFromJsonAsync<JsonElement>("/api/workspace/mcp");
        Assert.Contains(mcp.GetProperty("tools").EnumerateArray(), tool => tool.GetProperty("name").GetString() == "update_email_draft");
        Assert.DoesNotContain(mcp.GetProperty("readOnlyTools").EnumerateArray(), tool => tool.GetProperty("name").GetString() == "update_email_draft");

        var policy = await store.ReadMailAgentPolicyAsync();
        using var write = await client.PutAsJsonAsync("/api/workspace/policy",
            new { version = policy.PolicyVersion, supplement = "优先查看交付安排", consumer = "test-agent" });
        write.EnsureSuccessStatusCode();
        Assert.Contains("优先查看交付安排", (await store.ReadMailAgentPolicyForConsumerAsync("test-agent", default)).Instructions);
        Assert.DoesNotContain("优先查看交付安排", (await store.ReadMailAgentPolicyForConsumerAsync("other-agent", default)).Instructions);
        var current = await store.ReadMailAgentPolicyAsync();
        using var restore = await client.PutAsJsonAsync("/api/workspace/policy", new { version = current.PolicyVersion, restoreVersion = policy.PolicyVersion });
        restore.EnsureSuccessStatusCode();
        Assert.DoesNotContain("优先查看交付安排", (await store.ReadMailAgentPolicyForConsumerAsync("test-agent", default)).Instructions);
    }

    [Fact]
    public async Task AiTaskKeepsEmailIdsAndPublishesAgentOutputThroughHttp()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var mail = await store.ImportEmlAsync(await CreateMessageAsync("task@example.test", "合同", "请审阅", false));
        var secrets = new SecretStore(_paths);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(secrets);
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        MailHomeEndpoints.Map(app);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string path = "/api/mail-home/ai-tasks";
        Assert.Contains("AI 工作清单", await client.GetStringAsync("/ai-tasks"));
        using var unauthorized = await client.PostAsJsonAsync(path + "/claim", new AiTaskClaim("workbuddy"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new AiTaskRequest([mail.EmailId], "document", "整理合同意见"))
        };
        request.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("X-workmate-Task-Action", "1");
        using var enqueued = await client.SendAsync(request);
        enqueued.EnsureSuccessStatusCode();
        var id = (await enqueued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        var pending = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("pending", pending.GetProperty("items")[0].GetProperty("status").GetString());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secrets.GetOrCreateMcpToken());
        using var claim = await client.PostAsJsonAsync(path + "/claim", new AiTaskClaim("workbuddy"));
        claim.EnsureSuccessStatusCode();
        var task = await claim.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(id, task.GetProperty("id").GetInt64());
        Assert.Equal(mail.EmailId, task.GetProperty("emailIds")[0].GetInt64());
        var processing = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("processing", processing.GetProperty("items")[0].GetProperty("status").GetString());
        using var notClaimed = await client.PostAsJsonAsync(path + "/claim", new AiTaskClaim("other-agent"));
        Assert.Equal(HttpStatusCode.NoContent, notClaimed.StatusCode);
        var output = new AiTaskFinish(task.GetProperty("lease").GetString()!, "完成",
            [new("合同意见", "markdown", "# 合同意见")], null);
        using var finished = await client.PutAsJsonAsync($"{path}/{id}/result", output);
        finished.EnsureSuccessStatusCode();
        using var retry = await client.PutAsJsonAsync($"{path}/{id}/result", output);
        retry.EnsureSuccessStatusCode();
        var result = (await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("items")[0];
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.True(result.GetProperty("completedAtMs").GetInt64() > 0);
        Assert.Equal("# 合同意见", result.GetProperty("outputs")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task MailHomeAgentCanPageAndPublishWithoutDuplicatingOrReopeningTasks()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var a = await store.ImportEmlAsync(await CreateMessageAsync("home-a@example.test", "第一封", "正文 A", false));
        var b = await store.ImportEmlAsync(await CreateMessageAsync("home-b@example.test", "第二封", "正文 B", false));
        var emailDate = DateTimeOffset.FromUnixTimeMilliseconds(
            (await store.GetEmailsAsync([a.EmailId]))[0].ReceivedAtMs).LocalDateTime;
        var today = DateOnly.FromDateTime(emailDate);
        var date = MailHomeEndpoints.Iso(today);
        var secrets = new SecretStore(_paths);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(secrets);
        builder.Services.AddSingleton(_paths);
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        MailHomeEndpoints.Map(app);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string root = "/api/mail-home";
        var homepage = await client.GetStringAsync("/");
        Assert.Contains("<title>Workmate-你的AI工作助手</title>", homepage);
        Assert.Contains("href=\"/my-mail\"", homepage);
        Assert.DoesNotContain("打开邮件阅读器", homepage);
        using (var local = new HttpRequestMessage(HttpMethod.Get, $"{root}?date={date}"))
        {
            local.Headers.Host = "LOCALHOST";
            using var response = await client.SendAsync(local);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        using var denied = await client.GetAsync($"{root}/input?date={date}");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var deniedPolicy = await client.GetAsync(root + "/policy");
        Assert.Equal(HttpStatusCode.Unauthorized, deniedPolicy.StatusCode);
        var first = new MailHomeRun(date, [new(a.EmailId, "strong", "业务组", "需回复"), new(b.EmailId, "weak", "例行通知", null)],
            [new("event-1", date, "例会", "09:30", "10:00", a.EmailId, null)],
            [new("task-1", "交材料", date, a.EmailId, null)]);
        using var deniedWrite = await client.PutAsJsonAsync(root + "/runs", first);
        Assert.Equal(HttpStatusCode.Unauthorized, deniedWrite.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secrets.GetOrCreateMcpToken());
        var policy = await client.GetFromJsonAsync<JsonElement>(root + "/policy");
        var originalVersion = policy.GetProperty("policyVersion").GetInt64();
        Assert.True(await store.SaveMailAgentPolicyAsync(originalVersion, "优先关注预算审批"));
        Assert.False(await store.SaveMailAgentPolicyAsync(originalVersion, "过期编辑"));
        await new MailStore(_paths).InitializeAsync();
        var context = await client.GetFromJsonAsync<JsonElement>(root + "/context?consumer=workbuddy");
        Assert.Equal(originalVersion + 1, context.GetProperty("policyVersion").GetInt64());
        Assert.Contains("优先关注预算审批", context.GetProperty("instructions").GetString());
        using var unknownPolicy = await client.PutAsJsonAsync(root + "/runs", first with { PolicyVersion = long.MaxValue });
        Assert.Equal(HttpStatusCode.BadRequest, unknownPolicy.StatusCode);
        using var validPreviousPolicy = await client.PutAsJsonAsync(root + "/runs", first with { PolicyVersion = originalVersion });
        validPreviousPolicy.EnsureSuccessStatusCode();
        var page = await client.GetFromJsonAsync<JsonElement>($"{root}/input?date={date}&limit=1");
        Assert.Equal(a.EmailId, page.GetProperty("nextAfterId").GetInt64());
        Assert.Equal(1, page.GetProperty("items").GetArrayLength());
        var tail = await client.GetFromJsonAsync<JsonElement>($"{root}/input?date={date}&limit=1&afterId={a.EmailId}");
        Assert.Equal(b.EmailId, tail.GetProperty("items")[0].GetProperty("id").GetInt64());
        Assert.Equal(JsonValueKind.Null, tail.GetProperty("nextAfterId").ValueKind);

        using var created = await client.PutAsJsonAsync(root + "/runs", first);
        created.EnsureSuccessStatusCode();
        using var rejected = await client.PutAsJsonAsync(root + "/runs", first with
        {
            Emails = [new(long.MaxValue, "strong", "无效邮件", null)]
        });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var old = await client.GetFromJsonAsync<JsonElement>($"{root}?date={date}");
        Assert.Equal(2, old.GetProperty("emails").GetArrayLength());
        Assert.Equal(1, old.GetProperty("tasks").GetArrayLength());

        using var completed = await client.PutAsJsonAsync(root + "/runs", first with
        {
            Tasks = [first.Tasks![0] with { Status = "completed" }]
        });
        completed.EnsureSuccessStatusCode();
        using var rerun = await client.PutAsJsonAsync(root + "/runs", first with { Emails = [first.Emails[0]] });
        rerun.EnsureSuccessStatusCode();
        var latest = await client.GetFromJsonAsync<JsonElement>($"{root}?date={date}");
        Assert.Equal(1, latest.GetProperty("emails").GetArrayLength());
        Assert.Equal(1, latest.GetProperty("events").GetArrayLength());
        Assert.Equal("09:30", latest.GetProperty("events")[0].GetProperty("startTime").GetString());
        Assert.Equal(0, latest.GetProperty("tasks").GetArrayLength());

        MailHomeTask[] newTasks = [new("task-2", "确认材料", date, a.EmailId, null), new("task-3", "关注通知", null, b.EmailId, null)];
        using var published = await client.PutAsJsonAsync(root + "/runs", first with { Tasks = newTasks });
        published.EnsureSuccessStatusCode();
        using var noOrigin = await client.PostAsJsonAsync(root + "/task-decision", new MailHomeTaskDecision("task-2", "completed"));
        Assert.Equal(HttpStatusCode.Forbidden, noOrigin.StatusCode);
        foreach (var decision in new MailHomeTaskDecision[] { new("task-2", "completed"), new("task-3", "ignored") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, root + "/task-decision") { Content = JsonContent.Create(decision) };
            request.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
            request.Headers.Add("X-workmate-Task-Action", "1");
            using var saved = await client.SendAsync(request);
            saved.EnsureSuccessStatusCode();
        }
        using var republished = await client.PutAsJsonAsync(root + "/runs", first with
        {
            Tasks = newTasks.Select(task => task with { Status = "pending" }).ToArray()
        });
        republished.EnsureSuccessStatusCode();
        using var timedResponse = await client.GetAsync($"{root}?date={date}&range=today");
        timedResponse.EnsureSuccessStatusCode();
        var phases = string.Join(",", timedResponse.Headers.GetValues("Server-Timing"));
        Assert.Contains("local_emails;dur=", phases);
        Assert.Contains("data;dur=", phases);
        var filtered = await timedResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(filtered.GetProperty("tasks").EnumerateArray());

        await using (var db = OpenDatabase())
        {
            using var command = db.CreateCommand();
            command.CommandText = "DROP TABLE mail_home_events;";
            await command.ExecuteNonQueryAsync();
        }
        using var broken = await client.GetAsync($"{root}?date={date}");
        Assert.Equal(HttpStatusCode.InternalServerError, broken.StatusCode);
        var problem = await broken.Content.ReadFromJsonAsync<JsonElement>();
        var code = problem.GetProperty("diagnostic").GetString();
        Assert.True(Guid.TryParseExact(code, "N", out _));
        var log = await File.ReadAllTextAsync(Path.Combine(_root, "mail-home-error.log"));
        Assert.Contains(code!, log);
        Assert.Contains("no such table", log);
    }

    [Fact]
    public async Task WorkmateHomeMatchesVisibleMailInBulkWithoutGuessingAmbiguousReferences()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        await using var db = OpenDatabase();
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                WITH fixture(id,message_id,hash,received) AS (VALUES
                    (1,'unique','local-hash',10000),
                    (2,'duplicate','exact',10000),(3,'duplicate','different',10000),
                    (4,'ambiguous','same',10000),(5,'ambiguous','same',10000),
                    (6,NULL,'body-fallback',11000),(7,'with-id','missing-remote-id',9000),
                    (8,NULL,'ambiguous-body',10000),(9,NULL,'ambiguous-body',10000),
                    (10,NULL,'outside-tolerance',11001)
                )
                INSERT INTO emails(id,public_id,message_id,subject,normalized_subject,body_sha256,received_at_ms,
                    created_at_ms,updated_at_ms)
                SELECT id,'fixture-' || id,message_id,'Fixture','fixture',hash,received,0,0 FROM fixture;
                WITH RECURSIVE many(id) AS (SELECT 20 UNION ALL SELECT id+1 FROM many WHERE id<35)
                INSERT INTO emails(id,public_id,message_id,subject,normalized_subject,body_sha256,received_at_ms,
                    created_at_ms,updated_at_ms)
                SELECT id,'fixture-' || id,'many','Fixture','fixture',CASE WHEN id=20 THEN 'exact' ELSE 'other' END,
                    10000,0,0 FROM many;
                """;
            await command.ExecuteNonQueryAsync();
        }

        Dictionary<long, WorkmateMailRef> references = new()
        {
            [101] = new("unique", "remote-hash", 10000),
            [102] = new("duplicate", "exact", 10000),
            [103] = new("ambiguous", "same", 10000),
            [104] = new("not-found", "body-fallback", 10000),
            [105] = new(null, "missing-remote-id", 10000),
            [106] = new(null, "ambiguous-body", 10000),
            [107] = new(null, "outside-tolerance", 10000),
            [108] = new("many", "exact", 10000),
            [109] = new("different-id", "missing-remote-id", 10000),
            [110] = new("unique", "unused", 10000)
        };
        using var tx = db.BeginTransaction(deferred: true);
        var found = await MailStore.MatchWorkmateHomeMailAsync(db, tx,
            [101, 101, 102, 103, 104, 105, 106, 107, 108, 109, 999], references, default);
        Assert.Equal(new KeyValuePair<long, long>[] { new(101, 1), new(102, 2), new(104, 6), new(105, 7) },
            found.OrderBy(pair => pair.Key));
    }

    [Fact]
    public async Task MailHomeRangesUseActualReceivedTimeAcrossDigestDates()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var day = new DateOnly(2026, 11, 25);
        var now = new DateTimeOffset(day.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Local));
        var offsets = new[] { 2, 20, 28, 47, 49, 60 };
        var expectedCounts = new[] { 1, 2, 4, 5 };
        var digests = new Dictionary<string, List<MailHomeEmail>>();
        foreach (var hours in offsets)
        {
            var timestamp = now.AddHours(-hours);
            var mail = await store.ImportEmlAsync(await CreateMessageAsync($"range-{hours}@example.test", $"邮件 {hours}", "正文", false));
            await using var db = OpenDatabase();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE emails SET received_at_ms=$timestamp WHERE id=$id;";
            command.Parameters.AddWithValue("$timestamp", timestamp.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$id", mail.EmailId);
            await command.ExecuteNonQueryAsync();
            var date = MailHomeEndpoints.Iso(DateOnly.FromDateTime(timestamp.LocalDateTime));
            if (!digests.TryGetValue(date, out var items)) digests[date] = items = [];
            items.Add(new(mail.EmailId, "strong", "分组", null));
        }
        foreach (var (date, items) in digests)
            await store.SaveMailHomeAsync(new(date, items.ToArray(), [], []), default);
        foreach (var (range, count) in new[] { "today", "24h", "48h", "week" }.Zip(expectedCounts))
        {
            var home = JsonSerializer.SerializeToElement(await store.ReadMailHomeAsync(day, new(2026, 11, 1), day,
                default, MailHomeEndpoints.RangeBounds(range, day, now)));
            Assert.Equal(count, home.GetProperty("emails").GetArrayLength());
        }
    }

    [Fact]
    public void LocalProcessingRespectsIdleAndResourceGuards()
    {
        const ulong gigabyte = 1024L * 1024 * 1024;
        var unlocked = new WindowsUsageSnapshot(true, false, false, false, TimeSpan.FromMinutes(4), true);
        var healthy = new ProcessingResources(30, 6 * gigabyte, 16 * gigabyte);
        Assert.False(LocalProcessingPolicy.CanStart("idle", unlocked, healthy));
        Assert.True(LocalProcessingPolicy.CanStart("idle", unlocked with { IdleTime = TimeSpan.FromMinutes(5) }, healthy));
        Assert.True(LocalProcessingPolicy.CanStart("idle", unlocked with { IsLocked = true }, healthy));
        Assert.False(LocalProcessingPolicy.CanStart("idle", unlocked with { IsLocked = true }, healthy with { CpuPercent = 80 }));
        Assert.True(LocalProcessingPolicy.CanStart("half", unlocked, healthy));
        Assert.True(LocalProcessingPolicy.CanStart("full", unlocked, healthy with { CpuPercent = 80 }));
        Assert.False(LocalProcessingPolicy.CanStart("full", unlocked, healthy with { CpuPercent = 97 }));
        Assert.False(LocalProcessingPolicy.CanContinue("full", unlocked, healthy with { AvailableMemory = 0 }));
        var half = LocalProcessingPolicy.GetOptions("half", healthy, 8);
        Assert.InRange(half.OcrThreads, 1, 4);
        Assert.Equal(1, half.MarkItDownParallelism);
        Assert.Equal(ProcessPriorityClass.BelowNormal, half.ResolveWorkerPriority());
        Assert.False(half.AllowConcurrentHeavyWork);
        var full = LocalProcessingPolicy.GetOptions("full", healthy, 8);
        var fullThreads = full.AllowConcurrentHeavyWork
            ? full.OcrThreads + full.MarkItDownParallelism : Math.Max(full.OcrThreads, full.MarkItDownParallelism);
        Assert.InRange(fullThreads, 1, 7);
    }

    [Theory]
    [InlineData(17)]
    [InlineData(19)]
    public async Task CopiedDatabaseStartupRestoresMissingHomeTablesWithoutDeletingMail(int recordedVersion)
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var mail = await store.ImportEmlAsync(await CreateMessageAsync("legacy-home@example.test", "旧邮件", "原始正文", true));
        await using (var connection = OpenDatabase())
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE mail_home_emails;
                DROP TABLE mail_home_events;
                DROP TABLE mail_home_task_decisions;
                DROP TABLE mail_home_tasks;
                DROP TABLE mail_home_runs;
                DROP TABLE local_ocr_pages;
                DELETE FROM schema_migrations WHERE version > $version;
                """;
            command.Parameters.AddWithValue("$version", recordedVersion);
            await command.ExecuteNonQueryAsync();
        }
        var upgraded = new MailStore(_paths);
        await upgraded.InitializeAsync();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var home = JsonSerializer.SerializeToElement(
            await upgraded.ReadMailHomeAsync(today, new DateOnly(today.Year, today.Month, 1), today, default));
        Assert.Equal(JsonValueKind.Null, home.GetProperty("updatedAtMs").ValueKind);
        Assert.Empty(home.GetProperty("emails").EnumerateArray());
        Assert.Equal("旧邮件", Assert.Single(await upgraded.GetEmailsAsync([mail.EmailId])).Subject);
        Assert.Single(await upgraded.GetEmailAttachmentsAsync(mail.EmailId));
        Assert.Equal(0, (await upgraded.GetDashboardStatusAsync()).LocalOcrPagesTotal);
    }

    [Fact]
    public async Task DuplicateMessageKeepsBothSourcesAndIsSearchable()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var eml = await CreateMessageAsync("<same@example.test>", "仓储费报价", "这是中文仓储费测试正文", includeAttachment: false);

        var first = await store.ImportEmlAsync(eml, "pst", "store-a|100", "Inbox");
        var second = await store.ImportEmlAsync(eml, "imap", "account|Inbox|1|88", "Inbox");

        Assert.True(first.Inserted);
        Assert.False(second.Inserted);
        Assert.Equal(first.EmailId, second.EmailId);
        await using var connection = OpenDatabase();
        Assert.Equal(1L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM emails;")));
        Assert.Equal(2L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM email_sources;")));
        Assert.Single(await store.SearchAsync("仓储费"));
    }

    [Fact]
    public async Task DuplicateMessageStillImportsAttachmentsByTheirOwnHash()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var firstEml = await CreateMessageWithAttachmentAsync(
            "<same-body@example.test>", "同一邮件", "完全相同的正文", "first.txt", [1, 2, 3]);
        var secondEml = await CreateMessageWithAttachmentAsync(
            "<same-body@example.test>", "同一邮件", "完全相同的正文", "second.txt", [4, 5, 6]);
        var repeatedEml = await CreateMessageWithAttachmentAsync(
            "<same-body@example.test>", "同一邮件", "完全相同的正文", "renamed.txt", [1, 2, 3]);

        var first = await store.ImportEmlAsync(firstEml, "pst", "first", "Inbox");
        var second = await store.ImportEmlAsync(secondEml, "imap", "second", "Inbox");
        var repeated = await store.ImportEmlAsync(repeatedEml, "eml", "repeated", "Imported");

        Assert.True(first.Inserted);
        Assert.False(second.Inserted);
        Assert.False(repeated.Inserted);
        Assert.Equal(1, first.AttachmentCount);
        Assert.Equal(1, second.AttachmentCount);
        Assert.Equal(0, repeated.AttachmentCount);
        await using var connection = OpenDatabase();
        Assert.Equal(1L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM emails;")));
        Assert.Equal(3L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM email_sources;")));
        Assert.Equal(2L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM attachment_files;")));
        Assert.Equal(2L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM email_attachments;")));
        Assert.Equal(2L, Convert.ToInt64(await ScalarAsync(connection, "SELECT attachment_count FROM emails;")));
    }

    [Fact]
    public async Task AttachmentExtensionMigrationRenamesAndRecoversWithoutDuplicatingContent()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var first = await store.ImportEmlAsync(await CreateMessageWithAttachmentAsync(
            "<storage-first@example.test>", "First", "First body", "report.TXT", [1, 2, 3]));
        var second = await store.ImportEmlAsync(await CreateMessageWithAttachmentAsync(
            "<storage-second@example.test>", "Second", "Second body", "scan.pdf", [9, 8, 7]));
        var a = Assert.Single(await store.GetEmailAttachmentsAsync(first.EmailId));
        var b = Assert.Single(await store.GetEmailAttachmentsAsync(second.EmailId));
        Assert.Equal(a.Sha256 + ".txt", Path.GetFileName(a.RelativePath));
        Assert.Equal(b.Sha256 + ".pdf", Path.GetFileName(b.RelativePath));
        var aPath = Path.Combine(_paths.AttachmentDirectory, a.RelativePath);
        var bPath = Path.Combine(_paths.AttachmentDirectory, b.RelativePath);
        File.Move(aPath, aPath[..^4]);
        await using (var database = OpenDatabase())
        await using (var command = database.CreateCommand())
        {
            // The second file simulates an interruption after the disk rename and before the path update.
            command.CommandText = """
                DELETE FROM schema_migrations WHERE version=37;
                UPDATE attachment_files SET relative_path=substr(relative_path,1,length(relative_path)-4);
                UPDATE email_attachments SET original_filename='scan' WHERE attachment_file_id=$id;
                """;
            command.Parameters.AddWithValue("$id", b.FileId);
            await command.ExecuteNonQueryAsync();
        }
        await store.InitializeAsync();
        Assert.Equal(a.RelativePath, Assert.Single(await store.GetEmailAttachmentsAsync(first.EmailId)).RelativePath);
        Assert.Equal(b.RelativePath, Assert.Single(await store.GetEmailAttachmentsAsync(second.EmailId)).RelativePath);
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(aPath));
        Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(bPath));
        Assert.False(File.Exists(aPath[..^4]));

        var duplicate = await store.ImportEmlAsync(await CreateMessageWithAttachmentAsync(
            "<storage-duplicate@example.test>", "Duplicate", "Duplicate body", "renamed.dat", [1, 2, 3]));
        Assert.Equal(a.FileId, Assert.Single(await store.GetEmailAttachmentsAsync(duplicate.EmailId)).FileId);
        Assert.Equal(2, Directory.GetFiles(_paths.AttachmentDirectory, "*", SearchOption.AllDirectories).Length);
        Assert.Equal($"/select,\"{aPath}\"", AttachmentPreviewService.ExplorerSelection(aPath).Arguments);
    }

    [Fact]
    public async Task AttachmentFailureRetriesThreeTimesThenStops()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var eml = await CreateMessageAsync("<attachment@example.test>", "附件测试", "正文", includeAttachment: true);
        await store.ImportEmlAsync(eml, "eml", "attachment-source", "Imported");
        var pending = Assert.Single(await store.GetPendingAttachmentsAsync(10, CancellationToken.None));

        await store.SaveConversionAsync(pending, "failed", null, "test", "first", CancellationToken.None);
        await AssertAttachmentStateAsync("pending", 1);
        await store.SaveConversionAsync(pending, "failed", null, "test", "second", CancellationToken.None);
        await AssertAttachmentStateAsync("pending", 2);
        await store.SaveConversionAsync(pending, "failed", null, "test", "third", CancellationToken.None);
        await AssertAttachmentStateAsync("failed", 3);
    }

    [Fact]
    public async Task FailedAttachmentCanBeRequeuedAndRarBecomesUnsupported()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var eml = await CreateMessageAsync("<retry-attachment@example.test>", "失败附件重试", "正文", includeAttachment: true);
        await store.ImportEmlAsync(eml, "eml", "retry-source", "Imported");
        var pending = Assert.Single(await store.GetPendingAttachmentsAsync(10, CancellationToken.None));
        for (var attempt = 0; attempt < 3; attempt++)
            await store.SaveConversionAsync(pending, "failed", null, "test", "failure", CancellationToken.None);

        var reset = await store.ResetFailedAttachmentTextConversionsAsync();
        Assert.Equal(1, reset.Requeued);
        Assert.Equal(0, reset.MarkedUnsupported);
        await AssertAttachmentStateAsync("pending", 0);

        await using (var connection = OpenDatabase())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE email_attachments SET original_filename='archive.rar'";
            await command.ExecuteNonQueryAsync();
        }
        for (var attempt = 0; attempt < 3; attempt++)
            await store.SaveConversionAsync(pending, "failed", null, "test", "failure", CancellationToken.None);
        reset = await store.ResetFailedAttachmentTextConversionsAsync();
        Assert.Equal(0, reset.Requeued);
        Assert.Equal(1, reset.MarkedUnsupported);
        await AssertAttachmentStateAsync("unsupported", 0);
    }

    [Fact]
    public async Task UniqueAttachmentConversionUpdatesEveryReferenceAndIsSearchable()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var firstEml = await CreateMessageAsync("<file-one@example.test>", "第一封", "正文一", includeAttachment: true);
        var secondEml = await CreateMessageAsync("<file-two@example.test>", "第二封", "正文二", includeAttachment: true);
        var first = await store.ImportEmlAsync(firstEml, "eml", "file-one", "Imported");
        var second = await store.ImportEmlAsync(secondEml, "eml", "file-two", "Imported");

        var pending = Assert.Single(await store.GetPendingAttachmentsAsync(10, CancellationToken.None));
        await store.SaveConversionAsync(
            pending,
            "completed",
            "Zeebrugge storage tariff confirmed",
            null,
            null,
            CancellationToken.None);

        await using var connection = OpenDatabase();
        Assert.Equal(2L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM email_attachments WHERE extract_status='completed';")));
        Assert.Equal(1L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM attachment_conversions WHERE status='completed';")));
        Assert.Equal(1L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM attachments_fts;")));
        Assert.Equal(2, (await store.SearchAsync("Zeebrugge storage")).Count);
        Assert.Equal(2, (await store.SearchAttachmentsAsync("Zeebrugge storage")).Count);
        Assert.Single(await store.GetEmailAttachmentsAsync(first.EmailId));
        Assert.Single(await store.GetEmailAttachmentsAsync(second.EmailId));
    }

    [Fact]
    public void AttachmentFormatRouterUsesWhitelistAndExcludesImages()
    {
        Assert.Equal(AttachmentProcessingRoute.MarkItDown, AttachmentFormatRouter.Classify("report.docx"));
        Assert.Equal(AttachmentProcessingRoute.MarkItDown, AttachmentFormatRouter.Classify("report.pdf"));
        Assert.Equal(AttachmentProcessingRoute.ZipArchive, AttachmentFormatRouter.Classify("bundle.zip"));
        Assert.Equal(AttachmentProcessingRoute.Unsupported, AttachmentFormatRouter.Classify("scan.png"));
        Assert.Equal(AttachmentProcessingRoute.Unsupported, AttachmentFormatRouter.Classify("scan.bin", "image/jpeg"));
        Assert.Equal(AttachmentProcessingRoute.Unsupported, AttachmentFormatRouter.Classify("photo.heic"));
        Assert.Equal(AttachmentProcessingRoute.Unsupported, AttachmentFormatRouter.Classify("winmail.dat"));
        Assert.Equal(AttachmentProcessingRoute.MarkItDown, AttachmentFormatRouter.Classify("legacy.doc"));
        Assert.Equal(AttachmentProcessingRoute.MarkItDown, AttachmentFormatRouter.Classify("legacy.xls"));
        Assert.Equal(AttachmentProcessingRoute.Unsupported, AttachmentFormatRouter.Classify("archive.rar"));
        Assert.Equal(".csv", MarkItDownConverter.GetExtensionHint("data.CSV"));
        Assert.True(MarkItDownConverter.NeedsLibreOfficeFallback("legacy.doc"));
        Assert.True(MarkItDownConverter.NeedsLibreOfficeFallback("broken.xlsx"));
        Assert.False(MarkItDownConverter.NeedsLibreOfficeFallback("report.pdf"));
    }

    [Fact]
    public void BackgroundImportActivityPausesResourceHeavyConverters()
    {
        Assert.False(BackgroundWorkCoordinator.IsMailImportActive);
        using (BackgroundWorkCoordinator.EnterMailImport())
        {
            Assert.True(BackgroundWorkCoordinator.IsMailImportActive);
        }
        Assert.False(BackgroundWorkCoordinator.IsMailImportActive);
    }

    [Fact]
    public void ResourceHeavyConvertersCannotRunConcurrentlyInLowInterferenceMode()
    {
        var lowInterference = new FullSpeedOptions { Enabled = false };
        Assert.True(BackgroundWorkCoordinator.TryEnterHeavyWork(out var first, lowInterference));
        try
        {
            Assert.False(BackgroundWorkCoordinator.TryEnterHeavyWork(out var second, lowInterference));
            Assert.Null(second);
        }
        finally { first!.Dispose(); }
        Assert.True(BackgroundWorkCoordinator.TryEnterHeavyWork(out var next, lowInterference));
        next!.Dispose();
    }

    [Fact]
    public void FullSpeedLetsMarkItDownAndOcrRunAtTheSameTime()
    {
        var fullSpeed = new FullSpeedOptions { Enabled = true, AllowConcurrentHeavyWork = true };
        Assert.True(BackgroundWorkCoordinator.TryEnterHeavyWork(out var markItDown, fullSpeed));
        Assert.True(BackgroundWorkCoordinator.TryEnterHeavyWork(out var ocr, fullSpeed));
        markItDown!.Dispose();
        ocr!.Dispose();

        // 即使配置成串行，全速开关打开时也要等前一个结束。
        var serialized = new FullSpeedOptions { Enabled = true, AllowConcurrentHeavyWork = false };
        Assert.True(BackgroundWorkCoordinator.TryEnterHeavyWork(out var first, serialized));
        try { Assert.False(BackgroundWorkCoordinator.TryEnterHeavyWork(out _, serialized)); }
        finally { first!.Dispose(); }
    }

    [Fact]
    public void MailImportOnlyBlocksConversionInLowInterferenceMode()
    {
        using (BackgroundWorkCoordinator.EnterMailImport())
        {
            Assert.True(BackgroundWorkCoordinator.IsMailImportActive);
            Assert.False(BackgroundWorkCoordinator.IsMailImportBlocking(new FullSpeedOptions { Enabled = true, RunDuringMailImport = true }));
            Assert.True(BackgroundWorkCoordinator.IsMailImportBlocking(new FullSpeedOptions { Enabled = true, RunDuringMailImport = false }));
            Assert.True(BackgroundWorkCoordinator.IsMailImportBlocking(new FullSpeedOptions { Enabled = false }));
        }
    }

    [Fact]
    public void WindowsUsagePolicyRunsHeavyWorkOnlyWhenUserIsAwayInLowInterferenceMode()
    {
        var recentActivity = TimeSpan.FromMinutes(1);
        var idle = TimeSpan.FromMinutes(11);
        var lowInterference = new FullSpeedOptions { Enabled = false };

        Assert.False(WindowsUsagePolicy.CanRunHeavyWork(true, false, false, recentActivity, lowInterference));
        Assert.False(WindowsUsagePolicy.CanRunHeavyWork(true, false, false, idle, lowInterference));
        Assert.True(WindowsUsagePolicy.CanRunHeavyWork(true, true, false, recentActivity, lowInterference));
        Assert.True(WindowsUsagePolicy.CanRunHeavyWork(true, false, true, recentActivity, lowInterference));
        Assert.False(WindowsUsagePolicy.CanRunHeavyWork(false, true, true, idle, lowInterference));
    }

    [Fact]
    public void FullSpeedRunsHeavyWorkWhileTheUserIsStillWorking()
    {
        var recentActivity = TimeSpan.FromMinutes(1);
        var fullSpeed = new FullSpeedOptions { Enabled = true };

        Assert.True(WindowsUsagePolicy.CanRunHeavyWork(true, false, false, recentActivity, fullSpeed));
        Assert.True(WindowsUsagePolicy.CanRunHeavyWork(true, true, false, recentActivity, fullSpeed));
        Assert.True(WindowsUsagePolicy.CanRunHeavyWork(true, false, true, recentActivity, fullSpeed));
        // 没有登录会话时仍然要等，避免在无人会话里空转。
        Assert.False(WindowsUsagePolicy.CanRunHeavyWork(false, false, false, recentActivity, fullSpeed));
    }

    [Fact]
    public void FullSpeedUsesEveryLogicalCoreForMarkItDownAndOcr()
    {
        var running = new WindowsUsageSnapshot(true, false, true, false, TimeSpan.Zero, true, true);
        var paused = new WindowsUsageSnapshot(true, false, false, false, TimeSpan.Zero, false, false);
        var fullSpeed = new FullSpeedOptions { Enabled = true };

        Assert.True(running.IsHighThroughput);
        Assert.False(paused.IsHighThroughput);
        Assert.Equal(12, HeavyWorkTuning.MarkItDownParallelism(running, 12, fullSpeed));
        Assert.Equal(4, HeavyWorkTuning.MarkItDownParallelism(running, 4, fullSpeed));
        Assert.Equal(12, HeavyWorkTuning.OcrThreadCount(running, 12, fullSpeed));
        Assert.Equal(0, HeavyWorkTuning.MarkItDownParallelism(paused, 12, fullSpeed));
        Assert.Equal(0, HeavyWorkTuning.OcrThreadCount(paused, 12, fullSpeed));

        var capped = new FullSpeedOptions { Enabled = true, MarkItDownParallelism = 6, OcrThreads = 3, WorkerPriority = "AboveNormal" };
        Assert.Equal(6, HeavyWorkTuning.MarkItDownParallelism(running, 12, capped));
        Assert.Equal(3, HeavyWorkTuning.OcrThreadCount(running, 12, capped));
        Assert.Equal(ProcessPriorityClass.AboveNormal, capped.ResolveWorkerPriority());
        Assert.Equal(ProcessPriorityClass.Normal, fullSpeed.ResolveWorkerPriority());
        Assert.True(capped.ResolveKeepOcrWorkerAlive());
    }

    [Fact]
    public void LowInterferenceModeKeepsOneMarkItDownWorkerAndBoundedOcrThreads()
    {
        var running = new WindowsUsageSnapshot(true, false, true, false, TimeSpan.Zero, true, false);
        var lowInterference = new FullSpeedOptions { Enabled = false };

        Assert.False(running.IsHighThroughput);
        Assert.Equal(1, HeavyWorkTuning.MarkItDownParallelism(running, 12, lowInterference));
        Assert.Equal(4, HeavyWorkTuning.OcrThreadCount(running, 12, lowInterference));
        Assert.Equal(1, HeavyWorkTuning.OcrThreadCount(running, 4, lowInterference));
        Assert.Equal(ProcessPriorityClass.BelowNormal, lowInterference.ResolveWorkerPriority());
        Assert.False(lowInterference.ResolveKeepOcrWorkerAlive());
    }

    [Fact]
    public void WindowsSessionSnapshotCanBeRead()
    {
        var snapshot = WindowsSessionState.GetSnapshot();
        Assert.True(snapshot.IdleTime >= TimeSpan.Zero);
    }

    [Theory]
    [InlineData(1600, 1200, 1366, 768, 1334, 736)]
    [InlineData(800, 600, 1920, 1080, 800, 600)]
    [InlineData(900, 700, 800, 600, 768, 568)]
    public void ResponsiveWindowsStayInsideWorkingArea(
        int requestedWidth, int requestedHeight,
        int screenWidth, int screenHeight,
        int expectedWidth, int expectedHeight)
    {
        var size = ResponsiveFormLayout.ConstrainWindowSize(
            new Size(requestedWidth, requestedHeight),
            new Size(screenWidth, screenHeight));
        Assert.Equal(new Size(expectedWidth, expectedHeight), size);
    }

    [Theory]
    [InlineData(820, 590, 96, 820, 590)]
    [InlineData(820, 590, 120, 1025, 738)]
    [InlineData(820, 590, 144, 1230, 885)]
    [InlineData(820, 590, 192, 1640, 1180)]
    public void ResponsiveWindowsScaleFromStable96DpiBaseline(
        int width, int height, int dpi, int expectedWidth, int expectedHeight)
    {
        Assert.Equal(new Size(expectedWidth, expectedHeight),
            ResponsiveFormLayout.ScaleFrom96(new Size(width, height), dpi));
    }

    [Fact]
    public void HighDpiWindowMarginAlsoScales()
    {
        var size = ResponsiveFormLayout.ConstrainWindowSize(
            new Size(1640, 1180), new Size(1366, 768), 192);
        Assert.Equal(new Size(1302, 704), size);
    }

    [Fact]
    public void ImportProgressIsThrottledBeforePostingToUiThread()
    {
        var updates = 0;
        var progress = new ThrottledProgress<int>(_ => Interlocked.Increment(ref updates), TimeSpan.FromSeconds(1));
        progress.Report(1);
        progress.Report(2);
        progress.Report(3);
        Assert.Equal(1, updates);
    }

    [Fact]
    public void ShippedProcessingConfigurationEnablesFullSpeed()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "processing-service.json");
        Assert.True(File.Exists(path), "processing-service.json 必须随程序输出。");

        var options = FullSpeedOptions.Current;
        Assert.True(options.Enabled, "全速开关必须打开。");
        Assert.True(options.AllowConcurrentHeavyWork, "MarkItDown 与 OCR 必须可以同时运行。");
        Assert.True(options.RunDuringMailImport, "邮件导入期间不应暂停附件转换。");
        Assert.True(options.KeepOcrWorkerAlive, "OCR 工作进程应常驻，避免反复加载模型。");
        Assert.Equal(0, options.MarkItDownParallelism);
        Assert.Equal(0, options.OcrThreads);
        Assert.Equal(Environment.ProcessorCount, options.ResolveMarkItDownParallelism(Environment.ProcessorCount));
        Assert.Equal(Environment.ProcessorCount, options.ResolveOcrThreads(Environment.ProcessorCount));
    }

    [Fact]
    public void PackagedOcrWorkerHasHardResourceBounds()
    {
        var scriptPath = Path.Combine(
            AppContext.BaseDirectory, "Runtime", "ocr", "paddle_ocr_worker.py");
        var script = File.ReadAllText(scriptPath);
        Assert.Contains("_MAX_WORKING_SET_BYTES = int(3.5 * 1024**3)", script);
        Assert.Contains("_MAX_IMAGE_SIDE = 3000", script);
        Assert.Contains("max_pages = min(max(int(request.get(\"max_pages\", 20)), 1), 1000)", script);
        Assert.Contains("page.render(scale=150 / 72)", script);
        Assert.Contains("_set_low_priority()", script);
        Assert.Contains("WORKMATE_OCR_CPU_THREADS", script);
        Assert.Contains("WORKMATE_OCR_HIGH_THROUGHPUT", script);
        Assert.Contains("if _HIGH_THROUGHPUT:", script);
        Assert.Contains("cpu_threads=cpu_threads", script);
    }

    [Fact]
    public void MailboxFolderPathsUseOneLogicalSlashSeparatedStructure()
    {
        Assert.Equal("INBOX/客户/项目", MailboxFolderPath.Normalize(@"INBOX\\客户\\项目", '\\'));
        Assert.Equal(
            "客户/项目",
            MailboxFolderPath.FromPstExportRelativePath(
                "根目录 - 邮箱/IPM_SUBTREE/客户/项目/邮件.eml"));
        Assert.Equal(
            "客户/项目",
            MailboxFolderPath.FromPstSourceKey(
                @"C:\\Mail\\account.ost|100|200|根目录 - 邮箱/IPM_SUBTREE/客户/项目/邮件.eml"));
        Assert.Equal(
            "Freebusy Data",
            MailboxFolderPath.FromPstExportRelativePath("根目录 - 邮箱/Freebusy Data/项目.eml"));
        Assert.Equal(MailboxFolderPath.Root, MailboxFolderPath.FromPstExportRelativePath("邮件.eml"));
    }

    [Fact]
    public async Task VersionSixMigrationNormalizesExistingOutlookFolderPaths()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var eml = await CreateMessageAsync("<folder@example.test>", "路径测试", "正文", includeAttachment: false);
        await store.ImportEmlAsync(
            eml,
            "ost",
            @"C:\\Mail\\account.ost|100|200|根目录 - 邮箱/IPM_SUBTREE/客户/项目/邮件.eml",
            "Outlook PST/OST 导入");

        await using (var connection = OpenDatabase())
        {
            await using var reset = connection.CreateCommand();
            reset.CommandText = "DELETE FROM schema_migrations WHERE version>=6;";
            await reset.ExecuteNonQueryAsync();
        }

        await store.InitializeAsync();

        await using var verified = OpenDatabase();
        Assert.Equal(
            "客户/项目",
            Convert.ToString(await ScalarAsync(
                verified,
                "SELECT folder_name FROM email_sources WHERE source_type='ost' LIMIT 1;")));
        Assert.Equal((long)MailStore.LatestSchemaVersion, Convert.ToInt64(await ScalarAsync(
            verified,
            "SELECT MAX(version) FROM schema_migrations;")));
    }

    [Fact]
    public async Task Version35MigrationIndexesStatusLookupsForExistingMailSources()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var message = await CreateMessageAsync("<status-index@example.test>", "Existing source", "Fixture", includeAttachment: false);
        var imported = await store.ImportEmlAsync(message, "eml", "status-index", "INBOX");
        await using (var connection = OpenDatabase())
        {
            await using var rollback = connection.CreateCommand();
            rollback.CommandText = """
                DROP INDEX ix_email_sources_mail_status;
                DELETE FROM schema_migrations WHERE version>=35;
                UPDATE email_sources SET imap_seen=1 WHERE email_id=$id;
                """;
            rollback.Parameters.AddWithValue("$id", imported.EmailId);
            await rollback.ExecuteNonQueryAsync();
        }

        await store.InitializeAsync();

        await using var verified = OpenDatabase();
        Assert.Equal((long)MailStore.LatestSchemaVersion, await ScalarAsync(verified, "SELECT MAX(version) FROM schema_migrations;"));
        Assert.Equal(1L, await ScalarAsync(verified, "SELECT imap_seen FROM email_sources;"));
        await using var query = verified.CreateCommand();
        query.CommandText = """
            EXPLAIN QUERY PLAN SELECT folder_name FROM email_sources
            WHERE email_id=$id AND imap_non_received=0 AND imap_seen=1;
            """;
        query.Parameters.AddWithValue("$id", imported.EmailId);
        await using var plan = await query.ExecuteReaderAsync();
        Assert.True(await plan.ReadAsync());
        Assert.Contains("USING COVERING INDEX ix_email_sources_mail_status", plan.GetString(3));
    }

    [Fact]
    public void OutlookDataFileDiscoveryIsTopLevelAndCaseInsensitive()
    {
        var directory = Path.Combine(_root, "Outlook");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "primary.ost"), "a");
        File.WriteAllText(Path.Combine(directory, "archive.PST"), "b");
        File.WriteAllText(Path.Combine(directory, "ignore.txt"), "c");
        var nested = Path.Combine(directory, "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "nested.ost"), "d");

        var files = OutlookEnvironment.FindDataFiles(directory);

        Assert.Equal(2, files.Count);
        Assert.Contains(files, path => path.EndsWith("primary.ost", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(files, path => path.EndsWith("archive.pst", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OutlookDefaultsOnlyWhenOneDistinctAccountExists()
    {
        Assert.Equal("first@example.com", OutlookEnvironment.SelectDefaultEmailAddress([" first@example.com ", "FIRST@example.com"]));
        Assert.Null(OutlookEnvironment.SelectDefaultEmailAddress(["first@example.com", "second@example.com"]));
        Assert.Null(OutlookEnvironment.SelectDefaultEmailAddress([]));
    }

    [Fact]
    public async Task PaddleOcrTextUpdatesAttachmentIndex()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var eml = await CreateMessageWithAttachmentAsync(
            "<ocr@example.test>", "OCR附件", "正文", "scan.pdf", new byte[] { 1, 2, 3, 4 });
        await store.ImportEmlAsync(eml, "eml", "ocr-source", "Imported");
        var markitdown = Assert.Single(await store.GetPendingAttachmentsAsync(10, CancellationToken.None));
        await using (var connection = OpenDatabase())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE email_attachments SET extract_status='ocr_pending';";
            await command.ExecuteNonQueryAsync();
        }
        var pending = Assert.Single(await store.GetPendingOcrAttachmentsAsync(10, CancellationToken.None));
        await using (var connection = OpenDatabase())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO attachment_conversions(
                    attachment_file_id,conversion_type,engine_name,engine_version,status,
                    markdown_text,completed_at_ms)
                VALUES($file,'ocr','PaddleOCR','3.7.0-PP-OCRv5','completed','旧乱码 鏂囦欢',1);
                """;
            command.Parameters.AddWithValue("$file", pending.FileId);
            await command.ExecuteNonQueryAsync();
        }
        await store.SaveOcrConversionAsync(
            pending, "completed", "本地OCR识别 Zeebrugge terminal", null, null, CancellationToken.None);

        Assert.Equal("3.7.1-PP-OCRv5-utf8", PaddleOcrConverter.EngineVersion);
        Assert.Single(await store.SearchAttachmentsAsync("本地OCR识别"));
        Assert.Empty(await store.SearchAttachmentsAsync("旧乱码"));
        Assert.Single(await store.SearchAsync("Zeebrugge terminal"));
        var attachment = Assert.Single(await store.GetEmailAttachmentsAsync(1));
        Assert.Equal("completed", attachment.ExtractStatus);
        Assert.Contains("本地OCR识别", attachment.MarkdownText);
    }

    [Fact]
    public async Task ImageAttachmentsNeverEnterOcrQueue()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var eml = await CreateMessageWithAttachmentAsync(
            "<image-no-ocr@example.test>", "图片附件", "正文", "scan.png", new byte[] { 1, 2, 3, 4 });
        await store.ImportEmlAsync(eml, "eml", "image-no-ocr-source", "Imported");
        await using (var connection = OpenDatabase())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE email_attachments SET extract_status='ocr_pending';";
            await command.ExecuteNonQueryAsync();
        }

        Assert.Empty(await store.GetPendingOcrAttachmentsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task ImapCheckpointRoundTrips()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        await store.UpsertImapFolderStateAsync("user@example.test", "Inbox", 123, 456, 789, CancellationToken.None);
        var checkpoint = await store.GetImapCheckpointAsync("user@example.test", "Inbox", CancellationToken.None);
        Assert.NotNull(checkpoint);
        Assert.Equal(123u, checkpoint.UidValidity);
        Assert.Equal(456u, checkpoint.LastUid);
    }

    [Fact]
    public async Task DatabaseHasNoAttachmentBinaryColumnsAndPassesIntegrityCheck()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        await using var connection = OpenDatabase();
        Assert.Equal("ok", Convert.ToString(await ScalarAsync(connection, "PRAGMA integrity_check;")));
        Assert.Equal((long)MailStore.LatestSchemaVersion, Convert.ToInt64(await ScalarAsync(connection, "SELECT MAX(version) FROM schema_migrations;")));
        Assert.Equal(PreviewVersions.ForRevision(MailStore.LatestSchemaVersion), await ScalarAsync(connection, "SELECT version FROM schema_version;"));
        Assert.Equal(1L, Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='attachments_fts';")));
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name,sql FROM sqlite_master WHERE type='table';";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var sql = reader.IsDBNull(1) ? string.Empty : reader.GetString(1).ToLowerInvariant();
            Assert.DoesNotContain("base64", sql);
            Assert.DoesNotContain("attachment_blob", sql);
        }
    }

    [Fact]
    public async Task HtmlOnlyMessageRemovesCssAndDecodesEntitiesForSummary()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var message = new MimeMessage();
        message.MessageId = "<html-only@example.test>";
        message.From.Add(new MailboxAddress("HTML发件人", "html@example.test"));
        message.To.Add(new MailboxAddress("收件人", "recipient@example.test"));
        message.Subject = "HTML邮件";
        message.Date = DateTimeOffset.UtcNow;
        message.Body = new BodyBuilder
        {
            HtmlBody = @"<html><head><style>v\:* {behavior:url(#default#VML)}</style></head><body>Dear&nbsp;Mr. Tekk,<br><b>Attached &amp; stamped</b></body></html>"
        }.ToMessageBody();
        var path = Path.Combine(_root, "html-only.eml");
        await message.WriteToAsync(path);

        var imported = await store.ImportEmlAsync(path);
        var row = Assert.Single(await store.GetEmailsAsync([imported.EmailId]));

        Assert.Equal("Dear Mr. Tekk,\nAttached & stamped", row.BodyClean);
        Assert.DoesNotContain("behavior", row.BodyClean);
        Assert.DoesNotContain("&nbsp;", row.BodyClean);
        Assert.NotNull(row.BodyHtmlSanitized);
    }

    [Fact]
    public void ViewerUsesRequestedThreeColumnsAndProtectedMailResources()
    {
        Assert.Contains("grid-template-columns:12% 24% minmax(0,64%)", ViewerHtml.Page);
        Assert.Contains("id=\"folders\"", ViewerHtml.Page);
        Assert.Contains("frame.setAttribute('sandbox','allow-same-origin')", ViewerHtml.Page);
        Assert.Contains("Content-Security-Policy", ViewerHtml.Page);
        Assert.Contains("rewriteInlineImages", ViewerHtml.Page);
        Assert.Contains("?download=true", ViewerHtml.Page);
        Assert.DoesNotContain("/attachment-preview/capabilities", ViewerHtml.Page);
        Assert.DoesNotContain("base+'/preview'", ViewerHtml.Page);
        Assert.Contains("fetch(base+'/reveal',{method:'POST'", ViewerHtml.Page);
        Assert.Contains("link.textContent=filename", ViewerHtml.Page);
        Assert.Contains("link.onclick=async", ViewerHtml.Page);
        Assert.Contains("X-Workmate", ViewerHtml.Page);
        Assert.Contains("'['+m.id+'] '+m.subject", ViewerHtml.Page);
        Assert.Contains("class=\"envelope-label\">发件人", ViewerHtml.Page);
        Assert.Contains("m.attachmentCount>0", ViewerHtml.Page);
        foreach (var field in new[] { "subject", "from", "to", "cc", "body", "attachmentName", "attachmentBody", "since", "before" })
            Assert.Contains($"id=\"{field}\"", ViewerHtml.Page);
        Assert.Contains("/api/search-advanced", ViewerHtml.Page);
        Assert.Contains("id=\"pager\"", ViewerHtml.Page);
        Assert.Contains("第 ${data.page}/${data.totalPages} 页", ViewerHtml.Page);
        var firstRow = ViewerHtml.Page.IndexOf("search-primary", StringComparison.Ordinal);
        var from = ViewerHtml.Page.IndexOf("id=\"from\"", firstRow, StringComparison.Ordinal);
        var to = ViewerHtml.Page.IndexOf("id=\"to\"", from, StringComparison.Ordinal);
        var cc = ViewerHtml.Page.IndexOf("id=\"cc\"", to, StringComparison.Ordinal);
        var subject = ViewerHtml.Page.IndexOf("id=\"subject\"", cc, StringComparison.Ordinal);
        Assert.True(firstRow < from && from < to && to < cc && cc < subject);
        var secondRow = ViewerHtml.Page.IndexOf("search-secondary", subject, StringComparison.Ordinal);
        var body = ViewerHtml.Page.IndexOf("id=\"body\"", secondRow, StringComparison.Ordinal);
        var attachmentName = ViewerHtml.Page.IndexOf("id=\"attachmentName\"", body, StringComparison.Ordinal);
        var attachmentBody = ViewerHtml.Page.IndexOf("id=\"attachmentBody\"", attachmentName, StringComparison.Ordinal);
        var since = ViewerHtml.Page.IndexOf("id=\"since\"", attachmentBody, StringComparison.Ordinal);
        var search = ViewerHtml.Page.IndexOf("type=\"submit\"", since, StringComparison.Ordinal);
        Assert.True(secondRow < body && body < attachmentName && attachmentName < attachmentBody && attachmentBody < since && since < search);
        Assert.Contains(".date-field input{width:125px}", ViewerHtml.Page);
    }

    [Theory]
    [InlineData("document.pdf", 0)]
    [InlineData("photo.JPG", 0)]
    [InlineData("report.docx", 1)]
    [InlineData("sheet.XLSX", 1)]
    [InlineData("slides.ppt", 1)]
    [InlineData("archive.zip", 2)]
    [InlineData("page.html", 2)]
    public void AttachmentPreviewUsesSafeFormatRouting(string fileName, int expected)
    {
        Assert.Equal((AttachmentPreviewKind)expected, AttachmentPreviewService.Classify(fileName));
    }

    [Fact]
    public async Task ViewerPagesAtOneHundredAndLegacyMcpSearchHasNoTotalCap()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        for (var index = 0; index < 105; index++)
            await store.ImportEmlAsync(await CreateMessageAsync(
                $"<unlimited-{index}@example.test>", $"无限检索 {index}", "共同检索正文", includeAttachment: false));

        Assert.Equal(105, (await store.SearchAsync("共同检索正文")).Count);
        var first = await store.SearchViewerPageAsync(new(Body: "共同 检索正文"), 1);
        var second = await store.SearchViewerPageAsync(new(Body: "共同 检索正文"), 2);
        Assert.Equal(105, first.Total);
        Assert.Equal(100, first.Items.Count);
        Assert.Equal(2, first.TotalPages);
        Assert.Equal(5, second.Items.Count);
        Assert.Equal(2, second.Page);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var recentDefault = await store.SearchViewerPageAsync(new(), 1,
            defaultRecentWindow: true, includeFullContent: false, nowMs: now);
        Assert.Equal(105, recentDefault.Total);
        Assert.Equal(100, recentDefault.Items.Count);
        Assert.All(recentDefault.Items, item =>
        {
            Assert.Null(item.BodyText);
            Assert.Null(item.BodyHtmlSanitized);
        });

        await using (var connection = OpenDatabase())
        {
            using var age = connection.CreateCommand();
            age.CommandText = "UPDATE emails SET sent_at_ms=$old,received_at_ms=$old";
            age.Parameters.AddWithValue("$old", now - (long)TimeSpan.FromDays(10).TotalMilliseconds);
            await age.ExecuteNonQueryAsync();
        }
        var quietDefault = await store.SearchViewerPageAsync(new(), 1,
            defaultRecentWindow: true, includeFullContent: false, nowMs: now);
        Assert.Equal(100, quietDefault.Total);
        Assert.Equal(100, quietDefault.Items.Count);
    }

    [Fact]
    public async Task ViewerAdvancedSearchUsesAndTermsWithinEveryField()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var match = await store.ImportEmlAsync(await CreateMessageWithAttachmentAsync(
            "<advanced-match@example.test>", "北汽 陆运 报价", "正文包含项目编号 YHK008", "报价说明.xlsx", [1, 2, 3, 4]));
        await store.ImportEmlAsync(await CreateMessageAsync(
            "<advanced-other@example.test>", "北汽 海运", "另一封正文", includeAttachment: false));
        var pending = Assert.Single(await store.GetPendingAttachmentsAsync(10, CancellationToken.None));
        await store.SaveConversionAsync(pending, "completed", "装卸计划 最终报价", null, null, CancellationToken.None);
        await using (var connection = OpenDatabase())
        {
            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE emails SET cc_recipients='抄送经理 <cc@example.test>' WHERE id=$id";
            update.Parameters.AddWithValue("$id", match.EmailId);
            await update.ExecuteNonQueryAsync();
        }

        var result = await store.SearchViewerAsync(new ViewerSearchQuery(
            Subject: "北汽 陆运", From: "测试 sender", To: "收件人 recipient",
            Cc: "抄送经理 cc", Body: "项目编号 YHK008", AttachmentName: "报价 xlsx",
            AttachmentBody: "装卸 最终报价",
            SinceMs: DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds(),
            BeforeMs: DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds()));

        Assert.Equal(match.EmailId, Assert.Single(result).Id);
        Assert.Empty(await store.SearchViewerAsync(new ViewerSearchQuery(Subject: "北汽 不存在")));
    }

    [Fact]
    public void PaddleOcrWorkerAcceptsUtf8BomBeforeJsonPayload()
    {
        const string json = "{\"success\":true,\"text\":\"识别成功\"}";
        Assert.Equal(json, PaddleOcrWorker.NormalizeWorkerJson("\uFEFF" + json));
        Assert.Equal(json, PaddleOcrWorker.NormalizeWorkerJson(json));
    }

    [Fact]
    public async Task InlineCidImageIsStoredWithoutIncreasingAttachmentCount()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var message = new MimeMessage();
        message.MessageId = "<inline-image@example.test>";
        message.From.Add(new MailboxAddress("图片发件人", "sender@example.test"));
        message.To.Add(new MailboxAddress("收件人", "recipient@example.test"));
        message.Cc.Add(new MailboxAddress("抄送人", "cc@example.test"));
        message.Bcc.Add(new MailboxAddress("密送人", "bcc@example.test"));
        message.Subject = "内嵌图片";
        message.Date = DateTimeOffset.UtcNow;
        var builder = new BodyBuilder { HtmlBody = "<p>正文</p><img src=\"cid:logo@example.test\">" };
        var image = builder.LinkedResources.Add("logo.png", new byte[] { 137, 80, 78, 71 });
        image.ContentId = "logo@example.test";
        message.Body = builder.ToMessageBody();
        var path = Path.Combine(_root, "inline-image.eml");
        await message.WriteToAsync(path);

        var imported = await store.ImportEmlAsync(path, "eml", "inline-image", "收件箱/图片");
        var row = Assert.Single(await store.GetEmailsAsync([imported.EmailId]));
        var attachment = Assert.Single(await store.GetEmailAttachmentsAsync(imported.EmailId));

        Assert.Equal(0, row.AttachmentCount);
        Assert.Contains("收件人 <recipient@example.test>", row.ToRecipients);
        Assert.Contains("抄送人 <cc@example.test>", row.CcRecipients);
        Assert.Contains("密送人 <bcc@example.test>", row.BccRecipients);
        Assert.True(row.EmailSizeBytes > 0);
        Assert.True(attachment.IsInline);
        Assert.Equal("logo@example.test", attachment.ContentId);
        Assert.True(File.Exists(Path.Combine(_paths.AttachmentDirectory, attachment.RelativePath.Replace('/', Path.DirectorySeparatorChar))));
        var dashboard = await store.GetDashboardStatusAsync();
        Assert.Equal(0, dashboard.AttachmentCount);
    }

    [Fact]
    public async Task LegacyLibraryConnectsInPlaceAndRejectsAnOlderSchema()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var message = await CreateMessageAsync("<legacy-link@example.test>", "Legacy link", "Fixture", includeAttachment: true);
        var imported = await store.ImportEmlAsync(message, "eml", "legacy-link", "INBOX");
        var before = Directory.GetFiles(_paths.AttachmentDirectory, "*", SearchOption.AllDirectories);
        Assert.Equal(_paths.Root, LegacyDatabaseImport.GetExistingDataRoot(_paths.DatabasePath));
        Assert.Equal(_paths.Root, LegacyDatabaseImport.GetExistingDataRoot(_paths.Root));
        Assert.Equal("Legacy link", Assert.Single(await store.GetEmailsAsync([imported.EmailId])).Subject);
        Assert.Equal(before, Directory.GetFiles(_paths.AttachmentDirectory, "*", SearchOption.AllDirectories));
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _paths.DatabasePath, Pooling = false }.ToString());
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM schema_migrations WHERE version>=33";
        await command.ExecuteNonQueryAsync();
        Assert.Equal(_paths.Root, LegacyDatabaseImport.GetExistingDataRoot(_paths.DatabasePath));
        command.CommandText = "DELETE FROM schema_migrations WHERE version=32";
        await command.ExecuteNonQueryAsync();
        Assert.Throws<InvalidDataException>(() => LegacyDatabaseImport.GetExistingDataRoot(_paths.DatabasePath));
        command.CommandText = "SELECT MAX(version) FROM schema_migrations";
        Assert.Equal(31L, Convert.ToInt64(await command.ExecuteScalarAsync()));
    }

    [Fact]
    public void LegacySettingsRestoreOnlyFillsMissingConfigurationAndKeepsProcessingOptions()
    {
        var settingsRoot = Path.Combine(_root, "old-settings");
        Directory.CreateDirectory(Path.Combine(settingsRoot, "Runtime"));
        File.WriteAllText(Path.Combine(settingsRoot, "mail-client-discovery.json"), "old");
        File.WriteAllText(Path.Combine(_root, "mail-client-discovery.json"), "current");
        File.WriteAllText(Path.Combine(settingsRoot, "processing-service.json"), """{"FullSpeed":{"Enabled":false}}""");
        File.WriteAllBytes(Path.Combine(settingsRoot, "Runtime", "imap-profile.bin"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(settingsRoot, "mail_knowledge.db"), "never copied");

        Assert.Equal(2, LegacyDatabaseImport.RestoreMissingSettings(settingsRoot, _root));
        Assert.Equal(0, LegacyDatabaseImport.RestoreMissingSettings(settingsRoot, _root));
        Assert.Equal("current", File.ReadAllText(Path.Combine(_root, "mail-client-discovery.json")));
        Assert.False(File.Exists(Path.Combine(_root, "mail_knowledge.db")));
        Assert.False(FullSpeedOptions.LoadFromDisk(_root).Enabled);
    }

    [Fact]
    public async Task MailboxFoldersCanFilterTheMiddleMailList()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var inbox = await CreateMessageAsync("<folder-inbox@example.test>", "客户来信", "正文", includeAttachment: false);
        var sent = await CreateMessageAsync("<folder-sent@example.test>", "已发送", "正文", includeAttachment: false);
        var inboxAlias = await CreateMessageAsync("<folder-inbox-alias@example.test>", "客户来信二", "正文", includeAttachment: false);
        await store.ImportEmlAsync(inbox, "imap", "inbox", "INBOX/客户");
        await store.ImportEmlAsync(inboxAlias, "imap", "inbox-alias", "收件箱/客户");
        await store.ImportEmlAsync(sent, "imap", "sent", "已发送");

        var (folders, receivedCount) = await store.GetMailboxFoldersAsync();
        var filtered = await store.GetEmailsAsync([], "收件箱/客户");

        Assert.Contains(folders, x => x.Path == "收件箱/客户" && x.MessageCount == 2);
        Assert.DoesNotContain(folders, x => x.Path.StartsWith("INBOX", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(folders, x => x.Path == "已发送" && x.MessageCount == 1);
        Assert.Equal(2, receivedCount);
        Assert.Equal(2, filtered.Count);
        Assert.Contains(filtered, x => x.Subject == "客户来信");
        Assert.Contains(filtered, x => x.Subject == "客户来信二");
    }

    [Fact]
    public async Task ExistingImapSourceWithMissingCidResourcesCanBeRefreshed()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var message = new MimeMessage();
        message.MessageId = "<missing-inline@example.test>";
        message.From.Add(new MailboxAddress("发件人", "sender@example.test"));
        message.To.Add(new MailboxAddress("收件人", "recipient@example.test"));
        message.Subject = "缺失的内嵌图片";
        message.Date = DateTimeOffset.UtcNow;
        message.Body = new TextPart("html") { Text = "<p>正文</p><img src=\"cid:missing@example.test\">" };
        var path = Path.Combine(_root, "missing-inline.eml");
        await message.WriteToAsync(path);
        const string sourceKey = "user@example.test|INBOX|1|123";
        await store.ImportEmlAsync(path, "imap", sourceKey, "INBOX");

        Assert.True(await store.SourceExistsAsync("imap", sourceKey));
        Assert.True(await store.NeedsInlineResourceRefreshAsync("imap", sourceKey));
        await store.UpsertImapFolderStateAsync("user@example.test", "INBOX", 1, 200, 1, CancellationToken.None);
        await using (var connection = OpenDatabase())
        {
            await using var reset = connection.CreateCommand();
            reset.CommandText = "DELETE FROM schema_migrations WHERE version>=11;";
            await reset.ExecuteNonQueryAsync();
        }
        await store.InitializeAsync();
        var checkpoint = await store.GetImapCheckpointAsync("user@example.test", "INBOX", CancellationToken.None);
        Assert.NotNull(checkpoint);
        Assert.Equal(122u, checkpoint.LastUid);
    }

    [Fact]
    public async Task ModularMigrationCreatesPluginKnowledgeAndAiTables()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        await using var connection = OpenDatabase();
        foreach (var table in new[] { "plugin_registry", "plugin_audit_log", "source_checkpoints", "knowledge_items", "knowledge_items_fts", "ai_artifacts" })
            Assert.Equal(1L, Convert.ToInt64(await ScalarAsync(connection, $"SELECT COUNT(*) FROM sqlite_master WHERE name='{table}';")));
        Assert.Equal((long)MailStore.LatestSchemaVersion, Convert.ToInt64(await ScalarAsync(connection, "SELECT MAX(version) FROM schema_migrations;")));
    }

    [Fact]
    public async Task BuiltInCatalogExposesRequestedModulesThroughSeparateContractAssembly()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var profiles = new ProtectedProfileStore(_paths);
        var text = new AttachmentConversionScheduler(_paths, store);
        var ocr = new OcrScheduler(_paths, store);
        var modules = BuiltInModuleCatalog.Create(
            _paths, store, new SecretStore(_paths), profiles,
            new ImapScheduler(store, profiles), text, ocr, new RuntimePackageInstaller(_paths),
            new ModuleServiceProvider(new Dictionary<Type, object>()), new ImapWorkmateSync(_paths, store, profiles),
            new WorkspaceImports(_paths, store, profiles, text, ocr), false).Host.Modules;
        var ids = modules.Select(x => x.Descriptor.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("Workmate.Plugin.Abstractions", typeof(IKnowledgeModule).Assembly.GetName().Name);
        Assert.Contains("mail.transport.imap-pop3", ids);
        Assert.Contains("mail.archive.pst-ost", ids);
        Assert.Contains("mail.archive.foxmail", ids);
        Assert.Contains("mail.parser.mime", ids);
        Assert.Contains("attachment.markitdown", ids);
        Assert.Contains("attachment.paddleocr", ids);
        Assert.Contains("runtime.package-installer", ids);
        Assert.Contains("viewer.local-web", ids);
        Assert.Contains("agent.integration", ids);
        Assert.Contains("knowledge.office-files", ids);
        Assert.Contains("ai.mail-assistant", ids);

        await store.RegisterModulesAsync(modules.Select(x => x.Descriptor).ToArray(), CancellationToken.None);
        var registered = await store.GetRegisteredModulesAsync();
        Assert.Equal(modules.Count, registered.Count);
        Assert.Contains(registered, x => x.Id == "knowledge.office-files" && !x.Enabled);
        Assert.Contains(registered, x => x.Id == "agent.integration" && x.Capabilities.Contains("codex"));
    }

    [Fact]
    public async Task AgentIntegrationGeneratesMcpAndSkillPackage()
    {
        var module = new AgentIntegrationModule(_paths);
        var output = Path.Combine(_root, "agent-package");
        var result = await module.GenerateAsync(
            new AgentPackageRequest(AgentTarget.Codex, output, "http://127.0.0.1:9292/mcp", TestValue, "测试知识库"),
            CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal(3, result.Files.Count);
        Assert.All(result.Files, path => Assert.True(File.Exists(path)));
        var config = await File.ReadAllTextAsync(result.Files.Single(x => x.EndsWith(".toml")));
        Assert.Contains("[mcp_servers.workmate]", config);
        Assert.Contains("Workmate.exe", config);
        Assert.Contains("\"--mcp-stdio\"", config);
        Assert.Contains("\"--port\", \"9292\"", config);
        Assert.DoesNotContain(TestValue, config);
        var skill = await File.ReadAllTextAsync(Path.Combine(output, "SKILL.md"));
        Assert.Contains("Never guess", skill);
        Assert.Contains("search_attachments", skill);
        Assert.Contains("get_mail_viewer_link", skill);
        Assert.Contains("attachment_content", skill);
        Assert.Contains("search in both Chinese and English", skill);
        Assert.Contains("http://127.0.0.1:9292/mcp", skill);
    }

    [Fact]
    public async Task ChatGptPackageUsesReadOnlyTunnelAndTheServerRejectsWriteTools()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var module = new AgentIntegrationModule(_paths);
        var output = Path.Combine(_root, "chatgpt-package");
        var package = await module.GenerateAsync(new AgentPackageRequest(AgentTarget.OpenAiAgent,
            output, "http://127.0.0.1:9431/mcp", TestValue, "测试知识库"), default);
        Assert.True(package.Success);
        var spec = await File.ReadAllTextAsync(package.Files.Single(file => file.EndsWith(".txt")));
        Assert.Contains("--mcp-stdio --mcp-read-only", spec);
        Assert.Contains("--port 9431", spec);
        Assert.Contains("sample_mcp_stdio_local", spec);
        Assert.DoesNotContain(TestValue, spec);

        var secrets = new SecretStore(_paths);
        var profiles = new ProtectedProfileStore(_paths);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(secrets);
        builder.Services.AddSingleton(new McpMailActions(_paths, store, profiles));
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        McpEndpoint.Map(app);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var list = new { jsonrpc = "2.0", id = 1, method = "tools/list" };
        using var unauthenticated = await client.PostAsJsonAsync("/mcp/chatgpt", list);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secrets.GetOrCreateMcpToken());
        using var remote = await client.PostAsJsonAsync("/mcp/chatgpt", list);
        var readOnly = (await remote.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("tools");
        Assert.Equal(9, readOnly.GetArrayLength());
        Assert.All(readOnly.EnumerateArray(), tool => Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean()));
        Assert.DoesNotContain(readOnly.EnumerateArray(), item => item.GetProperty("name").GetString() == "create_email_share_link");
        using var local = await client.PostAsJsonAsync("/mcp", list);
        var full = (await local.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetProperty("tools");
        Assert.Contains(full.EnumerateArray(), item => item.GetProperty("name").GetString() == "create_email_draft");
        Assert.DoesNotContain(full.EnumerateArray(), item => item.GetProperty("name").GetString() == "create_email_share_link");
        using var rejected = await client.PostAsJsonAsync("/mcp/chatgpt",
            new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "create_email_draft" } });
        Assert.Equal(-32602, (await rejected.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("error").GetProperty("code").GetInt32());

        foreach (var remoteOnly in new[] { false, true })
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Workmate.exe"))
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                CreateNoWindow = true, StandardInputEncoding = new System.Text.UTF8Encoding(false),
                StandardOutputEncoding = System.Text.Encoding.UTF8
            };
            start.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(
                System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
            start.ArgumentList.Add("--mcp-stdio");
            start.ArgumentList.Add("--data-root");
            start.ArgumentList.Add(_paths.Root);
            start.ArgumentList.Add("--port");
            start.ArgumentList.Add(client.BaseAddress.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (remoteOnly) start.ArgumentList.Add("--mcp-read-only");
            using var bridge = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await bridge.StandardInput.WriteLineAsync("""
                    {"jsonrpc":"2.0","id":3,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}
                    """);
                var init = JsonSerializer.Deserialize<JsonElement>((await bridge.StandardOutput.ReadLineAsync(timeout.Token))!);
                Assert.Equal("2025-06-18", init.GetProperty("result").GetProperty("protocolVersion").GetString());
                await bridge.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
                await bridge.StandardInput.WriteLineAsync(JsonSerializer.Serialize(list));
                var fromBridge = JsonSerializer.Deserialize<JsonElement>((await bridge.StandardOutput.ReadLineAsync(timeout.Token))!);
                var tools = fromBridge.GetProperty("result").GetProperty("tools");
                Assert.Equal(remoteOnly ? readOnly.GetArrayLength() : full.GetArrayLength(), tools.GetArrayLength());
                bridge.StandardInput.Close();
                await bridge.WaitForExitAsync(timeout.Token);
                Assert.Equal(0, bridge.ExitCode);
            }
            finally { if (!bridge.HasExited) bridge.Kill(); }
        }
    }

    [Fact]
    public async Task WorkbuddyPackageUsesStreamableHttpMcpConfiguration()
    {
        var module = new AgentIntegrationModule();
        var output = Path.Combine(_root, "workbuddy-package");
        var result = await module.GenerateAsync(
            new AgentPackageRequest(AgentTarget.Workbuddy, output, "http://127.0.0.1:9292/mcp", TestValue, "本地知识库"),
            CancellationToken.None);

        Assert.True(result.Success);
        var json = await File.ReadAllTextAsync(result.Files.Single(x => x.EndsWith(".json")));
        Assert.Contains("\"mcpServers\"", json);
        Assert.Contains("\"workmate\"", json);
        Assert.Contains("\"type\": \"streamableHttp\"", json);
        Assert.Contains("\"Authorization\": \"Bearer " + TestValue + "\"", json);
        Assert.Contains("\"timeout\": 30000", json);
        Assert.Contains("\"disabled\": false", json);
    }

    [Fact]
    public async Task QwenOfficeUsesTheWorkbuddyMcpConfiguration()
    {
        var module = new AgentIntegrationModule();
        var output = Path.Combine(_root, "ai-search-qwen");
        var result = await module.GenerateAsync(
            new AgentPackageRequest(AgentTarget.QwenOffice, output, "http://127.0.0.1:9292/mcp", TestValue, "本地知识库"),
            CancellationToken.None);

        Assert.True(result.Success);
        var json = await File.ReadAllTextAsync(result.Files.Single(x => x.EndsWith(".json")));
        Assert.Contains("\"mcpServers\"", json);
        Assert.Contains("\"type\": \"streamableHttp\"", json);
        Assert.Contains("http://127.0.0.1:9292/mcp", json);
    }

    [Fact]
    public async Task DoubaoWorkGeneratesHumanReadableConnectorInstructions()
    {
        var module = new AgentIntegrationModule();
        var output = Path.Combine(_root, "ai-search-doubao");
        var result = await module.GenerateAsync(
            new AgentPackageRequest(AgentTarget.DoubaoWork, output, "http://127.0.0.1:9292/mcp", TestValue, "本地知识库"),
            CancellationToken.None);

        Assert.True(result.Success);
        var instructions = await File.ReadAllTextAsync(result.Files.Single(x => x.EndsWith(".txt")));
        Assert.Contains("传输类型：选择HTTP", instructions);
        Assert.Contains("服务器URL：http://127.0.0.1:9292/mcp", instructions);
        Assert.Contains("Header值：Bearer " + TestValue, instructions);
    }

    [Fact]
    public async Task DeepSeekHarnessGeneratesCordisMcpClientConfiguration()
    {
        var module = new AgentIntegrationModule();
        var output = Path.Combine(_root, "ai-search-deepseek");
        var result = await module.GenerateAsync(
            new AgentPackageRequest(AgentTarget.DeepSeekHarness, output, "http://127.0.0.1:9292/mcp", TestValue, "本地知识库"),
            CancellationToken.None);

        Assert.True(result.Success);
        var yaml = await File.ReadAllTextAsync(result.Files.Single(x => x.EndsWith(".yml")));
        Assert.Contains("name: '@deepseek-ai/dsh-mcp-client'", yaml);
        Assert.Contains("transport: streamable-http", yaml);
        Assert.Contains("url: http://127.0.0.1:9292/mcp", yaml);
        Assert.Contains("Authorization: Bearer " + TestValue, yaml);
    }

    [Fact]
    public void LegacyGb2312MojibakeIsRepairedWithoutChangingNormalText()
    {
        var broken = "·ÀÌ¨Ö¸»ÓÖÐÐÄ»áÒé¼ÇÂ¼";
        Assert.Equal("防台指挥中心会议记录", LegacyChineseEncoding.Repair(broken));
        Assert.Equal("陈林威", LegacyChineseEncoding.Repair("³ÂÁÖÍþ"));
        Assert.Equal("Résumé déjà normal", LegacyChineseEncoding.Repair("Résumé déjà normal"));
        Assert.Equal("正常中文不变", LegacyChineseEncoding.Repair("正常中文不变"));
        Assert.Equal("Re: Re: 【外部邮件】 Re: Coming Visit in September + Visa Support & Aqaba Bonded compound Discussion",
            LegacyChineseEncoding.Repair("Re: Re: 【Íâ²¿ÓÊ¼þ】 Re: Coming Visit in September + Visa Support & Aqaba Bonded compound Discussion"));
        Assert.Equal("中文 Résumé déjà normal", LegacyChineseEncoding.Repair("中文 Résumé déjà normal"));
        Assert.Equal("Example Vehicle Shipping）", LegacyChineseEncoding.Repair("Example Vehicle Shipping£©"));
        Assert.Equal("随船实习报告-远洋测试V80、V81-张三.pdf",
            LegacyChineseEncoding.Repair(TestMojibake("随船实习报告-远洋测试V80、V81-张三.pdf")));
    }

    private static string TestMojibake(string text) => System.Text.Encoding.Latin1.GetString(
        System.Text.CodePagesEncodingProvider.Instance.GetEncoding(936)!.GetBytes(text));

    [Fact]
    public async Task Version14MigrationRepairsStoredAttachmentNamesAndSearchIndex()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var imported = await store.ImportEmlAsync(await CreateMessageAsync(
            "<legacy-attachment-name@example.test>", "乱码附件名", "正文", includeAttachment: true));
        await using (var connection = OpenDatabase())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE email_attachments SET original_filename=$name WHERE email_id=$email; DELETE FROM schema_migrations WHERE version>=14";
            command.Parameters.AddWithValue("$name", TestMojibake("随船实习报告-远洋测试V80、V81-张三.pdf"));
            command.Parameters.AddWithValue("$email", imported.EmailId);
            await command.ExecuteNonQueryAsync();
        }

        await store.InitializeAsync();

        Assert.Equal("随船实习报告-远洋测试V80、V81-张三.pdf",
            Assert.Single(await store.GetEmailAttachmentsAsync(imported.EmailId)).OriginalFilename);
        Assert.Single(await store.SearchAttachmentsAsync("随船实习报告"));
    }

    [Fact]
    public async Task Version15MigrationRepairsStoredEmailHtmlAndSearchIndex()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var imported = await store.ImportEmlAsync(await CreateMessageAsync(
            "<legacy-email-text@example.test>", "占位主题", "占位正文", includeAttachment: false));
        await using (var connection = OpenDatabase())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE emails SET subject=$subject,normalized_subject=$subject,body_text=NULL,
                    body_html_sanitized=$html,body_clean=$clean WHERE id=$email;
                DELETE FROM schema_migrations WHERE version>=15;
                """;
            command.Parameters.AddWithValue("$subject", TestMojibake("示例经理8月3日-6日出差报告"));
            command.Parameters.AddWithValue("$html", "<html><body><p>¸÷Î»Áìµ¼¡¢Í¬ÊÂ£¬´ó¼ÒºÃ£¡</p></body></html>");
            command.Parameters.AddWithValue("$clean", "¸÷Î»Áìµ¼¡¢Í¬ÊÂ£¬´ó¼ÒºÃ£¡");
            command.Parameters.AddWithValue("$email", imported.EmailId);
            await command.ExecuteNonQueryAsync();
        }

        await store.InitializeAsync();

        await using (var connection = OpenDatabase())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT subject,body_html_sanitized,body_clean FROM emails WHERE id=$email";
            command.Parameters.AddWithValue("$email", imported.EmailId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("示例经理8月3日-6日出差报告", reader.GetString(0));
            Assert.Contains("各位领导、同事，大家好！", reader.GetString(1));
            Assert.Equal("各位领导、同事，大家好！", reader.GetString(2));
        }
        await using (var connection = OpenDatabase())
            Assert.Equal(1L, Convert.ToInt64(await ScalarAsync(connection,
                "SELECT COUNT(*) FROM legacy_email_text_backup_v15 WHERE email_id=" + imported.EmailId)));
        Assert.Single(await store.SearchAsync("出差报告"));
    }

    [Fact]
    public void PstTreeMessageCountSumsFolderCountsWithoutMatchingNames()
    {
        var tree = """
            (root)
              收件箱  (2174, 783 unread)
                项目（仅此计算机）  (478)
              Sent Items  (68)
              没有邮件的文件夹
            """;
        Assert.Equal(2720, PstImportService.ParseTreeMessageCount(tree));
    }

    [Fact]
    public void ProtectedProfileStoreReportsOnlyCompleteConfiguration()
    {
        var profiles = new ProtectedProfileStore(_paths);
        Assert.False(profiles.IsConfigured());
        profiles.Save(new ImapProfile("user@example.test", "mail.example.test", 993, "user@example.test", TestValue));
        Assert.True(profiles.IsConfigured());
    }

    [Fact]
    public void MailConnectionErrorsAreClassifiedWithoutLeakingServerDetails()
    {
        var authentication = new MailKit.Security.AuthenticationException("password=" + TestValue);
        Assert.Equal(MailConnectionFailureKind.Authentication, MailConnectionValidator.Classify(authentication));
        Assert.Equal("用户名或密码错误，或者邮箱服务器拒绝登录。", MailConnectionValidator.SafeError(authentication));
        Assert.DoesNotContain(TestValue, MailConnectionValidator.SafeError(authentication));

        Assert.Equal(
            MailConnectionFailureKind.Network,
            MailConnectionValidator.Classify(new System.Net.Sockets.SocketException()));
        Assert.Equal(
            MailConnectionFailureKind.Certificate,
            MailConnectionValidator.Classify(new System.Security.Authentication.AuthenticationException("certificate")));
    }

    [Fact]
    public void SchedulerPausesAfterThreeAuthenticationFailuresAndCanResume()
    {
        var profiles = new ProtectedProfileStore(_paths);
        var scheduler = new ImapScheduler(new MailStore(_paths), profiles);
        var notifications = 0;
        scheduler.Notification += (_, _) => notifications++;

        var failure = new ImapSyncResult(0, 0, 1, "authentication failed", MailConnectionFailureKind.Authentication);
        scheduler.HandleResult(failure);
        scheduler.HandleResult(new ImapSyncResult(0, 0, 1, "network", MailConnectionFailureKind.Network));
        scheduler.HandleResult(failure);
        scheduler.HandleResult(failure);
        Assert.False(scheduler.IsAuthenticationPaused);
        Assert.Equal(0, notifications);

        scheduler.HandleResult(failure);
        Assert.True(scheduler.IsAuthenticationPaused);
        Assert.Equal(1, notifications);

        scheduler.ResumeAndSyncNow();
        Assert.False(scheduler.IsAuthenticationPaused);
    }

    [Fact]
    public void ManualClientExportFolderIsStableAndInsideAppData()
    {
        var service = new ManualEmlImportService(_paths, new MailStore(_paths));
        var profile = new ImapProfile("user@example.test", "mail.example.test", 993, "user@example.test", TestValue);

        var directory = service.GetImportDirectory(profile);

        Assert.StartsWith(_paths.ManualImportDirectory, directory, StringComparison.OrdinalIgnoreCase);
        Assert.True(service.IsInManualImportRoot(directory));
        Assert.Equal(directory, service.GetImportDirectory(profile));
        Assert.Equal("客户/项目", MailboxFolderPath.FromClientExportRelativePath(@"客户\项目\message.eml"));
        Assert.Equal(MailboxFolderPath.Root, MailboxFolderPath.FromClientExportRelativePath("message.eml"));
    }

    [Fact]
    public async Task ManualClientImportKeepsFolderPathAndDeletesOnlySuccessfulEmlFiles()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var profile = new ImapProfile("user@example.test", "mail.example.test", 993, "user@example.test", TestValue);
        var service = new ManualEmlImportService(_paths, store);
        var directory = service.GetImportDirectory(profile);
        var projectFolder = Path.Combine(directory, "客户", "项目");
        Directory.CreateDirectory(projectFolder);
        var source = await CreateMessageAsync("<manual-client@example.test>", "手工导入", "客户端导出的邮件正文", includeAttachment: false);
        var good = Path.Combine(projectFolder, "message.eml");
        File.Copy(source, good);
        var bad = Path.Combine(directory, "broken.eml");
        await File.WriteAllTextAsync(bad, "not an eml file");

        var result = await service.ImportAsync(profile, null, CancellationToken.None);

        Assert.Equal(2, result.Total);
        Assert.Equal(1, result.Imported);
        Assert.Equal(0, result.Merged);
        Assert.Equal(1, result.Failed);
        await using (var connection = OpenDatabase())
        {
            Assert.Equal(
                "客户/项目",
                Convert.ToString(await ScalarAsync(connection, "SELECT folder_name FROM email_sources WHERE source_type='eml' AND source_key LIKE 'manual-eml|%';")));
        }

        var deleted = service.DeleteImportedFiles(directory, result.SuccessfulFiles);

        Assert.Equal(1, deleted);
        Assert.False(File.Exists(good));
        Assert.True(File.Exists(bad));
    }

    [Fact]
    public void FoxmailAccountDiscoveryFindsOnlyAccountDirectoriesWithKeys()
    {
        var storage = Path.Combine(_root, "Storage");
        var first = Path.Combine(storage, "first@example.test", "Mails");
        var second = Path.Combine(storage, "second@example.test", "Mails");
        var ignored = Path.Combine(storage, "not-an-account", "Mails");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        Directory.CreateDirectory(ignored);
        File.WriteAllBytes(Path.Combine(first, "Index.key"), new byte[16]);
        File.WriteAllBytes(Path.Combine(second, "Index"), "FXIS"u8.ToArray());

        var accounts = FoxmailImportService.DiscoverAccounts(storage);

        Assert.Equal(2, accounts.Count);
        Assert.Equal("first@example.test", accounts[0].Name);
        Assert.Equal("second@example.test", accounts[1].Name);
    }

    [Fact]
    public async Task VerifiedFoxmailSampleDecryptsByteForByteWhenInstalled()
    {
        var root = @"D:\Program Files\Foxmail 7.2";
        var exe = Path.Combine(root, "Foxmail.exe");
        var mails = Path.Combine(root, "Storage", "sample.user@example.com", "Mails");
        var sample = Path.Combine(mails, "28", "5", "12476");
        if (!File.Exists(exe) || !File.Exists(sample)) return;

        var tables = FoxmailCipherTables.Load(exe);
        foreach (var name in new[] { "IP", "FP", "E", "P", "S", "PC1", "PC2", "ROT" })
            Assert.Equal(tables[name], FoxmailCipherTables.Compatible[name]);
        tables = FoxmailCipherTables.Compatible;
        var key = FoxmailDecryptor.RecoverStorageKey(mails, tables);
        var output = Path.Combine(_root, "foxmail-verified.eml");
        try
        {
            await FoxmailDecryptor.DecryptMailToFileAsync(sample, output, key, tables, CancellationToken.None);
            var raw = await File.ReadAllBytesAsync(output);
            Assert.Equal(3058, raw.Length);
            Assert.Equal("43E7D24B0DFA9E8BBF6000AF37E6C4F8EC75AD2BB11C5FF9D290FC5CC421BA04", Convert.ToHexString(SHA256.HashData(raw)));
            using var message = await MimeMessage.LoadAsync(output);
            Assert.True(FoxmailImportService.IsPlainEml(output));
            Assert.False(string.IsNullOrWhiteSpace(message.Subject));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    [Fact]
    public void FoxmailModifiedUtf7FolderNamesAreDecoded()
    {
        Assert.Equal("INBOX/告知信息", FoxmailFolderMap.DecodeModifiedUtf7("INBOX/&VEp35U,hYG8-"));
        Assert.Equal("已发送", FoxmailFolderMap.DecodeModifiedUtf7("&XfJT0ZAB-"));
        Assert.Equal("R&D", FoxmailFolderMap.DecodeModifiedUtf7("R&-D"));
    }

    [Fact]
    public void VerifiedFoxmailFolderMapRestoresOriginalFoldersWhenInstalled()
    {
        var accountDirectory = @"D:\Program Files\Foxmail 7.2\Storage\sample.user@example.com";
        if (!Directory.Exists(accountDirectory)) return;
        var account = new FoxmailAccount(
            Path.GetFileName(accountDirectory), accountDirectory, Path.Combine(accountDirectory, "Mails"));

        var folders = FoxmailFolderMap.Load(account);

        Assert.Equal("INBOX", folders.GetFolderPath(12476));
        Assert.Equal("INBOX/告知信息", folders.GetFolderPath(522));
    }

    [Fact]
    public async Task ExistingSourceFolderCanBeCorrectedWithoutReimportingMessage()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var eml = await CreateMessageAsync("<folder-update@example.test>", "目录更新", "正文", includeAttachment: false);
        await store.ImportEmlAsync(eml, "foxmail", "foxmail-source", "Foxmail/account");

        await store.UpdateSourceFolderAsync("foxmail", "foxmail-source", "INBOX/项目");

        await using var connection = OpenDatabase();
        Assert.Equal("INBOX/项目", Convert.ToString(await ScalarAsync(connection,
            "SELECT folder_name FROM email_sources WHERE source_type='foxmail' AND source_key='foxmail-source';")));
    }

    [Fact]
    public async Task SourceKeysCanBeLoadedAsOneSnapshot()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var eml = await CreateMessageAsync("<source-snapshot@example.test>", "批量读取来源", "正文", includeAttachment: false);
        await store.ImportEmlAsync(eml, "foxmail", "foxmail-source-a", "INBOX");
        await store.ImportEmlAsync(eml, "foxmail", "foxmail-source-b", "Sent Items");
        await store.ImportEmlAsync(eml, "coremail", "coremail-source", "INBOX");

        var keys = await store.GetSourceKeysAsync("foxmail");

        Assert.Equal(2, keys.Count);
        Assert.Contains("foxmail-source-a", keys);
        Assert.Contains("foxmail-source-b", keys);
        Assert.DoesNotContain("coremail-source", keys);
    }

    private async Task<string> CreateMessageAsync(string messageId, string subject, string body, bool includeAttachment)
    {
        var message = new MimeMessage();
        message.MessageId = messageId;
        message.From.Add(new MailboxAddress("测试发件人", "sender@example.test"));
        message.To.Add(new MailboxAddress("测试收件人", "recipient@example.test"));
        message.Subject = subject;
        message.Date = DateTimeOffset.UtcNow;
        var builder = new BodyBuilder { TextBody = body };
        if (includeAttachment) builder.Attachments.Add("test.txt", new byte[] { 1, 2, 3, 4 });
        message.Body = builder.ToMessageBody();
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".eml");
        await message.WriteToAsync(path);
        return path;
    }

    private async Task<string> CreateMessageWithAttachmentAsync(
        string messageId, string subject, string body, string fileName, byte[] content)
    {
        var message = new MimeMessage();
        message.MessageId = messageId;
        message.From.Add(new MailboxAddress("测试发件人", "sender@example.test"));
        message.To.Add(new MailboxAddress("测试收件人", "recipient@example.test"));
        message.Subject = subject;
        message.Date = DateTimeOffset.UtcNow;
        var builder = new BodyBuilder { TextBody = body };
        builder.Attachments.Add(fileName, content);
        message.Body = builder.ToMessageBody();
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".eml");
        await message.WriteToAsync(path);
        return path;
    }

    [Fact]
    public async Task FoxmailPlainMailNeedsNeitherKnownExecutableNorEncryptionKeys()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var source = Path.Combine(_root, "FoxmailPlain");
        var mails = Path.Combine(source, "Storage", "plain-account", "Mails");
        Directory.CreateDirectory(mails);
        File.WriteAllBytes(Path.Combine(source, "Foxmail.exe"), [1]);
        var eml = await CreateMessageAsync("<plain-foxmail@test>", "plain message", "body", false);
        File.Copy(eml, Path.Combine(mails, "1"));
        File.WriteAllBytes(Path.Combine(mails, "2"), new byte[600]);
        var service = new FoxmailImportService(_paths, store);
        var installation = service.OpenInstallation(source);
        var result = await service.ImportAsync(installation, installation.Accounts, null, default);
        Assert.Equal(1, result.Imported);
        Assert.Equal(1, result.Failed);
        Assert.Contains("不支持本版本号", Assert.Single(result.FailedFiles));
        var repeat = await service.ImportAsync(installation, installation.Accounts, null, default);
        Assert.Equal(1, repeat.Merged);
    }

    [Fact]
    public async Task AttachmentProgressShowsWaitingWorkAndHidesCompletedFiles()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        await store.ImportEmlAsync(await CreateMessageWithAttachmentAsync("<progress-old@test>", "旧任务", "body A", "old.pdf", [1]));
        await store.ImportEmlAsync(await CreateMessageWithAttachmentAsync("<progress-new@test>", "新任务", "body B", "recent.pdf", [2]));
        await store.ImportEmlAsync(await CreateMessageWithAttachmentAsync("<progress-wait@test>", "等待任务", "body C", "waiting.pdf", [3]));
        await using var db = OpenDatabase();
        await using var command = db.CreateCommand();
        var now = DateTimeOffset.UtcNow;
        command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        command.CommandText = """
            UPDATE email_attachments SET extract_status=CASE original_filename WHEN 'waiting.pdf' THEN 'ocr_pending' ELSE 'pending' END;
            INSERT INTO attachment_conversions(attachment_file_id,conversion_type,engine_name,engine_version,status,completed_at_ms)
            SELECT attachment_file_id,'markitdown','markitdown','0.1.7','completed',
                CASE original_filename WHEN 'old.pdf' THEN $now-46800000 ELSE $now-1000 END
            FROM email_attachments WHERE original_filename IN ('old.pdf','recent.pdf');
            INSERT INTO local_ocr_pages(file_id,page_number,status)
            SELECT attachment_file_id,1,'completed' FROM email_attachments WHERE original_filename='waiting.pdf';
            INSERT INTO local_ocr_pages(file_id,page_number,status)
            SELECT attachment_file_id,2,'pending' FROM email_attachments WHERE original_filename='waiting.pdf';
            """;
        await command.ExecuteNonQueryAsync();
        var rows = await store.ReadAttachmentProcessingAsync(new("local", "local"), default);
        var queued = Assert.Single(rows);
        Assert.Equal("waiting.pdf", queued.Name);
        Assert.Equal(2, queued.Pages);
        Assert.Equal("等待处理 · 1/2 页", AttachmentProcessingStatus.Describe(queued, null));
        Assert.True(queued.EmailId > 0);
        var dashboard = await store.GetDashboardStatusAsync();
        Assert.Equal(0, dashboard.WaitingAttachmentCount);
        Assert.Equal(1, dashboard.OcrWaitingCount);
    }

    [Fact]
    public async Task LocalOcrSelectsAnotherFileAfterTimeoutEvenWithSingleFileBatches()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        await store.ImportEmlAsync(await CreateMessageWithAttachmentAsync("<timeout-first@test>", "第一项", "First", "first.pdf", [1]));
        await store.ImportEmlAsync(await CreateMessageWithAttachmentAsync("<timeout-next@test>", "下一项", "Second", "next.pdf", [2]));
        await using var db = OpenDatabase();
        await using var command = db.CreateCommand();
        command.CommandText = "UPDATE email_attachments SET extract_status='ocr_pending';";
        await command.ExecuteNonQueryAsync();
        var first = Assert.Single(await store.GetPendingOcrAttachmentsAsync(1, default));
        var next = Assert.Single(await store.GetPendingOcrAttachmentsAsync(1, default, first.FileId));
        Assert.Equal("first.pdf", first.FileName);
        Assert.Equal("next.pdf", next.FileName);
    }

    [Fact]
    public async Task LocalOcrQueuePreservesCompletedPagesWhenRetryingAndResuming()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        await store.ImportEmlAsync(await CreateMessageAsync("<local-ocr-pages@test>", "PDF", "body", true));
        await using var db = OpenDatabase();
        var file = Convert.ToInt64(await ScalarAsync(db, "SELECT id FROM attachment_files"));
        var pages = await store.InitializeLocalOcrPagesAsync(file, 23, default);
        Assert.Equal(23, pages.Count);
        await store.SaveLocalOcrPageAsync(file, 23, "completed", "最后一页", null, 0, default);
        await store.SaveLocalOcrPageAsync(file, 1, "completed", "第一页", null, 0, default);
        await store.SaveLocalOcrPageAsync(file, 2, "failed", null, "timeout", 0, default);
        Assert.Equal(("## 第 1 页\n\n第一页\n\n## 第 23 页\n\n最后一页", 1),
            await store.ReadLocalOcrResultAsync(file, default));
        Assert.Equal(1, (await store.ResetFailedAttachmentTextConversionsAsync()).Requeued);

        var reopened = new MailStore(_paths);
        pages = await reopened.GetLocalOcrPagesAsync(file, default);
        Assert.Equal("completed", pages[0].Status);
        Assert.Equal("pending", pages[1].Status);
        Assert.Equal(0, pages[1].Attempts);
        Assert.Equal("completed", pages[22].Status);
        Assert.Equal(2, (await reopened.GetDashboardStatusAsync()).LocalOcrPagesCompleted);
    }

    [Fact]
    public async Task ResetOcrFailuresRequeuesAttachmentAndRetainsLegacyPageResults()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        await store.ImportEmlAsync(await CreateMessageAsync("<ocr-reset@test>", "OCR", "body", true));
        await using var db = OpenDatabase();
        await using var sql = db.CreateCommand();
        sql.CommandText = """
            UPDATE email_attachments SET extract_status='ocr_failed',retry_count=3;
            INSERT INTO company_ocr_pages(file_id,page_number,request_id,task_id,status,text,attempts)
            SELECT id,1,'success-request','success-task','completed','retained text',0 FROM attachment_files;
            INSERT INTO company_ocr_pages(file_id,page_number,request_id,task_id,status,attempts)
            SELECT id,2,'failed-request','failed-task','failed',3 FROM attachment_files;
            """;
        await sql.ExecuteNonQueryAsync();
        var result = await store.ResetFailedAttachmentTextConversionsAsync();
        Assert.Equal(1, result.Requeued);
        Assert.Equal("ocr_pending", await ScalarAsync(db, "SELECT extract_status FROM email_attachments LIMIT 1"));
        Assert.Equal("retained text", await ScalarAsync(db, "SELECT text FROM company_ocr_pages WHERE page_number=1"));
        Assert.Equal(1L, Convert.ToInt64(await ScalarAsync(db,
            "SELECT COUNT(*) FROM company_ocr_pages WHERE page_number=2 AND status='failed' AND task_id='failed-task' AND attempts=3")));
        Assert.Equal(0, (await store.ResetFailedAttachmentTextConversionsAsync()).Requeued);
    }

    [Fact]
    public async Task CorruptOpenXmlAttachmentIsIgnoredDuringImport()
    {
        var store = new MailStore(_paths);
        await store.InitializeAsync();
        var eml = await CreateMessageWithAttachmentAsync(
            "corrupt-openxml@example.test", "Corrupt attachment", "Body", "broken.xlsx",
            new byte[] { 0x50, 0x4B, 0x03, 0x04, 1, 2, 3, 4 });

        var imported = await store.ImportEmlAsync(eml);

        Assert.Empty(await store.GetEmailAttachmentsAsync(imported.EmailId));
        await using var connection = OpenDatabase();
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM attachment_files;"));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT attachment_count FROM emails WHERE id={imported.EmailId};"));
    }

    private SqliteConnection OpenDatabase()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _paths.DatabasePath }.ToString());
        connection.Open();
        return connection;
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private async Task AssertAttachmentStateAsync(string status, int retryCount)
    {
        await using var connection = OpenDatabase();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT extract_status,retry_count FROM email_attachments LIMIT 1;";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(status, reader.GetString(0));
        Assert.Equal(retryCount, reader.GetInt32(1));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
