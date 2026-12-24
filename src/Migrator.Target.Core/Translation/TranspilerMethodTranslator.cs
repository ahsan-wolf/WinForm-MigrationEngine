using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Migrator.Transpiler;
using WebFormsMigrator.IR.Models;

namespace Migrator.Target.Core.Translation;

/// <summary>
/// The transpiler behind the interface of <see cref="MethodTranslator"/>: the same input (the page scope and the text of one member) in, the same statement lines out.
/// Page-specific meaning (controls, dialogs, project classes, fields, own functions) comes from <see cref="WinFormsTranspileHost"/>; the rest is Migrator.Transpiler.
/// If the transpiler cannot be run for a member the built-in translator answers (nothing is lost).
/// </summary>
internal sealed class TranspilerMethodTranslator : IMethodTranslator
{
    private sealed class Holder
    {
        public required TextSession Session { get; init; }
        public required WinFormsTranspileHost Host { get; init; }
        public int Fields { get; init; }
        public int Functions { get; init; }
    }

    private static readonly ConditionalWeakTable<PageScope, Holder> Holders = new();

    private readonly PageScope _scope;
    private readonly MemberIr? _method;
    private readonly bool _constantContext;
    private MethodTranslator _rules;

    public List<string> Reasons { get; } = new();
    public List<string> Bypasses { get; } = new();
    public int Todos { get; private set; }

    public TranspilerMethodTranslator(PageScope scope, MemberIr? method, bool constantContext = false)
    {
        _scope = scope;
        _method = method;
        _constantContext = constantContext;
        _rules = new MethodTranslator(scope, method, constantContext);
    }

    public List<string> TranslateBody(out int top, out int fallbacks)
    {
        top = 0;
        fallbacks = 0;
        if (_method is null || string.IsNullOrWhiteSpace(_method.Body)) return new List<string>();

        BodyResult result;
        try
        {
            var holder = HolderFor(_scope);
            holder.Host.Begin(_rules);
            result = holder.Session.TranslateBody(Input(_method));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Builtin(out top, out fallbacks, ex.Message);
        }

        var todos = _rules.Todos + result.Issues.Count;
        if (todos > 0)
        {
            // The built-in rules know some page constructs (server-bound data access kept as one commented block, grid events) better than a general
            // translator: when they leave fewer open items, their answer is used. Ties go to the transpiler.
            var builtin = new MethodTranslator(_scope, _method, _constantContext);
            var builtinLines = builtin.TranslateBody(out var builtinTop, out var builtinFallbacks);
            if (builtin.Todos < todos)
            {
                top = builtinTop;
                fallbacks = builtinFallbacks;
                Todos = builtin.Todos;
                Reasons.AddRange(builtin.Reasons);
                Bypasses.AddRange(builtin.Bypasses);
                return builtinLines;
            }
        }

        top = result.Top;
        fallbacks = result.Fallbacks;
        Todos = todos;
        Reasons.AddRange(_rules.Reasons);
        Reasons.AddRange(result.Issues);
        Bypasses.AddRange(_rules.Bypasses);
        return result.Lines;
    }

    public string TranslateConstant(string expression)
    {
        // Constants are literals and `new` of known types: the page rules (typed defaults, mock values) answer first. What they reject goes to the transpiler,
        // and a result that still names a type that is not declared anywhere is not used (the rules' own reason is reported instead).
        Untranslatable? reason = null;
        try { return new MethodTranslator(_scope, null, _constantContext).TranslateConstant(expression); }
        catch (Untranslatable u) { reason = u; }

        try
        {
            var holder = HolderFor(_scope);
            _rules = new MethodTranslator(_scope, null, _constantContext);
            holder.Host.Begin(_rules);
            if (holder.Session.TryTranslateExpression(expression, out var ts, out _) && ts.Length > 0 && !Regex.IsMatch(ts, @"\bnew\s+(?!Cs|Date\b|Map\b|Set\b|Array\b|Error\b|Object\b|Promise\b)[A-Z]\w*\s*\(")) return ts;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        throw reason;
    }

    private List<string> Builtin(out int top, out int fallbacks, string why)
    {
        var builtin = new MethodTranslator(_scope, _method, _constantContext);
        var lines = builtin.TranslateBody(out top, out fallbacks);
        Todos = builtin.Todos;
        Reasons.AddRange(builtin.Reasons);
        Bypasses.AddRange(builtin.Bypasses);
        return lines;
    }

    // ------------------------------------------------------------------------------------------ text input from the scope

    private static Holder HolderFor(PageScope scope)
    {
        var fields = scope.Fields.Count;
        var functions = scope.Functions.Sum(f => f.Value.Count);
        if (Holders.TryGetValue(scope, out var existing) && existing.Fields == fields && existing.Functions == functions) return existing;
        var owner = Owner(scope);
        var host = new WinFormsTranspileHost(owner.Name);
        var holder = new Holder { Session = new TextSession(owner, new TextOptions { Host = host }), Host = host, Fields = fields, Functions = functions };
        Holders.AddOrUpdate(scope, holder);
        return holder;
    }

    private static OwnerContext Owner(PageScope scope)
    {
        var name = Ident(scope.IsModule ? scope.OwnerName : scope.RootId, "Page");
        var owner = new OwnerContext { Name = name, BaseType = scope.IsModule ? null : "Form" };
        foreach (var f in scope.Fields.Values)
            owner.Fields.Add(new TextField { Name = f.Name, Type = TypeText(f.Type, "object"), IsStatic = f.IsStatic });
        foreach (var overloads in scope.Functions.Values)
            foreach (var fn in overloads)
                owner.Methods.Add(new TextMethod { Name = fn.Member.Name, ReturnType = TypeText(fn.Member.Type, "void"), IsStatic = fn.Member.IsStatic, Parameters = Parameters(fn.Member) });
        return owner;
    }

    private static MemberInput Input(MemberIr m) => new()
    {
        Name = m.Name,
        ReturnType = TypeText(m.Type, "void"),
        IsStatic = m.IsStatic,
        Parameters = Parameters(m),
        Body = m.Body ?? ""
    };

    private static List<TextParameter> Parameters(MemberIr m) =>
        m.Parameters.Select(p =>
        {
            var type = TypeText(p.Type, "object");
            var refKind = "";
            var match = Regex.Match(type, @"^(ref|out|in)\s+(.+)$");
            if (match.Success) { refKind = match.Groups[1].Value; type = match.Groups[2].Value; }
            return new TextParameter { Name = p.Name, Type = type, RefKind = refKind, Default = p.DefaultValue };
        }).ToList();

    private static string TypeText(string? type, string fallback) => string.IsNullOrWhiteSpace(type) ? fallback : type.Trim();

    private static string Ident(string name, string fallback)
    {
        var clean = Regex.Replace(name ?? "", @"[^A-Za-z0-9_]", "_");
        return clean.Length == 0 || char.IsDigit(clean[0]) ? fallback : clean;
    }
}
