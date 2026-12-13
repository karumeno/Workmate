namespace Workmate;

internal enum MailboxFolderKind { Inbox, Drafts, Sent, Custom, Junk, Deleted, Archive, System, Calendar }

internal static class MailboxFolderPath
{
    public const string Root = "/";

    internal static MailboxFolderKind Kind(string? folderPath)
    {
        var path = WithoutProviderRoot(Normalize(folderPath));
        var slash = path.IndexOf('/');
        var root = slash < 0 ? path : path[..slash];
        return root.ToLowerInvariant() switch
        {
            "inbox" or "收件箱" or "收件" => MailboxFolderKind.Inbox,
            "draft" or "drafts" or "draft items" or "草稿" or "草稿箱" => MailboxFolderKind.Drafts,
            "sent" or "sent items" or "sent mail" or "sent messages" or "已发送" or "已发送邮件" or "发送箱" or "发件箱"
                => MailboxFolderKind.Sent,
            "calendar" or "calendars" or "日历" or "行事历" => MailboxFolderKind.Calendar,
            "archive" or "archives" or "归档" or "存档" => MailboxFolderKind.Archive,
            "junk" or "junk mail" or "junk e-mail" or "spam" or "垃圾邮件" or "垃圾箱" => MailboxFolderKind.Junk,
            "trash" or "bin" or "deleted" or "deleted items" or "deleted messages"
                or "已删除" or "已删除邮件" or "回收站" or "废件箱" => MailboxFolderKind.Deleted,
            "all" or "all mail" or "all messages" or "全部邮件" or "所有邮件"
                or "outbox" or "待发送" or "contacts" or "tasks" or "notes" or "联系人" or "任务" or "便笺"
                or "starred" or "important" or "已加星标" or "重要邮件" => MailboxFolderKind.System,
            _ => MailboxFolderKind.Custom
        };
    }

    internal static bool IsReceived(string? folderPath) =>
        Kind(folderPath) is MailboxFolderKind.Inbox or MailboxFolderKind.Custom or MailboxFolderKind.Archive;

    public static string Normalize(string? folderPath, char directorySeparator = '/')
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return Root;
        var normalized = folderPath.Replace(directorySeparator, '/').Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(segment => segment != ".");
        var result = string.Join('/', segments);
        return string.IsNullOrEmpty(result) ? Root : result;
    }

    public static string ToViewerPath(string? folderPath)
    {
        var normalized = WithoutProviderRoot(Normalize(folderPath));
        if (normalized.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) return "收件箱";
        if (normalized.StartsWith("INBOX/", StringComparison.OrdinalIgnoreCase)) return "收件箱/" + normalized[6..];
        return normalized;
    }

    public static IReadOnlyList<string> ViewerAliases(string? folderPath)
    {
        var display = ToViewerPath(folderPath);
        var providerAliases = ProviderRoots.Select(root => root + "/" + display).ToArray();
        if (display.Equals("收件箱", StringComparison.OrdinalIgnoreCase)) return ["收件箱", "INBOX"];
        if (display.StartsWith("收件箱/", StringComparison.OrdinalIgnoreCase))
            return [display, "INBOX/" + display[4..]];
        return [display, ..providerAliases];
    }

    private static readonly string[] ProviderRoots = ["[Gmail]", "[Google Mail]"];
    private static string WithoutProviderRoot(string path)
    {
        var slash = path.IndexOf('/');
        return slash > 0 && ProviderRoots.Contains(path[..slash], StringComparer.OrdinalIgnoreCase)
            ? path[(slash + 1)..] : path;
    }

    public static string FromPstExportRelativePath(string relativeFilePath)
    {
        var normalized = Normalize(relativeFilePath);
        var slash = normalized.LastIndexOf('/');
        var directory = slash < 0 ? Root : normalized[..slash];
        if (directory == Root) return Root;

        var segments = directory.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ipmIndex = Array.FindIndex(segments, segment =>
            segment.Equals("IPM_SUBTREE", StringComparison.OrdinalIgnoreCase));
        if (ipmIndex >= 0)
        {
            segments = segments.Skip(ipmIndex + 1).ToArray();
        }
        else if (segments.Length > 1 &&
                 (segments[0].StartsWith("根目录", StringComparison.OrdinalIgnoreCase) ||
                  segments[0].StartsWith("Root", StringComparison.OrdinalIgnoreCase)))
        {
            segments = segments.Skip(1).ToArray();
        }

        return segments.Length == 0 ? Root : string.Join('/', segments);
    }

    public static string FromPstSourceKey(string sourceKey)
    {
        var separator = -1;
        for (var index = 0; index < 3; index++)
        {
            separator = sourceKey.IndexOf('|', separator + 1);
            if (separator < 0) return Root;
        }
        return FromPstExportRelativePath(sourceKey[(separator + 1)..]);
    }

    public static string FromClientExportRelativePath(string relativeFilePath)
    {
        var normalized = Normalize(relativeFilePath);
        var slash = normalized.LastIndexOf('/');
        return slash < 0 ? Root : Normalize(normalized[..slash]);
    }
}
