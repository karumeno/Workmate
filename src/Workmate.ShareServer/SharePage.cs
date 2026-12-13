using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Workmate.Sharing;

internal static class SharePage
{
    private static readonly string[] Template = LoadTemplate();
    private static readonly string DisplayScript = """
        const format = new Intl.DateTimeFormat('zh-CN', {dateStyle:'medium',timeStyle:'short'});
        for (const item of document.querySelectorAll('time[datetime]')) {
          const date = new Date(item.dateTime);
          if (Number.isFinite(date.getTime())) item.textContent = format.format(date);
        }
        const contents = document.querySelector('.contents');
        if (contents && matchMedia('(max-width: 720px)').matches) contents.open = false;
        """.ReplaceLineEndings("\n");
    public static string SecurityPolicy { get; } =
        "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; " +
        $"script-src 'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(DisplayScript)))}'";

    private static readonly HashSet<string> Elements = new(StringComparer.Ordinal)
    {
        "a", "b", "blockquote", "br", "caption", "code", "dd", "div", "dl", "dt", "em", "h1", "h2", "h3",
        "h4", "h5", "h6", "hr", "i", "li", "ol", "p", "pre", "s", "small", "span", "strong", "sub",
        "sup", "table", "tbody", "td", "tfoot", "th", "thead", "tr", "u", "ul"
    };
    private static readonly HashSet<string> Omitted = new(StringComparer.Ordinal)
    {
        "script", "style", "template", "iframe", "noscript", "object", "svg", "math", "head", "title"
    };

