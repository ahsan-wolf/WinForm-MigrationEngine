using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Migrator.Transpiler;

// Text input: one member (the text of its body, its parameters) plus the facts about its owner (fields, other methods) instead of a source file.
// The same shape a tool that keeps C# as data (not as files) has at hand.

public sealed class TextParameter
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "object";

    /// <summary>"", "ref", "out" (or "in").</summary>
    public string RefKind { get; set; } = "";

    /// <summary>The default value text, null when the parameter is required. Only its presence matters for the signature.</summary>
    public string? Default { get; set; }
}

public sealed class TextField
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "object";
    public bool IsStatic { get; set; }
}

public sealed class TextMethod
{
    public string Name { get; set; } = "";
    public string ReturnType { get; set; } = "void";
    public bool IsStatic { get; set; }
    public List<TextParameter> Parameters { get; set; } = new();
}

/// <summary>The class a member belongs to: what the other members are, so names and calls resolve.</summary>
public sealed class OwnerContext
{
    public string Name { get; set; } = "Owner";

    /// <summary>The base type text (`Form`); it need not resolve.</summary>
    public string? BaseType { get; set; }

    public List<TextField> Fields { get; set; } = new();
    public List<TextMethod> Methods { get; set; } = new();
}

public sealed class MemberInput
{
    public string Name { get; set; } = "Member";
    public string ReturnType { get; set; } = "void";
    public bool IsStatic { get; set; }
    public bool IsAsync { get; set; }
    public List<TextParameter> Parameters { get; set; } = new();

    /// <summary>The body text as written in the source: with its braces (`{ ... }`) or an expression body (`=> expr;`).</summary>
    public string Body { get; set; } = "";
}

public sealed class TextOptions
{
    /// <summary>A project copy of `transpile-bcl.json` merged over the built-in mapping.</summary>
    public string? RulesPath { get; set; }

    /// <summary>Asked first about statements, names, member accesses, calls, assignments and creations (see <see cref="ITranspileHost"/>).</summary>
    public ITranspileHost? Host { get; set; }

    /// <summary>True (default): a call, construction or name the input does not declare ends its statement as a commented original + TODO. False: code is emitted for it (it then needs a declaration of the type).</summary>
    public bool UnresolvedBecomesTodo { get; set; } = true;
}

public sealed class BodyResult
{
    /// <summary>The statements of the body as TypeScript lines (no braces, no signature); commented original + TODO where something was not translated.</summary>
    public List<string> Lines { get; } = new();

    public MemberStatus Status { get; set; } = MemberStatus.Complete;
    public List<string> Issues { get; } = new();

    /// <summary>Top-level statements, and how many of them fell back entirely to a commented original.</summary>
    public int Top { get; set; }
    public int Fallbacks { get; set; }

    /// <summary>Statements dropped by a host (`// dropped ...`) and bypassed by it (`// BYPASSED ...`), one entry per statement.</summary>
    public List<string> Dropped { get; } = new();
}

/// <summary>Translates members of one owner from text. Create one session per owner and reuse it: the owner's facts are compiled once.</summary>
public sealed class TextSession
{
    private static readonly CSharpParseOptions Parse = new(LanguageVersion.Latest);
    private static readonly SyntaxTree ImplicitUsings = CSharpSyntaxTree.ParseText(
        "global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Net.Http; global using System.Threading; global using System.Threading.Tasks;",
        Parse, "$implicit.cs");
    private static readonly Lazy<BclRules> DefaultRules = new(() => BclRules.Load(null));

    private readonly OwnerContext _owner;
    private readonly TextOptions _options;
    private readonly BclRules _rules;
    private readonly Compilation _baseCompilation;
    private int _count;

