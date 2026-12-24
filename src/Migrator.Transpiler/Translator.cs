using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Migrator.Transpiler;

/// <summary>A construct the rules do not translate: caught per statement / member, the original stays as a comment + TODO.</summary>
internal sealed class Unsupported : Exception
{
    public Unsupported(string reason, bool wireToRealApi = false) : base(reason) => WireToRealApi = wireToRealApi;

    /// <summary>The TODO reads "wire to real API" (a call that needs a real implementation) instead of "not translated".</summary>
    public bool WireToRealApi { get; }
}

/// <summary>A statement a host drops: no browser equivalent, nothing to keep.</summary>
internal sealed class Dropped : Exception
{
    public Dropped(string reason) : base(reason) { }
}

/// <summary>
/// C# -> TypeScript for one source file. Syntax-directed with the semantic model (exact types, overloads, symbols), so integer division,
/// string concatenation, overloads, events and library calls are resolved by what they are, not by how they look.
/// Partial class: Translator.cs (naming, types, bookkeeping) · .Declarations · .Statements · .Expressions · .Calls · .Patterns.
/// </summary>
internal sealed partial class Translator : IHostServices
{
    /// <summary>Optional host (see <see cref="ITranspileHost"/>); null for the standalone transpiler.</summary>
    public ITranspileHost? Host { get; set; }

    private readonly Compilation _compilation;
    private readonly SyntaxTree _tree;
    private readonly SemanticModel _model;
    private readonly BclRules _rules;
    private readonly ServerRules? _server;
    private readonly Dictionary<SyntaxTree, string> _treePaths;
    private readonly string _file;

    public List<Chunk> Chunks { get; } = new();
    public List<MemberReport> Reports { get; } = new();
    public Dictionary<string, HashSet<string>> ForeignImports { get; } = new(StringComparer.Ordinal);
    public List<ServerMethod> ServerMethods { get; } = new();

    // state of the member being lowered
    private MemberReport _member = new();
    private List<string> _hoisted = new();
    private List<string> _pending = new();
    private string _this = "this";
    private INamedTypeSymbol? _currentType;
    private readonly Dictionary<SyntaxNode, string> _switchLabels = new();
    private readonly Stack<string> _catchVars = new();

    /// <summary>Locals whose declaration statement could not be translated: statements that use them fail too (no dangling references).</summary>
    private readonly HashSet<string> _poisoned = new(StringComparer.Ordinal);
    private readonly Stack<string> _nullTemps = new();
    private int _counter;
    private readonly Dictionary<string, int> _typePlaceholders = new(StringComparer.Ordinal);   // unmapped library types used as types -> type arity
    private List<string>? _stubOnFail;   // set by a lowering once its stub is known: an Unsupported construct in the body then yields this stub, not a bare comment
    private readonly HashSet<string> _placeholders = new(StringComparer.Ordinal);

    public Translator(Compilation compilation, SyntaxTree tree, BclRules rules, ServerRules? server, Dictionary<SyntaxTree, string> treePaths)
    {
        _compilation = compilation;
        _tree = tree;
        _model = compilation.GetSemanticModel(tree);
        _rules = rules;
        _server = server;
        _treePaths = treePaths;
        _file = tree.FilePath;
    }

    // ---------- bookkeeping ----------
    private void Issue(string text)
    {
        if (!_member.Issues.Contains(text)) _member.Issues.Add(text);
        if (_member.Status == MemberStatus.Complete) _member.Status = MemberStatus.Partial;
    }

    /// <summary>`// TODO: wire to real API — ...` and similar lines that go in front of the statement being lowered (CLAUDE.md 6).</summary>
    private void Pending(string line)
    {
        if (!_pending.Contains(line)) _pending.Add(line);
    }

