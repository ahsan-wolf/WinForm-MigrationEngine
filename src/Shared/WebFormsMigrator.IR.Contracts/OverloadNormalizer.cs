using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// C# allows several methods with one name (<c>GetChunk(text)</c>, <c>GetChunk(text, bold)</c>); a TypeScript function name is one
/// function, and every table the generator keeps (bodies, parameters, workflow steps) is keyed by method name, so the overloads would
/// silently collapse into whichever was last. This renames each overload whose arity is unique within its set to
/// <c>Name_&lt;parameterCount&gt;</c> and rewrites the calls in every method body to match, once, before generation starts. Overloads
/// that share an arity cannot be told apart by call site and are left alone (they keep collapsing, as before).
/// </summary>
internal static class OverloadNormalizer
{
    /// <summary>The IR with its overloads normalised: the same instance when it has none, otherwise a normalised copy (the shared IR is
    /// left alone, so the Web API generator keeps the original method names).</summary>
    public static PageIr Normalized(PageIr ir)
    {
        var hasOverloads = ir.Members.Where(m => m.Kind == MemberKind.Method).GroupBy(m => Camel(m.Name), StringComparer.Ordinal).Any(g => g.Count() > 1);
        var setterClashes = SetterClashes(ir);
        if (!hasOverloads && setterClashes.Count == 0) return ir;
        var copy = System.Text.Json.JsonSerializer.Deserialize<PageIr>(System.Text.Json.JsonSerializer.Serialize(ir)) ?? ir;
        Apply(copy);
        RenameSetterClashes(copy, SetterClashes(copy));
        return copy;
    }

    /// <summary>
    /// A page property/field becomes component state <c>[value, setValue]</c>, so a method called <c>SetValue</c> would declare the same
    /// TypeScript name twice. Such a method is renamed <c>SetValueMethod</c> (declaration, calls and workflow references).
    /// </summary>
    private static Dictionary<string, string> SetterClashes(PageIr ir)
    {
        var setters = ir.Members.Where(m => m.Kind is MemberKind.Property or MemberKind.Field && !string.IsNullOrEmpty(m.Name))
            .Select(m => "set" + char.ToUpperInvariant(m.Name[0]) + m.Name[1..]).ToHashSet(StringComparer.Ordinal);
        return ir.Members.Where(m => m.Kind == MemberKind.Method && !string.IsNullOrEmpty(m.Name) && setters.Contains(Camel(m.Name)))
            .Select(m => m.Name).Distinct().ToDictionary(n => n, n => n + "Method", StringComparer.Ordinal);
    }

    private static void RenameSetterClashes(PageIr ir, Dictionary<string, string> renames)
    {
        if (renames.Count == 0) return;
        foreach (var m in ir.Members.Where(m => m.Kind == MemberKind.Method && !string.IsNullOrWhiteSpace(m.Body)))
            m.Body = RewriteNames(m.Body, renames);
        foreach (var w in ir.Workflows)
        {
            if (renames.TryGetValue(w.HandlerMethod ?? string.Empty, out var h)) w.HandlerMethod = h;
            foreach (var step in w.Steps) if (renames.TryGetValue(step.MethodName, out var n)) step.MethodName = n;
        }
        foreach (var m in ir.Members.Where(m => m.Kind == MemberKind.Method && renames.ContainsKey(m.Name))) m.Name = renames[m.Name];
    }

