using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WebFormsMigrator.Translation;
using static WebFormsMigrator.Translation.SolutionTypeCatalog;

namespace WebFormsMigrator.IR.Contracts.WebApi;

/// <summary>
/// Restates the solution types a code-behind method uses (read by <see cref="SolutionTypeCatalog"/>) so the method's original C#
/// body can run in the generated Web API: a data-access type (repository, helper over a database) becomes a mock class with the same
/// public signatures, a pure data class becomes an entity. Both are marked as mocks. Decided from the catalog's structure
/// (data access reached, no behaviour on a data class), never from a type's name. Anything that cannot be restated faithfully
/// (unknown parameter types, ambiguous names, real logic) is left out, so a body that needs it keeps the marked stub.
/// </summary>
internal static class HelperTypeEmitter
{
    /// <summary>Entity and Enum: data shapes. DataAccessMock: a data-access type with empty results. Verbatim: logic of a helper class carried over as written.</summary>
    internal enum EmittedKind { Entity, DataAccessMock, Enum, Verbatim }

    internal sealed record Emitted(string Name, string Category, EmittedKind Kind, string Declaration, string ExtraUsings = "");

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Emitted> Used = new(StringComparer.Ordinal);

    public const string Usings =
        "using System; using System.Collections.Generic; using System.Data; using System.IO; using System.Linq; " +
        "using System.Text; using System.Threading.Tasks;\n";

    /// <summary>Starts a generation run: forgets the types recorded by the previous one.</summary>
    public static void BeginRun() { lock (Gate) Used.Clear(); }

    /// <summary>Types recorded as needed by bodies that were carried over during this run.</summary>
    public static IReadOnlyList<Emitted> UsedTypes() { lock (Gate) return Used.Values.OrderBy(e => e.Name, StringComparer.Ordinal).ToList(); }

    /// <summary>Marks types as needed by an emitted body.</summary>
    public static void Record(IEnumerable<Emitted> types) { lock (Gate) foreach (var t in types) Used[t.Name] = t; }

    /// <summary>A catalog entity (pure data class) as an emitted entity, with the types it needs; null if it is not one or not restatable.</summary>
    public static IReadOnlyList<Emitted> EntityClosure(string typeName)
    {
        var result = new Dictionary<string, Emitted>(StringComparer.Ordinal);
        // Only a pure data class stands in for a missing type here; a data-access type is restated only where a body calls it.
        var asked = Merged(typeName);
        if (asked is null ? !EnumCatalog.IsKnownType(typeName) : asked.IsDataAccess) return Array.Empty<Emitted>();
        return TryAdd(typeName, result, 0) && result.Count > 0 ? result.Values.ToList() : Array.Empty<Emitted>();
    }

