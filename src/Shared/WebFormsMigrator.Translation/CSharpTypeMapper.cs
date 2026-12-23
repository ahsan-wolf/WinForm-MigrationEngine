using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.Translation;

/// <summary>A C# type translated to TypeScript, with the value used when a parameter is not supplied.</summary>
/// <param name="Ts">The TypeScript type text.</param>
/// <param name="Default">A literal of that type; a missing argument renders instead of crashing ("everything must render").</param>
/// <param name="Known">False when the C# type has no TypeScript counterpart here and was widened to <c>any</c>.</param>
public sealed record TsType(string Ts, string Default, bool Known);

/// <summary>
/// Maps C# type names to TypeScript types and builds typed method signatures. Driven by the syntax of the type text only,
/// never by a member, entity or page name; a custom type (a model class not in scope) widens to <c>any</c> and is reported
/// as not <see cref="TsType.Known"/> so the caller can leave a review marker.
/// </summary>
public static class CSharpTypeMapper
{
    private static readonly HashSet<string> NumericKeywords = new(StringComparer.Ordinal)
    {
        "int", "long", "short", "byte", "sbyte", "uint", "ulong", "ushort", "double", "float", "decimal"
    };

    private static readonly HashSet<string> ReservedWords = new(StringComparer.Ordinal)
    {
        "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do", "else", "enum",
        "export", "extends", "false", "finally", "for", "function", "if", "import", "in", "instanceof", "new", "null",
        "return", "super", "switch", "this", "throw", "true", "try", "typeof", "var", "void", "while", "with", "yield",
        "let", "static", "await", "async", "arguments", "eval", "package", "interface", "implements", "private",
        "protected", "public"
    };

    /// <summary>True for names that cannot be used as TypeScript identifiers (legal in C#, e.g. a parameter called <c>delete</c>).</summary>
    public static bool IsReservedWord(string name) => ReservedWords.Contains(name);

    public static TsType Map(string? csType)
    {
        var text = (csType ?? string.Empty).Trim();
        if (text.Length == 0) return new TsType("any", "null", false);
        return Map(SyntaxFactory.ParseTypeName(text));
    }

    public static TsType Map(TypeSyntax type)
    {
        switch (type)
        {
            case NullableTypeSyntax n:
            {
                var inner = Map(n.ElementType);
                return new TsType(inner.Ts == "any" ? "any" : $"{inner.Ts} | null", "null", inner.Known);
            }

            case PredefinedTypeSyntax p:
                return p.Keyword.Text switch
                {
                    var k when NumericKeywords.Contains(k) => new TsType("number", "0", true),
                    "bool" => new TsType("boolean", "false", true),
                    "string" or "char" => new TsType("string", "\"\"", true),
                    "void" => new TsType("void", "undefined", true),
                    _ => new TsType("any", "null", false)   // object
                };

            case IdentifierNameSyntax i:
                return MapName(i.Identifier.Text);

            case QualifiedNameSyntax q:
                return MapName(q.Right.Identifier.Text, qualified: true);

            case ArrayTypeSyntax { RankSpecifiers.Count: 1 } a when a.RankSpecifiers[0].Sizes.Count == 1:
                return Array(Map(a.ElementType));

            case GenericNameSyntax g:
                return MapGeneric(g);

            default:
                return new TsType("any", "null", false);
        }
    }

    private static TsType MapName(string name, bool qualified = false) => name switch
    {
        "String" => new TsType("string", "\"\"", true),
        "Int32" or "Int64" or "Int16" or "Double" or "Decimal" or "Single" or "Byte" => new TsType("number", "0", true),
        "Boolean" => new TsType("boolean", "false", true),
        "DateTime" or "DateTimeOffset" => new TsType("Date", "new Date()", true),
        "Guid" => new TsType("string", "\"\"", true),
        "Object" => new TsType("any", "null", false),
        _ => new TsType("any", "null", false)
    };

    private static TsType Array(TsType element)
    {
        var inner = element.Ts.Contains('|') ? $"({element.Ts})" : element.Ts;
        return new TsType($"{inner}[]", "[]", element.Known);
    }

    private static TsType MapGeneric(GenericNameSyntax g)
    {
        var args = g.TypeArgumentList.Arguments;
        switch (g.Identifier.Text)
        {
            case "List" or "IList" or "ICollection" or "IEnumerable" or "IReadOnlyList" or "IReadOnlyCollection" or "HashSet" or "ISet"
                when args.Count == 1:
                return Array(Map(args[0]));

            case "Dictionary" or "IDictionary" or "IReadOnlyDictionary" when args.Count == 2:
            {
                var key = Map(args[0]);
                var value = Map(args[1]);
                var keyTs = key.Ts == "number" ? "number" : "string";
                return new TsType($"Record<{keyTs}, {value.Ts}>", "{}", value.Known);
            }

            case "Nullable" when args.Count == 1:
            {
                var inner = Map(args[0]);
                return new TsType($"{inner.Ts} | null", "null", inner.Known);
            }

            default:
                return new TsType("any", "null", false);
        }
    }

    /// <summary>
    /// Builds a typed parameter list, e.g. <c>(id: number = 0, names: string[] = [])</c>. Every parameter gets a default of its
    /// type so a call that cannot resolve its arguments still compiles and renders; the caller marks such call sites.
    /// </summary>
    public static string BuildParameterList(IEnumerable<ParameterIr> parameters) =>
        "(" + string.Join(", ", parameters.Select(p =>
        {
            var t = Map(p.Type);
            return $"{p.Name}: {t.Ts} = {t.Default}";
        })) + ")";

    /// <summary>The <c>: T</c> return annotation, or empty when the return type is unknown (an <c>any</c> annotation adds nothing).</summary>
    public static string BuildReturnAnnotation(string? returnType, bool isAsync)
    {
        var t = Map(returnType);
        if (!t.Known) return string.Empty;
        return isAsync ? $": Promise<{t.Ts}>" : $": {t.Ts}";
    }

    /// <summary>True when a parameter or local name is a TypeScript reserved word, so it cannot be carried over unchanged.</summary>
    public static bool AnyReserved(IEnumerable<ParameterIr> parameters) => parameters.Any(p => IsReservedWord(p.Name));
}