    private static string RewriteNames(string body, Dictionary<string, string> renames)
    {
        var (root, text) = Parse(body);
        var edits = new List<(int Start, int Length, string Replacement)>();
        foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var callee = CalleeName(inv);
            if (callee is null || !renames.TryGetValue(callee, out var to)) continue;
            var token = inv.Expression is MemberAccessExpressionSyntax m ? m.Name.Identifier : ((IdentifierNameSyntax)inv.Expression).Identifier;
            edits.Add((token.SpanStart, token.Span.Length, to));
        }
        if (edits.Count == 0) return body;
        foreach (var (start, length, replacement) in edits.OrderByDescending(e => e.Start))
            text = text.Remove(start, length).Insert(start, replacement);
        return text[Prefix.Length..^3];
    }

    public static void Apply(PageIr ir)
    {
        var methods = ir.Members.Where(m => m.Kind == MemberKind.Method && !string.IsNullOrEmpty(m.Name)).ToList();
        var overloaded = Groups(methods);
        if (overloaded.Count == 0) return;

        // Calls first (they still carry the original names), then the declarations.
        foreach (var method in methods.Where(m => !string.IsNullOrWhiteSpace(m.Body)))
            method.Body = RewriteCalls(method.Body, overloaded);

        foreach (var workflow in ir.Workflows)
        {
            var handlerBody = ir.Members.FirstOrDefault(m => m.Kind == MemberKind.Method && m.Name == workflow.HandlerMethod)?.Body;
            foreach (var step in workflow.Steps.Where(s => overloaded.ContainsKey(s.MethodName)))
            {
                var set = overloaded[step.MethodName];
                step.MethodName = Name(step.MethodName, FirstCallArity(handlerBody, step.MethodName) is { } n && set.ContainsKey(n) ? n : set.Keys.Min());
            }
        }

        foreach (var set in overloaded.Values.Distinct())
            foreach (var (arity, member) in set) member.Name = Name(member.Name, arity);
        foreach (var (member, n) in Extras) member.Name = $"{member.Name}_{member.Parameters.Count}_{n}";
        Extras.Clear();
    }

    private static readonly Dictionary<MemberIr, int> Extras = new();

    private static string Camel(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];

    /// <summary>Methods whose names are one TypeScript name (<c>ShowEr</c> and <c>showEr</c> too) with a distinct parameter count each,
    /// keyed by every spelling they are written with.</summary>
    private static Dictionary<string, Dictionary<int, MemberIr>> Groups(List<MemberIr> methods)
    {
        var result = new Dictionary<string, Dictionary<int, MemberIr>>(StringComparer.Ordinal);
        foreach (var g in methods.GroupBy(m => Camel(m.Name), StringComparer.Ordinal))
        {
            if (g.Count() < 2) continue;
            // Same-arity overloads cannot be told apart at a call site: the first keeps the arity name (calls resolve to it), the rest get a numbered one.
            var set = g.GroupBy(m => m.Parameters.Count).ToDictionary(x => x.Key, x => x.First());
            foreach (var extra in g.GroupBy(m => m.Parameters.Count).SelectMany(x => x.Skip(1).Select((m, i) => (m, n: i + 2))))
                Extras[extra.m] = extra.n;
            foreach (var spelling in g.Select(m => m.Name).Distinct()) result[spelling] = set;
        }
        return result;
    }

    private static string Name(string name, int arity) => $"{name}_{arity}";

    private static int? FirstCallArity(string? body, string name)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        var call = Parse(body).root.DescendantNodes().OfType<InvocationExpressionSyntax>().FirstOrDefault(i => CalleeName(i) == name);
        return call?.ArgumentList.Arguments.Count;
    }

    private const string Prefix = "class C { void M() { ";

    private static (SyntaxNode root, string text) Parse(string body)
    {
        var text = Prefix + body + " } }";
        return (CSharpSyntaxTree.ParseText(text).GetRoot(), text);
    }

    private static string? CalleeName(InvocationExpressionSyntax inv) => inv.Expression switch
    {
        IdentifierNameSyntax id => id.Identifier.Text,
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } m => m.Name.Identifier.Text,
        _ => null
    };

    private static string RewriteCalls(string body, Dictionary<string, Dictionary<int, MemberIr>> overloaded)
    {
        var (root, text) = Parse(body);
        var edits = new List<(int Start, int Length, string Replacement)>();
        foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var callee = CalleeName(inv);
            if (callee is null || !overloaded.TryGetValue(callee, out var set)) continue;
            var arity = inv.ArgumentList.Arguments.Count;
            if (!set.ContainsKey(arity)) continue;
            var nameToken = inv.Expression is MemberAccessExpressionSyntax m ? m.Name.Identifier : ((IdentifierNameSyntax)inv.Expression).Identifier;
            edits.Add((nameToken.SpanStart, nameToken.Span.Length, Name(callee, arity)));
        }
        if (edits.Count == 0) return body;
        foreach (var (start, length, replacement) in edits.OrderByDescending(e => e.Start))
            text = text.Remove(start, length).Insert(start, replacement);
        return text[Prefix.Length..^3];
    }
}
