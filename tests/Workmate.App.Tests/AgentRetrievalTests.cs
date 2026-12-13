using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MimeKit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Workmate;

public sealed class AgentRetrievalTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "agent-retrieval-" + Guid.NewGuid().ToString("N"));
    private LocalPaths Paths => new(root);
    private MailStore Store => new(Paths);
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private async Task<long> Import(string subject, string body, string? messageId = null, string? reply = null, string[]? references = null, string account = "a@test", string folder = "INBOX", bool attachment = false, int day = 1)
    {
        Directory.CreateDirectory(Paths.TempDirectory); Directory.CreateDirectory(Paths.AttachmentDirectory);
        var message = new MimeMessage { Subject = subject, MessageId = messageId ?? Guid.NewGuid().ToString("N") + "@test", Date = new DateTimeOffset(2026, 8, day, 12, 0, 0, TimeSpan.Zero), InReplyTo = reply };
        message.From.Add(new MailboxAddress("张三", "sender@test")); message.To.Add(new MailboxAddress("李四", "recipient@test")); message.Cc.Add(new MailboxAddress("抄送", "cc@test"));
        foreach (var reference in references ?? []) message.References.Add(reference);
        var builder = new BodyBuilder { TextBody = body };
        if (attachment) builder.Attachments.Add("报价.xlsx", Encoding.UTF8.GetBytes("attachment fixture " + subject));
        message.Body = builder.ToMessageBody();
        var eml = Path.Combine(Paths.TempDirectory, Guid.NewGuid() + ".eml"); await message.WriteToAsync(eml);
        return (await Store.ImportEmlAsync(eml, "imap", account + "|" + folder + "|1|" + Guid.NewGuid(), folder)).EmailId;
    }
    private async Task Sql(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Paths.DatabasePath}"); await db.OpenAsync(); using var c = db.CreateCommand(); c.CommandText = sql; await c.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task RepliesInheritTopicsAcrossLateImportsAndCatalogListsExistingKeys()
    {
        await Store.InitializeAsync();
        var reply = await Import("renamed", "third", "third@test", reply: "second@test");
        var separate = await Import("renamed", "unrelated", "other@test");
        await Import("another title", "second", "second@test", references: ["first@test"]);
        var rootId = await Import("original", "first", "first@test");
        await Sql($"""
            INSERT INTO mail_focus_topics VALUES('port','Port','Summary','2026-08-01','2026-08-10',NULL,1);
            INSERT INTO mail_focus_topic_evidence VALUES('port',{rootId});
            INSERT INTO mail_home_email_analysis(email_id,revision,policy_version,level,base_score,group_title,
                reason,topics,actions,issues,updated_at)
            SELECT {rootId},0,active_version,'weak',1,'A','R','["rail"]','[]','[]',1 FROM mail_agent_policy_state;
            """);
        var inherited = Json(await Store.ReadEmailSectionAsync(reply, false, 0, 100)).GetProperty("topicIds");
        Assert.Equal(new[] { "port", "rail" }, inherited.Deserialize<string[]>());
        Assert.Empty(Json(await Store.ReadEmailSectionAsync(separate, false, 0, 100)).GetProperty("topicIds").EnumerateArray());
        var page = Json(await Store.ListMailTopicsAsync(null, 1, default));
        Assert.Equal("port", page.GetProperty("nextCursor").GetString());
        var next = Json(await Store.ListMailTopicsAsync("port", 1, default));
        Assert.Equal("rail", next.GetProperty("topics")[0].GetProperty("key").GetString());
        Assert.Equal(JsonValueKind.Null, next.GetProperty("nextCursor").ValueKind);
    }

    [Fact]
    public async Task SearchFiltersCombinationsAndLiteralTerms()
    {
        await Store.InitializeAsync();
        var match = await Import("项目 YHK-008", "北汽 吉达 陆运 100%完成", attachment: true);
        await Import("项目 YHK-009", "北汽 海运", account: "b@test", folder: "Sent Items", day: 2);
        Assert.Equal(match, Assert.Single((await Store.SearchEmailsPageAsync(new(Query: "北汽 陆运"))).Items).Id);
        Assert.Equal(1, (await Store.SearchEmailsPageAsync(new(Query: "吉达 海运", Mode: "any"))).Total);
        Assert.Equal(0, (await Store.SearchEmailsPageAsync(new(Query: "北汽 陆运", Mode: "phrase"))).Total);
        Assert.Single((await Store.SearchEmailsPageAsync(new(Query: "\"北汽 吉达\" YHK-008"))).Items);
        Assert.Single((await Store.SearchEmailsPageAsync(new(Query: "100%"))).Items);
        Assert.Equal(0, (await Store.SearchEmailsPageAsync(new(Query: "_' OR 1=1 --", Mode: "phrase"))).Total);
        var pending = Assert.Single(await Store.GetPendingAttachmentsAsync(10, default));
        await Store.SaveConversionAsync(pending, "completed", "USD 陆运报价", null, null, default);
        var q = new MailQuery(Account: "imap:a@test", Folder: "收件箱", From: "张三 sender", To: "recipient", Cc: "抄送 cc@test",
            Subject: "项目 YHK-008", Body: "北汽 吉达", AttachmentName: "报价 xlsx", AttachmentContent: "USD 陆运",
            Participant: "cc@test", HasAttachments: true, AttachmentType: "xlsx", SourceType: "imap",
            SinceMs: new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            BeforeMs: new DateTimeOffset(2026, 8, 2, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
        Assert.Equal(match, Assert.Single((await Store.SearchEmailsPageAsync(q)).Items).Id);
        Assert.Empty((await Store.SearchEmailsPageAsync(q with { Account = "imap:b@test" })).Items);
        Assert.Empty((await Store.SearchEmailsPageAsync(q with { Subject = "YHK-009" })).Items);
        Assert.Equal(match, Assert.Single((await Store.SearchAttachmentPassagesAsync(q)).Items).EmailId);
        var sources = Json(await Store.ListMailSourcesAsync()); Assert.Equal(2, sources.GetArrayLength());
    }

    [Fact]
    public async Task InboxAndCustomFoldersAppearInDefaultSearchWithOrderedMailboxFolders()
    {
        await Store.InitializeAsync();
        var inbox = await Import("Inbox message", "scope test", folder: "INBOX/Customers", attachment: true);
        var custom = await Import("Custom message", "scope test", "custom@test", folder: "Operations");
        await Import("Custom message", "scope test", "custom@test", folder: "INBOX");
        await Import("Draft message", "scope test", folder: "Drafts", attachment: true);
        await Import("Sent message", "scope test", folder: "[Gmail]/Sent Mail", attachment: true);
        await Import("Spam message", "scope test", folder: "[Gmail]/Spam");
        await Import("Deleted message", "scope test", folder: "Deleted Items");
        await Import("Calendar message", "scope test", folder: "Calendar");

        Assert.Equal(new[] { inbox, custom }.Order(), (await Store.SearchEmailsPageAsync(new())).Items.Select(x => x.Id).Order());
        Assert.Empty((await Store.SearchEmailsPageAsync(new(Folder: "Drafts"))).Items);
        Assert.Equal(inbox, Assert.Single((await Store.SearchAttachmentPassagesAsync(new())).Items).EmailId);
        Assert.Equal(2, (await Store.SearchViewerPageAsync(new(), 1)).Total);
        Assert.Equal(2, (await Store.SearchViewerPageAsync(new(Body: "scope test"), 1)).Total);
        Assert.Equal(2, (await Store.SearchAsync("scope")).Count);
        Assert.Equal(2, (await Store.SearchAsync("st")).Count);
        Assert.Equal("Sent message", Assert.Single((await Store.SearchViewerPageAsync(new(), 1, "Sent Mail")).Items).Subject);

        var (folders, count) = await Store.GetMailboxFoldersAsync();
        Assert.Equal(2, count);
        Assert.Equal(new[] { "收件箱", "收件箱/Customers", "Drafts", "Sent Mail", "Operations", "Spam", "Deleted Items", "Calendar" },
            folders.Select(x => x.Path));
    }

    [Fact]
    public async Task SameSourceAccountFolderAndSubfoldersAreRequired()
    {
        await Store.InitializeAsync();
        await Import("same", "content", "same@test", account: "a@test", folder: "INBOX/客户");
        await Import("same", "content", "same@test", account: "b@test", folder: "Sent Items");
        Assert.Empty((await Store.SearchEmailsPageAsync(new(Account: "imap:a@test", Folder: "Sent Items"))).Items);
        Assert.Single((await Store.SearchEmailsPageAsync(new(Account: "imap:a@test", Folder: "收件箱", IncludeSubfolders: true))).Items);
        Assert.Empty((await Store.SearchEmailsPageAsync(new(Account: "imap:a@test", Folder: "收件箱"))).Items);
    }

    [Fact]
    public async Task CursorPagesExcludeNewImportsAndRejectChangedQuery()
    {
        await Store.InitializeAsync();
        var ids = new List<long>(); for (var i = 0; i < 5; i++) ids.Add(await Import("分页", "body " + i));
        var q = new MailQuery(Query: "分页", PageSize: 2);
        var first = await Store.SearchEmailsPageAsync(q); Assert.Equal(5, first.Total); Assert.True(first.Truncated);
        await Import("分页", "newbody", day: 2);
        var second = await Store.SearchEmailsPageAsync(q with { Cursor = first.NextCursor });
        var third = await Store.SearchEmailsPageAsync(q with { Cursor = second.NextCursor });
        Assert.Null(third.NextCursor); Assert.False(third.Truncated);
        Assert.Equal(ids.OrderDescending(), first.Items.Concat(second.Items).Concat(third.Items).Select(x => x.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.SearchEmailsPageAsync(q with { Query = "changed", Cursor = first.NextCursor }));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.SearchEmailsPageAsync(q with { Cursor = "invalid" }));
        Assert.DoesNotContain("bodyText", Json(first).ToString());
    }

    [Fact]
    public async Task PageSizeCanReturnMoreThanOneHundredResults()
    {
        await Store.InitializeAsync();
        for (var i = 0; i < 105; i++) await Import("批量查询", "正文 " + i);
        var first = await Store.SearchEmailsPageAsync(new(Query: "批量查询", PageSize: 101));
        Assert.Equal(105, first.Total);
        Assert.Equal(101, first.Items.Count);
        Assert.NotNull(first.NextCursor);
        var second = await Store.SearchEmailsPageAsync(new(Query: "批量查询", PageSize: 101, Cursor: first.NextCursor));
        Assert.Equal(4, second.Items.Count);
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public async Task LayeredReadingDoesNotSendBodyUnlessRequested()
    {
        await Store.InitializeAsync(); var id = await Import("正文", "First\nSecond\n" + new string('x', 10000));
        var metadata = Json(await Store.ReadEmailSectionAsync(id)); Assert.Equal(JsonValueKind.Null, metadata.GetProperty("body").ValueKind);
        var first = Json(await Store.ReadEmailSectionAsync(id, true, 0, 7)).GetProperty("body");
        Assert.Equal("First\nS", first.GetProperty("text").GetString()); Assert.Equal(7, first.GetProperty("nextOffset").GetInt32());
        var next = Json(await Store.ReadEmailSectionAsync(id, true, 7, 7)).GetProperty("body"); Assert.Equal(2, next.GetProperty("startLine").GetInt32());
        Assert.False(Json(await Store.ReadEmailSectionAsync(999999)).GetProperty("found").GetBoolean());
        var emoji = MailStore.Slice("😀abc", 0, 1); Assert.Equal("😀", emoji.Text); Assert.Equal(2, emoji.NextOffset);
    }

    [Fact]
    public async Task ThreadsUseHeadersNotSubjectAndHandleMissingParentCycles()
    {
        await Store.InitializeAsync();
        var parent = await Import("同主题", "parent", "parent@test", day: 2);
        var reply = await Import("RE: 同主题", "reply", "reply@test", "parent@test", day: 3);
        await Import("同主题", "unrelated", "unrelated@test", day: 1);
        await Import("different", "sibling", "sibling@test", references: ["parent@test"], day: 4);
        var result = Json(await Store.GetThreadAsync(reply, 2)); var page = result.GetProperty("page"); Assert.Equal(3, page.GetProperty("total").GetInt64());
        Assert.Equal(parent, page.GetProperty("items")[0].GetProperty("id").GetInt64());
        var last = Json(await Store.GetThreadAsync(reply, 2, page.GetProperty("nextCursor").GetString())).GetProperty("page"); Assert.Single(last.GetProperty("items").EnumerateArray());
        var orphan = await Import("orphan", "orphan", "orphan@test", "missing@test");
        await Import("sibling orphan", "orphan 2", "orphan2@test", "missing@test");
        result = Json(await Store.GetThreadAsync(orphan)); Assert.Equal(2, result.GetProperty("page").GetProperty("total").GetInt64()); Assert.Equal(1, result.GetProperty("missingMessageCount").GetInt32());
        await Sql($"INSERT INTO email_thread_links VALUES({parent},'reply@test','references'); UPDATE emails SET thread_headers_known=0 WHERE id={parent}");
        result = Json(await Store.GetThreadAsync(parent)); Assert.Equal(1, result.GetProperty("headersMissingCount").GetInt64());
    }

    [Fact]
    public async Task AttachmentSearchReadsLocatedPassagesAndDetectsTextChanges()
    {
        await Store.InitializeAsync(); var id = await Import("附件", "邮件内容", attachment: true);
        var pending = Assert.Single(await Store.GetPendingAttachmentsAsync(10, default));
        var text = "# 运费表\n" + new string('x', 2000) + "\n陆运报价 YHK-008\n" + new string('z', 4000);
        await Store.SaveConversionAsync(pending, "completed", text, null, null, default);
        var result = await Store.SearchAttachmentPassagesAsync(new(Query: "陆运 YHK-008", AttachmentType: "xlsx"));
        var hit = Assert.Single(result.Items); Assert.Equal(id, hit.EmailId); Assert.Contains("陆运报价", hit.Passage.Text); Assert.Equal("运费表", hit.Sheet); Assert.Null(hit.Page);
        Assert.True(hit.Passage.Truncated); Assert.Contains("提取文本L", hit.Citation);
        var continued = await Store.ReadAttachmentPassageAsync(id, hit.AttachmentIndex, hit.Passage.NextOffset!.Value, 50, hit.TextVersion);
        Assert.Equal(50, continued!.Passage.Text.Length);
        Assert.Null(await Store.ReadAttachmentPassageAsync(999999, hit.AttachmentIndex));
        await Store.SaveConversionAsync(pending, "completed", "new text", null, null, default);
        await Assert.ThrowsAsync<ArgumentException>(() => Store.ReadAttachmentPassageAsync(id, hit.AttachmentIndex, 0, 20, hit.TextVersion));
    }

    [Fact]
    public async Task UnconvertedAttachmentHasStatusAndNoInventedLocation()
    {
        await Store.InitializeAsync(); await Import("未转换", "正文", attachment: true);
        var hit = Assert.Single((await Store.SearchAttachmentPassagesAsync(new(Query: "报价"))).Items);
        Assert.Empty(hit.Passage.Text); Assert.Null(hit.Page); Assert.Null(hit.Sheet); Assert.Null(hit.ConversionStatus);
    }

    [Fact]
    public async Task McpToolsReturnCamelCaseAndStructuredErrors()
    {
        await Store.InitializeAsync(); await Import("工具测试", "正文");
        var result = Json(await AgentTools.CallAsync("search_emails", Json(new { query = "工具", page_size = 1 }), Store));
        Assert.False(result.GetProperty("isError").GetBoolean());
        using var payload = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal(1, payload.RootElement.GetProperty("total").GetInt64());
        foreach (var args in new[] { Json(new { page_size = 0 }), Json(new { typo = "yes" }), Json(new { since_ms = 3, before_ms = 2 }), Json(new { query = "\"unclosed" }) })
            Assert.True(Json(await AgentTools.CallAsync("search_emails", args, Store)).GetProperty("isError").GetBoolean());
        Assert.False(Json(await AgentTools.CallAsync("search_emails", Json(new { page_size = 101 }), Store)).GetProperty("isError").GetBoolean());
        Assert.False(Json(await AgentTools.CallAsync("list_mail_sources", default, Store)).GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task UpgradeBackfillsAccountsWithoutInventingThreadHeaders()
    {
        await Store.InitializeAsync(); var id = await Import("历史邮件", "正文");
        await Sql("DELETE FROM schema_migrations WHERE version>=13; UPDATE email_sources SET account_key='',account_name=''; UPDATE emails SET thread_headers_known=0");
        await Store.InitializeAsync();
        Assert.Single((await Store.SearchEmailsPageAsync(new(Account: "imap:a@test"))).Items);
        Assert.Equal(1, Json(await Store.GetThreadAsync(id)).GetProperty("headersMissingCount").GetInt64());
    }

    [Fact]
    public async Task OcrPageIsOnlyTakenFromExplicitHeading()
    {
        await Store.InitializeAsync(); var id = await Import("OCR", "body", attachment: true);
        var file = Assert.Single(await Store.GetPendingAttachmentsAsync(10, default));
        await Sql($"UPDATE email_attachments SET extract_status='ocr_pending',original_filename='scan.pdf' WHERE attachment_file_id={file.FileId}");
        var pending = Assert.Single(await Store.GetPendingOcrAttachmentsAsync(10, default));
        await Store.SaveOcrConversionAsync(pending, "completed", "## 第 7 页\n报价说明\n" + new string('x', 200), null, null, default);
        var hit = Assert.Single((await Store.SearchAttachmentPassagesAsync(new(Query: "报价说明", EmailId: id))).Items);
        Assert.Equal(7, hit.Page); Assert.Null(hit.Sheet); Assert.Contains("not_recorded", hit.ExtractionCoverage);
        await Store.SaveOcrConversionAsync(pending, "completed", "报价说明，没有页码", null, null, default);
        hit = Assert.Single((await Store.SearchAttachmentPassagesAsync(new(Query: "报价说明"))).Items);
        Assert.Null(hit.Page);
    }

    [Fact]
    public async Task McpEndpointListsAndDispatchesCurrentToolsOnly()
    {
        await Store.InitializeAsync(); await Import("HTTP工具", "验证正文");
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        async Task<JsonElement> Request(object request)
        {
            var ctx = new DefaultHttpContext { RequestServices = services };
            ctx.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(request)); ctx.Response.Body = new MemoryStream();
            var result = await McpEndpoint.HandleAsync(ctx, Store); await result.ExecuteAsync(ctx);
            ctx.Response.Body.Position = 0; using var document = await JsonDocument.ParseAsync(ctx.Response.Body); return document.RootElement.Clone();
        }
        var initialized = await Request(new { jsonrpc = "2.0", id = 0, method = "initialize",
            @params = new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "test", version = "1" } } });
        Assert.Equal("2024-11-05", initialized.GetProperty("result").GetProperty("protocolVersion").GetString());
        var listing = await Request(new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        var definitions = listing.GetProperty("result").GetProperty("tools"); Assert.Equal(14, definitions.GetArrayLength());
        var names = definitions.EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
        Assert.Equal(14, names.Distinct().Count());
        Assert.Contains("list_mail_topics", names); Assert.Contains("search_emails", names); Assert.Contains("read_email", names);
        Assert.Contains("search_attachments", names); Assert.Contains("read_attachment", names);
        Assert.Contains("create_email_draft", names); Assert.Contains("update_email_draft", names); Assert.Contains("set_email_flagged", names);
        Assert.Contains("claim_mail_ai_task", names); Assert.Contains("finish_mail_ai_task", names);
        Assert.DoesNotContain("create_email_share_link", names);
        var removedShare = await Request(new { jsonrpc = "2.0", id = 4, method = "tools/call",
            @params = new { name = "create_email_share_link" } });
        using (var payload = JsonDocument.Parse(removedShare.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!))
            Assert.Equal("未知工具", payload.RootElement.GetProperty("error").GetString());
        Assert.DoesNotContain("search_emails_v2", names); Assert.DoesNotContain("get_email_attachments", names);
        var response = await Request(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "search_emails", arguments = new { subject = "HTTP", body = "验证", page_size = 101 } } });
        using (var payload = JsonDocument.Parse(response.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!))
            Assert.Equal(1, payload.RootElement.GetProperty("total").GetInt64());
        var linkResponse = await Request(new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name = "get_mail_viewer_link", arguments = new { ids = new[] { 1, 2 } } } });
        using var linkPayload = JsonDocument.Parse(linkResponse.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal("http://127.0.0.1:9292/mail-viewer?ids=1,2", linkPayload.RootElement.GetProperty("url").GetString());
        Assert.False(linkPayload.RootElement.TryGetProperty("ticket", out _));
    }

    [Fact]
    public async Task DraftBuilderSupportsStoredAndBase64AttachmentsWithoutSending()
    {
        await Store.InitializeAsync();
        var sourceId = await Import("附件来源", "正文", attachment: true);
        var sourceAttachmentIndex = Assert.Single(await Store.GetEmailAttachmentsAsync(sourceId), x => !x.IsInline).AttachmentIndex;
        var actions = new McpMailActions(Paths, Store, new ProtectedProfileStore(Paths));
        var message = await actions.BuildDraftMessageAsync(
            new ImapProfile("author@example.test", "imap.example.test", 993, "author@example.test", Guid.NewGuid().ToString("N")),
            new CreateDraftRequest(
                ["recipient@example.test"], ["copy@example.test"], [], "草稿主题", "纯文本", "<p>HTML</p>",
                [new(sourceId, sourceAttachmentIndex, null, null, null), new(null, null, "note.txt", "text/plain", Convert.ToBase64String(Encoding.UTF8.GetBytes("hello")))]),
            CancellationToken.None);
        Assert.Equal("草稿主题", message.Subject);
        Assert.Equal("author@example.test", message.From.Mailboxes.Single().Address);
        Assert.Equal(2, message.Attachments.Count());
    }

    [Fact]
    public async Task DraftUpdatePreservesOmittedFieldsAndCanClearAttachments()
    {
        var actions = new McpMailActions(Paths, Store, new ProtectedProfileStore(Paths));
        var message = await actions.BuildDraftMessageAsync(
            new ImapProfile("author@example.test", "imap.example.test", 993, "author@example.test", Guid.NewGuid().ToString("N")),
            new CreateDraftRequest(["recipient@example.test"], ["copy@example.test"], [], "原主题", "原正文", "<b>原正文</b>",
                [new(null, null, "note.txt", "text/plain", "SGVsbG8=")]), CancellationToken.None);
        var originalBody = message.Body;
        var originalAttachment = Assert.Single(message.Attachments);
        var update = new UpdateDraftRequest("author@example.test", "Drafts", message.MessageId!, null, null,
            null, [], null, "新主题", null, null, null);

        await actions.ApplyDraftUpdateAsync(message, update, CancellationToken.None);
        Assert.Equal("新主题", message.Subject);
        Assert.Empty(message.Cc);
        Assert.Equal("recipient@example.test", Assert.Single(message.To.Mailboxes).Address);
        Assert.Same(originalBody, message.Body);

        await actions.ApplyDraftUpdateAsync(message, update with { BodyText = "新正文" }, CancellationToken.None);
        Assert.Equal("新正文", message.TextBody);
        Assert.Null(message.HtmlBody);
        Assert.Same(originalAttachment, Assert.Single(message.Attachments));

        await actions.ApplyDraftUpdateAsync(message, update with { Attachments = [] }, CancellationToken.None);
        Assert.Empty(message.Attachments);
        Assert.Equal("新正文", message.TextBody);
    }

    [Fact]
    public void ImapSourceLocationParserUsesServerUidNotDatabaseId()
    {
        Assert.True(MailStore.TryParseImapSourceKey("user@example.test|INBOX/客户|报价|123|456", out var location));
        Assert.NotNull(location);
        Assert.Equal("user@example.test", location!.Account);
        Assert.Equal("INBOX/客户|报价", location.Folder);
        Assert.Equal((uint)123, location.UidValidity);
        Assert.Equal((uint)456, location.Uid);
        Assert.False(MailStore.TryParseImapSourceKey("user@example.test|INBOX|123|not-a-uid", out _));
    }

    [Fact]
    public async Task EmptyResultsAndLiteralWildcardsStayBounded()
    {
        await Store.InitializeAsync(); await Import("100% _", "正文"); await Import("正常", "内容");
        Assert.Single((await Store.SearchEmailsPageAsync(new(Query: "%"))).Items);
        Assert.Single((await Store.SearchEmailsPageAsync(new(Query: "_"))).Items);
        var empty = await Store.SearchEmailsPageAsync(new(Query: "absent")); Assert.Equal(0, empty.Total); Assert.Null(empty.NextCursor);
        Assert.False(Json(await Store.GetThreadAsync(999999)).GetProperty("found").GetBoolean());
        await Assert.ThrowsAsync<ArgumentException>(() => Store.ReadEmailSectionAsync(1, true, -1));
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(root)) Directory.Delete(root, true); }
}
