using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WebFormsMigrator.IR.Models;
using WebFormsMigrator.Translation;
using static WebFormsMigrator.Translation.SolutionTypeCatalog;

namespace WebFormsMigrator.IR.Contracts.WebApi;

/// <summary>
/// The data shapes (entities and enums) of the solution's other projects that the migrated pages and the generated API talk about,
/// written as TypeScript interfaces/enums for the React and Angular apps (<c>src/models/&lt;category&gt;/&lt;Entity&gt;.ts</c>) and as C# classes in the API.
/// Which types are included is decided from structure: a type named in a page member's signature (or needed by a restated type)
/// that the catalog knows as a data class or enum. Property names follow ASP.NET Core's JSON (camelCase) so the TypeScript shape
/// matches what the API returns. Types outside the catalog widen to <c>any</c>.
/// </summary>
internal static class EntityModelEmitter
{
    internal sealed record TsModel(string Name, string Category, string Source, IReadOnlyList<string> Imports);

    /// <summary>Type names mentioned in the members of the given pages and controls: member types, parameter types, generic arguments.</summary>
    public static IReadOnlyList<string> CollectNames(IEnumerable<PageIr> pages)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var page in pages)
            foreach (var m in page.Members)
            {
                AddIdentifiers(m.Type, names);
                foreach (var p in m.Parameters) AddIdentifiers(p.Type, names);
            }
        return names.OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    private static void AddIdentifiers(string? typeText, HashSet<string> names)
    {
        if (string.IsNullOrWhiteSpace(typeText)) return;
        TypeSyntax parsed;
        try { parsed = SyntaxFactory.ParseTypeName(typeText.Trim()); } catch { return; }
        foreach (var node in parsed.DescendantNodesAndSelf())
        {
            if (node is IdentifierNameSyntax id) names.Add(id.Identifier.Text);
            else if (node is GenericNameSyntax g) names.Add(g.Identifier.Text);
        }
    }

    /// <summary>The data classes and enums the catalog knows among <paramref name="names"/>, closed over their property types.</summary>
    public static IReadOnlyList<HelperTypeEmitter.Emitted> Closure(IEnumerable<string> names, IEnumerable<HelperTypeEmitter.Emitted>? alreadyRestated = null)
    {
        var result = new Dictionary<string, HelperTypeEmitter.Emitted>(StringComparer.Ordinal);
        foreach (var e in alreadyRestated ?? Array.Empty<HelperTypeEmitter.Emitted>()) result[e.Name] = e;
        foreach (var name in names)
        {
            if (SolutionTypeCatalog.ResolveAll(name).Count == 0 && !EnumCatalog.IsKnownType(name)) continue;
            // Data classes and enums only: a data-access or logic type is the API's business, not the client's.
            if (HelperTypeEmitter.Describe(name) is not (HelperTypeEmitter.EmittedKind.Entity or HelperTypeEmitter.EmittedKind.Enum)) continue;
            HelperTypeEmitter.TryAddPublic(name, result);
        }
        return result.Values.Where(e => e.Kind is HelperTypeEmitter.EmittedKind.Entity or HelperTypeEmitter.EmittedKind.Enum)
            .OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>TypeScript for each entity or enum in <paramref name="types"/>.</summary>
    public static IReadOnlyList<TsModel> BuildTypeScript(IReadOnlyList<HelperTypeEmitter.Emitted> types)
    {
        var known = types.ToDictionary(t => t.Name, t => t, StringComparer.Ordinal);
        var result = new List<TsModel>();
        foreach (var t in types)
        {
            if (t.Kind == HelperTypeEmitter.EmittedKind.Enum)
            {
                result.Add(new TsModel(t.Name, t.Category, BuildEnum(t.Name), Array.Empty<string>()));
                continue;
            }
            var merged = HelperTypeEmitter.MergedPublic(t.Name);
            if (merged is null) continue;
            var imports = new SortedSet<string>(StringComparer.Ordinal);
            var sb = new StringBuilder();
            var baseName = merged.BaseTypes.FirstOrDefault(b => b != t.Name && known.ContainsKey(b) && known[b].Kind == HelperTypeEmitter.EmittedKind.Entity);
            if (baseName is not null) imports.Add(baseName);
            var body = new StringBuilder();
            foreach (var p in merged.Properties)
            {
                var ts = MapType(p.Type, known, imports);
                body.Append($"  {CamelCase(p.Name)}: {ts};\n");
            }
            sb.Append($"// Restated from the solution's {merged.Category} data class {t.Name} (property names as ASP.NET Core serialises them).\n");
            result.Add(new TsModel(t.Name, t.Category, "", imports.ToList()));
            result[^1] = result[^1] with
            {
                Source = $"{sb}export interface {t.Name}{(baseName is null ? "" : " extends " + baseName)} {{\n{body}}}\n"
            };
        }
        return result;
    }

    private static string BuildEnum(string name)
    {
        EnumCatalog.TryGetMembers(name, out var members);
        var sb = new StringBuilder();
        sb.Append($"export enum {name} {{\n");
        foreach (var (k, v) in members) sb.Append($"  {k} = {v},\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    private static string CamelCase(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];

    /// <summary>C# type text to TypeScript; entities and enums of the batch are named (and imported), anything else widens to <c>any</c>.</summary>
    private static string MapType(string csType, Dictionary<string, HelperTypeEmitter.Emitted> known, SortedSet<string> imports)
    {
        TypeSyntax parsed;
        try { parsed = SyntaxFactory.ParseTypeName(csType.Trim()); } catch { return "any"; }
        return Map(parsed, known, imports);
    }

    private static string Map(TypeSyntax type, Dictionary<string, HelperTypeEmitter.Emitted> known, SortedSet<string> imports)
    {
        switch (type)
        {
            case NullableTypeSyntax n:
            {
                var inner = Map(n.ElementType, known, imports);
                return inner == "any" ? "any" : $"{inner} | null";
            }
            case ArrayTypeSyntax { RankSpecifiers.Count: 1 } a when a.ElementType is PredefinedTypeSyntax { Keyword.Text: "byte" }:
                return "string";   // base64
            case ArrayTypeSyntax { RankSpecifiers.Count: 1 } a:
                return ArrayOf(Map(a.ElementType, known, imports));
            case IdentifierNameSyntax i when known.ContainsKey(i.Identifier.Text):
                imports.Add(i.Identifier.Text);
                return i.Identifier.Text;
            case GenericNameSyntax g:
            {
                var args = g.TypeArgumentList.Arguments;
                switch (g.Identifier.Text)
                {
                    case "List" or "IList" or "ICollection" or "IEnumerable" or "IReadOnlyList" or "IReadOnlyCollection" or "HashSet" or "ISet" when args.Count == 1:
                        return ArrayOf(Map(args[0], known, imports));
                    case "Dictionary" or "IDictionary" or "IReadOnlyDictionary" when args.Count == 2:
                        return $"Record<string, {Map(args[1], known, imports)}>";
                    case "Nullable" when args.Count == 1:
                    {
                        var inner = Map(args[0], known, imports);
                        return inner == "any" ? "any" : $"{inner} | null";
                    }
                }
                return "any";
            }
            case IdentifierNameSyntax { Identifier.Text: "DateTime" or "DateTimeOffset" or "TimeSpan" }:
                return "string";   // ISO 8601 on the wire
        }
        var mapped = CSharpTypeMapper.Map(type);
        // The shared mapper types dates as Date (mock rows); over JSON they arrive as strings.
        return mapped.Ts == "Date" ? "string" : mapped.Ts;
    }

    private static string ArrayOf(string element) => (element.Contains('|') ? $"({element})" : element) + "[]";

    /// <summary>Writes the models under <c>modelsDir/&lt;category&gt;/&lt;Name&gt;.ts</c> and a barrel <c>modelsDir/entities.ts</c>; returns the files written.</summary>
    public static int WriteTypeScript(IReadOnlyList<TsModel> models, string modelsDir)
    {
        if (models.Count == 0) return 0;
        var barrel = new StringBuilder("// Entities and enums restated from the original solution (SolutionTypeCatalog), grouped by category.\n");
        foreach (var m in models)
        {
            var cat = Folder(m.Category);
            var dir = Path.Combine(modelsDir, cat);
            Directory.CreateDirectory(dir);
            var header = new StringBuilder();
            foreach (var imp in m.Imports)
            {
                var other = models.FirstOrDefault(x => x.Name == imp);
                if (other is null) continue;
                var otherCat = Folder(other.Category);
                header.Append(otherCat == cat
                    ? $"import type {{ {imp} }} from './{imp}';\n"
                    : $"import type {{ {imp} }} from '../{otherCat}/{imp}';\n");
            }
            if (header.Length > 0) header.Append('\n');
            // Enums are values; an interface extending or using one needs a normal import, not a type-only one.
            var text = header.ToString();
            foreach (var enumModel in models.Where(x => x.Source.StartsWith("export enum", StringComparison.Ordinal)))
                text = text.Replace($"import type {{ {enumModel.Name} }}", $"import {{ {enumModel.Name} }}");
            File.WriteAllText(Path.Combine(dir, m.Name + ".ts"), text + m.Source);
            barrel.Append($"export * from './{cat}/{m.Name}';\n");
        }
        File.WriteAllText(Path.Combine(modelsDir, "entities.ts"), barrel.ToString());
        return models.Count;
    }

    private static string Folder(string category) => new string(category.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant() is { Length: > 0 } f ? f : "general";
}
