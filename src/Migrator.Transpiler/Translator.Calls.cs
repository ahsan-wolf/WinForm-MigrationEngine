using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Migrator.Transpiler;

internal sealed partial class Translator
{
    // ---------- arguments ----------
    /// <summary>Arguments in parameter order: named arguments reordered, `params` extras packed (source methods), ref/out passed as Ref boxes.</summary>
    internal List<string> Args(SeparatedSyntaxList<ArgumentSyntax> args, IMethodSymbol? ms)
    {
        var list = args.ToList();
        var ps = ms?.Parameters ?? default;
        var inSource = ms is not null && IsInSource(ms.OriginalDefinition);

        if (ms is null || ps.IsDefaultOrEmpty && list.Count > 0)
            return list.Select(a => ArgText(a, null)).ToList();

        // named arguments: place by parameter position, fill gaps with undefined; `params` extras stay separate arguments (rest parameter)
        var hasParams = inSource && ps.Length > 0 && ps[^1].IsParams;
        var arrayPassed = hasParams && IsParamsArrayPassed(list, ps);
        var slots = new string?[Math.Max(ps.Length, list.Count)];
        var tail = new List<string>();
        var position = 0;
        var anyNamed = list.Any(a => a.NameColon is not null);
        foreach (var a in list)
        {
            int idx;
            if (a.NameColon is { } nc)
            {
                idx = ps.ToList().FindIndex(p => p.Name == nc.Name.Identifier.ValueText);
                if (idx < 0) idx = position;
            }
            else idx = position;
            position = idx + 1;
            var p = idx < ps.Length ? ps[idx] : (ps.Length > 0 ? ps[^1] : null);
            if (hasParams && idx >= ps.Length - 1)
            {
                var text = ArgText(a, null);
                tail.Add(arrayPassed ? "..." + text : text);
            }
            else slots[idx] = ArgText(a, p);
        }

        var result = new List<string>();
        var fixedCount = hasParams ? ps.Length - 1 : (anyNamed ? ps.Length : Math.Min(slots.Length, list.Count));
        for (var i = 0; i < fixedCount && i < slots.Length; i++) result.Add(slots[i] ?? "undefined");
        result.AddRange(tail);
        // trailing undefined are redundant
        while (result.Count > 0 && result[^1] == "undefined") result.RemoveAt(result.Count - 1);
        return result;
    }

    private bool IsParamsArrayPassed(List<ArgumentSyntax> list, System.Collections.Immutable.ImmutableArray<IParameterSymbol> ps)
    {
        if (list.Count != ps.Length) return false;
        var t = TypeOf(list[^1].Expression);
        return t is IArrayTypeSymbol || t is null && false || list[^1].Expression.IsKind(SyntaxKind.NullLiteralExpression);
    }

