using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// What the V3.0 state mapping did with a page's Session / Application / Cache access.
/// Session and Application/Cache literal-key reads resolve to the generated <c>serverState</c> module (backed by statekit);
/// boolean role-flag members resolve to statekit role checks; the rest stays disclosed with a review marker.
/// </summary>
internal sealed class ServerStateMapping
{
    /// <summary>Boolean members backed by a role check / Session key, grouped by member (case-insensitive).</summary>
    public Dictionary<string, List<string>> RoleFlagRoles { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Usages with no client-side mapping (non-literal key, passed-along store, writes, bare members).</summary>
    public List<ServerStateUsage> Unmapped { get; } = new();

    /// <summary>Session/Application/Cache literal-key reads that were resolved, for the README.</summary>
    public List<ServerStateUsage> MappedReads { get; } = new();

    public bool HasAny => RoleFlagRoles.Count > 0 || MappedReads.Count > 0 || Unmapped.Count > 0;
}

internal static class ServerStateMapper
{
    private static readonly HashSet<string> SharedStores = new(StringComparer.Ordinal) { "Session", "Application", "Cache" };

    public static ServerStateMapping Analyze(PageIr ir)
    {
        var mapping = new ServerStateMapping();
        foreach (var flag in ServerStateUsageDetector.DetectRoleFlags(ir))
        {
            if (!mapping.RoleFlagRoles.TryGetValue(flag.MemberName, out var roles))
                mapping.RoleFlagRoles[flag.MemberName] = roles = new List<string>();
            if (!roles.Contains(flag.Role)) roles.Add(flag.Role);
        }

        foreach (var u in ServerStateUsageDetector.Detect(ir))
        {
            // ViewState is component-local and owned by ViewStateMapper; literal keys are mapped there.
            if (u.Store == "ViewState")
            {
                if (u.Key is null) AddUnique(mapping.Unmapped, u);
                continue;
            }
            // A role-flag member's own Session/IsInRole read is replaced by the role check.
            if (mapping.RoleFlagRoles.ContainsKey(u.MemberName)) continue;
            // Application locking has no client equivalent (single-threaded state), so it is simply dropped.
            if (u.Access == ServerStateAccess.Lock) continue;
            // Only inline server blocks in markup are rewritten; code-behind member bodies are not translated in this
            // version (original C# stays a comment), so reads there remain disclosed rather than claimed as mapped.
            if (u.Access == ServerStateAccess.Index && u.Key is not null && !u.IsWrite && SharedStores.Contains(u.Store)
                && u.MemberName.StartsWith("markup:", StringComparison.Ordinal))
            {
                AddUnique(mapping.MappedReads, u);
                continue;
            }
            AddUnique(mapping.Unmapped, u);
        }
        return mapping;
    }

    private static void AddUnique(List<ServerStateUsage> list, ServerStateUsage u)
    {
        if (!list.Contains(u)) list.Add(u);
    }

    /// <summary>TypeScript literal used when a Session/Application value has not been set yet: the <c>??</c> fallback if
    /// present, else a default for the cast type. Bool defaults to true so gated UI renders (CLAUDE.md "everything must render").</summary>
    public static string DefaultFor(string? clrType, string? csharpFallback)
    {
        if (csharpFallback is not null)
        {
            var lit = SyntaxFactory.ParseExpression(csharpFallback);
            if (lit is LiteralExpressionSyntax l && ViewStateMapper.TsLiteral(l) is { } ts) return ts;
        }
        return (clrType ?? string.Empty).TrimEnd('?') switch
        {
            "int" or "long" or "short" or "byte" or "double" or "float" or "decimal" => "0",
            "bool" or "Boolean" => "true",
            _ => "''"
        };
    }