    /// <summary>The restated solution types a method body mentions, closed over their signatures. Empty when it mentions none or one cannot be restated.</summary>
    public static IReadOnlyList<Emitted> SourcesFor(string body)
    {
        if (SolutionTypeCatalog.IsEmpty || string.IsNullOrWhiteSpace(body)) return Array.Empty<Emitted>();
        var text = body.Trim();
        var statement = SyntaxFactory.ParseStatement(text.StartsWith("{", StringComparison.Ordinal) ? text : "{" + text + "}");
        var names = statement.DescendantNodes().OfType<IdentifierNameSyntax>().Select(i => i.Identifier.Text).Distinct(StringComparer.Ordinal);

        var result = new Dictionary<string, Emitted>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (SolutionTypeCatalog.ResolveAll(name).Count == 0 && !EnumCatalog.IsKnownType(name))
            {
                // x.AddSpaces(): an extension method of the solution never names its class; carry the first declaring class that compiles.
                foreach (var owner in SolutionTypeCatalog.ExtensionOwners(name))
                    if (TryAdd(owner.Name, result, 0)) break;
                continue;
            }
            TryAdd(name, result, 0);
        }
        return result.Values.ToList();
    }

    /// <summary>What kind of restated type a name would become (data class, enum, mock, carried helper), or null when it is not restatable.</summary>
    public static EmittedKind? Describe(string simpleName)
    {
        if (EnumCatalog.TryGetMembers(simpleName, out var members) && members.Count > 0 && SolutionTypeCatalog.ResolveAll(simpleName).Count == 0) return EmittedKind.Enum;
        var type = Merged(simpleName);
        if (type is null || type.Kind == TypeKind.Interface || ShadowsFramework(type)) return null;
        if (type.IsDataAccess) return EmittedKind.DataAccessMock;
        if (type.Methods.Count == 0 && type.Properties.Count > 0) return EmittedKind.Entity;
        return type.Methods.Count > 0 ? EmittedKind.Verbatim : null;
    }

    public static bool TryAddPublic(string simpleName, Dictionary<string, Emitted> result) => TryAdd(simpleName, result, 0);

    public static CatalogType? MergedPublic(string simpleName) => Merged(simpleName);

    private static bool TryAdd(string simpleName, Dictionary<string, Emitted> result, int depth)
    {
        if (result.ContainsKey(simpleName)) return true;
        if (depth > 6) return false;
        // An enum of the solution (or a System.Web one) is restated with its real values.
        if (EnumCatalog.TryGetMembers(simpleName, out var enumMembers) && SolutionTypeCatalog.ResolveAll(simpleName).Count == 0 && enumMembers.Count > 0)
        {
            var values = string.Join(", ", enumMembers.Select(kv => $"{kv.Key} = {kv.Value}"));
            var needsLong = enumMembers.Values.Any(v => v > int.MaxValue || v < int.MinValue);
            result[simpleName] = new Emitted(simpleName, "General", EmittedKind.Enum, $"public enum {simpleName}{(needsLong ? " : long" : "")} {{ {values} }}{Environment.NewLine}");
            return true;
        }

        var type = Merged(simpleName);
        if (type is null || type.Kind == TypeKind.Interface || ShadowsFramework(type)) return false;

        // A helper with real logic (not data access) is carried over as written; it is only used if it compiles with what it needs.
        if (!type.IsDataAccess && type.Methods.Count > 0 && SolutionTypeCatalog.ResolveAll(simpleName) is { Count: 1 } single && single[0].Source is { } source)
        {
            result[type.Name] = new Emitted(type.Name, type.Category, EmittedKind.Verbatim, "");
            foreach (var used in single[0].Uses.Where(u => u != type.Name)) TryAdd(used, result, depth + 1);
            foreach (var ext in ExtensionClassesCalledBy(source, type.Name)) TryAdd(ext, result, depth + 1);
            var carried = new Emitted(type.Name, type.Category, EmittedKind.Verbatim,
                $"// Carried over unchanged from {single[0].FullName} (category {type.Category}).{Environment.NewLine}{source}{Environment.NewLine}", single[0].FileUsings);
            result[type.Name] = carried;
            // Only logic that compiles together with what it needs is carried over; otherwise the type is left out and its callers stay stubs.
            if (ServiceBodyEmitter.TypesCompile(result.Values.ToList())) return true;
            result.Remove(type.Name);
            return false;
        }
        if (type.Arity > 0) return false;

        if (type.IsDataAccess)
        {
            // Reserve the name first so a type that refers to itself does not recurse forever.
            result[type.Name] = new Emitted(type.Name, type.Category, EmittedKind.DataAccessMock, "");
            var decl = BuildMock(type, result, depth);
            result[type.Name] = new Emitted(type.Name, type.Category, EmittedKind.DataAccessMock, decl);
            return true;
        }
        if (type.Methods.Count == 0 && type.Properties.Count > 0)
        {
            result[type.Name] = new Emitted(type.Name, type.Category, EmittedKind.Entity, "");
            result[type.Name] = new Emitted(type.Name, type.Category, EmittedKind.Entity, BuildEntity(type, result, depth));
            return true;
        }
        return false;
    }

    private static readonly Dictionary<string, string> TypeAliases = new(StringComparer.Ordinal)
    {
        ["String"] = "string", ["Int32"] = "int", ["Int64"] = "long", ["Int16"] = "short", ["Boolean"] = "bool", ["Decimal"] = "decimal",
        ["Double"] = "double", ["Single"] = "float", ["Object"] = "object", ["Char"] = "char", ["Byte"] = "byte", ["UInt32"] = "uint", ["UInt64"] = "ulong"
    };

    /// <summary>Spelling-independent form of a type name: <c>String</c>, <c>System.String</c> and <c>string</c> are one type.</summary>
    internal static string CanonicalType(string type)
    {
        var t = type.Replace(" ", "");
        if (t.StartsWith("System.", StringComparison.Ordinal) && t.IndexOf('.', 7) < 0) t = t[7..];
        var nullable = t.EndsWith("?", StringComparison.Ordinal);
        if (nullable) t = t[..^1];
        return (TypeAliases.TryGetValue(t, out var alias) ? alias : t) + (nullable ? "?" : "");
    }

    /// <summary>
    /// One view of a simple name. A name defined once is that definition. A name defined in several namespaces (parallel copies of a
    /// repository or entity in two projects) becomes the union of what they agree on: members present in any copy, minus those the
    /// copies declare differently. Classes only; a name that is a class in one place and something else elsewhere is not restated.
    /// </summary>
    private static CatalogType? Merged(string simpleName)
    {
        var all = SolutionTypeCatalog.ResolveAll(simpleName);
        if (all.Count == 0) return null;
        if (all.Count == 1) return all[0];
        if (all.Any(t => t.Kind != all[0].Kind || t.Arity != all[0].Arity)) return null;

        var methods = new List<CatalogMethod>();
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in all.SelectMany(t => t.Methods))
        {
            var key = m.Name + "(" + string.Join(",", m.Parameters.Select(p => CanonicalType(p.Type))) + ")";
            var seen = methods.FirstOrDefault(o => o.Name + "(" + string.Join(",", o.Parameters.Select(p => CanonicalType(p.Type))) + ")" == key);
            if (seen is null) methods.Add(m);
            else if (CanonicalType(seen.ReturnType) != CanonicalType(m.ReturnType) || seen.IsStatic != m.IsStatic) conflicts.Add(key);
        }
        methods.RemoveAll(m => conflicts.Contains(m.Name + "(" + string.Join(",", m.Parameters.Select(p => CanonicalType(p.Type))) + ")"));

        var props = new List<CatalogProperty>();
        var badProps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in all.SelectMany(t => t.Properties))
        {
            var seen = props.FirstOrDefault(o => o.Name == p.Name);
            if (seen is null) props.Add(p);
            else if (seen.Type != p.Type) badProps.Add(p.Name);
        }
        props.RemoveAll(p => badProps.Contains(p.Name));

        var category = all.GroupBy(t => t.Category).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;
        var merged = new CatalogType
        {
            Name = all[0].Name, Namespace = string.Join(" | ", all.Select(t => t.Namespace).Distinct()), Kind = all[0].Kind,
            Methods = methods, Properties = props,
            BaseTypes = all.SelectMany(t => t.BaseTypes).Distinct().ToList(),
            Constructors = all.SelectMany(t => t.Constructors)
                .GroupBy(c => string.Join(",", c.Select(p => CanonicalType(p.Type)))).Select(g => g.First()).ToList()
        };
        merged.Arity = all[0].Arity;
        merged.IsDataAccess = all.Any(t => t.IsDataAccess);
        merged.Category = category;
        return merged;
    }

    private static string BuildEntity(CatalogType type, Dictionary<string, Emitted> result, int depth)
    {
        var sb = new StringBuilder();
        var baseName = type.BaseTypes.FirstOrDefault(b => b != type.Name && Merged(b) is { Kind: TypeKind.Class, Arity: 0 } bt
                                                          && bt.Methods.Count == 0 && TryAdd(b, result, depth + 1));
        sb.AppendLine($"// Entity restated from the solution type {type.FullName} (category {type.Category}).");
        sb.AppendLine($"public class {type.Name}{(baseName is null ? "" : " : " + baseName)}");
        sb.AppendLine("{");
        foreach (var p in type.Properties)
        {
            if (!Restatable(p.Type, result, depth) || !IsIdentifier(p.Name)) continue;
            sb.AppendLine($"    public {p.Type} {p.Name} {{ get; set; }}{DefaultInitializer(p.Type)}");
        }
        // Callers write `new T(a, b)`: restate each constructor, filling the property a parameter is named after (case-insensitive).
        var emittedCtors = type.Constructors.Where(c => c.Count > 0 && c.All(p => Restatable(p.Type, result, depth) && IsIdentifier(p.Name))).ToList();
        if (emittedCtors.Count > 0) sb.AppendLine($"    public {type.Name}() {{ }}");
        foreach (var c in emittedCtors)
        {
            var cps = string.Join(", ", c.Select(p => $"{p.Type} {p.Name}" + (p.DefaultValue is null ? "" : " = " + p.DefaultValue)));
            var assigns = string.Concat(c.Select(p =>
            {
                var prop = type.Properties.FirstOrDefault(q => string.Equals(q.Name, p.Name, StringComparison.OrdinalIgnoreCase));
                if (prop is null || !IsIdentifier(prop.Name)) return "";
                if (prop.Type.Trim() == p.Type.Trim()) return $" this.{prop.Name} = {p.Name};";
                return prop.Type.Trim() == "string" ? $" this.{prop.Name} = System.Convert.ToString({p.Name}) ?? string.Empty;" : "";
            }));
            sb.AppendLine($"    public {type.Name}({cps}) {{{assigns} }}");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string BuildMock(CatalogType type, Dictionary<string, Emitted> result, int depth)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"// TODO: wire to real API — {type.FullName} is a data-access type of the original solution; this mock returns empty values");
        sb.AppendLine($"// (category {type.Category}). Replace it with the real repository/query.");
        sb.AppendLine($"public class {type.Name}");
        sb.AppendLine("{");
        // Constructors the original code calls; always a parameterless one too, so a plain `new T()` compiles.
        sb.AppendLine($"    public {type.Name}() {{ }}");
        foreach (var c in type.Constructors)
        {
            if (c.Count == 0 || !c.All(p => Restatable(p.Type, result, depth) && IsIdentifier(p.Name))) continue;
            var cps = string.Join(", ", c.Select(p => $"{p.Type} {p.Name}" + (p.DefaultValue is null ? "" : " = " + p.DefaultValue)));
            sb.AppendLine($"    public {type.Name}({cps}) {{ }}");
        }
        foreach (var m in type.Methods)
        {
            if (!IsIdentifier(m.Name) || m.Name == type.Name) continue;
            if (!(m.ReturnType.Trim() == "void" || Restatable(m.ReturnType, result, depth))) continue;
            if (!m.Parameters.All(p => Restatable(p.Type, result, depth) && IsIdentifier(p.Name))) continue;
            var ps = string.Join(", ", m.Parameters.Select(p => $"{p.Type} {p.Name}" + (p.DefaultValue is null ? "" : " = " + p.DefaultValue)));
            var ret = m.ReturnType.Trim();
            var body = MockBody(ret);
            // A caller that fills a DataSet through the mock and then reads Tables[0] must find an (empty) table, not crash.
            var dataSets = m.Parameters.Where(p => p.Type.Trim() is "DataSet" or "System.Data.DataSet").Select(p => p.Name).ToList();
            if (dataSets.Count > 0)
            {
                var fill = string.Concat(dataSets.Select(n => $" if ({n} != null && {n}.Tables.Count == 0) {n}.Tables.Add(new System.Data.DataTable());"));
                body = body == " { }" ? " {" + fill + " }" : " {" + fill + " return " + body[4..].TrimEnd(';') + "; }";
            }
            sb.AppendLine($"    public {(m.IsStatic ? "static " : "")}{ret} {m.Name}({ps}){body}");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string MockBody(string ret)
    {
        if (ret == "void") return " { }";
        if (ret == "Task") return " => Task.CompletedTask;";
        if (ret.StartsWith("Task<", StringComparison.Ordinal) && ret.EndsWith(">"))
        {
            var inner = ret["Task<".Length..^1];
            return $" => Task.FromResult<{inner}>({MockValue(inner)});";
        }
        return $" => {MockValue(ret)};";
    }

    private static string MockValue(string type)
    {
        var t = type.Trim();
        if (t == "string") return "string.Empty";
        if (t.EndsWith("[]", StringComparison.Ordinal)) return $"new {t[..^2]}[0]";
        foreach (var prefix in new[] { "IEnumerable<", "IList<", "ICollection<", "IReadOnlyList<", "IReadOnlyCollection<", "List<" })
            if (t.StartsWith(prefix, StringComparison.Ordinal) && t.EndsWith(">"))
                return $"new List<{t[prefix.Length..^1]}>()";
        if (t.StartsWith("Dictionary<", StringComparison.Ordinal) || t.StartsWith("IDictionary<", StringComparison.Ordinal))
            return $"new Dictionary<{t[(t.IndexOf('<') + 1)..^1]}>()";
        if (t is "DataTable" or "DataSet") return $"new {t}()";
        return "default!";
    }

    private static string DefaultInitializer(string type)
    {
        var t = type.Trim();
        if (t == "string") return " = string.Empty;";
        foreach (var prefix in new[] { "IList<", "ICollection<", "IEnumerable<", "List<" })
            if (t.StartsWith(prefix, StringComparison.Ordinal) && t.EndsWith(">")) return $" = new List<{t[prefix.Length..^1]}>();";
        return "";
    }

    private static bool IsIdentifier(string s) => s.Length > 0 && (char.IsLetter(s[0]) || s[0] == '_') && s.All(c => char.IsLetterOrDigit(c) || c == '_');

    /// <summary>Whether every type name in <paramref name="typeText"/> is a keyword, a framework type, or a solution type that can be restated too.</summary>
    private static bool Restatable(string typeText, Dictionary<string, Emitted> result, int depth)
    {
        TypeSyntax parsed;
        try { parsed = SyntaxFactory.ParseTypeName(typeText); } catch { return false; }
        if (parsed.ContainsDiagnostics) return false;
        foreach (var node in parsed.DescendantNodesAndSelf())
        {
            if (node is QualifiedNameSyntax) return false;
            if (node is GenericNameSyntax g && !KnownType(g.Identifier.Text, g.TypeArgumentList.Arguments.Count)
                && !(SolutionTypeCatalog.ResolveAll(g.Identifier.Text) is { Count: 1 } gt && gt[0].Arity == g.TypeArgumentList.Arguments.Count && TryAdd(g.Identifier.Text, result, depth + 1))) return false;
            if (node is IdentifierNameSyntax id && node.Parent is not QualifiedNameSyntax
                && !KnownType(id.Identifier.Text, 0) && !TryAdd(id.Identifier.Text, result, depth + 1)) return false;
        }
        return true;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string[]> ExtensionCalls = new(StringComparer.Ordinal);

    /// <summary>Static classes declaring an extension method that <paramref name="source"/> calls without naming the class (first declaring class per method name).</summary>
    private static IEnumerable<string> ExtensionClassesCalledBy(string source, string selfName) =>
        ExtensionCalls.GetOrAdd(selfName + ":" + source.GetHashCode(), _ =>
            SyntaxFactory.ParseCompilationUnit(source).DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                .Select(m => m.Name.Identifier.Text).Distinct(StringComparer.Ordinal)
                .Select(n => SolutionTypeCatalog.ExtensionOwners(n).FirstOrDefault(o => o.Name != selfName)?.Name)
                .Where(n => n is not null).Select(n => n!).Distinct(StringComparer.Ordinal).ToArray());

    /// <summary>A solution type called like a framework type (a domain <c>Task</c>) would make every reference in the generated API ambiguous.</summary>
    private static bool ShadowsFramework(CatalogType type) =>
        WebApiProjectGenerator.BuiltInTypes.Contains(type.Name)
        || Enumerable.Range(0, 4).Any(n => WebApiProjectGenerator.IsFrameworkType(type.Name, n));

    private static bool KnownType(string name, int arity)
    {
        if (WebApiProjectGenerator.IsFrameworkType(name, arity)) return true;
        if (!WebApiProjectGenerator.BuiltInTypes.Contains(name)) return false;
        // A generic framework name written without its arguments (the non-generic ICollection) does not resolve in the generated project.
        return arity > 0 || !Enumerable.Range(1, 3).Any(n => WebApiProjectGenerator.IsFrameworkType(name, n)) || WebApiProjectGenerator.IsFrameworkType(name, 0);
    }
}
