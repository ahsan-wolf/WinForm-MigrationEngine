using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.Translation;

/// <summary>
/// The enums of the project being migrated (and the common System.Web ones), read from source with Roslyn so a translated
/// <c>ActorRoleType.SysAdmin</c> becomes its real numeric value instead of a guess. Sources are the migrated project itself plus any
/// folders given with <c>--enums</c> / <c>WFM_ENUM_SOURCES</c> (a shared "Common" or "Domain" project the web project references).
/// An enum name defined twice with different values is ambiguous and is not resolved - a wrong constant is worse than a marked one.
/// </summary>
public static class EnumCatalog
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Dictionary<string, long>?> Types = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, List<StaticMethod>> Statics = new(StringComparer.Ordinal);
    private static readonly HashSet<string> AmbiguousStatics = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string?> Constants = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Dictionary<string, string>?> Shapes = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string?> BaseTypes = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Loaded = new(StringComparer.OrdinalIgnoreCase);
    private static bool _initialized;

    /// <summary>System.Web enums that code-behind uses by name and that no project source defines.</summary>
    private static readonly (string Type, string[] Members)[] BuiltIns =
    {
        ("DetailsViewMode", new[] { "ReadOnly", "Edit", "Insert" }),
        ("FormViewMode", new[] { "ReadOnly", "Edit", "Insert" }),
        ("SortDirection", new[] { "Ascending", "Descending" }),
        ("ListItemType", new[] { "Header", "Footer", "Item", "AlternatingItem", "SelectedItem", "EditItem", "Separator", "Pager" }),
        ("DataControlRowType", new[] { "Header", "Footer", "DataRow", "Separator", "Pager", "EmptyDataRow" }),
        ("DataControlRowState", new[] { "Normal", "Alternate", "Selected", "Edit", "Insert" }),
    };

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        _initialized = true;
        foreach (var (type, members) in BuiltIns)
            Types[type] = members.Select((m, i) => (m, (long)i)).ToDictionary(p => p.m, p => p.Item2, StringComparer.Ordinal);
        foreach (var dir in (Environment.GetEnvironmentVariable("WFM_ENUM_SOURCES") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            AddDirectoryCore(dir);
    }

    /// <summary>Reads every enum declared under <paramref name="directory"/> (skipping build output). Safe to call repeatedly.</summary>
    public static void AddDirectory(string? directory)
    {
        lock (Gate)
        {
            EnsureInitialized();
            AddDirectoryCore(directory);
        }
    }

    private static void AddDirectoryCore(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory) || !Loaded.Add(Path.GetFullPath(directory))) return;
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)) continue;
            string text;
            try { text = File.ReadAllText(file); } catch { continue; }
            var root = CSharpSyntaxTree.ParseText(text).GetRoot();
            foreach (var decl in root.DescendantNodes().OfType<EnumDeclarationSyntax>())
                Register(decl);
            foreach (var decl in root.DescendantNodes().OfType<TypeDeclarationSyntax>().Where(t => t is ClassDeclarationSyntax or StructDeclarationSyntax or InterfaceDeclarationSyntax))
                RegisterType(decl);
        }
    }

    private static void Register(EnumDeclarationSyntax decl)
    {
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        long next = 0;
        var known = true;
        foreach (var member in decl.Members)
        {
            var name = member.Identifier.Text;
            if (member.EqualsValue is { } eq)
            {
                if (TryEvaluate(eq.Value, values, out var v)) { next = v; known = true; }
                else { known = false; }
            }
            if (!known) continue;   // the value (and every implicit one after it) is not a constant we can compute
            values[name] = next;
            next++;
        }

        var typeName = decl.Identifier.Text;
        if (Types.TryGetValue(typeName, out var existing))
        {
            // The same name declared twice (e.g. an old and a new assembly): keep it only if the definitions agree.
            if (existing is null || !values.OrderBy(p => p.Key).SequenceEqual(existing.OrderBy(p => p.Key))) Types[typeName] = null;
            return;
        }
        Types[typeName] = values;
    }

    private static bool TryEvaluate(ExpressionSyntax e, Dictionary<string, long> earlier, out long value)
    {
        value = 0;
        switch (e)
        {
            case LiteralExpressionSyntax { Token.Value: var lit } when lit is int or uint or long or ulong or short or ushort or byte or sbyte:
                value = Convert.ToInt64(lit);
                return true;
            case ParenthesizedExpressionSyntax p:
                return TryEvaluate(p.Expression, earlier, out value);
            case CastExpressionSyntax c:
                return TryEvaluate(c.Expression, earlier, out value);
            case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.UnaryMinusExpression } u when TryEvaluate(u.Operand, earlier, out var neg):
                value = -neg;
                return true;
            case IdentifierNameSyntax id when earlier.TryGetValue(id.Identifier.Text, out var prev):
                value = prev;
                return true;
            case BinaryExpressionSyntax b when TryEvaluate(b.Left, earlier, out var l) && TryEvaluate(b.Right, earlier, out var r):
                switch (b.Kind())
                {
                    case SyntaxKind.BitwiseOrExpression: value = l | r; return true;
                    case SyntaxKind.BitwiseAndExpression: value = l & r; return true;
                    case SyntaxKind.LeftShiftExpression: value = l << (int)r; return true;
                    case SyntaxKind.RightShiftExpression: value = l >> (int)r; return true;
                    case SyntaxKind.AddExpression: value = l + r; return true;
                    case SyntaxKind.SubtractExpression: value = l - r; return true;
                    case SyntaxKind.MultiplyExpression: value = l * r; return true;
                }
                return false;
            default:
                return false;
        }
    }

    /// <summary>The numeric value of <c>Type.Member</c>, when that enum is known, unambiguous and the member is a computable constant.</summary>
    public static bool TryGet(string typeName, string memberName, out long value)
    {
        lock (Gate)
        {
            EnsureInitialized();
            value = 0;
            return Types.TryGetValue(typeName, out var members) && members is not null && members.TryGetValue(memberName, out value);
        }
    }

    /// <summary>The members (name and value) of a known, unambiguous enum.</summary>
    public static bool TryGetMembers(string typeName, out IReadOnlyDictionary<string, long> members)
    {
        lock (Gate)
        {
            EnsureInitialized();
            if (Types.TryGetValue(typeName, out var m) && m is not null) { members = new Dictionary<string, long>(m); return true; }
            members = new Dictionary<string, long>();
            return false;
        }
    }

    /// <summary>Whether <paramref name="typeName"/> names a known enum, whether or not it is ambiguous (so its members are not mistaken for something else).</summary>
    public static bool IsKnownType(string typeName)
    {
        lock (Gate)
        {
            EnsureInitialized();
            return Types.ContainsKey(typeName);
        }
    }

    // ----------------------------------------------------------------- constants and data shapes

    private static void RegisterType(TypeDeclarationSyntax decl)
    {
        var typeName = decl.Identifier.Text;

        // Constants: `const` fields and `static readonly` fields with a literal initializer.
        foreach (var field in decl.Members.OfType<FieldDeclarationSyntax>())
        {
            var isConst = field.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword));
            var isStaticReadonly = field.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)) && field.Modifiers.Any(m => m.IsKind(SyntaxKind.ReadOnlyKeyword));
            if (!isConst && !isStaticReadonly) continue;
            foreach (var v in field.Declaration.Variables)
            {
                var key = typeName + "." + v.Identifier.Text;
                var literal = v.Initializer is null ? null : LiteralOf(v.Initializer.Value);
                if (literal is null) continue;
                Constants[key] = Constants.TryGetValue(key, out var seen) && seen != literal ? null : literal;
            }
        }

        // Static methods (helpers/utilities): found by `Type.Method`, translated on demand by HelperModuleBuilder.
        if (decl is ClassDeclarationSyntax)
        {
            foreach (var m in decl.Members.OfType<MethodDeclarationSyntax>())
            {
                if (!m.Modifiers.Any(x => x.IsKind(SyntaxKind.StaticKeyword)) || m.TypeParameterList is not null) continue;
                var body = m.Body?.ToString() ?? (m.ExpressionBody is { } eb ? "{ return " + eb.Expression + "; }" : null);
                if (body is null) continue;
                var ps = m.ParameterList.Parameters.Select(pr => new ParameterIr
                {
                    Name = pr.Identifier.Text,
                    Type = pr.Type?.ToString() ?? "object",
                    DefaultValue = pr.Default?.Value.ToString()
                }).ToList();
                var key = typeName + "." + m.Identifier.Text;
                var item = new StaticMethod(typeName, m.Identifier.Text, ps, m.ReturnType.ToString(), body, m.Modifiers.Any(x => x.IsKind(SyntaxKind.AsyncKeyword)));
                if (!Statics.TryGetValue(key, out var list)) Statics[key] = list = new List<StaticMethod>();
                // Same type name, name and arity declared twice (two assemblies, or a lookalike class): not resolvable.
                if (list.Any(o => o.Parameters.Count == ps.Count)) AmbiguousStatics.Add(key + "/" + ps.Count);
                else list.Add(item);
            }
        }

        // Data shape: settable instance properties and public fields, each with a default (a class with behaviour still has a shape).
        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in decl.Members.OfType<PropertyDeclarationSyntax>())
        {
            if (prop.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)) || prop.ExpressionBody is not null) continue;
            if (prop.AccessorList is null || (decl is not InterfaceDeclarationSyntax && !prop.AccessorList.Accessors.Any(a => a.IsKind(SyntaxKind.SetAccessorDeclaration)))) continue;
            members[prop.Identifier.Text] = (prop.Initializer is null ? null : LiteralOf(prop.Initializer.Value)) ?? DefaultFor(prop.Type);
        }
        foreach (var field in decl.Members.OfType<FieldDeclarationSyntax>())
        {
            if (!field.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword))
                || field.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword) || m.IsKind(SyntaxKind.ConstKeyword))) continue;
            foreach (var v in field.Declaration.Variables)
                members[v.Identifier.Text] = (v.Initializer is null ? null : LiteralOf(v.Initializer.Value)) ?? DefaultFor(field.Declaration.Type);
        }
        if (members.Count == 0) return;

        var baseName = decl.BaseList?.Types.Select(t => t.Type).OfType<IdentifierNameSyntax>().Select(i => i.Identifier.Text)
            .FirstOrDefault(n => decl is InterfaceDeclarationSyntax || !(n.Length > 1 && n[0] == 'I' && char.IsUpper(n[1])));
        if (Shapes.TryGetValue(typeName, out var existing))
        {
            // Partial classes merge; two different classes with one name are ambiguous and so not resolved.
            if (decl.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)) && existing is not null) { foreach (var (k, v) in members) existing[k] = v; }
            else if (existing is not null && !members.OrderBy(p => p.Key).SequenceEqual(existing.OrderBy(p => p.Key))) Shapes[typeName] = null;
            return;
        }
        Shapes[typeName] = members;
        BaseTypes[typeName] = baseName;
    }

    /// <summary>A TypeScript literal for a constant C# expression (string, number, bool, char, negated number), or null.</summary>
    private static string? LiteralOf(ExpressionSyntax e) => e switch
    {
        LiteralExpressionSyntax { Token.Value: string str } => System.Text.Json.JsonSerializer.Serialize(str),
        LiteralExpressionSyntax { Token.Value: char ch } => System.Text.Json.JsonSerializer.Serialize(ch.ToString()),
        LiteralExpressionSyntax { Token.Value: bool b } => b ? "true" : "false",
        LiteralExpressionSyntax { Token.Value: var n } when n is int or uint or long or ulong or short or ushort or byte or sbyte or double or float or decimal
            => Convert.ToString(n, System.Globalization.CultureInfo.InvariantCulture),
        PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.UnaryMinusExpression } u when LiteralOf(u.Operand) is { Length: > 0 } inner && char.IsDigit(inner[0])
            => "-" + inner,
        ParenthesizedExpressionSyntax p => LiteralOf(p.Expression),
        _ => null
    };

    /// <summary>The C# default of a type as a TypeScript literal: 0 for numbers and enums, false for bool, [] for collections, null otherwise.</summary>
    private static string DefaultFor(TypeSyntax type)
    {
        var full = type.ToString();
        if (full.EndsWith('?')) return "null";
        return full switch
        {
            "int" or "long" or "short" or "byte" or "sbyte" or "uint" or "ulong" or "ushort" or "double" or "float" or "decimal"
                or "Int32" or "Int64" or "Int16" or "Byte" or "Double" or "Single" or "Decimal" => "0",
            "bool" or "Boolean" => "false",
            _ when full.StartsWith("List<") || full.StartsWith("IList<") || full.StartsWith("IEnumerable<") || full.StartsWith("ICollection<") || full.EndsWith("[]") => "[]",
            _ => IsKnownType(full) ? "0" : "null"
        };
    }

    /// <summary>The value of a constant <c>Type.Member</c> found in the project, when it is unambiguous.</summary>
    public static bool TryGetConstant(string typeName, string memberName, out string literal)
    {
        lock (Gate)
        {
            EnsureInitialized();
            literal = string.Empty;
            if (!Constants.TryGetValue(typeName + "." + memberName, out var v) || v is null) return false;
            literal = v;
            return true;
        }
    }

    /// <summary>The members of a data class of the project with their default values (base classes included), when it is unambiguous.</summary>
    public static bool TryGetShape(string typeName, out IReadOnlyDictionary<string, string> members)
    {
        lock (Gate)
        {
            EnsureInitialized();
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            members = result;
            var chain = new List<string>();
            for (var t = typeName; t is not null && chain.Count < 8; t = BaseTypes.GetValueOrDefault(t))
            {
                if (!Shapes.TryGetValue(t, out var shape) || shape is null)
                {
                    if (chain.Count == 0) return false;
                    break;
                }
                chain.Insert(0, t);
            }
            foreach (var t in chain)
                foreach (var (k, v) in Shapes[t]!) result[k] = v;
            return result.Count > 0;
        }
    }

    /// <summary>A static method of the project: everything needed to translate it on its own.</summary>
    public sealed record StaticMethod(string Type, string Name, List<ParameterIr> Parameters, string ReturnType, string Body, bool IsAsync);

    /// <summary>The static method <c>Type.Name</c> that accepts <paramref name="argCount"/> arguments (counting parameters with defaults), when unambiguous.</summary>
    public static StaticMethod? FindStatic(string typeName, string methodName, int argCount)
    {
        lock (Gate)
        {
            EnsureInitialized();
            var key = typeName + "." + methodName;
            if (!Statics.TryGetValue(key, out var list)) return null;
            var fits = list.Where(m => !AmbiguousStatics.Contains(key + "/" + m.Parameters.Count)
                && argCount <= m.Parameters.Count && argCount >= m.Parameters.Count(p => p.DefaultValue is null)).ToList();
            return fits.Count == 1 ? fits[0] : null;
        }
    }

    /// <summary>Every overload of the static method <c>Type.Name</c> that is not ambiguous.</summary>
    public static IReadOnlyList<StaticMethod> StaticsOf(string typeName, string methodName)
    {
        lock (Gate)
        {
            EnsureInitialized();
            var key = typeName + "." + methodName;
            return Statics.TryGetValue(key, out var list)
                ? list.Where(m => !AmbiguousStatics.Contains(key + "/" + m.Parameters.Count)).ToList()
                : new List<StaticMethod>();
        }
    }

    /// <summary>For tests: forget everything that was loaded.</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            Types.Clear();
            Constants.Clear();
            Statics.Clear();
            AmbiguousStatics.Clear();
            Shapes.Clear();
            BaseTypes.Clear();
            Loaded.Clear();
            _initialized = false;
        }
    }
}
