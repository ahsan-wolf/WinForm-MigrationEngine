using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>A property whose only job is to read/write one ViewState key (<c>get { ViewState["K"] ... } set { ViewState["K"] = value; }</c>).</summary>
/// <param name="Key">The ViewState key.</param>
/// <param name="DefaultTs">The getter's fallback as a TypeScript literal (<c>?? 25</c>, <c>if (== null) return "x"</c>), or null when none was found.</param>
internal sealed record ViewStateBackedProperty(string Key, string? DefaultTs);

/// <summary>
/// ViewState is scoped to one page/control instance, so it maps to component-local state (V1.5, no state store):
/// a ViewState-backed property keeps its own local state seeded from the getter's fallback, and every other literal key
/// lives in one <c>viewState</c> object per component. Session/Application/Cache are not component-scoped and stay
/// disclosed-only (V3.0). Driven by syntax only — never by member, key or page names.
/// </summary>
internal sealed class ViewStateMapping
{
    /// <summary>Keyed by code-behind member name (case-insensitive).</summary>
    public Dictionary<string, ViewStateBackedProperty> BackedProperties { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Literal ViewState keys used outside a backed property, in first-use order.</summary>
    public List<string> DirectKeys { get; } = new();

    /// <summary>Usages that are NOT mapped: other stores, and ViewState with a non-literal key.</summary>
    public List<ServerStateUsage> Unmapped { get; } = new();

    public bool HasAnyViewState => BackedProperties.Count > 0 || DirectKeys.Count > 0;
}

internal static class ViewStateMapper
{
    public static ViewStateMapping Analyze(PageIr ir)
    {
        var mapping = new ViewStateMapping();
        foreach (var member in ir.Members)
        {
            var text = string.Join("\n", new[] { member.Body, member.Initializer }.Where(t => !string.IsNullOrWhiteSpace(t)));
            if (text.Length == 0) continue;
            var usages = ServerStateUsageDetector.DetectInText(text, member.Name).ToList();
            if (usages.Count == 0) continue;

            var viewState = usages.Where(u => u.Store == "ViewState").ToList();
            var singleKey = viewState.Count > 0 && viewState.All(u => u.Key is not null) && viewState.Select(u => u.Key).Distinct().Count() == 1
                ? viewState[0].Key
                : null;
            var isBacked = member.Kind == MemberKind.Property && singleKey is not null
                           && usages.All(u => u.Store == "ViewState");
            if (isBacked) mapping.BackedProperties[member.Name] = new ViewStateBackedProperty(singleKey!, FallbackOf(text));

            foreach (var u in usages)
            {
                if (u.Store != "ViewState" || u.Key is null) { AddUnique(mapping.Unmapped, u); continue; }
                if (!isBacked && !mapping.DirectKeys.Contains(u.Key)) mapping.DirectKeys.Add(u.Key);
            }
        }
        // A key owned by a backed property already has local state; direct uses of it go through that property.
        mapping.DirectKeys.RemoveAll(k => mapping.BackedProperties.Values.Any(b => b.Key == k));
        return mapping;
    }

    /// <summary>Name of the backed property that owns <paramref name="key"/>, if any.</summary>
    public static string? OwnerOf(ViewStateMapping mapping, string key) =>
        mapping.BackedProperties.FirstOrDefault(p => p.Value.Key == key).Key;

    private static void AddUnique(List<ServerStateUsage> list, ServerStateUsage u)
    {
        if (!list.Contains(u)) list.Add(u);
    }

    /// <summary>Getter fallback literal: <c>ViewState[k] ?? literal</c> or <c>if (ViewState[k] == null) return literal;</c>.</summary>
    internal static string? FallbackOf(string text)
    {
        // A member body is an accessor list, a statement block or an expression; try each shape on its own.
        var trimmed = text.Trim();
        var expr = trimmed.StartsWith("=>", StringComparison.Ordinal) ? trimmed[2..].Trim().TrimEnd(';') : trimmed.TrimEnd(';');
        foreach (var wrapped in new[]
        {
            $"class __C {{ object __P {trimmed} }}",
            $"class __C {{ void __M() {{ {trimmed} }} }}",
            $"class __C {{ object __E => {expr}; }}"
        })
        {
            foreach (var node in CSharpSyntaxTree.ParseText(wrapped).GetRoot().DescendantNodes())
            {
                if (node is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.CoalesceExpression)
                    && ContainsViewState(b.Left) && b.Right is LiteralExpressionSyntax rl && TsLiteral(rl) is { } v) return v;

                if (node is IfStatementSyntax s && ContainsViewState(s.Condition) && s.Condition.ToString().Contains("null", StringComparison.Ordinal))
                {
                    var ret = s.Statement.DescendantNodesAndSelf().OfType<ReturnStatementSyntax>().FirstOrDefault();
                    if (ret?.Expression is LiteralExpressionSyntax il && TsLiteral(il) is { } v2) return v2;
                }
            }
        }
        return null;
    }