    /// <summary>Replaces each Session/Application/Cache <c>Store["Key"]</c> read (and a cast / <c>??</c> / <c>Convert.ToX</c> /
    /// <c>.ToString()</c> wrapper) in an expression with an opaque placeholder; <paramref name="resolve"/> receives
    /// (store, key, default TypeScript literal) and returns the target text. Roslyn-based, so quotes and nesting are safe.</summary>
    internal static string RewriteReads(string expression, Func<string, string, string, string> resolve, string placeholderPrefix, List<string> resolved)
    {
        var parsed = SyntaxFactory.ParseExpression(expression);
        var spans = new List<(int Start, int End, string Store, string Key, string Default)>();
        foreach (var ea in parsed.DescendantNodesAndSelf().OfType<ElementAccessExpressionSyntax>())
        {
            var store = ea.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.Text,
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
                _ => null
            };
            if (store is null || !SharedStores.Contains(store) || ea.ArgumentList.Arguments.Count != 1
                || ea.ArgumentList.Arguments[0].Expression is not LiteralExpressionSyntax lit
                || !lit.IsKind(SyntaxKind.StringLiteralExpression)) continue;
            // Writes are not rewritten in expressions.
            if (ea.Parent is AssignmentExpressionSyntax a && a.Left == ea) continue;

            SyntaxNode target = ea;
            string? fallback = null;
            if (target.Parent is BinaryExpressionSyntax bin && bin.IsKind(SyntaxKind.CoalesceExpression) && bin.Left == target
                && bin.Right is LiteralExpressionSyntax rl)
            {
                fallback = rl.Token.Text;
                target = bin;
            }
            string? clr = null;
            while (target.Parent is CastExpressionSyntax or ParenthesizedExpressionSyntax)
            {
                if (target.Parent is CastExpressionSyntax cast) clr ??= cast.Type.ToString();
                target = target.Parent!;
            }
            // .ToString() on the read is a string conversion of the resolved value.
            if (target.Parent is MemberAccessExpressionSyntax { Name.Identifier.Text: "ToString" } tm
                && tm.Parent is InvocationExpressionSyntax ti && ti.ArgumentList.Arguments.Count == 0)
            {
                target = ti;
                clr = "string";
            }
            spans.Add((target.SpanStart, target.Span.End, store, lit.Token.ValueText, DefaultFor(clr, fallback)));
        }
        if (spans.Count == 0) return expression;

        // Outer spans win when nested; process right-to-left.
        var sb = new StringBuilder(expression);
        var lastStart = int.MaxValue;
        foreach (var (start, end, store, key, def) in spans.OrderByDescending(s => s.Start))
        {
            if (start < 0 || end > sb.Length || end > lastStart) continue;
            resolved.Add(resolve(store, key, def));
            sb.Remove(start, end - start).Insert(start, $"{placeholderPrefix}{resolved.Count - 1}__");
            lastStart = start;
        }
        return sb.ToString();
    }

    public static void AppendReadmeSection(StringBuilder sb, ServerStateMapping mapping)
    {
        if (mapping.RoleFlagRoles.Count == 0 && mapping.MappedReads.Count == 0) return;
        sb.Append("## Server state mapped to statekit (V3.0)\n\n");
        sb.Append("Session/Application/Cache reads resolve to `src/state/serverState.ts` (statekit stores). ");
        sb.Append("The signed-in user is a **mock** identity that holds every role so gated UI renders — production auth is a separate task. ");
        sb.Append("Writes (`Session[\"K\"] = ...`) inside handler bodies stay as commented C#; business logic belongs in the generated Web API.\n\n");
        foreach (var (member, roles) in mapping.RoleFlagRoles.OrderBy(p => p.Key, StringComparer.Ordinal))
            sb.Append($"- Role flag `{member}` → `useHasAnyRole([{string.Join(", ", roles.Select(r => $"'{r}'"))}])` (the role comes from the key or `IsInRole` argument, not the member name).\n");
        foreach (var g in mapping.MappedReads.GroupBy(u => u.Describe()).OrderBy(g => g.Key, StringComparer.Ordinal))
            sb.Append($"- `{g.Key}` read → {(g.First().Store == "Session" ? "`sessionValues`" : "`appValues`")} (statekit store).\n");
        sb.Append('\n');
    }
}
