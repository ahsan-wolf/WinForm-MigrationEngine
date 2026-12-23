using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace WebFormsMigrator.Translation;

/// <summary>
/// The classes, interfaces and structs of the other projects of a solution (domain entities, repositories, helpers), read from
/// source with Roslyn (syntax only) next to the web project's IR. Types are keyed by their full namespace, so two projects that
/// define the same simple name stay apart; <see cref="Resolve"/> picks one using the caller's <c>using</c> directives.
/// Every type gets one <see cref="CatalogType.Category"/>, derived from its namespace only (never from a project's own names).
/// </summary>
public static class SolutionTypeCatalog
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, CatalogType> ByFullName = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, List<CatalogType>> BySimpleName = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Loaded = new(StringComparer.OrdinalIgnoreCase);
    private static List<string> _excludes = new();
    private static Dictionary<string, string> _categoryOverrides = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Namespace segments that say what kind of code a type is, not which business area it belongs to.</summary>
    private static readonly HashSet<string> GenericSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "Domain", "Infrastructure", "Repositories", "Repository", "Entities", "Entity", "Services", "Service", "Models", "Model",
        "Common", "DAL", "Data", "DataAccess", "Controls", "UserControls", "Core", "Interfaces", "Contracts", "Abstractions", "Helpers", "Utilities",
        "Types", "Code", "Objects", "Persistence", "Extensions", "Extensibility", "Properties", "Components", "Stubs", "Exceptions", "Localization", "Web"
    };

    private static readonly HashSet<string> DataAccessTypes = new(StringComparer.Ordinal)
    {
        "SqlConnection", "SqlCommand", "SqlDataAdapter", "SqlDataReader", "DbConnection", "DbCommand", "DbDataAdapter",
        "OleDbConnection", "OleDbCommand", "OdbcConnection", "OdbcCommand", "OracleConnection", "OracleCommand",
        "DbContext", "DbSet"
    };

    private static readonly HashSet<string> DataAccessCalls = new(StringComparer.Ordinal)
    {
        "ExecuteReader", "ExecuteNonQuery", "ExecuteScalar", "Fill", "ExecuteReaderAsync", "ExecuteNonQueryAsync", "ExecuteScalarAsync",
        "SaveChanges", "SaveChangesAsync"
    };

    public enum TypeKind { Class, Interface, Struct }

    public sealed record CatalogParameter(string Name, string Type, string? DefaultValue = null);

    public sealed record CatalogProperty(string Name, string Type);

    public sealed record CatalogMethod(string Name, string ReturnType, IReadOnlyList<CatalogParameter> Parameters, bool IsStatic, bool UsesDataAccess);

    public sealed class CatalogType
    {
        public string Name { get; init; } = "";
        public string Namespace { get; init; } = "";
        public string FullName => string.IsNullOrEmpty(Namespace) ? Name : Namespace + "." + Name;
        public TypeKind Kind { get; init; }
        /// <summary>Number of generic type parameters (0 for a plain type); a generic type is not restated as a plain one.</summary>
        public int Arity { get; set; }
        /// <summary>The type's declaration as written (null for nested or partial types), so logic that compiles on its own can be carried over.</summary>
        public string? Source { get; set; }
        /// <summary>The plain <c>using System...;</c> directives of the file the type was declared in.</summary>
        public string FileUsings { get; set; } = "";
        /// <summary>The project folder (nearest directory holding a .csproj) the type was found in.</summary>
        public string Project { get; init; } = "";
        public List<string> BaseTypes { get; init; } = new();
        public List<CatalogProperty> Properties { get; init; } = new();
        public List<CatalogMethod> Methods { get; init; } = new();
        /// <summary>Public constructors (parameter lists), without ref/out/params ones.</summary>
        public List<IReadOnlyList<CatalogParameter>> Constructors { get; init; } = new();
        /// <summary>Simple names of other types this type instantiates or holds in fields (used to follow data access through helpers).</summary>
        public HashSet<string> Uses { get; init; } = new(StringComparer.Ordinal);
        /// <summary>True when a method runs ADO.NET/EF calls directly, or (after <see cref="Finish"/>) reaches a type that does.</summary>
        public bool IsDataAccess { get; set; }
        public string Category { get; set; } = "General";
        /// <summary>The same simple name is declared in more than one namespace.</summary>
        public bool IsAmbiguousName { get; set; }
        /// <summary>Names of the extension methods (first parameter <c>this</c>) this type declares; a body calling one needs the type even though it never names it.</summary>
        public HashSet<string> ExtensionMethods { get; init; } = new(StringComparer.Ordinal);
    }

    /// <summary>Optional category overrides from configuration: namespace prefix or type name to category.</summary>
    public static void SetCategoryOverrides(IDictionary<string, string>? overrides)
    {
        lock (Gate)
        {
            _categoryOverrides = overrides is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(overrides, StringComparer.OrdinalIgnoreCase);
            Recompute();
        }
    }

    /// <summary>Folder-name fragments to skip while scanning (e.g. a partial port of the same solution that would duplicate every type).</summary>
    public static void SetExcludes(IEnumerable<string>? fragments)
    {
        lock (Gate) _excludes = (fragments ?? Array.Empty<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
    }

    public static bool IsEmpty { get { lock (Gate) return ByFullName.Count == 0; } }

    public static IReadOnlyList<CatalogType> All { get { lock (Gate) return ByFullName.Values.ToList(); } }

    /// <summary>Reads every type under <paramref name="directory"/> (skipping build output). Safe to call repeatedly.</summary>
    public static void AddDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
        lock (Gate)
        {
            if (!Loaded.Add(Path.GetFullPath(directory))) return;
            var projectRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
            {
                if (IsSkipped(file)) continue;
                string text;
                try { text = File.ReadAllText(file); } catch { continue; }
                // Generated proxies (service references, designer files) describe someone else's contract, not this solution's domain.
                if (text.AsSpan(0, Math.Min(text.Length, 600)).Contains("<auto-generated", StringComparison.OrdinalIgnoreCase)) continue;
                var root = CSharpSyntaxTree.ParseText(text).GetRoot();
                var project = ProjectFolderOf(file, projectRoots);
                foreach (var decl in root.DescendantNodes().OfType<TypeDeclarationSyntax>()
                             .Where(t => t is ClassDeclarationSyntax or StructDeclarationSyntax or InterfaceDeclarationSyntax))
                    Register(decl, project);
            }
            Finish();
        }
    }

    private static bool IsSkipped(string file)
    {
        var sep = Path.DirectorySeparatorChar;
        // A test project describes how the solution is checked, not what it does.
        foreach (var segment in file.Split(sep, '/'))
            if (System.Text.RegularExpressions.Regex.IsMatch(segment, @"(^|\.)(Unit|Integration)?Tests?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return true;
        foreach (var skip in new[] { "obj", "bin", "node_modules", ".git", "packages" })
            if (file.Contains($"{sep}{skip}{sep}", StringComparison.OrdinalIgnoreCase)) return true;
        return _excludes.Any(e => file.Contains(e, StringComparison.OrdinalIgnoreCase));
    }

    private static string ProjectFolderOf(string file, Dictionary<string, string> cache)
    {
        var dir = Path.GetDirectoryName(file);
        var start = dir;
        while (dir is not null)
        {
            if (cache.TryGetValue(dir, out var known)) return cache[start!] = known;
            if (Directory.EnumerateFiles(dir, "*.csproj").Any()) { cache[dir] = dir; return cache[start!] = dir; }
            dir = Path.GetDirectoryName(dir);
        }
        return start ?? "";
    }

    private static void Register(TypeDeclarationSyntax decl, string project)
    {
        var ns = NamespaceOf(decl);
        var kind = decl is InterfaceDeclarationSyntax ? TypeKind.Interface : decl is StructDeclarationSyntax ? TypeKind.Struct : TypeKind.Class;
        var key = (string.IsNullOrEmpty(ns) ? "" : ns + ".") + decl.Identifier.Text;

        // Nested types and generic arity are folded into the outer name; a partial class merges its parts.
        if (!ByFullName.TryGetValue(key, out var type))
        {
            type = new CatalogType { Name = decl.Identifier.Text, Namespace = ns, Kind = kind, Project = project };
            ByFullName[key] = type;
            if (!BySimpleName.TryGetValue(type.Name, out var list)) BySimpleName[type.Name] = list = new List<CatalogType>();
            list.Add(type);
        }

        type.Arity = Math.Max(type.Arity, decl.TypeParameterList?.Parameters.Count ?? 0);
        if (decl.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax && !decl.Modifiers.Any(m => m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PartialKeyword)) && type.Source is null)
        {
            type.Source = decl.ToString();
            type.FileUsings = string.Concat(decl.SyntaxTree.GetRoot().DescendantNodes().OfType<UsingDirectiveSyntax>()
                .Where(u => u.Alias is null && u.StaticKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.None) && u.Name is not null
                            && (u.Name.ToString() == "System" || u.Name.ToString().StartsWith("System.", StringComparison.Ordinal)))
                .Select(u => u.ToString() + " ").Distinct());
        }

        if (decl.BaseList is not null)
            foreach (var b in decl.BaseList.Types)
            {
                var n = SimpleName(b.Type.ToString());
                if (!type.BaseTypes.Contains(n)) type.BaseTypes.Add(n);
            }

        foreach (var prop in decl.Members.OfType<PropertyDeclarationSyntax>())
        {
            if (prop.Modifiers.Any(m => m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword))) continue;
            if (type.Properties.All(p => p.Name != prop.Identifier.Text))
                type.Properties.Add(new CatalogProperty(prop.Identifier.Text, prop.Type.ToString()));
            NoteUses(type, prop.Type);
        }
        foreach (var field in decl.Members.OfType<FieldDeclarationSyntax>())
        {
            NoteUses(type, field.Declaration.Type);
            if (field.Modifiers.Any(m => m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PublicKeyword))
                && !field.Modifiers.Any(m => m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword) || m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ConstKeyword)))
                foreach (var v in field.Declaration.Variables)
                    if (type.Properties.All(p => p.Name != v.Identifier.Text))
                        type.Properties.Add(new CatalogProperty(v.Identifier.Text, field.Declaration.Type.ToString()));
        }

        foreach (var m in decl.Members.OfType<MethodDeclarationSyntax>())
        {
            if (!m.Modifiers.Any(x => x.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PublicKeyword)) && decl is not InterfaceDeclarationSyntax) continue;
            if (m.ParameterList.Parameters.FirstOrDefault()?.Modifiers.Any(x => x.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ThisKeyword)) == true)
                type.ExtensionMethods.Add(m.Identifier.Text);
            var usesDb = UsesDataAccess(m);
            foreach (var creation in m.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()) type.Uses.Add(SimpleName(creation.Type.ToString()));
            foreach (var local in m.DescendantNodes().OfType<VariableDeclarationSyntax>()) NoteUses(type, local.Type);
            // ref/out/params/this parameters and generic methods cannot be restated faithfully as a plain signature: left out, so a caller stays a marked stub.
            if (m.TypeParameterList is not null || m.ParameterList.Parameters.Any(p => p.Modifiers.Count > 0)) continue;
            var ps = m.ParameterList.Parameters.Select(p => new CatalogParameter(p.Identifier.Text, p.Type?.ToString() ?? "object", p.Default?.Value.ToString())).ToList();
            var sig = new CatalogMethod(m.Identifier.Text, m.ReturnType.ToString(), ps,
                m.Modifiers.Any(x => x.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword)), usesDb);
            if (!type.Methods.Any(o => o.Name == sig.Name && o.Parameters.Select(p => p.Type).SequenceEqual(ps.Select(p => p.Type))))
                type.Methods.Add(sig);
            if (usesDb) type.IsDataAccess = true;
        }
        foreach (var ctor in decl.Members.OfType<ConstructorDeclarationSyntax>())
        {
            foreach (var p in ctor.ParameterList.Parameters) if (p.Type is not null) NoteUses(type, p.Type);
            if (!ctor.Modifiers.Any(x => x.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PublicKeyword))
                || ctor.Modifiers.Any(x => x.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword))
                || ctor.ParameterList.Parameters.Any(p => p.Modifiers.Count > 0)) continue;
            var cps = ctor.ParameterList.Parameters.Select(p => new CatalogParameter(p.Identifier.Text, p.Type?.ToString() ?? "object", p.Default?.Value.ToString())).ToList();
            if (!type.Constructors.Any(o => o.Select(q => q.Type).SequenceEqual(cps.Select(q => q.Type)))) type.Constructors.Add(cps);
        }
    }

    private static void NoteUses(CatalogType type, TypeSyntax t)
    {
        var n = SimpleName(t.ToString());
        if (n.Length > 0) type.Uses.Add(n);
        if (t is GenericNameSyntax g)
            foreach (var a in g.TypeArgumentList.Arguments) type.Uses.Add(SimpleName(a.ToString()));
    }

    private static bool UsesDataAccess(MethodDeclarationSyntax m)
    {
        foreach (var id in m.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var text = id.Identifier.Text;
            if (DataAccessTypes.Contains(text)) return true;
            if (DataAccessCalls.Contains(text) && id.Parent is MemberAccessExpressionSyntax) return true;
        }
        return false;
    }

    private static string NamespaceOf(SyntaxNode node)
    {
        var parts = new List<string>();
        for (var p = node.Parent; p is not null; p = p.Parent)
        {
            if (p is BaseNamespaceDeclarationSyntax nsd) parts.Insert(0, nsd.Name.ToString());
            else if (p is TypeDeclarationSyntax outer) parts.Insert(0, outer.Identifier.Text);
        }
        return string.Join(".", parts);
    }

    private static string SimpleName(string typeText)
    {
        var t = typeText.Trim().TrimEnd('?');
        var lt = t.IndexOf('<');
        if (lt >= 0) t = t[..lt];
        t = t.TrimEnd('[', ']');
        var dot = t.LastIndexOf('.');
        return dot >= 0 ? t[(dot + 1)..] : t;
    }

    // ------------------------------------------------------------------ resolution and classification

    private static void Finish()
    {
        foreach (var list in BySimpleName.Values)
            foreach (var t in list) t.IsAmbiguousName = list.Count > 1;

        // Data access reaches through helpers: a type that instantiates or holds a data-access type is itself one.
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var t in ByFullName.Values.Where(t => !t.IsDataAccess))
            {
                if (t.Uses.Any(u => u != t.Name && BySimpleName.TryGetValue(u, out var cands) && cands.Any(c => c.IsDataAccess)))
                {
                    t.IsDataAccess = true;
                    changed = true;
                }
            }
        }
        Recompute();
    }

    private static void Recompute()
    {
        var roots = RootNamespaces();
        foreach (var t in ByFullName.Values) t.Category = CategoryOf(t, roots);

        // A repository/helper with no business area of its own takes the area of the entity types it returns or accepts.
        foreach (var t in ByFullName.Values.Where(t => t.Category == "General" && !_categoryOverrides.ContainsKey(t.Name)))
        {
            var votes = t.Uses.Select(u => BySimpleName.GetValueOrDefault(u))
                .Where(c => c is { Count: 1 }).Select(c => c![0])
                .Where(c => c != t && c.Category != "General" && !c.IsDataAccess)
                .GroupBy(c => c.Category).OrderByDescending(g => g.Count()).FirstOrDefault();
            if (votes is not null) t.Category = votes.Key;
        }
    }

    /// <summary>Root namespace per project folder: the longest namespace prefix that at least half of its types share
    /// (a few stray namespaces must not push the root up to nothing).</summary>
    private static Dictionary<string, string> RootNamespaces()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in ByFullName.Values.GroupBy(t => t.Project, StringComparer.OrdinalIgnoreCase))
        {
            var types = group.ToList();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var t in types)
            {
                var segs = t.Namespace.Split('.', StringSplitOptions.RemoveEmptyEntries);
                for (var n = 1; n <= segs.Length; n++)
                {
                    var prefix = string.Join(".", segs.Take(n));
                    counts[prefix] = counts.GetValueOrDefault(prefix) + 1;
                }
            }
            result[group.Key] = counts.Where(c => c.Value * 2 >= types.Count)
                .OrderByDescending(c => c.Key.Count(ch => ch == '.')).Select(c => c.Key).FirstOrDefault() ?? "";
        }
        return result;
    }

    private static string CategoryOf(CatalogType t, Dictionary<string, string> roots)
    {
        if (_categoryOverrides.TryGetValue(t.FullName, out var byType) || _categoryOverrides.TryGetValue(t.Name, out byType)) return byType;
        foreach (var (prefix, cat) in _categoryOverrides.OrderByDescending(o => o.Key.Length))
            if (t.Namespace.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return cat;
        return CategoryFromNamespace(t.Namespace, roots.GetValueOrDefault(t.Project) ?? "");
    }

    /// <summary>The first namespace segment after the project's root that is not a generic container word; "General" when none is.</summary>
    public static string CategoryFromNamespace(string ns, string rootNamespace)
    {
        // Leading segments that repeat the project's root namespace (or its company/product prefix) name the project, not a business area.
        var rootSegs = rootNamespace.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var segs = ns.Split('.', StringSplitOptions.RemoveEmptyEntries).ToList();
        var skip = 0;
        while (skip < segs.Count && skip < rootSegs.Length && segs[skip] == rootSegs[skip]) skip++;
        var rest = segs.Skip(skip).Where(seg => rootSegs.Length == 0 || seg != rootSegs[0]);
        foreach (var seg in rest)
            if (!GenericSegments.Contains(seg)) return Regex.Replace(seg, @"[^A-Za-z0-9]", "");
        return "General";
    }

    /// <summary>
    /// The type a code-behind means by <paramref name="simpleName"/>: the only one, or the one in a namespace the file imports.
    /// Null when unknown or when the imports do not settle it (a wrong guess is worse than a marked gap).
    /// </summary>
    public static CatalogType? Resolve(string simpleName, IEnumerable<string>? usings = null)
    {
        lock (Gate)
        {
            if (!BySimpleName.TryGetValue(SimpleName(simpleName), out var cands)) return null;
            if (cands.Count == 1) return cands[0];
            var imported = (usings ?? Array.Empty<string>()).ToList();
            var fit = cands.Where(c => imported.Contains(c.Namespace, StringComparer.Ordinal)).ToList();
            return fit.Count == 1 ? fit[0] : null;
        }
    }

    /// <summary>Every type with this simple name (one per namespace), for callers that can merge duplicate definitions.</summary>
    public static IReadOnlyList<CatalogType> ResolveAll(string simpleName)
    {
        lock (Gate) return BySimpleName.TryGetValue(SimpleName(simpleName), out var l) ? l.ToList() : new List<CatalogType>();
    }

    /// <summary>The static classes that declare an extension method of this name and carry their source (so a body calling <c>x.AddSpaces()</c> can pull the class in).</summary>
    public static IReadOnlyList<CatalogType> ExtensionOwners(string methodName)
    {
        lock (Gate)
            return ByFullName.Values.Where(t => t.Source is not null && t.ExtensionMethods.Contains(methodName)).OrderBy(t => t.FullName, StringComparer.Ordinal).ToList();
    }

    /// <summary>For tests: forget everything that was loaded.</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            ByFullName.Clear();
            BySimpleName.Clear();
            Loaded.Clear();
            _excludes = new List<string>();
            _categoryOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