    private static bool ContainsViewState(SyntaxNode n) =>
        n.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>().Any(e =>
            e.Expression is IdentifierNameSyntax { Identifier.Text: "ViewState" }
            || e.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "ViewState" });

    internal static string? TsLiteral(LiteralExpressionSyntax lit) => lit.Kind() switch
    {
        SyntaxKind.StringLiteralExpression => "'" + lit.Token.ValueText.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "").Replace("\n", "\\n") + "'",
        SyntaxKind.NumericLiteralExpression => Convert.ToString(lit.Token.Value, System.Globalization.CultureInfo.InvariantCulture),
        SyntaxKind.TrueLiteralExpression => "true",
        SyntaxKind.FalseLiteralExpression => "false",
        _ => null
    };

    /// <summary>The fallback only when it fits the member's TypeScript type, so a stray literal never breaks the build.</summary>
    public static string SeedInitializer(string tsType, string typeDefault, string? fallbackTs)
    {
        if (fallbackTs is null) return typeDefault;
        var fits = tsType switch
        {
            "number" => double.TryParse(fallbackTs, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _),
            "boolean" => fallbackTs is "true" or "false",
            "string" => fallbackTs.StartsWith('\''),
            _ => false
        };
        return fits ? fallbackTs : typeDefault;
    }

    /// <summary>Replaces each <c>ViewState["Key"]</c> read in an expression (and a cast wrapped around it, e.g.
    /// <c>(int)ViewState["K"]</c>) with an opaque placeholder, returning the rewritten text and the resolved target of each
    /// placeholder. Roslyn-based, so quotes and nesting in the surrounding expression can't confuse it.</summary>
    internal static string RewriteReads(string expression, Func<string, string> resolve, string placeholderPrefix, List<string> resolved)
    {
        var parsed = SyntaxFactory.ParseExpression(expression);
        var spans = new List<(int Start, int End, string Key)>();
        foreach (var ea in parsed.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>())
        {
            var isViewState = ea.Expression is IdentifierNameSyntax { Identifier.Text: "ViewState" }
                              || ea.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "ViewState" };
            if (!isViewState || ea.ArgumentList.Arguments.Count != 1
                || ea.ArgumentList.Arguments[0].Expression is not LiteralExpressionSyntax lit
                || !lit.IsKind(SyntaxKind.StringLiteralExpression)) continue;
            SyntaxNode target = ea;
            while (target.Parent is CastExpressionSyntax) target = target.Parent;
            spans.Add((target.SpanStart, target.Span.End, lit.Token.ValueText));
        }
        if (spans.Count == 0) return expression;

        var sb = new StringBuilder(expression);
        foreach (var (start, end, key) in spans.OrderByDescending(s => s.Start))
        {
            if (start < 0 || end > sb.Length) continue;
            resolved.Add(resolve(key));
            sb.Remove(start, end - start).Insert(start, $"{placeholderPrefix}{resolved.Count - 1}__");
        }
        return sb.ToString();
    }

    /// <summary>Statements <c>ViewState["K"] = value;</c> in a body, as (key, TypeScript literal or null when not a literal).</summary>
    public static List<(string Key, string? ValueTs)> Assignments(string body)
    {
        var result = new List<(string, string?)>();
        var root = CSharpSyntaxTree.ParseText($"class __C {{ void __M() {{ {body} }} }}").GetRoot();
        foreach (var a in root.DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(a => a.IsKind(SyntaxKind.SimpleAssignmentExpression)))
        {
            if (a.Left is ElementAccessExpressionSyntax ea && ContainsViewState(ea)
                && ea.ArgumentList.Arguments.Count == 1
                && ea.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax key && key.IsKind(SyntaxKind.StringLiteralExpression))
            {
                result.Add((key.Token.ValueText, a.Right is LiteralExpressionSyntax rl ? TsLiteral(rl) : null));
            }
        }
        return result;
    }

    /// <summary>Object-literal text for the per-component <c>viewState</c> object: <c>{ 'Sort': '', 'Page': '' }</c>.</summary>
    public static string ObjectLiteral(IEnumerable<string> keys) =>
        "{ " + string.Join(", ", keys.Select(k => $"'{k.Replace("'", "\\'")}': ''")) + " }";

    public static void AppendReadmeSection(StringBuilder sb, ViewStateMapping mapping, string stateVarName)
    {
        if (!mapping.HasAnyViewState) return;
        sb.Append("## ViewState mapped to component state (V1.5)\n\n");
        sb.Append("ViewState is scoped to one page/control instance, so it is mapped to **component-local state** (no state store). ");
        sb.Append("Original C# is still preserved as comments; handler bodies are not translated in V1.0.\n\n");
        foreach (var (member, prop) in mapping.BackedProperties.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            sb.Append($"- Property `{member}` (ViewState `{prop.Key}`) → local state{(prop.DefaultTs is null ? "" : $", initial value `{prop.DefaultTs}` from its getter fallback")}.\n");
        }
        if (mapping.DirectKeys.Count > 0)
        {
            sb.Append($"- Keys used directly in code-behind → `{stateVarName}` object: {string.Join(", ", mapping.DirectKeys.OrderBy(k => k, StringComparer.Ordinal).Select(k => $"`{k}`"))}.\n");
        }
        sb.Append('\n');
    }
}
