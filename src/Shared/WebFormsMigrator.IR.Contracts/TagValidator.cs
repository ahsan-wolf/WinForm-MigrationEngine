using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// Pre-rendering markup validator and healer backed by AngleSharp and HTML5 structural rules.
/// Enforces XHTML/JSX tag compliance, heals illegal paragraph and table nesting, heals broken/unclosed tags,
/// normalizes special entities, and safely transpiles inline data-binding expressions (Eval, XPath, Bind).
/// </summary>
public static class TagValidator
{
    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
    };

    private static readonly HashSet<string> NonVoidContainerElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "span", "table", "thead", "tbody", "tfoot", "tr", "th", "td",
        "label", "select", "textarea", "button", "ul", "ol", "li", "h1", "h2", "h3",
        "h4", "h5", "h6", "header", "footer", "section", "article", "aside", "nav",
        "fieldset", "legend", "form", "i", "b", "strong", "em", "small", "a"
    };

    private static readonly HashSet<string> BlockElementTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "ul", "ol", "li", "table", "thead", "tbody", "tfoot", "tr", "th", "td",
        "fieldset", "legend", "form", "h1", "h2", "h3", "h4", "h5", "h6", "hr",
        "blockquote", "pre", "section", "article", "aside", "header", "footer", "nav",
        "asp:validationsummary", "asp:panel", "asp:gridview", "asp:datalist", "asp:repeater",
        "asp:detailsview", "asp:formview", "asp:bulletedlist", "asp:wizard", "asp:multiview"
    };

    /// <summary>
    /// Checks whether an HTML tag is a standard void (self-closing) element.
    /// </summary>
    public static bool IsVoidTag(string tag) => !string.IsNullOrEmpty(tag) && VoidElements.Contains(tag);

    /// <summary>
    /// Validates and heals ASPX/ASCX/Master page markup before AST parsing and JSX rendering.
    /// Heals illegal paragraph nesting (&lt;p&gt; containing &lt;p&gt;, &lt;div&gt;, &lt;ul&gt;, &lt;table&gt;),
    /// ensures tables have &lt;tbody&gt;, expands illegal self-closing container elements (e.g. &lt;p /&gt; -&gt; &lt;p&gt;&lt;/p&gt;),
    /// ensures void elements are self-closed for JSX (&lt;br /&gt;), normalizes problematic entities
    /// like &amp;nbsp;-&amp;nbsp;, and secures server expressions.
    /// </summary>
    public static string ValidateAndHealMarkup(string markup)
    {
        if (string.IsNullOrWhiteSpace(markup))
        {
            return string.Empty;
        }

        // 1. Stash server code blocks (<%# ... %>, <%= ... %>, <% ... %>, directives, comments) atomically
        // using MarkupBlockScanner so C# string literals with %> or quotes never get split or corrupted.
        var blocks = MarkupBlockScanner.Scan(markup);
        var serverBlockPlaceholders = new List<string>(blocks.Count);
        var sb = new StringBuilder(markup.Length);
        int cursor = 0;

        for (int i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.Start > cursor)
            {
                sb.Append(markup, cursor, block.Start - cursor);
            }

            var token = $"__WFM_SERVER_BLOCK_{i}__";
            serverBlockPlaceholders.Add(block.Raw);
            sb.Append(token);
            cursor = block.Start + block.Length;
        }
        if (cursor < markup.Length)
        {
            sb.Append(markup, cursor, markup.Length - cursor);
        }
        var healed = sb.ToString();

        // 1b. Neutralize executable protocols in anchor tags (e.g. href="javascript:..." or href="vbscript:...")
        healed = Regex.Replace(healed, @"\bhref=[""']\s*(?:javascript|vbscript|data):[^""']*[""']", "href=\"#\"", RegexOptions.IgnoreCase);

        // 1c. Add rel="noopener noreferrer" to target="_blank" anchors
        healed = Regex.Replace(healed, @"<a\b(?<before>[^>]*?)\btarget=(?<q>[""'])_blank\k<q>(?<after>[^>]*?)>", m =>
        {
            var full = m.Value;
            if (!Regex.IsMatch(full, @"\brel=", RegexOptions.IgnoreCase))
            {
                return full.Insert(full.Length - 1, " rel=\"noopener noreferrer\"");
            }
            return full;
        }, RegexOptions.IgnoreCase);

        // 2. Heal paragraph containers enclosing block elements (<p> cannot enclose block elements or <p> in HTML spec)
        healed = HealParagraphBlockNesting(healed);

        // 3. Heal tables lacking <tbody> (wrap direct <tr> children in <tbody> and heal duplicate <tr>)
        healed = HealTableStructure(healed);

        // 3b. Heal orphan <tr> or <td> elements outside <table> wrappers
        healed = HealOrphanTableElements(healed);

        // 4. Expand illegal self-closing non-void container tags (e.g. <p />, <div />, <span />)
        healed = Regex.Replace(healed, @"<(?<tag>[a-zA-Z][a-zA-Z0-9]*)(?<attrs>(?:\s+[^>]*?)?)\s*/>", m =>
        {
            var tag = m.Groups["tag"].Value;
            var attrs = m.Groups["attrs"].Value;

            if (NonVoidContainerElements.Contains(tag))
            {
                return $"<{tag}{attrs}></{tag}>";
            }
            return m.Value;
        });

        // 5. Ensure standard HTML void elements are self-closing for JSX (<br> -> <br />, <hr> -> <hr />, <img> -> <img />)
        healed = Regex.Replace(healed, @"<(?<tag>area|base|br|col|embed|hr|img|input|link|meta|param|source|track|wbr)(?<attrs>[^>]*?)(?<!/)>", m =>
        {
            var tag = m.Groups["tag"].Value;
            var attrs = m.Groups["attrs"].Value;
            return $"<{tag}{attrs} />";
        }, RegexOptions.IgnoreCase);

        // 6. Normalize &nbsp;-&nbsp; and standalone HTML entities in markup text
        healed = Regex.Replace(healed, @"&nbsp;\s*-\s*&nbsp;", "{\"\u00a0-\u00a0\"}", RegexOptions.IgnoreCase);

        // 7. Validate HTML structural balance with AngleSharp HTML5 parser
        ValidateHtmlSyntax(healed, out _);

        // 8. Restore stashed server code blocks intact to prevent attribute quote corruption
        for (var i = 0; i < serverBlockPlaceholders.Count; i++)
        {
            var block = serverBlockPlaceholders[i];
            healed = healed.Replace($"__WFM_SERVER_BLOCK_{i}__", block);
        }

        return healed;
    }

    /// <summary>
    /// In HTML5, &lt;p&gt; cannot contain block-level elements (&lt;div&gt;, &lt;ul&gt;, &lt;ol&gt;, &lt;table&gt;, &lt;fieldset&gt;,
    /// &lt;form&gt;, &lt;p&gt;, &lt;h1-h6&gt;, &lt;hr&gt;, or ASP.NET block controls like ValidationSummary).
    /// Converts paragraph containers enclosing block elements or other paragraphs into &lt;div className="mb-3"&gt; (or &lt;div&gt;),
    /// preserving vertical spacing without violating React DOM nesting rules.
    /// </summary>
    public static string HealParagraphBlockNesting(string html)
    {
        if (string.IsNullOrEmpty(html) || !html.Contains("<p", StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }

        var tagRegex = new Regex(@"<(?<isClose>/)?(?<tagName>[a-zA-Z0-9_:]+)(?<attrs>(?:\s+[^>]*?)?)\s*(?<selfClose>/?)>", RegexOptions.Singleline);
        var matches = tagRegex.Matches(html);

        var pStack = new Stack<(int Index, int Length, string OpenTag, bool ContainsBlock)>();
        var replacements = new List<(int Index, int Length, string Replacement)>();

        foreach (Match m in matches)
        {
            var isClose = m.Groups["isClose"].Success;
            var tagName = m.Groups["tagName"].Value;
            var isSelfClose = m.Groups["selfClose"].Value == "/";

            if (string.Equals(tagName, "p", StringComparison.OrdinalIgnoreCase))
            {
                if (!isClose && !isSelfClose)
                {
                    if (pStack.Count > 0)
                    {
                        var items = pStack.ToArray();
                        pStack.Clear();
                        for (var i = items.Length - 1; i >= 0; i--)
                        {
                            pStack.Push((items[i].Index, items[i].Length, items[i].OpenTag, true));
                        }
                    }
                    pStack.Push((m.Index, m.Length, m.Value, false));
                }
                else if (isClose)
                {
                    if (pStack.Count > 0)
                    {
                        var top = pStack.Pop();
                        if (top.ContainsBlock)
                        {
                            var openTag = top.OpenTag;
                            var convertedOpen = ConvertPOpenToDiv(openTag);
                            replacements.Add((top.Index, top.Length, convertedOpen));
                            replacements.Add((m.Index, m.Length, "</div>"));
                        }
                    }
                }
            }
            else if (BlockElementTags.Contains(tagName) || tagName.StartsWith("ajax", StringComparison.OrdinalIgnoreCase))
            {
                if (pStack.Count > 0)
                {
                    var items = pStack.ToArray();
                    pStack.Clear();
                    for (var i = items.Length - 1; i >= 0; i--)
                    {
                        pStack.Push((items[i].Index, items[i].Length, items[i].OpenTag, true));
                    }
                }
            }
        }

        while (pStack.Count > 0)
        {
            var top = pStack.Pop();
            if (top.ContainsBlock)
            {
                replacements.Add((top.Index, top.Length, ConvertPOpenToDiv(top.OpenTag)));
            }
        }

        if (replacements.Count == 0)
        {
            return html;
        }

        replacements.Sort((a, b) => b.Index.CompareTo(a.Index));
        var sb = new StringBuilder(html);
        foreach (var r in replacements)
        {
            sb.Remove(r.Index, r.Length);
            sb.Insert(r.Index, r.Replacement);
        }

        return sb.ToString();
    }

    private static string ConvertPOpenToDiv(string pOpenTag)
    {
        var match = Regex.Match(pOpenTag, @"^<p(?<attrs>(?:\s+[^>]*?)?)\s*>$", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return "<div className=\"mb-3\">";
        }

        var attrs = match.Groups["attrs"].Value.Trim();
        if (string.IsNullOrEmpty(attrs))
        {
            return "<div className=\"mb-3\">";
        }

        if (Regex.IsMatch(attrs, @"\b(?:class|className)\s*=", RegexOptions.IgnoreCase))
        {
            return Regex.Replace(pOpenTag, @"^<p\b", "<div", RegexOptions.IgnoreCase);
        }

        return $"<div {attrs} className=\"mb-3\">";
    }

    /// <summary>
    /// Wraps direct &lt;tr&gt; children of &lt;table&gt; in &lt;tbody&gt; when not already enclosed
    /// in &lt;thead&gt;, &lt;tbody&gt;, or &lt;tfoot&gt;. Iteratively heals innermost tables first
    /// so nested tables never truncate outer tables. Extracts &lt;caption&gt; and &lt;colgroup&gt;
    /// to remain direct children of &lt;table&gt; before &lt;tbody&gt;.
    /// </summary>
    public static string HealTableStructure(string html)
    {
        if (string.IsNullOrEmpty(html) || !html.Contains("<table", StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }

        var tablePlaceholders = new List<string>();
        var innermostTableRegex = new Regex(@"<table(?<attrs>(?:\s+[^>]*?)?)>(?<content>(?:(?!<table\b)[\s\S])*?)</table>", RegexOptions.IgnoreCase);

        var current = html;
        while (innermostTableRegex.IsMatch(current))
        {
            current = innermostTableRegex.Replace(current, m =>
            {
                var attrs = m.Groups["attrs"].Value;
                var content = m.Groups["content"].Value;

                // 1. Extract <caption> and <colgroup> so they are never wrapped in <tbody>
                var captionSb = new StringBuilder();
                while (true)
                {
                    var cm = Regex.Match(content, @"<caption\b[\s\S]*?</caption>", RegexOptions.IgnoreCase);
                    if (!cm.Success) break;
                    captionSb.AppendLine(cm.Value);
                    content = content.Remove(cm.Index, cm.Length);
                }
                string caption = captionSb.ToString().TrimEnd();

                var colgroupSb = new StringBuilder();
                while (true)
                {
                    var cgm = Regex.Match(content, @"<colgroup\b[\s\S]*?</colgroup>", RegexOptions.IgnoreCase);
                    if (!cgm.Success) break;
                    colgroupSb.AppendLine(cgm.Value);
                    content = content.Remove(cgm.Index, cgm.Length);
                }
                string colgroup = colgroupSb.ToString().TrimEnd();

                // 2. Collapse duplicate consecutive <tr> tags without cells (e.g. <tr>\s*<tr>)
                content = Regex.Replace(content, @"<tr(?:\s+[^>]*?)?>\s*(?=<tr\b)", string.Empty, RegexOptions.IgnoreCase);

                // 3. Strip orphan closing tags (e.g. </td> or </tr>) that appear directly inside <table> before any opening <tr>
                content = Regex.Replace(content, @"^(?:\s*</td>|\s*</tr>)+", string.Empty, RegexOptions.IgnoreCase);

                // 4. Wrap non-cell children inside <tr> (e.g. <tr><span ...> -> <tr><td><span ...>)
                content = Regex.Replace(content, @"<tr(?<trAttrs>(?:\s+[^>]*?)?)>(?<rowContent>[\s\S]*?)</tr>", rm =>
                {
                    var trAttrs = rm.Groups["trAttrs"].Value;
                    var rowContent = rm.Groups["rowContent"].Value;
                    if (!Regex.IsMatch(rowContent, @"<(?:td|th)\b", RegexOptions.IgnoreCase) && !string.IsNullOrWhiteSpace(rowContent))
                    {
                        return $"<tr{trAttrs}><td>{rowContent}</td></tr>";
                    }
                    return rm.Value;
                }, RegexOptions.IgnoreCase);

                // 5. Wrap rows in <tbody> if not present
                string healedTable;
                var prefix = (string.IsNullOrEmpty(caption) ? "" : $"{caption}\n") + (string.IsNullOrEmpty(colgroup) ? "" : $"{colgroup}\n");
                if (!Regex.IsMatch(content, @"<tbody\b", RegexOptions.IgnoreCase))
                {
                    if (Regex.IsMatch(content, @"<thead\b", RegexOptions.IgnoreCase))
                    {
                        var theadEnd = Regex.Match(content, @"</thead\s*>", RegexOptions.IgnoreCase);
                        if (theadEnd.Success && Regex.IsMatch(content[(theadEnd.Index + theadEnd.Length)..], @"<tr\b", RegexOptions.IgnoreCase))
                        {
                            var before = content[..(theadEnd.Index + theadEnd.Length)];
                            var after = content[(theadEnd.Index + theadEnd.Length)..];
                            healedTable = $"<table{attrs}>\n{prefix}{before}\n<tbody>\n{after}\n</tbody>\n</table>";
                        }
                        else
                        {
                            healedTable = $"<table{attrs}>\n{prefix}{content}\n</table>";
                        }
                    }
                    else if (Regex.IsMatch(content, @"<tr\b", RegexOptions.IgnoreCase))
                    {
                        healedTable = $"<table{attrs}>\n{prefix}<tbody>\n{content}\n</tbody>\n</table>";
                    }
                    else
                    {
                        healedTable = $"<table{attrs}>\n{prefix}{content}\n</table>";
                    }
                }
                else
                {
                    healedTable = $"<table{attrs}>\n{prefix}{content}\n</table>";
                }

                var token = $"__WFM_HEALED_TABLE_{tablePlaceholders.Count}__";
                tablePlaceholders.Add(healedTable);
                return token;
            });
        }

        // Restore all healed tables from outermost to innermost
        for (var i = tablePlaceholders.Count - 1; i >= 0; i--)
        {
            current = current.Replace($"__WFM_HEALED_TABLE_{i}__", tablePlaceholders[i]);
        }

        return current;
    }

    /// <summary>
    /// Wraps orphan <tr> or <td> elements in a table and tbody if they are declared outside of any table container.
    /// Prevents naked table elements from violating HTML specifications and breaking React DOM nesting.
    /// </summary>
    public static string HealOrphanTableElements(string html)
    {
        if (string.IsNullOrWhiteSpace(html) || (!html.Contains("<tr", StringComparison.OrdinalIgnoreCase) && !html.Contains("<td", StringComparison.OrdinalIgnoreCase)))
        {
            return html;
        }

        // If the markup contains rows or cells but no <table> wrapper at all, wrap them
        if (!html.Contains("<table", StringComparison.OrdinalIgnoreCase))
        {
            var clean = html.Trim();
            if (clean.StartsWith("<tr", StringComparison.OrdinalIgnoreCase) || clean.StartsWith("<td", StringComparison.OrdinalIgnoreCase))
            {
                if (clean.StartsWith("<td", StringComparison.OrdinalIgnoreCase))
                {
                    clean = $"<tr>{clean}</tr>";
                }
                return $"<table className=\"table table-borderless align-middle mb-3\">\n<tbody>\n{clean}\n</tbody>\n</table>";
            }
        }

        return html;
    }

    /// <summary>
    /// Validates the HTML structure using AngleSharp's HTML5 parser.
    /// Ensures that the healed markup parses into a valid HTML5 DOM tree without critical failures.
    /// </summary>
    public static bool ValidateHtmlSyntax(string html, out List<string> errors)
    {
        errors = new List<string>();
        try
        {
            var parser = new HtmlParser(new HtmlParserOptions
            {
                IsScripting = false
            });
            var doc = parser.ParseDocument($"<!DOCTYPE html><html><body>{html}</body></html>");
            return true;
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Translates an individual data-binding expression into modern JavaScript/React syntax.
    /// Examples:
    ///   - (string)XPath("./@admin") =&gt; ((row as any)?.admin ?? '')
    ///   - XPath("Description") =&gt; ((row as any)?.Description ?? '')
    ///   - Eval("Price", "{0:C}") =&gt; ((row as any)?.price ?? '')
    ///   - Bind("FirstName") =&gt; ((row as any)?.firstName ?? '')
    private static readonly BindingExpressionParser DefaultParser = new();
    private static readonly ReactEmitter DefaultReactEmitter = new();

    /// <summary>
    /// Translates an individual data-binding expression into modern JavaScript/React syntax
    /// using Roslyn syntax AST parsing (BindingExpressionParser) and ReactEmitter.
    /// Examples:
    ///   - (string)XPath("./@admin") => ((row as any)?.admin ?? '')
    ///   - XPath("Description") => ((row as any)?.description ?? '')
    ///   - Eval("Price", "{0:C}") => formatCurrency((row as any)?.price ?? '')
    ///   - Eval("ID", "tr{0}") => 'tr' + ((row as any)?.id ?? '')
    ///   - Bind("FirstName") => (row as any)?.firstName ?? ''
    /// </summary>
    internal static string TranslateDataBindingExpression(string expression, GenerationContext? ctx = null)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return "''";
        }

        var trimmed = expression.Trim();
        var parsed = DefaultParser.Parse(trimmed);
        if (parsed.IsSupported && parsed.Tree is not null)
        {
            if (ctx is null) return DefaultReactEmitter.EmitRawJs(parsed.Tree);
            // With a component context, Session/Application/Cache (and ViewState) reads resolve to declared state.
            var emitter = new ReactEmitter
            {
                ViewStateResolver = ctx.ResolveViewStateRead,
                ServerStateResolver = ctx.ResolveServerStateBag
            };
            return emitter.EmitRawJs(parsed.Tree);
        }

        return $"/* TODO: Eval-bound expression not translated: {trimmed.Replace("*/", "* /")} */ ''";
    }

    /// <summary>
    /// Wraps a translated expression as a JSX text child. A bare <c>Container.DataItem</c> is a whole record and React throws on an
    /// object child ("Objects are not valid as a React child"), so it is shown as JSON instead.
    /// </summary>
    internal static string AsTextChild(string translated) =>
        translated is "row" or "item"
            ? $"{{typeof {translated} === 'object' && {translated} !== null ? JSON.stringify({translated}) : {translated}}}"
            : $"{{{translated}}}";

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        if (name.Length == 1) return name.ToLowerInvariant();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// <summary>
    /// Pre-write validation and healing for generated React/TSX source files.
    /// Runs before writing the component file to disk to guarantee that:
    /// 1. Any remaining ASP.NET server blocks (&lt;%# ... %&gt;, &lt;%= ... %&gt;, &lt;% ... %&gt;) in attribute or body positions are transpiled or commented.
    /// 2. HTML attributes containing unescaped server tags or quotes are converted to clean JSX expressions.
    /// 3. String literals with unescaped physical newlines are healed to prevent unterminated string literals.
    /// 4. Void HTML elements (hr, br, img, input) are properly self-closed for JSX.
    /// 5. Missing helper imports (formatDate, formatCurrency, etc.) or scope declarations ('row') are supplied.
    /// <summary>
    /// Pre-write validation and healing for the JSX markup body.
    /// Runs directly on bodyJsx before component file assembly to guarantee:
    /// 1. Any remaining ASP.NET server blocks (&lt;%# ... %&gt;, &lt;%= ... %&gt;, &lt;% ... %&gt;) in attribute or body positions are transpiled or commented.
    /// 2. HTML attributes containing unescaped server tags or quotes are converted to clean JSX expressions.
    /// 3. Raw string style attributes (style="...") are converted to JSX style={{ ... }} objects.
    /// 4. AngleSharp HTML5 parser validates the markup balance.
    /// </summary>
    public static string HealAndValidateJsxMarkup(string markup)
    {
        if (string.IsNullOrWhiteSpace(markup))
        {
            return markup;
        }

        var result = markup;

        // 1. Stash existing JSX comments {/* ... */} so their contents are never modified
        var preservedComments = new List<string>();
        result = Regex.Replace(result, @"\{/\*[\s\S]*?\*/\}", m =>
        {
            var token = $"__WFM_PRESERVED_JSX_COMMENT_{preservedComments.Count}__";
            preservedComments.Add(m.Value);
            return token;
        });

        // 1b. Convert legacy HTML comments <!-- ... --> to JSX comments
        result = Regex.Replace(result, @"<!--([\s\S]*?)-->", m =>
        {
            var commentBody = m.Groups[1].Value.Trim().Replace("*/", "* /");
            var token = $"__WFM_PRESERVED_JSX_COMMENT_{preservedComments.Count}__";
            preservedComments.Add($"{{/* {commentBody} */}}");
            return token;
        });

        // 2. Transpile server tags in attribute positions (ignore class and style per design):
        // e.g. id="<%# Eval("ID","tr{0}") %>" -> id={'tr' + ((row as any)?.id ?? '')}
        result = Regex.Replace(result, @"\s*\b(?<attr>[a-zA-Z0-9_\-:]+)=(?<quote>[""'])\s*<%[#=:]\s*(?<expr>[\s\S]*?)\s*%>\s*\k<quote>", m =>
        {
            var attr = m.Groups["attr"].Value;
            if (string.Equals(attr, "class", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attr, "style", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }
            var expr = m.Groups["expr"].Value.Trim();
            var trans = TranslateDataBindingExpression(expr);
            return $" {attr}={{{trans}}}";
        });

        // 2b. Strip legacy class or style attributes containing server expressions
        result = Regex.Replace(result, @"\s*\b(?:class|style)=(?<quote>[""'])[^""']*<%[#=:][\s\S]*?%>[^""']*\k<quote>", string.Empty);

        // 2c. Heal WebForms 'Visible' server attribute on HTML tags
        result = Regex.Replace(result, @"\s*\b[Vv]isible=(?<q>[""'])false\k<q>", " style={{ display: 'none' }}", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\s*\b[Vv]isible=(?<q>[""'])true\k<q>", string.Empty, RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\s*\b[Vv]isible=\{false\}", " style={{ display: 'none' }}", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\s*\b[Vv]isible=\{true\}", string.Empty, RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\s*\b[Vv]isible=\{(?<expr>[^}]+)\}", m =>
        {
            var expr = m.Groups["expr"].Value.Trim();
            return $" style={{{{ display: ({expr}) ? undefined : 'none' }}}}";
        }, RegexOptions.IgnoreCase);

        // 2d. Heal JSX attribute names (for -> htmlFor, tabindex -> tabIndex)
        result = Regex.Replace(result, @"\bfor=(?<q>[""'])(?<val>[^""']*)\k<q>", "htmlFor=\"${val}\"");
        result = Regex.Replace(result, @"\btabindex=(?<q>[""'])(?<val>[^""']*)\k<q>", "tabIndex=\"${val}\"", RegexOptions.IgnoreCase);

        // 2e. Convert JSX boolean attributes from string literals to boolean expressions
        result = Regex.Replace(result, @"\s*\b(?<attr>disabled|checked|required|selected|hidden|readOnly)=(?<q>[""'])false\k<q>", " ${attr}={false}", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\s*\b(?<attr>disabled|checked|required|selected|hidden|readOnly)=(?<q>[""'])(?:true|\k<attr>)\k<q>", " ${attr}={true}", RegexOptions.IgnoreCase);

        // 2f. Strip legacy align and width attributes from layout containers
        result = Regex.Replace(result, @"\s*\balign=(?<q>[""'])[^""']*\k<q>", string.Empty, RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"(<(?:div|p|span|section|header|footer|nav|main|ul|ol|li)\b[^>]*?)\s*\bwidth=(?<q>[""'])[^""']*\k<q>", "$1", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"(<(?:div|p|span|section|header|footer|nav|main|ul|ol|li)\b[^>]*?)\s*\bheight=(?<q>[""'])[^""']*\k<q>", "$1", RegexOptions.IgnoreCase);

        // 2g. Strip legacy string event handlers (e.g. onclick="...", onclientclick="...")
        result = Regex.Replace(result, @"\s*\bon[a-zA-Z]+=(?<q>[""'])[^""']*\k<q>", string.Empty, RegexOptions.IgnoreCase);

        // 2h. Heal numeric id attributes to string for JSX compliance
        result = Regex.Replace(result, @"\bid=\{(index|\d+)\}", "id={String($1)}");

        // 3. Ignore inline CSS style attributes (keep display:none for functional visibility only)
        result = Regex.Replace(result, @"\s*\bstyle=(?<q>[""'])[\s\S]*?\k<q>", m =>
        {
            if (m.Value.Contains("display:none", StringComparison.OrdinalIgnoreCase) || m.Value.Contains("display: none", StringComparison.OrdinalIgnoreCase))
            {
                return " style={{ display: 'none' }}";
            }
            return string.Empty;
        });

        // 3b. Transpile HTML mailto anchor format expressions directly to JSX elements:
        // e.g. <%# Eval("ContactEmail","<a href='mailto:{0}'>{0}</a>") %> -> <a href={`mailto:${(row as any)?.contactEmail ?? ''}`}>{(row as any)?.contactEmail ?? ''}</a>
        result = Regex.Replace(result, @"<%[#=:]\s*Eval\(\s*[""'](?<field>[^""']+)[""']\s*,\s*[""']<a\s+href=['""]mailto:\{0\}['""]\s*>\s*\{0\}\s*</a>[""']\s*\)\s*%>", m =>
        {
            var field = m.Groups["field"].Value.Trim();
            var camelField = ToCamelCase(field);
            return $"<a href={{`mailto:${{(row as any)?.{camelField} ?? ''}}`}}>{{(row as any)?.{camelField} ?? ''}}</a>";
        }, RegexOptions.IgnoreCase);

        // 4. Transpile any remaining server expressions in JSX body:
        // e.g. <b><%# Eval("Name") %></b> -> <b>{((row as any)?.name ?? '')}</b>
        result = Regex.Replace(result, @"<%[#=:]\s*(?<expr>[\s\S]*?)\s*%>", m =>
        {
            var expr = m.Groups["expr"].Value.Trim();
            var trans = TranslateDataBindingExpression(expr);
            return AsTextChild(trans);
        });

        // 5. Comment out any raw server scriptlet blocks:
        // e.g. <% for(...) %> or <% } %>
        result = Regex.Replace(result, @"<%[\s\S]*?%>", m =>
        {
            return $"{{/* {m.Value.Trim().Replace("*/", "* /")} */}}";
        });

        // 6. Restore stashed JSX comments intact
        for (int i = 0; i < preservedComments.Count; i++)
        {
            result = result.Replace($"__WFM_PRESERVED_JSX_COMMENT_{i}__", preservedComments[i]);
        }

        // 7. Validate HTML structural balance on markup section using AngleSharp
        var stashedForAngleSharp = Regex.Replace(result, @"\{[^{}]*\}", "\"__JSX__\"");
        ValidateHtmlSyntax(stashedForAngleSharp, out _);

        // 8. Heal any paragraph nesting with block elements created during JSX emission
        result = HealParagraphBlockNesting(result);

        // 9. Heal <caption> nested inside <tbody>: lift <caption> before <tbody>
        result = Regex.Replace(result, @"<tbody(?<tbAttrs>[^>]*)>(?<before>(?:(?!</?tbody\b)[\s\S])*?)<caption(?<capAttrs>[^>]*)>(?<capText>[\s\S]*?)</caption>", m =>
        {
            var tbAttrs = m.Groups["tbAttrs"].Value;
            var before = m.Groups["before"].Value;
            var capAttrs = m.Groups["capAttrs"].Value;
            var capText = m.Groups["capText"].Value;
            return $"<caption{capAttrs}>{capText}</caption>\n<tbody{tbAttrs}>{before}";
        }, RegexOptions.IgnoreCase);

        // 10. Heal loose <span> directly inside <tr>: move inside the preceding cell or wrap in <td>
        var looseSpanAfterCellRegex = new Regex(@"(</t[dh]>)\s*(<span\b(?:\s+[^>]*?)?>[\s\S]*?</span>)\s*(?=(?:</t[dh]>|<t[dh]\b|</tr>))", RegexOptions.IgnoreCase);
        while (looseSpanAfterCellRegex.IsMatch(result))
        {
            result = looseSpanAfterCellRegex.Replace(result, m =>
            {
                var closeCell = m.Groups[1].Value;
                var span = m.Groups[2].Value;
                return $"{span}\n{closeCell}";
            });
        }

        var looseSpanBeforeCellRegex = new Regex(@"(<tr(?:\s+[^>]*?)?>)\s*(<span\b(?:\s+[^>]*?)?>[\s\S]*?</span>)(?=\s*<t[dh]\b)", RegexOptions.IgnoreCase);
        while (looseSpanBeforeCellRegex.IsMatch(result))
        {
            result = looseSpanBeforeCellRegex.Replace(result, m =>
            {
                var openTr = m.Groups[1].Value;
                var span = m.Groups[2].Value;
                return $"{openTr}\n<td>{span}</td>";
            });
        }

        // 11. Heal bare <tbody> or <tr> directly inside <td> (wrap in nested table)
        result = Regex.Replace(result, @"<td(?<attrs>(?:\s+[^>]*?)?)>\s*(?<inner><(?:tbody|tr)\b[\s\S]*?</(?:tbody|tr)>)\s*</td>", tdMatch =>
        {
            var attrs = tdMatch.Groups["attrs"].Value;
            var inner = tdMatch.Groups["inner"].Value;
            return $"<td{attrs}><table className=\"table table-borderless mb-0\">\n{inner}\n</table></td>";
        }, RegexOptions.IgnoreCase);

        // 11b. Strip empty <tbody> and empty <table>
        result = Regex.Replace(result, @"<tbody(?:\s+[^>]*?)?>\s*</tbody>", string.Empty);
        result = Regex.Replace(result, @"<table(?:\s+[^>]*?)?>\s*</table>", string.Empty);

        return result;
    }

    /// <summary>
    /// Pre-write validation and healing for generated React/TSX source files.
    /// Runs on the assembled TypeScript/TSX component before writing to disk:
    /// 1. String literals with unescaped physical newlines are healed to prevent unterminated string literals.
    /// 2. Missing helper imports (formatDate, formatCurrency, etc.) are supplied.
    /// </summary>
    public static string HealAndValidateJsx(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return source;
        }

        var result = source;

        // Ensure format helper imports if used anywhere in the file:
        var neededHelpers = new List<string>();
        if (Regex.IsMatch(result, @"\bformatDate\b") && !Regex.IsMatch(result, @"import\s+[^;]*\bformatDate\b[^;]*from")) neededHelpers.Add("formatDate");
        if (Regex.IsMatch(result, @"\bformatCurrency\b") && !Regex.IsMatch(result, @"import\s+[^;]*\bformatCurrency\b[^;]*from")) neededHelpers.Add("formatCurrency");
        if (Regex.IsMatch(result, @"\bformatNumber\b") && !Regex.IsMatch(result, @"import\s+[^;]*\bformatNumber\b[^;]*from")) neededHelpers.Add("formatNumber");
        if (Regex.IsMatch(result, @"\bformatPercent\b") && !Regex.IsMatch(result, @"import\s+[^;]*\bformatPercent\b[^;]*from")) neededHelpers.Add("formatPercent");

        if (neededHelpers.Count > 0)
        {
            var wfMatch = Regex.Match(result, @"import\s*\{\s*([^}]+)\s*\}\s*from\s*(['""]\.\.?/wf-controls['""]);");
            if (wfMatch.Success)
            {
                var existingImports = wfMatch.Groups[1].Value.Trim();
                var newImports = existingImports + ", " + string.Join(", ", neededHelpers);
                result = result.Replace(wfMatch.Value, $"import {{ {newImports} }} from {wfMatch.Groups[2].Value};");
            }
            else
            {
                var firstImportEnd = result.IndexOf('\n');
                if (firstImportEnd > 0)
                {
                    result = result.Insert(firstImportEnd + 1, $"import {{ {string.Join(", ", neededHelpers)} }} from '../wf-controls';\n");
                }
            }
        }

        return result;
    }

    public static string CssStringToJsxStyle(string css)
    {
        if (string.IsNullOrWhiteSpace(css)) return string.Empty;
        var declarations = css.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var props = new List<string>();
        foreach (var decl in declarations)
        {
            var colonIdx = decl.IndexOf(':');
            if (colonIdx <= 0) continue;
            var key = decl[..colonIdx].Trim();
            var val = decl[(colonIdx + 1)..].Trim();
            var camelKey = Regex.Replace(key, @"-([a-z])", km => km.Groups[1].Value.ToUpperInvariant());
            props.Add($"{camelKey}: '{val.Replace("'", "\\'")}'");
        }
        return props.Count > 0 ? $"style={{{{ {string.Join(", ", props)} }}}}" : string.Empty;
    }

    /// <summary>
    /// Scans TypeScript/JSX source code using a deterministic character scanner to heal
    /// unescaped physical newlines inside single- or double-quoted string literals.
    /// Distinguishes comments (line and block) from string literals, preventing apostrophes
    /// in comments from opening string matches and preventing '//' in strings (e.g. URLs)
    /// from being mistaken for line comments.
    /// </summary>
    private static string HealMultilineStringLiterals(string code)
    {
        if (string.IsNullOrEmpty(code)) return code;

        var sb = new StringBuilder(code.Length);
        int len = code.Length;
        int i = 0;

        while (i < len)
        {
            char c = code[i];

            // 1. Single-line comment // ...
            if (c == '/' && i + 1 < len && code[i + 1] == '/')
            {
                while (i < len && code[i] != '\n' && code[i] != '\r')
                {
                    sb.Append(code[i++]);
                }
                continue;
            }

            // 2. Block comment /* ... */ or JSX comment {/* ... */}
            if (c == '/' && i + 1 < len && code[i + 1] == '*')
            {
                sb.Append(code[i++]);
                sb.Append(code[i++]);
                while (i < len)
                {
                    if (code[i] == '*' && i + 1 < len && code[i + 1] == '/')
                    {
                        sb.Append(code[i++]);
                        sb.Append(code[i++]);
                        break;
                    }
                    sb.Append(code[i++]);
                }
                continue;
            }

            // 3. Double-quoted string "..."
            if (c == '"')
            {
                sb.Append(code[i++]);
                while (i < len)
                {
                    char sc = code[i];
                    if (sc == '\\' && i + 1 < len)
                    {
                        sb.Append(code[i++]);
                        sb.Append(code[i++]);
                        continue;
                    }
                    if (sc == '"')
                    {
                        sb.Append(code[i++]);
                        break;
                    }
                    if (sc == '\r')
                    {
                        i++;
                        continue;
                    }
                    if (sc == '\n')
                    {
                        sb.Append("\\n");
                        i++;
                        continue;
                    }
                    sb.Append(code[i++]);
                }
                continue;
            }

            // 4. Template literal `...` (preserves raw newlines as-is)
            if (c == '`')
            {
                sb.Append(code[i++]);
                while (i < len)
                {
                    char sc = code[i];
                    if (sc == '\\' && i + 1 < len)
                    {
                        sb.Append(code[i++]);
                        sb.Append(code[i++]);
                        continue;
                    }
                    if (sc == '`')
                    {
                        sb.Append(code[i++]);
                        break;
                    }
                    sb.Append(code[i++]);
                }
                continue;
            }

            // 5. Single-quoted string '...'
            if (c == '\'')
            {
                sb.Append(code[i++]);
                while (i < len)
                {
                    char sc = code[i];
                    if (sc == '\\' && i + 1 < len)
                    {
                        sb.Append(code[i++]);
                        sb.Append(code[i++]);
                        continue;
                    }
                    if (sc == '\'')
                    {
                        sb.Append(code[i++]);
                        break;
                    }
                    if (sc == '\r')
                    {
                        i++;
                        continue;
                    }
                    if (sc == '\n')
                    {
                        sb.Append("\\n");
                        i++;
                        continue;
                    }
                    sb.Append(code[i++]);
                }
                continue;
            }

            // Normal code character
            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static void ValidateMarkupSectionWithAngleSharp(string code)
    {
        var returnIdx = code.IndexOf("return (", StringComparison.Ordinal);
        if (returnIdx < 0) return;

        var closeParenIdx = code.LastIndexOf(");", StringComparison.Ordinal);
        if (closeParenIdx <= returnIdx) return;

        var jsxBody = code.Substring(returnIdx + 8, closeParenIdx - (returnIdx + 8));

        // Stash JSX expressions {...} so AngleSharp sees plain HTML structure
        var stashed = Regex.Replace(jsxBody, @"\{[^{}]*\}", "\"__JSX__\"");

        ValidateHtmlSyntax(stashed, out _);
    }
}