    /// <summary>A variable declared in front of the statement (out variables, pattern bindings); the same declaration is written once.</summary>
    private void Hoist(string declaration)
    {
        if (!_hoisted.Contains(declaration)) _hoisted.Add(declaration);
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do", "else", "enum", "export", "extends", "false", "finally", "for", "function",
        "if", "import", "in", "instanceof", "new", "null", "return", "super", "switch", "this", "throw", "true", "try", "typeof", "var", "void", "while", "with", "yield", "let",
        "static", "implements", "interface", "package", "private", "protected", "public", "await", "arguments", "eval", "of", "type", "async", "any", "number", "string", "boolean",
        "symbol", "undefined", "never", "unknown", "object", "constructor", "declare", "module", "namespace", "require", "from", "get", "set"
    };

    /// <summary>A C# identifier that is a TypeScript/JavaScript keyword gets a trailing underscore (locals, parameters).</summary>
    private static string Id(string name)
    {
        name = name.TrimStart('@');
        return Reserved.Contains(name) ? name + "_" : name;
    }

    private static List<string> Indent(IEnumerable<string> lines) => lines.Select(l => l.Length == 0 ? l : "  " + l).ToList();

    private static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                case '\u2028': sb.Append("\\u2028"); break;
                case '\u2029': sb.Append("\\u2029"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        return sb.Append('"').ToString();
    }

    private static bool IsInSource(ISymbol? s) => s is not null && s.Locations.Any(l => l.IsInSource);

    private static List<string> CommentOut(SyntaxNode node, string reason)
    {
        var lines = new List<string> { $"// TODO: not translated — {reason}" };
        foreach (var l in node.ToString().Split('\n')) lines.Add("// " + l.TrimEnd('\r'));
        return lines;
    }

    // ---------- type names ----------
    /// <summary>The TypeScript name of a source type (nested types are flattened: Outer_Inner). Not an import.</summary>
    private static string FlatName(INamedTypeSymbol t)
    {
        t = t.OriginalDefinition;
        var name = t.Name;
        for (var c = t.ContainingType; c is not null; c = c.ContainingType) name = c.Name + "_" + name;
        return name;
    }

    /// <summary>The name of a source type as used here; a type declared in another file is imported.</summary>
    private string TypeName(INamedTypeSymbol t)
    {
        t = t.OriginalDefinition;
        var name = FlatName(t);
        var loc = t.Locations.FirstOrDefault(l => l.IsInSource);
        if (loc?.SourceTree is { } tree && tree != _tree && _treePaths.TryGetValue(tree, out var path))
        {
            if (!ForeignImports.TryGetValue(path, out var set)) ForeignImports[path] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(name);
        }
        return name;
    }

    private static string TypeKey(INamedTypeSymbol t)
    {
        t = t.OriginalDefinition;
        var ns = t.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() + "." : "";
        var name = t.Name;
        for (var c = t.ContainingType; c is not null; c = c.ContainingType) name = c.Name + "+" + name;
        return ns + name;
    }

    private static string TypeArgs(INamedTypeSymbol t, Func<ITypeSymbol, string> map) =>
        t.TypeArguments.Length == 0 ? "" : "<" + string.Join(", ", t.TypeArguments.Select(map)) + ">";

    private bool IsEnumerableOf(ITypeSymbol t) => t is INamedTypeSymbol n && TypeKey(n) is "System.Collections.Generic.IEnumerable" or "System.Collections.Generic.IEnumerator";

    private static bool IsNumeric(ITypeSymbol? t) => t?.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Int16 or SpecialType.System_Byte or SpecialType.System_SByte
        or SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_UInt64 or SpecialType.System_Double or SpecialType.System_Single or SpecialType.System_Decimal;

    private static bool IsIntegral(ITypeSymbol? t) => t?.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Int16 or SpecialType.System_Byte or SpecialType.System_SByte
        or SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_UInt64 or SpecialType.System_Char;

    private static bool IsFloating(ITypeSymbol? t) => t?.SpecialType is SpecialType.System_Double or SpecialType.System_Single or SpecialType.System_Decimal;

