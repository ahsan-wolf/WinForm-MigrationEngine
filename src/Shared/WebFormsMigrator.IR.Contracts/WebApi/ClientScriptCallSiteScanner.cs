using System.Text.RegularExpressions;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts.WebApi;

/// <summary>One place in a page's client script that calls an ASP.NET PageMethod (<c>[WebMethod]</c>).</summary>
/// <param name="Method">The server method name.</param>
/// <param name="PageStem">File name without extension of the page that defines the method (<c>View</c> for <c>View.aspx/X</c>); null for <c>PageMethods.X</c>, which always means the calling page.</param>
/// <param name="PathSegments">Folder segments of the URL (<c>so</c>, <c>Order</c>), used to pick between pages that share a file name.</param>
/// <param name="Kind"><c>url</c> for a call by URL (<c>$.ajax</c>, <c>$.post</c>, <c>fetch</c>, ...) or <c>PageMethods</c>.</param>
/// <param name="ScriptFunction">The JavaScript function the call sits in, or null at top level.</param>
/// <param name="HttpVerb">The <c>type:</c> of a <c>$.ajax</c> call when written as a literal.</param>
/// <param name="DataExpression">The <c>data:</c> expression of a <c>$.ajax</c> call, as written.</param>
internal sealed record ClientCallSite(
    string Method, string? PageStem, IReadOnlyList<string> PathSegments, string Kind,
    string? ScriptFunction, string? HttpVerb, string? DataExpression);

/// <summary>
/// Finds the calls to PageMethods in the inline scripts the IR keeps as raw text. Structural, not tied to any project: a call is
/// a string literal naming <c>&lt;Page&gt;.aspx/&lt;Method&gt;</c> (any folder prefix, <c>ResolveUrl</c> and <c>~/</c> included) or
/// <c>PageMethods.&lt;Method&gt;(</c>. The enclosing function and <c>$.ajax</c> options are read with a string/comment-aware brace
/// matcher; nothing is executed.
/// </summary>
internal static class ClientScriptCallSiteScanner
{
    private static readonly Regex UrlCall = new(
        @"(?<path>[A-Za-z0-9_~./\-]*?)(?<stem>[A-Za-z0-9_\-]+)\.aspx/(?<method>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PageMethodsCall = new(@"\bPageMethods\s*\.\s*(?<method>[A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.Compiled);
    private static readonly Regex FunctionDecl = new(@"\bfunction\s+(?<name>[A-Za-z_$][A-Za-z0-9_$]*)\s*\(", RegexOptions.Compiled);
    private static readonly Regex AjaxStart = new(@"\$\s*\.\s*(ajax|post|getJSON)\s*\(|\bfetch\s*\(", RegexOptions.Compiled);

    /// <summary>All script text of a page: raw content of every node of the control tree, joined.</summary>
    public static string ScriptText(PageIr page)
    {
        var parts = new List<string>();
        void Walk(ControlNodeIr? n)
        {
            if (n is null) return;
            if (!string.IsNullOrWhiteSpace(n.RawContent)) parts.Add(n.RawContent!);
            foreach (var c in n.Children) Walk(c);
        }
        Walk(page.RootControl);
        return string.Join("\n", parts);
    }

    public static IReadOnlyList<ClientCallSite> Scan(PageIr page) => Scan(ScriptText(page));

    public static IReadOnlyList<ClientCallSite> Scan(string text)
    {
        var sites = new List<ClientCallSite>();
        if (string.IsNullOrEmpty(text) || text.IndexOf("aspx/", StringComparison.OrdinalIgnoreCase) < 0
            && text.IndexOf("PageMethods", StringComparison.Ordinal) < 0) return sites;

        var functions = FunctionDecl.Matches(text)
            .Select(m => (Name: m.Groups["name"].Value, Start: m.Index, End: BlockEnd(text, m.Index + m.Length)))
            .Where(f => f.End > f.Start)
            .ToList();

        foreach (Match m in UrlCall.Matches(text))
        {
            var segments = m.Groups["path"].Value
                .Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(s => s != "~" && s != "." && s != "..")
                .ToList();
            var (verb, data) = AjaxOptions(text, m.Index);
            sites.Add(new ClientCallSite(m.Groups["method"].Value, m.Groups["stem"].Value, segments, "url",
                Enclosing(functions, m.Index), verb, data));
        }

        foreach (Match m in PageMethodsCall.Matches(text))
            sites.Add(new ClientCallSite(m.Groups["method"].Value, null, Array.Empty<string>(), "PageMethods",
                Enclosing(functions, m.Index), null, null));

        return sites;
    }

    private static string? Enclosing(List<(string Name, int Start, int End)> functions, int pos) =>
        functions.Where(f => f.Start <= pos && pos < f.End).OrderByDescending(f => f.Start).Select(f => f.Name).FirstOrDefault();

    /// <summary>The <c>type:</c> and <c>data:</c> of the nearest <c>$.ajax({...})</c> that contains the URL literal.</summary>
    private static (string? Verb, string? Data) AjaxOptions(string text, int pos)
    {
        Match? start = null;
        foreach (Match a in AjaxStart.Matches(text))
        {
            if (a.Index >= pos) break;
            start = a;
        }
        if (start is null) return (null, null);
        var open = text.IndexOf('(', start.Index);
        var end = open < 0 ? -1 : ParenEnd(text, open + 1);
        if (end < pos) return (null, null);
        var span = text[open..end];

        var verb = Regex.Match(span, @"\b(?:type|method)\s*:\s*['""](?<v>[A-Za-z]+)['""]");
        var data = Regex.Match(span, @"\bdata\s*:\s*(?<d>[^,\r\n}]+)");
        return (verb.Success ? verb.Groups["v"].Value.ToUpperInvariant() : null, data.Success ? data.Groups["d"].Value.Trim() : null);
    }

    /// <summary>Index just past the closing <c>}</c> of the block whose header ends at <paramref name="from"/>; -1 when unbalanced.</summary>
    private static int BlockEnd(string s, int from)
    {
        var open = s.IndexOf('{', from);
        return open < 0 ? -1 : MatchClose(s, open, '{', '}');
    }

    private static int ParenEnd(string s, int afterOpen) => MatchClose(s, afterOpen - 1, '(', ')');

    /// <summary>Matches a bracket pair, skipping string literals and comments; returns the index past the closer or -1.</summary>
    private static int MatchClose(string s, int openIndex, char open, char close)
    {
        var depth = 0;
        for (var i = openIndex; i < s.Length; i++)
        {
            var c = s[i];
            if (c is '"' or '\'' or '`')
            {
                for (i++; i < s.Length && s[i] != c; i++)
                    if (s[i] == '\\') i++;
                continue;
            }
            if (c == '/' && i + 1 < s.Length)
            {
                if (s[i + 1] == '/') { while (i < s.Length && s[i] != '\n') i++; continue; }
                if (s[i + 1] == '*') { var e = s.IndexOf("*/", i + 2, StringComparison.Ordinal); if (e < 0) return -1; i = e + 1; continue; }
            }
            if (c == open) depth++;
            else if (c == close && --depth == 0) return i + 1;
        }
        return -1;
    }
}