    public TextSession(OwnerContext owner, TextOptions? options = null)
    {
        _owner = owner;
        _options = options ?? new TextOptions();
        _rules = string.IsNullOrEmpty(_options.RulesPath) ? DefaultRules.Value : BclRules.Load(_options.RulesPath);
        var context = CSharpSyntaxTree.ParseText(ContextSource(owner), Parse, "$context.cs");
        _baseCompilation = CSharpCompilation.Create("Text", new[] { ImplicitUsings, context }, Transpiler.SharedReferences, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    // ---------- source of the synthetic class ----------
    private static string Ident(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None && name is "value" or "var" or "await" ? "@" + name : name;

    private static string Params(IEnumerable<TextParameter> ps) =>
        string.Join(", ", ps.Select(p => $"{(p.RefKind.Length > 0 ? p.RefKind + " " : "")}{p.Type} {Ident(p.Name)}{(p.Default is not null ? " = default" : "")}"));

    private static string ContextSource(OwnerContext o)
    {
        var sb = new StringBuilder();
        sb.Append("partial class ").Append(o.Name);
        if (!string.IsNullOrWhiteSpace(o.BaseType)) sb.Append(" : ").Append(o.BaseType);
        sb.AppendLine(" {");
        foreach (var f in o.Fields) sb.Append("  ").Append(f.IsStatic ? "static " : "").Append(f.Type).Append(' ').Append(Ident(f.Name)).AppendLine(";");
        foreach (var m in o.Methods)
        {
            sb.Append("  ").Append(m.IsStatic ? "static " : "").Append(m.ReturnType).Append(' ').Append(Ident(m.Name)).Append('(').Append(Params(m.Parameters)).Append(") { ");
            sb.AppendLine(m.ReturnType is "void" ? "}" : "throw null; }");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string BodyText(string body)
    {
        var t = body.Trim();
        return t.StartsWith('{') || t.StartsWith("=>", StringComparison.Ordinal) ? t : "{ " + t + " }";
    }

    // ---------- translation ----------
    /// <summary>Translates the body of one member. Never throws for C# that does not translate: the statement stays a commented original.</summary>
    public BodyResult TranslateBody(MemberInput member)
    {
        var result = new BodyResult();
        if (string.IsNullOrWhiteSpace(member.Body)) return result;

        // the member is declared under a private name: calls to a method of the same name resolve to the owner's own (stub) declaration
        var name = "__M" + (++_count);
        var source = $"partial class {_owner.Name} {{ {(member.IsStatic ? "static " : "")}{(member.IsAsync ? "async " : "")}{member.ReturnType} {name}({Params(member.Parameters)}) {BodyText(member.Body)} }}";
        var tree = CSharpSyntaxTree.ParseText(source, Parse, name + ".cs");
        var compilation = _baseCompilation.AddSyntaxTrees(tree);
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().First();

        var translator = new Translator(compilation, tree, _rules, null, new Dictionary<SyntaxTree, string>()) { Host = _options.Host, StrictUnresolved = _options.UnresolvedBecomesTodo };
        translator.TranslateMemberBody(method, member.Name, _owner.Name, result);
        return result;
    }

    /// <summary>Translates one expression (a field initializer, a default value). False with a reason when it does not translate.</summary>
    public bool TryTranslateExpression(string expression, out string typeScript, out string reason)
    {
        var source = $"partial class {_owner.Name} {{ void __E() {{ var __v = {expression}; }} }}";
        var tree = CSharpSyntaxTree.ParseText(source, Parse, "__E.cs");
        var compilation = _baseCompilation.AddSyntaxTrees(tree);
        var init = tree.GetRoot().DescendantNodes().OfType<VariableDeclaratorSyntax>().First().Initializer!.Value;
        var translator = new Translator(compilation, tree, _rules, null, new Dictionary<SyntaxTree, string>()) { Host = _options.Host, StrictUnresolved = _options.UnresolvedBecomesTodo };
        return translator.TryTranslateExpression(init, _owner.Name, out typeScript, out reason);
    }
}

/// <summary>The runtime the transpiled code imports (`cs-runtime.ts`): its text, and the import line a piece of code needs. For tools that place the output in their own files.</summary>
public static class TranspilerRuntime
{
    private static readonly Lazy<RuntimeInfo> Info = new(RuntimeInfo.Load);

    /// <summary>The TypeScript source of the runtime (write it as `lib/cs-runtime.ts`).</summary>
    public static string Source => Info.Value.Source;

    /// <summary>The import line for the runtime members the code uses (`import { CsList, csIntDiv } from '../lib/cs-runtime';`), null when it uses none. Comment lines are ignored.</summary>
    public static string? ImportFor(string code, string modulePath)
    {
        var text = string.Join("\n", code.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        var used = new List<string>();
        foreach (var n in Info.Value.Values.OrderBy(n => n, StringComparer.Ordinal))
            if (System.Text.RegularExpressions.Regex.IsMatch(text, $@"(?<![\w.$]){System.Text.RegularExpressions.Regex.Escape(n)}\b")) used.Add(n);
        foreach (var n in Info.Value.Types.OrderBy(n => n, StringComparer.Ordinal))
            if (System.Text.RegularExpressions.Regex.IsMatch(text, $@"(?<![\w.$]){System.Text.RegularExpressions.Regex.Escape(n)}\b")) used.Add("type " + n);
        return used.Count == 0 ? null : $"import {{ {string.Join(", ", used)} }} from '{modulePath}';";
    }
}
