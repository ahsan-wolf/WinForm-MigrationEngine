using System.Text;
using System.Text.RegularExpressions;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// HTML helpers for Angular templates. The IR keeps unrecognized markup as raw HTML fragments whose
/// open/close tags are split across sibling nodes (e.g. <c>&lt;div class="x"&gt;</c> in one node and
/// <c>&lt;/div&gt;</c> in a later one), so fragments are sanitized individually and each sibling list
/// is then balanced as a whole. These operate on HTML tags, never on C#.
/// </summary>
internal static class AngularHtml
{
    private static readonly Regex ServerComment = new(@"<%--.*?--%>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ServerBlock = new(@"<%.*?%>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex DocType = new(@"<!DOCTYPE[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex IeConditionalBlock = new(@"<!--\[if[^\]]*\]>.*?<!\[endif\]-->", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex IeConditionalMarker = new(@"<!--\[if[^\]]*\]>|<!\[if[^\]]*\]>|<!\[endif\]-->|<!\[endif\]>|<!--<!\[endif\]-->|<!-->", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Script =new(@"<script\b.*?</script\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex StyleBlock = new(@"<style\b.*?</style\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LegacyEmbed = new(@"<(object|applet|marquee)\b.*?</\1\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RunAt = new(@"\s+runat\s*=\s*(""[^""]*""|'[^']*'|\w+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Token = new(
        @"<!--.*?-->|</\s*(?<close>[A-Za-z][\w:-]*)\s*>|<(?<open>[A-Za-z][\w:-]*)(?<attrs>(?:""[^""]*""|'[^']*'|[^>""'])*)>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    public static string Comment(string text) => "<!-- " + text.Replace("--", "- -").Replace("\r", " ").Replace("\n", " ").Trim() + " -->";

    /// <summary>Escapes characters Angular's template parser treats as syntax in plain text.</summary>
    public static string EscapeText(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("{", "&#123;").Replace("}", "&#125;").Replace("@", "&#64;");

    public static string EscapeAttr(string value) =>
        value.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("{", "&#123;").Replace("}", "&#125;");

    /// <summary>Makes one raw fragment safe to embed: server blocks and legacy/unsafe elements become
    /// visible review comments (never silently dropped), <c>runat</c> is stripped, and plain-text
    /// segments are escaped. The fragment is NOT balanced here — see <see cref="Balance"/>.</summary>
    public static string SanitizeFragment(string raw, ICollection<string> notes, Func<string, string?>? translateServerBlock = null)
    {
        var s = ServerComment.Replace(raw, "");
        s = DocType.Replace(s, "");
        // IE-only conditional comments carry content no modern browser shows; then drop stray markers
        // left when a block was split across fragments (downlevel-revealed markers keep their content).
        s = IeConditionalBlock.Replace(s, "");
        s = IeConditionalMarker.Replace(s, "");
        s = Script.Replace(s, _ => { notes.Add("Legacy <script> block omitted"); return Comment("Legacy <script> omitted — client behavior not carried over"); });
        s = StyleBlock.Replace(s, _ => Comment("Inline <style> omitted — original styling is not available (CssAssets are reserved)"));
        s = LegacyEmbed.Replace(s, m => { notes.Add($"Legacy <{m.Groups[1].Value.ToLowerInvariant()}> omitted"); return Comment($"Legacy <{m.Groups[1].Value.ToLowerInvariant()}> omitted"); });
        // Server blocks become alphanumeric placeholders first, so one inside an attribute value
        // (<form action="<%= Url %>">) can't break the tag; they are restored below as a visible review
        // comment in text, or dropped from an attribute value (with a note).
        var blocks = new List<string>();
        s = ServerBlock.Replace(s, m =>
        {
            blocks.Add(m.Value);
            return $"WFMSRV{blocks.Count - 1}X";
        });
        s = RunAt.Replace(s, "");

        string RestoreInText(string text) => ServerPlaceholder.Replace(text, pm =>
        {
            // <%# Eval("X") %> / <%= expr %> become Angular interpolations when the expression translates.
            if (translateServerBlock?.Invoke(blocks[int.Parse(pm.Groups[1].Value)]) is { } translated) return translated;
            notes.Add("Inline server block needs manual translation");
            return Comment("TODO: manual translation needed: " + blocks[int.Parse(pm.Groups[1].Value)]);
        });
        string DropFromAttrs(string attrs) => ServerPlaceholder.Replace(attrs, _ =>
        {
            notes.Add("Inline server block in an attribute needs manual translation (attribute value left empty)");
            return "";
        });

        s = TitleBlock.Replace(s, "");

        var sb = new StringBuilder();
        var last = 0;
        foreach (Match m in Token.Matches(s))
        {
            sb.Append(RestoreInText(EscapeTextKeepEntities(s[last..m.Index])));
            last = m.Index + m.Length;

            if (m.Value.StartsWith("<!--", StringComparison.Ordinal))
            {
                sb.Append(m.Value);
                continue;
            }

            var isOpen = m.Groups["open"].Success;
            var name = isOpen ? m.Groups["open"].Value : m.Groups["close"].Value;
            var lower = name.ToLowerInvariant();

            if (lower == "link")
            {
                // <link href="...css"> would make Angular try to resolve a stylesheet that doesn't exist here.
                if (isOpen) sb.Append(Comment("<link> omitted — original styling is not available (CssAssets are reserved)"));
            }
            else if (DroppedWrappers.Contains(lower))
            {
                // document-level wrappers carry no content of their own
            }
            else if (!HtmlElements.Contains(lower))
            {
                // Legacy WebForms wrapper tags (ContentTemplate, FieldHeaderStyle, ...) are not HTML; Angular rejects
                // them. Their inner content is kept; the tag itself is dropped and reported once per name.
                notes.Add($"Removed unrecognized markup tag <{name}> (content kept)");
            }
            else if (isOpen)
            {
                // Known HTML is case-insensitive in the source but Angular matches open/close names exactly.
                sb.Append('<').Append(lower).Append(DropFromAttrs(m.Groups["attrs"].Value)).Append('>');
            }
            else
            {
                sb.Append("</").Append(lower).Append('>');
            }
        }
        sb.Append(RestoreInText(EscapeTextKeepEntities(s[last..])));
        return sb.ToString();
    }

    private static readonly Regex ServerPlaceholder = new(@"WFMSRV(\d+)X", RegexOptions.Compiled);

    /// <summary>Angular's HTML parser implicitly closes the open element on top of its stack when one of
    /// these children opens (same table as Angular's own tag definitions). The balancer's stack must
    /// mirror this, or it would later emit an explicit closer Angular no longer expects.</summary>
    private static readonly Dictionary<string, HashSet<string>> ClosedByChild = new(StringComparer.Ordinal)
    {
        ["p"] = new(StringComparer.Ordinal) { "address", "article", "aside", "blockquote", "div", "dl", "fieldset", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup", "hr", "main", "nav", "ol", "p", "pre", "section", "table", "ul" },
        ["thead"] = new(StringComparer.Ordinal) { "tbody", "tfoot" },
        ["tbody"] = new(StringComparer.Ordinal) { "tbody", "tfoot" },
        ["tfoot"] = new(StringComparer.Ordinal) { "tbody" },
        ["tr"] = new(StringComparer.Ordinal) { "tr" },
        ["td"] = new(StringComparer.Ordinal) { "td", "th" },
        ["th"] = new(StringComparer.Ordinal) { "td", "th" },
        ["li"] = new(StringComparer.Ordinal) { "li" },
        ["dt"] = new(StringComparer.Ordinal) { "dt", "dd" },
        ["dd"] = new(StringComparer.Ordinal) { "dt", "dd" },
        ["optgroup"] = new(StringComparer.Ordinal) { "optgroup" },
        ["option"] = new(StringComparer.Ordinal) { "option", "optgroup" },
    };

    private static readonly Regex TitleBlock = new(@"<title\b.*?</title\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> DroppedWrappers = new(StringComparer.Ordinal) { "html", "head", "body", "meta", "base", "title" };

    private static readonly HashSet<string> HtmlElements = new(StringComparer.Ordinal)
    {
        "a", "abbr", "address", "area", "article", "aside", "audio", "b", "bdi", "bdo", "big", "blockquote", "br", "button",
        "canvas", "caption", "center", "cite", "code", "col", "colgroup", "data", "datalist", "dd", "del", "details", "dfn",
        "dialog", "div", "dl", "dt", "em", "embed", "fieldset", "figcaption", "figure", "font", "footer", "form", "h1", "h2",
        "h3", "h4", "h5", "h6", "header", "hr", "i", "iframe", "img", "input", "ins", "kbd", "label", "legend", "li", "main",
        "map", "mark", "menu", "nav", "noscript", "ol", "optgroup", "option", "output", "p", "param", "picture", "pre",
        "progress", "q", "s", "samp", "section", "select", "small", "source", "span", "strike", "strong", "sub", "summary",
        "sup", "table", "tbody", "td", "textarea", "tfoot", "th", "thead", "time", "tr", "track", "tt", "u", "ul", "var",
        "video", "wbr",
    };

    // Raw fragments are HTML, so existing entities (&nbsp;) stay; only template-syntax characters are escaped.
    private static string EscapeTextKeepEntities(string text) =>
        text.Replace("{", "&#123;").Replace("}", "&#125;").Replace("@", "&#64;").Replace("<", "&lt;");

    /// <summary>Closes unclosed tags and drops stray closers so a sibling list is well-formed. All element
    /// names are compared and emitted lowercase — generated components emit lowercase tags, and
    /// <see cref="SanitizeFragment"/> has already lowercased known HTML in raw fragments.</summary>
    public static string Balance(string html)
    {
        var sb = new StringBuilder();
        var stack = new Stack<string>();
        var last = 0;
        foreach (Match m in Token.Matches(html))
        {
            sb.Append(html, last, m.Index - last);
            last = m.Index + m.Length;

            if (m.Value.StartsWith("<!--", StringComparison.Ordinal))
            {
                sb.Append(m.Value);
            }
            else if (m.Groups["open"].Success)
            {
                var tag = m.Groups["open"].Value;
                sb.Append(m.Value);
                var selfClosing = m.Groups["attrs"].Value.TrimEnd().EndsWith('/');
                var key = tag.ToLowerInvariant();
                // Mirror Angular's implicit end tags: <td>a<td>b, <li>a<li>b, <p>text<div> ...
                while (stack.Count > 0 && ClosedByChild.TryGetValue(stack.Peek(), out var closers) && closers.Contains(key))
                {
                    stack.Pop();
                }
                if (!selfClosing && !TagValidator.IsVoidTag(key))
                {
                    stack.Push(key);
                }
            }
            else
            {
                var tag = m.Groups["close"].Value.ToLowerInvariant();
                if (TagValidator.IsVoidTag(tag) || !stack.Contains(tag))
                {
                    continue; // stray closer
                }
                while (stack.Peek() != tag)
                {
                    sb.Append("</").Append(stack.Pop()).Append('>');
                }
                stack.Pop();
                sb.Append("</").Append(tag).Append('>');
            }
        }
        sb.Append(html, last, html.Length - last);
        while (stack.Count > 0)
        {
            sb.Append("</").Append(stack.Pop()).Append('>');
        }
        return sb.ToString();
    }
}
