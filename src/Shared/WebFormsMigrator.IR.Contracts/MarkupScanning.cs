using System;
using System.Collections.Generic;

namespace WebFormsMigrator.IR.Contracts;

public enum BlockKind
{
    DataBinding,       // <%# ... %>
    Output,            // <%= ... %>
    EncodedOutput,     // <%: ... %>
    ExpressionBuilder, // <%$ ... %>
    Directive,         // <%@ ... %>
    Comment,           // <%-- ... --%>
    Code               // <% ... %>  (scriptlet)
}

public sealed record MarkupBlock(BlockKind Kind, string Raw, string Inner, int Start)
{
    public int Length => Raw.Length;
}

/// <summary>
/// Treats every server block as ONE atomic token, so a '>' or a quote inside
/// <%# Eval("X") %> can never terminate a tag or an attribute value.
/// </summary>
public static class MarkupBlockScanner
{
    public static IReadOnlyList<MarkupBlock> Scan(string markup)
    {
        var blocks = new List<MarkupBlock>();
        if (string.IsNullOrEmpty(markup)) return blocks;

        int i = 0;
        while (i < markup.Length)
        {
            int start = markup.IndexOf("<%", i, StringComparison.Ordinal);
            if (start < 0) break;

            if (TryReadBlock(markup, start, out var block))
            {
                blocks.Add(block);
                i = start + block.Length;
            }
            else
            {
                i = start + 2; // unterminated, skip
            }
        }
        return blocks;
    }

    public static bool TryReadBlock(string s, int start, out MarkupBlock block)
    {
        block = null!;
        if (string.IsNullOrEmpty(s) || start + 1 >= s.Length || s[start] != '<' || s[start + 1] != '%') return false;

        int p = start + 2;

        // <%-- comment --%>
        if (p + 1 < s.Length && s[p] == '-' && s[p + 1] == '-')
        {
            int e = s.IndexOf("--%>", p + 2, StringComparison.Ordinal);
            if (e < 0) return false;
            int endC = e + 4;
            block = new MarkupBlock(
                BlockKind.Comment,
                s.Substring(start, endC - start),
                s.Substring(p + 2, e - (p + 2)).Trim(),
                start);
            return true;
        }

        var kind = BlockKind.Code;
        if (p < s.Length)
        {
            switch (s[p])
            {
                case '#': kind = BlockKind.DataBinding; p++; break;
                case '=': kind = BlockKind.Output; p++; break;
                case ':': kind = BlockKind.EncodedOutput; p++; break;
                case '$': kind = BlockKind.ExpressionBuilder; p++; break;
                case '@': kind = BlockKind.Directive; p++; break;
            }
        }

        int innerStart = p;
        bool inString = false;
        for (; p + 1 < s.Length; p++)
        {
            char c = s[p];
            if (inString)
            {
                if (c == '\\') p++;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; continue; }
            if (c == '\'' && p + 2 < s.Length && s[p + 2] == '\'') { p += 2; continue; } // char literal like '"'

            if (c == '%' && s[p + 1] == '>')
            {
                int end = p + 2;
                block = new MarkupBlock(
                    kind,
                    s.Substring(start, end - start),
                    s.Substring(innerStart, p - innerStart).Trim(),
                    start);
                return true;
            }
        }
        return false;
    }
}

public static class MarkupTagScanner
{
    /// <summary>Index of the '>' that really closes the tag starting at tagStart, or -1.</summary>
    public static int FindTagEnd(string s, int tagStart)
    {
        char quote = '\0';
        for (int i = tagStart; i < s.Length; i++)
        {
            if (MarkupBlockScanner.TryReadBlock(s, i, out var b)) { i += b.Length - 1; continue; }

            char c = s[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c == '"' || c == '\'') { quote = c; continue; }
            if (c == '>') return i;
        }
        return -1;
    }

    /// <summary>Parses attributes of one complete tag; server blocks stay intact inside values.</summary>
    public static Dictionary<string, string> ParseAttributes(string tag)
    {
        var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        if (i < tag.Length && tag[i] == '<') i++;
        while (i < tag.Length && !char.IsWhiteSpace(tag[i]) && tag[i] != '/' && tag[i] != '>') i++; // tag name

        while (i < tag.Length)
        {
            int before = i;
            while (i < tag.Length && char.IsWhiteSpace(tag[i])) i++;
            if (i >= tag.Length || tag[i] == '>' || tag[i] == '/') break;

            int nameStart = i;
            while (i < tag.Length && tag[i] != '=' && !char.IsWhiteSpace(tag[i]) && tag[i] != '>' && tag[i] != '/') i++;
            string name = tag.Substring(nameStart, i - nameStart);

            while (i < tag.Length && char.IsWhiteSpace(tag[i])) i++;

            string value = "";
            if (i < tag.Length && tag[i] == '=')
            {
                i++;
                while (i < tag.Length && char.IsWhiteSpace(tag[i])) i++;

                if (i < tag.Length && (tag[i] == '"' || tag[i] == '\''))
                {
                    char q = tag[i++];
                    int vs = i;
                    while (i < tag.Length)
                    {
                        if (MarkupBlockScanner.TryReadBlock(tag, i, out var b)) { i += b.Length; continue; }
                        if (tag[i] == q) break;
                        i++;
                    }
                    value = tag.Substring(vs, i - vs);
                    if (i < tag.Length) i++; // closing quote
                }
                else
                {
                    int vs = i;
                    while (i < tag.Length && !char.IsWhiteSpace(tag[i]) && tag[i] != '>')
                    {
                        if (MarkupBlockScanner.TryReadBlock(tag, i, out var b)) { i += b.Length; continue; }
                        i++;
                    }
                    value = tag.Substring(vs, i - vs);
                }
            }

            if (name.Length > 0) attrs[name] = value;
            if (i == before) i++; // guarantee progress
        }
        return attrs;
    }
}