    private static ITypeSymbol? Unwrap(ITypeSymbol? t) =>
        t is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n ? n.TypeArguments[0] : t;

    private static bool IsUserStruct(ITypeSymbol? t) => t is { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None } && IsInSource(t);

    /// <summary>The TypeScript type of a C# type. Unmapped library types keep their name and are listed in the report.</summary>
    internal string Ts(ITypeSymbol? t)
    {
        switch (t)
        {
            case null: return "unknown";
            case IArrayTypeSymbol a:
            {
                var e = Ts(a.ElementType);
                if (e.Contains("=>", StringComparison.Ordinal) || e.Contains('|')) e = "(" + e + ")";
                return e + string.Concat(Enumerable.Repeat("[]", a.Rank));
            }
            case ITypeParameterSymbol p: return p.Name;
            case IDynamicTypeSymbol: return "unknown";
            case IPointerTypeSymbol: return "unknown";
            case IErrorTypeSymbol err:
                Issue($"unresolved type {(err.Name.Length == 0 ? "(inferred)" : err.Name)} (typed any, check against the real type)");
                return "any";
            case INamedTypeSymbol n: return NamedTs(n);
            default: return "unknown";
        }
    }

    private string NamedTs(INamedTypeSymbol n)
    {
        switch (n.SpecialType)
        {
            case SpecialType.System_Void: return "void";
            case SpecialType.System_Boolean: return "boolean";
            case SpecialType.System_String: return "string";
            case SpecialType.System_Char: return "string";
            case SpecialType.System_Object: return "unknown";
            case SpecialType.System_DateTime: return "Date";
            case SpecialType.System_Decimal: Issue("decimal is a double in TypeScript (precision differs)"); return "number";
            case SpecialType.System_Int64: case SpecialType.System_UInt64: Issue("long is a double in TypeScript (values above 2^53 lose precision)"); return "number";
            case SpecialType.System_Enum: return "number";
            case SpecialType.System_Delegate: case SpecialType.System_MulticastDelegate: return "Function";
            case SpecialType.System_Array: return "unknown[]";
            case SpecialType.System_ValueType: return "object";
            case SpecialType.System_IntPtr: case SpecialType.System_UIntPtr: return "number";
        }
        if (n.IsNumericPrimitive()) return "number";
        if (n.IsTupleType) return "[" + string.Join(", ", n.TupleElements.Select(e => Ts(e.Type))) + "]";
        if (n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return Ts(n.TypeArguments[0]) + " | null";
        if (n.IsAnonymousType) return "{ " + string.Join("; ", n.GetMembers().OfType<IPropertySymbol>().Select(p => $"{p.Name}: {Ts(p.Type)}")) + " }";

        var key = TypeKey(n);
        switch (key)
        {
            case "System.Threading.Tasks.Task": case "System.Threading.Tasks.ValueTask":
                return n.TypeArguments.Length == 1 ? $"Promise<{Ts(n.TypeArguments[0])}>" : "Promise<void>";
            case "System.TimeSpan": return "number";
            case "System.DateTimeOffset": return "Date";
            case "System.Guid": return "string";
            case "System.Type": return "Function";
            case "System.Index": case "System.Range": throw new Unsupported("Index / Range");
        }

        if (n.TypeKind == TypeKind.Delegate)
        {
            if (IsInSource(n)) return TypeName(n) + TypeArgs(n, Ts);
            return n.DelegateInvokeMethod is { } inv ? FuncType(inv) : "Function";
        }
        if (IsInSource(n)) return TypeName(n) + TypeArgs(n, Ts);
        if (_rules.Types.TryGetValue(key, out var mapped)) return mapped + TypeArgs(n, Ts);
        Issue($"unmapped type {key}");
        _typePlaceholders[n.Name] = Math.Max(_typePlaceholders.GetValueOrDefault(n.Name), n.TypeArguments.Length);
        return n.Name + TypeArgs(n, Ts);
    }

    private string FuncType(IMethodSymbol invoke)
    {
        var ps = invoke.Parameters.Select(p => $"{Id(p.Name)}: {(p.RefKind != RefKind.None ? "Ref<" + Ts(p.Type) + ">" : Ts(p.Type))}");
        return $"({string.Join(", ", ps)}) => {Ts(invoke.ReturnType)}";
    }

    /// <summary>`[unknown, CsEventArgs]`: the argument tuple of an event's delegate type.</summary>
    private string EventArgsTuple(ITypeSymbol eventType)
    {
        if (eventType is INamedTypeSymbol { DelegateInvokeMethod: { } inv })
            return "[" + string.Join(", ", inv.Parameters.Select(p => p.RefKind != RefKind.None ? $"Ref<{Ts(p.Type)}>" : Ts(p.Type))) + "]";
        return "unknown[]";
    }

    /// <summary>C# `default(T)` as TypeScript.</summary>
    private string Default(ITypeSymbol? t)
    {
        if (t is null) return "null";
        switch (t.SpecialType)
        {
            case SpecialType.System_Boolean: return "false";
            case SpecialType.System_Char: return "\"\\0\"";
            case SpecialType.System_DateTime: return "new Date(0)";
        }
        if (IsNumeric(t) || t.TypeKind == TypeKind.Enum) return "0";
        if (t is INamedTypeSymbol n)
        {
            if (n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return "null";
            if (n.IsTupleType) return "[" + string.Join(", ", n.TupleElements.Select(e => Default(e.Type))) + "]";
            if (TypeKey(n) is "System.TimeSpan") return "0";
            if (TypeKey(n) is "System.DateTimeOffset") return "new Date(0)";
            if (TypeKey(n) is "System.Guid") return "\"00000000-0000-0000-0000-000000000000\"";
            if (IsUserStruct(n)) return $"new {TypeName(n)}{(n.TypeArguments.Length > 0 ? TypeArgs(n, Ts) : "")}()";
        }
        return "null";
    }

    // ---------- members: names, access ----------
    private static (string Path, int Start) Order(ISymbol s)
    {
        var r = s.DeclaringSyntaxReferences.FirstOrDefault();
        return r is null ? ("", 0) : (r.SyntaxTree.FilePath, r.Span.Start);
    }

    /// <summary>Methods keep their C# name; overloads get `_2`, `_3` … in declaration order; overrides and interface implementations take the name of the member they override or implement.</summary>
    internal string MethodName(IMethodSymbol m)
    {
        m = m.ReducedFrom ?? m;
        m = m.OriginalDefinition;
        if (m.MethodKind is MethodKind.LocalFunction or MethodKind.UserDefinedOperator or MethodKind.DelegateInvoke) return m.Name;
        if (m.ExplicitInterfaceImplementations.Length > 0) return MethodName(m.ExplicitInterfaceImplementations[0]);
        var root = m;
        while (root.OverriddenMethod is { } o) root = o.OriginalDefinition;
        if (!IsInSource(root)) return root.Name;
        var owner = root.ContainingType;
        if (owner.TypeKind != TypeKind.Interface)
            foreach (var iface in owner.AllInterfaces)
                foreach (var im in iface.GetMembers(root.Name).OfType<IMethodSymbol>())
                    if (SymbolEqualityComparer.Default.Equals(owner.FindImplementationForInterfaceMember(im), root))
                        return IsInSource(im) ? MethodName(im.OriginalDefinition) : im.Name;
        var siblings = owner.GetMembers(root.Name).OfType<IMethodSymbol>().Where(x => x.MethodKind == MethodKind.Ordinary).OrderBy(Order).ToList();
        var idx = siblings.FindIndex(x => SymbolEqualityComparer.Default.Equals(x, root));
        return idx <= 0 ? root.Name : $"{root.Name}_{idx + 1}";
    }

    private static string Access(ISymbol s) => s.DeclaredAccessibility switch
    {
        Accessibility.Private => "private ",
        Accessibility.Protected or Accessibility.ProtectedOrInternal or Accessibility.ProtectedAndInternal => "protected ",
        _ => "public "
    };

    private static bool IsInternalAccess(ISymbol s) => s.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal;

    private static bool HasThisInitializer(IMethodSymbol ctor) =>
        ctor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ConstructorDeclarationSyntax { Initializer: { } i } && i.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword);

    /// <summary>TypeScript has one constructor: the root constructor with the most parameters is the real one; the others become `static Create_N(...)` factories.</summary>
    private static string? FactoryName(IMethodSymbol ctor)
    {
        ctor = ctor.OriginalDefinition;
        var type = ctor.ContainingType;
        var ctors = type.InstanceConstructors.Where(x => IsInSource(x) && !x.IsImplicitlyDeclared).OrderBy(Order).ToList();
        if (ctors.Count <= 1) return null;
        var roots = ctors.Where(x => !HasThisInitializer(x)).ToList();
        var primary = (roots.Count > 0 ? roots : ctors).OrderByDescending(x => x.Parameters.Length).ThenBy(Order).First();
        if (SymbolEqualityComparer.Default.Equals(primary, ctor)) return null;
        return "Create_" + (ctors.FindIndex(x => SymbolEqualityComparer.Default.Equals(x, ctor)) + 1);
    }

    // ---------- driver ----------
    public void TranslateFile()
    {
        var root = (CompilationUnitSyntax)_tree.GetRoot();
        Walk(root.Members);
        if (_typePlaceholders.Count > 0)
        {
            var lines = new List<string> { "// TODO: wire to real API — library types without a mapping, used as types only (typed any):" };
            foreach (var (name, arity) in _typePlaceholders.OrderBy(k => k.Key, StringComparer.Ordinal))
                lines.Add($"type {name}{(arity == 0 ? "" : "<" + string.Join(", ", Enumerable.Range(0, arity).Select(i => $"T{i} = any")) + ">")} = any;");
            lines.Add("");
            Chunks.Insert(0, new Chunk { Lines = lines });
        }
    }

    private void Walk(SyntaxList<MemberDeclarationSyntax> members)
    {
        foreach (var m in members)
        {
            switch (m)
            {
                case BaseNamespaceDeclarationSyntax ns: Walk(ns.Members); break;
                case GlobalStatementSyntax g:
                    Chunks.Add(new Chunk { Lines = CommentOut(g, "top-level statements are not supported") });
                    break;
                default: LowerType(m); break;
            }
        }
    }

    /// <summary>Lowers one member into a chunk; a member that cannot be translated becomes a commented original with a TODO.</summary>
    private void EmitMember(string owner, string name, SyntaxNode node, Func<(List<string> Lines, List<string> Stub)> build)
    {
        var mr = new MemberReport { File = _file, Type = owner, Member = name };
        _member = mr;
        _hoisted = new(); _pending = new(); _this = "this"; _catchVars.Clear(); _nullTemps.Clear(); _stubOnFail = null;
        List<string> lines, stub;
        try { (lines, stub) = build(); }
        catch (Unsupported u)
        {
            lines = _stubOnFail is null ? CommentOut(node, u.Message) : _stubOnFail.Select(l => l.Replace("see TRANSPILE_REPORT.md", u.Message)).ToList();
            stub = lines;
            mr.Status = MemberStatus.NotTranslated;
            mr.Issues.Add(u.Message);
        }
        Chunks.Add(new Chunk { Lines = Indent(lines), Member = mr, Stub = Indent(stub) });
        Reports.Add(mr);
        _this = "this";
    }
}

internal static class SymbolExtensions
{
    public static bool IsNumericPrimitive(this INamedTypeSymbol n) => n.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int16 or SpecialType.System_Byte or SpecialType.System_SByte
        or SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_Double or SpecialType.System_Single;
}