    public static string Render(ShareManifest manifest, string key, DateTimeOffset expiry)
    {
        var page = new StringBuilder(Template[0]);
        var multiple = manifest.Emails.Length > 1;
        page.Append("<header class='masthead'><div class='masthead-inner'><strong>邮件分享</strong><p class='expiry'>有效至 ");
        AppendTime(page, expiry);
        page.Append("</p></div></header><main class='layout ").Append(multiple ? "multiple" : "single").Append("'>");
        if (multiple)
        {
            page.Append("<details class='contents' open><summary>邮件目录（").Append(manifest.Emails.Length).Append(" 封）</summary><nav aria-label='邮件目录'><ol>");
            for (var i = 0; i < manifest.Emails.Length; i++)
                page.Append("<li><a href='#mail-").Append(i).Append("'>").Append(Encode(Subject(manifest.Emails[i]))).Append("</a></li>");
            page.Append("</ol></nav></details>");
        }

        var parser = new HtmlParser();
        var files = manifest.Files.Select((file, index) => (File: file, Index: index)).ToLookup(item => item.File.EmailIndex);
        page.Append("<div class='mail-list'>");
        for (var i = 0; i < manifest.Emails.Length; i++)
        {
            var mail = manifest.Emails[i];
            var titleTag = multiple ? "h2" : "h1";
            page.Append("<article class='message' id='mail-").Append(i).Append("' aria-labelledby='subject-").Append(i)
                .Append("'><header class='mail-head'><").Append(titleTag).Append(" id='subject-").Append(i).Append("'>")
                .Append(Encode(Subject(mail))).Append("</").Append(titleTag).Append("><dl class='envelope'><dt>发件人</dt><dd>")
                .Append(Encode(string.IsNullOrWhiteSpace(mail.Sender) ? "未知" : mail.Sender)).Append("</dd>");
            if (mail.SentAtMs != 0)
            {
                page.Append("<dt>发件时间</dt><dd>");
                AppendTime(page, DateTimeOffset.FromUnixTimeMilliseconds(mail.SentAtMs));
                page.Append("</dd>");
            }
            page.Append("</dl></header>");
            var attachments = files[i].ToArray();
            if (attachments.Length > 0) AppendAttachments(page, attachments, key, multiple);

            page.Append("<div class='mail-body' dir='auto'>");
            if (!string.IsNullOrWhiteSpace(mail.Html))
            {
                var imageIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var (file, index) in attachments)
                    if (!string.IsNullOrWhiteSpace(file.ContentId)) imageIndices.TryAdd(file.ContentId.Trim().Trim('<', '>'), index);
                var rich = new StringBuilder();
                var hasContent = false;
                if (parser.ParseDocument(mail.Html).Body is { } body)
                    foreach (var node in body.ChildNodes)
                        AppendSafeNode(rich, node, key, imageIndices, 0, ref hasContent);
                if (hasContent)
                    page.Append(rich);
                else
                    AppendPlain(page, mail.Body);
            }
            else AppendPlain(page, mail.Body);
            page.Append("</div></article>");
        }
        return page.Append("</div></main><script>").Append(DisplayScript).Append("</script>").Append(Template[1]).ToString();
    }

    private static void AppendSafeNode(StringBuilder page, INode node, string key,
        Dictionary<string, int> images, int depth, ref bool hasContent)
    {
        if (node is IText text)
        {
            page.Append(Encode(text.Data));
            hasContent |= !string.IsNullOrWhiteSpace(text.Data);
            return;
        }
        if (depth >= 80 || node is not IElement element || element.NamespaceUri != "http://www.w3.org/1999/xhtml" ||
            Omitted.Contains(element.LocalName)) return;
        var name = element.LocalName;
        if (name == "img")
        {
            var source = element.GetAttribute("src");
            if (source is not null && source.StartsWith("cid:", StringComparison.OrdinalIgnoreCase) &&
                images.TryGetValue(Uri.UnescapeDataString(source[4..]).Trim().Trim('<', '>'), out var index))
            {
                page.Append("<img loading='lazy' src='/s/").Append(key).Append("/inline/").Append(index)
                    .Append("' alt=\"").Append(Encode(element.GetAttribute("alt"))).Append("\">");
                hasContent = true;
            }
            return;
        }
        var known = Elements.Contains(name);
        if (known)
        {
            if (name == "table") page.Append("<div class='table-scroll' tabindex='0' role='region' aria-label='邮件表格'>");
            page.Append('<').Append(name);
            if (name == "a" && Uri.TryCreate(element.GetAttribute("href"), UriKind.Absolute, out var uri) &&
                uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host))
                page.Append(" href=\"").Append(Encode(uri.AbsoluteUri)).Append("\" target='_blank' rel='noopener noreferrer'");
            if (name is "td" or "th")
                foreach (var attribute in new[] { "colspan", "rowspan" })
                    if (int.TryParse(element.GetAttribute(attribute), out var span) && span is >= 1 and <= 100)
                        page.Append(' ').Append(attribute).Append('=').Append(span.ToString(CultureInfo.InvariantCulture));
            page.Append('>');
        }
        foreach (var child in element.ChildNodes) AppendSafeNode(page, child, key, images, depth + 1, ref hasContent);
        if (known && name is not ("br" or "hr")) page.Append("</").Append(name).Append('>');
        if (name == "table") page.Append("</div>");
    }

    private static void AppendAttachments(StringBuilder page, (ShareFile File, int Index)[] files, string key, bool multiple)
    {
        var heading = multiple ? "h3" : "h2";
        page.Append("<section class='attachments' aria-label='附件'><").Append(heading).Append(">附件（")
            .Append(files.Length).Append("）</").Append(heading).Append("><ul>");
        foreach (var (file, index) in files)
        {
            var size = file.SizeBytes switch
            {
                < 1024 => $"{file.SizeBytes} B",
                < 1024 * 1024 => FormattableString.Invariant($"{file.SizeBytes / 1024d:0.#} KB"),
                _ => FormattableString.Invariant($"{file.SizeBytes / (1024d * 1024):0.#} MB")
            };
            page.Append("<li><a class='file' href='/s/").Append(key).Append("/files/").Append(index)
                .Append("' download><span class='file-name'>").Append(Encode(file.Name))
                .Append("</span><span class='file-size'>").Append(size);
            if (file.IsInline) page.Append(" · 内嵌");
            page.Append("</span></a></li>");
        }
        page.Append("</ul></section>");
    }

    public static string? InlineImageContentType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (bytes.StartsWith(new byte[] { 255, 216, 255 })) return "image/jpeg";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "image/gif";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8)) return "image/webp";
        return null;
    }

    private static void AppendPlain(StringBuilder page, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) page.Append("<p class='empty'>无正文</p>");
        else page.Append("<div class='plain'>").Append(Encode(text)).Append("</div>");
    }

    private static void AppendTime(StringBuilder page, DateTimeOffset time) =>
        page.Append("<time datetime='").Append(time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)).Append("'>")
            .Append(time.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)).Append("</time>");

    private static string Subject(ShareMail mail) => string.IsNullOrWhiteSpace(mail.Subject) ? "无主题" : mail.Subject;
    private static string Encode(string? value) => WebUtility.HtmlEncode(value) ?? "";
    private static string[] LoadTemplate()
    {
        using var stream = typeof(SharePage).Assembly.GetManifestResourceStream("SharePage.html")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split("<!-- share-content -->", 2, StringSplitOptions.None);
    }
}
