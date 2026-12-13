using System.Text.Json;

namespace Workmate;

internal static class AgentTools
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static object Field(string type, string description) => new { type, description };
    private static readonly Dictionary<string, object> QueryFields = new()
    {
        ["query"] = Field("string", "跨字段关键词；mode控制全部、任一或完整短语。留空时只使用字段条件。"),
        ["email_id"] = Field("integer", "限定一封邮件；附件查询时可按此ID列出其普通附件及短片段。"),
        ["mode"] = new { type = "string", @enum = new[] { "all", "any", "phrase" }, @default = "all" },
        ["account"] = Field("string", "list_mail_sources 返回的 account 键，精确匹配。"),
        ["source_type"] = Field("string", "来源类型，例如 foxmail/coremail/imap/pst/ost。"),
        ["folder"] = Field("string", "原文件夹或展示目录路径；收件箱与INBOX视为别名。"),
        ["include_subfolders"] = Field("boolean", "是否包含子目录，默认false。账号和目录必须属于同一来源记录。"),
        ["from"] = Field("string", "发件人姓名或地址。空格分词，各词必须同时匹配此字段；双引号保留短语。"),
        ["to"] = Field("string", "收件人。空格分词，各词必须同时匹配此字段；双引号保留短语。"),
        ["cc"] = Field("string", "抄送人。空格分词，各词必须同时匹配此字段；双引号保留短语。"),
        ["participant"] = Field("string", "发件人、收件人、抄送或密送中的参与者；每个词可出现在任一参与者字段。"),
        ["subject"] = Field("string", "主题。空格分词，各词必须同时出现在主题中；双引号保留短语。"),
        ["body"] = Field("string", "邮件正文。空格分词，各词必须同时出现在正文中；双引号保留短语。"),
        ["attachment_name"] = Field("string", "普通附件名。各词必须同时出现在同一附件名中。"),
        ["attachment_content"] = Field("string", "已经成功提取的普通附件文字。各词必须同时出现在同一附件的当前提取文本中。"),
        ["since_ms"] = Field("integer", "发送时间下界，包含；Unix毫秒。无发送时间时用接收时间。"),
        ["before_ms"] = Field("integer", "发送时间上界，不包含；Unix毫秒。"),
        ["has_attachments"] = Field("boolean", "是否有普通附件，不含正文内嵌图片。"),
        ["attachment_type"] = Field("string", "普通附件扩展名，例如pdf、xlsx。"),
        ["page_size"] = new { type = "integer", minimum = 1, @default = 20 },
        ["cursor"] = Field("string", "上一页nextCursor；继续翻页时必须保留所有其他查询参数。"),
        ["sort"] = new { type = "string", @enum = new[] { "newest", "oldest" }, @default = "newest" }
    };
    private static object Tool(string name, string description, Dictionary<string, object> properties, params string[] required) =>
        new { name, description, inputSchema = new { type = "object", properties, required, additionalProperties = false } };
    private static readonly Dictionary<string, object> DraftFields = new()
    {
        ["to"] = new { type = "array", items = new { type = "string" }, description = "收件人邮箱地址数组，可为空。" },
        ["cc"] = new { type = "array", items = new { type = "string" }, description = "抄送邮箱地址数组，可为空。" },
        ["bcc"] = new { type = "array", items = new { type = "string" }, description = "密送邮箱地址数组，可为空。" },
        ["subject"] = Field("string", "草稿主题。"),
        ["body_text"] = Field("string", "纯文本正文，可与HTML正文同时提供。"),
        ["body_html"] = Field("string", "HTML正文，可与纯文本正文同时提供。"),
        ["attachments"] = new
        {
            type = "array", maxItems = 20,
            description = "附件数组。已有附件使用source_email_id和attachment_index；新附件使用filename和content_base64。两种方式不能混用。解码后总计最多25MB。",
            items = new
            {
                type = "object", additionalProperties = false,
                properties = new Dictionary<string, object>
                {
                    ["source_email_id"] = Field("integer", "知识库邮件ID。"),
                    ["attachment_index"] = Field("integer", "该邮件的普通附件索引，使用search_attachments返回的attachmentIndex。"),
                    ["filename"] = Field("string", "Base64附件的文件名。"),
                    ["content_type"] = Field("string", "可选MIME类型，例如application/pdf。"),
                    ["content_base64"] = Field("string", "新附件的Base64内容。")
                }
            }
        }
    };

    internal static readonly object[] Definitions =
    [
        Tool("list_mail_topics", "分页读取已有话题的稳定 key、标题和摘要。继续翻页传 nextCursor。", new()
        {
            ["cursor"] = Field("string", "上一页的 nextCursor。"),
            ["page_size"] = new { type = "integer", minimum = 1, maximum = 100, @default = 50 }
        }),
        Tool("list_mail_sources", "只读列出来源账号键、账号名称、文件夹和邮件数；先查询此工具获得account筛选值，不返回源文件路径。", []),
        Tool("search_emails", "默认仅搜索已收邮件。组合搜索邮件。主题、发件人、收件人、抄送、正文、附件名、附件格式、附件内容和邮件时间均可在一次调用中分别限定；返回精简候选、总数和分页游标。", QueryFields),
        Tool("read_email", "按ID读取信封、来源和可选正文；include_body默认false。正文按offset/max_chars分段返回，nextOffset非空时继续读取。", new()
        {
            ["id"] = Field("integer", "内部邮件ID。"), ["include_body"] = Field("boolean", "是否读取纯文本正文，默认false。"),
            ["offset"] = Field("integer", "正文UTF-16字符偏移，默认0，使用上次nextOffset。"),
            ["max_chars"] = new { type = "integer", minimum = 1, maximum = 12000, @default = 4000 }
        }, "id"),
        Tool("get_thread", "按Message-ID/In-Reply-To/References读取可确认的邮件会话，时间正序，支持分页。不会按相同主题猜测关联；检查headersMissingCount、missingMessageCount和graphTruncated。", new()
        {
            ["id"] = Field("integer", "任一会话内邮件ID。"), ["page_size"] = new { type = "integer", minimum = 1, @default = 20 },
            ["cursor"] = Field("string", "上一页page.nextCursor；保留id与page_size。")
        }, "id"),
        Tool("search_attachments", "默认仅搜索已收邮件。组合搜索普通附件，支持邮件字段、附件名、格式、提取内容和邮件时间筛选；返回附件命中片段、位置、提取状态、总数和分页游标。", QueryFields),
        Tool("read_attachment", "按邮件ID和attachmentIndex分段读取单个附件提取文本。nextOffset非空时继续读取；传text_version防止重提取后引用错位。", new()
        {
            ["email_id"] = Field("integer", "邮件ID。"), ["attachment_index"] = Field("integer", "搜索结果attachmentIndex，不是fileId。"),
            ["offset"] = Field("integer", "标准化换行后的UTF-16偏移，默认0，使用上次nextOffset。"),
            ["max_chars"] = new { type = "integer", minimum = 1, maximum = 12000, @default = 4000 },
            ["text_version"] = Field("string", "搜索或上次读取返回的textVersion。")
        }, "email_id", "attachment_index"),
        Tool("claim_mail_ai_task", "按任务编号和 WorkBuddy GUID 领取指定邮件任务，返回处理要求、邮件 ID 和结果回写 lease。", new()
        {
            ["task_id"] = Field("integer", "指令中的 Workmate 邮件任务编号。"),
            ["workbuddy_id"] = Field("string", "同一指令中的 WorkBuddy GUID。")
        }, "task_id", "workbuddy_id"),
        Tool("finish_mail_ai_task", "向指定邮件任务回写结构化结果。需要文件时先将文件保存到该 WorkBuddy 工作目录。回复邮件输出 draft 草稿，等待用户确认。", new()
        {
            ["task_id"] = Field("integer", "已领取的 Workmate 邮件任务编号。"),
            ["lease"] = Field("string", "领取该任务返回的 lease。"),
            ["summary"] = Field("string", "处理结果摘要，可列出实际生成的交付文件名。"),
            ["error"] = Field("string", "执行失败时填写具体原因。"),
            ["outputs"] = new { type = "array", maxItems = 10, items = new
            {
                type = "object", additionalProperties = false,
                properties = new { title = Field("string", "结果标题或草稿主题。"),
                    format = new { type = "string", @enum = new[] { "draft", "markdown", "text" } },
                    content = Field("string", "结果或草稿正文。") },
                required = new[] { "title", "format", "content" }
            } }
        }, "task_id", "lease"),
        Tool("create_email_draft", "把邮件草稿写入当前IMAP账号的服务器草稿箱；只保存草稿，绝不发送。附件可引用知识库已有普通附件，也可传入Base64内容。", DraftFields, "subject"),
        Tool("update_email_draft", "按 create_email_draft 返回的 account、folder 和 messageId 修改当前 IMAP 草稿。只修改提供的字段，不发送。成功后保存返回的新标识。", new(DraftFields)
        {
            ["account"] = Field("string", "创建草稿时返回的账号。"),
            ["folder"] = Field("string", "创建草稿时返回的草稿箱目录。"),
            ["message_id"] = Field("string", "草稿创建或上次更新返回的 messageId。"),
            ["uid"] = Field("integer", "可选，草稿创建或上次更新返回的 uid；无值时省略。"),
            ["uid_validity"] = Field("integer", "可选，草稿创建或上次更新返回的 uidValidity；无值时省略。"),
            ["body_text"] = Field("string", "新纯文本正文；提供任一正文字段会整体替换正文。"),
            ["body_html"] = Field("string", "新 HTML 正文；需要两种版本时与 body_text 一起提供。")
        }, "account", "folder", "message_id"),
        Tool("set_email_flagged", "在当前IMAP服务器上设置或取消邮件的\\Flagged星标。email_id是知识库内部ID，程序会校验其服务器UID和UIDVALIDITY；多个服务器位置时必须指定folder。", new()
        {
            ["email_id"] = Field("integer", "search_emails或read_email返回的知识库邮件ID。"),
            ["flagged"] = Field("boolean", "true设置星标，false取消星标；默认true。"),
            ["folder"] = Field("string", "可选的IMAP原始文件夹名；同一邮件对应多个服务器位置时必填。")
        }, "email_id")
    ];
    internal static bool Handles(string? name) => name is "list_mail_topics" or "list_mail_sources" or "search_emails" or "read_email" or "get_thread" or "search_attachments" or "read_attachment" or "create_email_draft" or "update_email_draft" or "set_email_flagged" or "claim_mail_ai_task" or "finish_mail_ai_task";

    private static string? String(JsonElement a, string key) => a.TryGetProperty(key, out var v) ? v.GetString() : null;
    private static long? Long(JsonElement a, string key) => a.TryGetProperty(key, out var v) ? v.GetInt64() : null;
    private static int Int(JsonElement a, string key, int fallback) => checked((int)(Long(a, key) ?? fallback));
    private static bool? Bool(JsonElement a, string key) => a.TryGetProperty(key, out var v) ? v.GetBoolean() : null;
    private static string RequiredString(JsonElement a, string key) =>
        String(a, key) is { } value && !string.IsNullOrWhiteSpace(value) ? value
            : throw new ArgumentException(key + " 不能为空。");
    private static uint? OptionalUid(JsonElement a, string key) =>
        a.TryGetProperty(key, out _) ? checked((uint)Id(a, key)) : null;
    private static long Id(JsonElement a, string key) => Long(a, key) is long id && id > 0 ? id : throw new ArgumentException(key + " 必须为正整数。");
    private static MailQuery Query(JsonElement a) => new(
        Query: String(a, "query") ?? "", Mode: String(a, "mode") ?? "all", Account: String(a, "account"), Folder: String(a, "folder"),
        IncludeSubfolders: Bool(a, "include_subfolders") ?? false, From: String(a, "from"), To: String(a, "to"), Cc: String(a, "cc"),
        Participant: String(a, "participant"), Subject: String(a, "subject"), Body: String(a, "body"), AttachmentName: String(a, "attachment_name"),
        AttachmentContent: String(a, "attachment_content"), SinceMs: Long(a, "since_ms"), BeforeMs: Long(a, "before_ms"),
        HasAttachments: Bool(a, "has_attachments"), AttachmentType: String(a, "attachment_type"), SourceType: String(a, "source_type"),
        PageSize: Int(a, "page_size", 20), Cursor: String(a, "cursor"), Sort: String(a, "sort") ?? "newest", EmailId: Long(a, "email_id"));

    private static IReadOnlyList<string> StringArray(JsonElement a, string key)
    {
        if (!a.TryGetProperty(key, out var value)) return [];
        if (value.ValueKind != JsonValueKind.Array) throw new ArgumentException(key + " 必须是字符串数组。");
        var result = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw new ArgumentException(key + " 必须是字符串数组。");
            result.Add(item.GetString() ?? string.Empty);
        }
        return result;
    }

    private static IReadOnlyList<DraftAttachmentInput> DraftAttachments(JsonElement a)
    {
        if (!a.TryGetProperty("attachments", out var value)) return [];
        if (value.ValueKind != JsonValueKind.Array) throw new ArgumentException("attachments 必须是数组。");
        var allowed = new HashSet<string>(["source_email_id", "attachment_index", "filename", "content_type", "content_base64"], StringComparer.Ordinal);
        var result = new List<DraftAttachmentInput>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Any(x => !allowed.Contains(x.Name)))
                throw new ArgumentException("attachments包含未知字段或不是对象。");
            result.Add(new(Long(item, "source_email_id"), Long(item, "attachment_index") is long index ? checked((int)index) : null,
                String(item, "filename"), String(item, "content_type"), String(item, "content_base64")));
        }
        return result;
    }

    internal static async Task<object> CallAsync(string name, JsonElement a, MailStore db, McpMailActions? mailActions = null, CancellationToken cancellationToken = default)
    {
        try
        {
            if (a.ValueKind == JsonValueKind.Undefined) a = JsonSerializer.SerializeToElement(new { });
            if (a.ValueKind != JsonValueKind.Object) throw new ArgumentException("arguments 必须是对象。");
            var definition = JsonSerializer.SerializeToElement(Definitions.First(d => JsonSerializer.SerializeToElement(d).GetProperty("name").GetString() == name));
            var schema = definition.GetProperty("inputSchema").GetProperty("properties");
            if (a.EnumerateObject().Any(p => !schema.TryGetProperty(p.Name, out _))) throw new ArgumentException("存在未知参数，请按工具schema填写。");
            object? payload = name switch
            {
                "list_mail_topics" => await db.ListMailTopicsAsync(String(a, "cursor"), Int(a, "page_size", 50), cancellationToken),
                "list_mail_sources" => await db.ListMailSourcesAsync(),
                "search_emails" => await db.SearchEmailsPageAsync(Query(a)),
                "read_email" => await db.ReadEmailSectionAsync(Id(a, "id"), Bool(a, "include_body") ?? false, Int(a, "offset", 0), Int(a, "max_chars", 4000)),
                "get_thread" => await db.GetThreadAsync(Id(a, "id"), Int(a, "page_size", 20), String(a, "cursor")),
                "search_attachments" => await db.SearchAttachmentPassagesAsync(Query(a)),
                "read_attachment" => await db.ReadAttachmentPassageAsync(Id(a, "email_id"), Int(a, "attachment_index", -1), Int(a, "offset", 0), Int(a, "max_chars", 4000), String(a, "text_version")),
                "claim_mail_ai_task" => await ClaimMailTaskAsync(db, a, cancellationToken),
                "finish_mail_ai_task" => await FinishMailTaskAsync(db, a, cancellationToken),
                "create_email_draft" => await (mailActions ?? throw new InvalidOperationException("邮箱写入服务未初始化。"))
                    .CreateDraftAsync(new(StringArray(a, "to"), StringArray(a, "cc"), StringArray(a, "bcc"), String(a, "subject") ?? string.Empty,
                        String(a, "body_text"), String(a, "body_html"), DraftAttachments(a)), cancellationToken),
                "update_email_draft" => await (mailActions ?? throw new InvalidOperationException("邮箱写入服务未初始化。"))
                    .UpdateDraftAsync(new(RequiredString(a, "account"), RequiredString(a, "folder"), RequiredString(a, "message_id"),
                        OptionalUid(a, "uid"), OptionalUid(a, "uid_validity"),
                        a.TryGetProperty("to", out _) ? StringArray(a, "to") : null,
                        a.TryGetProperty("cc", out _) ? StringArray(a, "cc") : null,
                        a.TryGetProperty("bcc", out _) ? StringArray(a, "bcc") : null,
                        String(a, "subject"), String(a, "body_text"), String(a, "body_html"),
                        a.TryGetProperty("attachments", out _) ? DraftAttachments(a) : null), cancellationToken),
                "set_email_flagged" => await (mailActions ?? throw new InvalidOperationException("邮箱写入服务未初始化。"))
                    .SetFlaggedAsync(Id(a, "email_id"), Bool(a, "flagged") ?? true, String(a, "folder"), cancellationToken),
                _ => throw new ArgumentException("未知工具")
            };
            return new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(payload, Json) } }, isError = false };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or OverflowException or JsonException)
        {
            return new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(new { error = "invalid_arguments", message = ex.Message }, Json) } }, isError = true };
        }
        catch (Exception ex) when (name is "create_email_draft" or "update_email_draft" or "set_email_flagged" && ex is not OperationCanceledException)
        {
            var message = MailConnectionValidator.Classify(ex) == MailConnectionFailureKind.Unknown
                ? "邮箱服务器操作失败，请检查服务器是否支持该操作并稍后重试。"
                : MailConnectionValidator.SafeError(ex);
            return new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(new { error = "mail_server_error", message }, Json) } }, isError = true };
        }
    }

    private static async Task<object> ClaimMailTaskAsync(MailStore db, JsonElement args, CancellationToken token)
    {
        var id = Id(args, "task_id");
        if (!Guid.TryParseExact(RequiredString(args, "workbuddy_id"), "D", out var guid) || guid == Guid.Empty)
            throw new ArgumentException("workbuddy_id 必须是本次任务的 GUID。");
        return await db.ClaimAiTaskAsync(new("workbuddy-" + guid.ToString("N"), id, guid), token)
            ?? throw new InvalidOperationException("任务编号与 GUID 不匹配，或该任务已结束。");
    }

    private static async Task<object> FinishMailTaskAsync(MailStore db, JsonElement args, CancellationToken token)
    {
        var id = Id(args, "task_id");
        var outputs = args.TryGetProperty("outputs", out var data) ? data.Deserialize<AiTaskOutput[]>(Json) : null;
        var finish = new AiTaskFinish(RequiredString(args, "lease"), String(args, "summary"), outputs, String(args, "error"));
        if (!await db.FinishAiTaskAsync(id, finish, token))
            throw new InvalidOperationException("任务领取凭证无效或不同的结果已保存。");
        return new { id, saved = true };
    }

}