    private string ArgText(ArgumentSyntax a, IParameterSymbol? p)
    {
        var e = a.Expression;
        if (a.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) || a.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) || p is { RefKind: RefKind.Ref or RefKind.Out })
        {
            if (a.RefKindKeyword.IsKind(SyntaxKind.None) && p is { RefKind: RefKind.Ref or RefKind.Out } && !(p.RefKind == RefKind.Out)) { /* `in`-style call without keyword */ }
            if (e is DeclarationExpressionSyntax de)
            {
                if (de.Designation is DiscardDesignationSyntax) return "csRefDiscard()";
                if (de.Designation is SingleVariableDesignationSyntax sv)
                {
                    var type = _model.GetTypeInfo(de).Type;
                    var name = Id(sv.Identifier.ValueText);
                    Hoist($"let {name}: {Ts(type)};");
                    return $"csRef(() => {name}, ($v) => {{ {name} = $v; }})";
                }
                throw new Unsupported("out argument designation");
            }
            if (e is IdentifierNameSyntax { Identifier.ValueText: "_" } && SymbolOf(e) is null or IDiscardSymbol) return "csRefDiscard()";
            if (e is IdentifierNameSyntax id && SymbolOf(id) is IParameterSymbol { RefKind: RefKind.Ref or RefKind.Out } pp) return Id(pp.Name);
            if (a.RefKindKeyword.IsKind(SyntaxKind.None)) return ExConv(e);
            return $"csRef(() => {Ex(e)}, ($v) => {{ {AssignText(e, "$v")}; }})";
        }
        return ExConv(e);
    }

    // ---------- templates ----------
    private static readonly Regex Slot = new(@"\{(?:(\d+)|(,\*)|(\*))\}", RegexOptions.Compiled);

    /// <summary>One pass over the template, so braces inside the argument text (format strings) are never read as slots.</summary>
    private static string Apply(string template, string recv, List<string> args) =>
        Slot.Replace(template, m =>
        {
            if (m.Groups[2].Success) return string.Concat(args.Select(a => ", " + a));
            if (m.Groups[3].Success) return string.Join(", ", args);
            var n = int.Parse(m.Groups[1].Value);
            if (n == 0) return recv;
            return n - 1 < args.Count ? args[n - 1] : "undefined";
        });

    /// <summary>A library member (method, property, field, event, constructor) through the rules; unmapped members are kept as `recv.Name(args)` with a TODO.</summary>
    private string Bcl(ISymbol sym, string recv, List<string> args, bool lastEnum)
    {
        var type = sym.ContainingType;
        var key = TypeKey(type);
        var isCtor = sym is IMethodSymbol { MethodKind: MethodKind.Constructor };
        var name = isCtor ? ".ctor" : sym.Name;
        var isCall = sym is IMethodSymbol;
        var template = _rules.Member(key, name, args.Count, lastEnum);
        // members every object has (ToString, Equals, GetHashCode, GetType) may be redeclared on a library type: the object rule still applies
        if (template is null && !sym.IsStatic && name is "ToString" or "Equals" or "GetHashCode" or "GetType" && !(_rules.Types.ContainsKey(key) && key is "System.Text.StringBuilder"))
            template = _rules.Member("System.Object", name, args.Count, lastEnum);
        if (template is not null) return Apply(template, recv, args);

        var mapped = _rules.Types.TryGetValue(key, out var m) ? m : null;
        var typeText = mapped ?? type.Name;
        var head = sym.IsStatic ? typeText : recv;
        if (mapped is null && !(type.TypeKind == TypeKind.Enum))
        {
            Issue($"unmapped {key}.{name}");
            if (StrictUnresolved) throw new Unsupported($"call to {key}.{name} not resolvable from IR", wireToRealApi: true);
            Pending($"// TODO: wire to real API — call to {key}.{name} not resolvable from IR");
        }
        if (isCtor) return $"new {typeText}({string.Join(", ", args)})";
        return isCall ? $"{head}.{sym.Name}({string.Join(", ", args)})" : $"{head}.{sym.Name}";
    }

    // ---------- invocations ----------
    private ExpressionSyntax? CondReceiver(SyntaxNode n)
    {
        for (var p = n.Parent; p is not null; p = p.Parent)
            if (p is ConditionalAccessExpressionSyntax ca && ca.WhenNotNull.Span.Contains(n.Span)) return ca.Expression;
        return null;
    }

    private string Invocation(InvocationExpressionSyntax inv)
    {
        if (inv.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" } && _model.GetConstantValue(inv) is { HasValue: true, Value: string nm})
            return Quote(nm);

        var sym = SymbolOf(inv) as IMethodSymbol;
        var argSyntax = inv.ArgumentList.Arguments;

        if (sym is null)
        {
            var args0 = Args(argSyntax, null);
            if (TypeOf(inv.Expression)?.TypeKind == TypeKind.Delegate) return $"{Wrap(inv.Expression, 20)}({string.Join(", ", args0)})";
            Unresolved(inv);
            return $"{Wrap(inv.Expression, 20)}({string.Join(", ", args0)})";
        }

        var args = Args(argSyntax, sym);
        var orig = (sym.ReducedFrom ?? sym).OriginalDefinition;

        if (sym.MethodKind == MethodKind.LocalFunction) return $"{Id(sym.Name)}({string.Join(", ", args)})";

        if (sym.MethodKind == MethodKind.DelegateInvoke)
        {
            ExpressionSyntax recvExpr;
            string recvText;
            switch (inv.Expression)
            {
                case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Invoke" } m: recvExpr = m.Expression; recvText = RecvText(m.Expression); break;
                case MemberBindingExpressionSyntax { Name.Identifier.ValueText: "Invoke" } : recvExpr = CondReceiver(inv)!; recvText = _nullTemps.Peek(); break;
                default: recvExpr = inv.Expression; recvText = Wrap(inv.Expression, 20); break;
            }
            var isEvent = recvExpr is not null && SymbolOf(recvExpr) is IEventSymbol;
            return isEvent ? $"{recvText}.Invoke({string.Join(", ", args)})" : $"{recvText}({string.Join(", ", args)})";
        }

        ExpressionSyntax? recvSyntax = inv.Expression is MemberAccessExpressionSyntax ma ? ma.Expression : null;
        var viaBinding = inv.Expression is MemberBindingExpressionSyntax;
        var isExt = sym.ReducedFrom is not null;
        var recvIsType = recvSyntax is not null && SymbolOf(recvSyntax) is INamedTypeSymbol or INamespaceSymbol;
        string recv;
        if (viaBinding) recv = _nullTemps.Peek();
        else if (recvSyntax is not null && !recvIsType) recv = RecvText(recvSyntax);
        else recv = orig.IsStatic ? "" : _this;

        // enum.ToString()
        if (sym.Name == "ToString" && args.Count == 0 && !viaBinding && recvSyntax is not null && TypeOf(recvSyntax) is { TypeKind: TypeKind.Enum } et && et is INamedTypeSymbol en)
            return $"csEnumName({EnumRef(en)}, {Ex(recvSyntax)})";

        var lastEnum = argSyntax.Count > 0 && TypeOf(argSyntax[^1].Expression)?.TypeKind == TypeKind.Enum;

        if (IsInSource(orig))
        {
            var name = MethodName(orig);
            if (isExt || orig.IsStatic)
            {
                var a = isExt ? new List<string> { recv }.Concat(args).ToList() : args;
                return $"{TypeName(orig.ContainingType)}.{name}({string.Join(", ", a)})";
            }
            return $"{recv}.{name}({string.Join(", ", args)})";
        }

        var key = TypeKey(orig.ContainingType);
        if (key is "System.Linq.Enumerable" or "System.Linq.Queryable" && isExt)
        {
            var t = _rules.Member("System.Linq.Enumerable", orig.Name, args.Count, lastEnum);
            if (t is not null) return Apply(t, recv, args);
            var n = _rules.EnumerableRenames.TryGetValue(orig.Name, out var r) ? r : orig.Name;
            return $"csAsList({recv}).{n}({string.Join(", ", args)})";
        }
        if (key == "System.Linq.Enumerable")
        {
            var t = _rules.Member(key, orig.Name, args.Count, lastEnum);
            if (t is not null) return Apply(t, recv, args);
        }
        return Bcl(orig, isExt ? recv : recv, args, lastEnum);
    }
}
