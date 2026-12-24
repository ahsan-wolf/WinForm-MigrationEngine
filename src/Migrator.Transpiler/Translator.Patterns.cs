using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Migrator.Transpiler;

internal sealed partial class Translator
{
    private static bool IsSimpleSubject(ExpressionSyntax e) =>
        e is IdentifierNameSyntax or ThisExpressionSyntax || e is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax or ThisExpressionSyntax };

    /// <summary>A runtime type test: `x is T`.</summary>
    private string TypeTest(string subj, ITypeSymbol? t)
    {
        t = Unwrap(t);
        switch (t)
        {
            case null: return $"{subj} != null";
            case IArrayTypeSymbol: return $"Array.isArray({subj})";
            case ITypeParameterSymbol: Issue("type test against a type parameter is only a null check"); return $"{subj} != null";
        }
        switch (t.SpecialType)
        {
            case SpecialType.System_Object: return $"{subj} != null";
            case SpecialType.System_String: case SpecialType.System_Char: return $"typeof {subj} === \"string\"";
            case SpecialType.System_Boolean: return $"typeof {subj} === \"boolean\"";
            case SpecialType.System_DateTime: return $"{subj} instanceof Date";
        }
        if (IsIntegral(t) && t.SpecialType != SpecialType.System_Char) return $"(typeof {subj} === \"number\" && Number.isInteger({subj}))";   // int vs double cannot be told apart at run time: a whole number counts as int
        if (IsNumeric(t) || t.TypeKind == TypeKind.Enum) return $"typeof {subj} === \"number\"";
        if (t is not INamedTypeSymbol n) return $"{subj} != null";
        if (n.TypeKind == TypeKind.Delegate) return $"typeof {subj} === \"function\"";
        if (IsInSource(n))
            return n.TypeKind == TypeKind.Interface ? $"csImplements({subj}, {Quote(FlatName(n))})" : $"{subj} instanceof {TypeName(n)}";
        var key = TypeKey(n);
        if (_rules.Implementable.Contains(key))
        {
            var m = n.Name switch { "IDisposable" => "Dispose", "IComparable" => "CompareTo", "IEquatable" => "Equals", _ => n.Name[1..] };
            return $"({subj} != null && typeof ({subj} as any).{m} === \"function\")";
        }
        if (_rules.Types.TryGetValue(key, out var mapped)) return $"{subj} instanceof {mapped}";
        if (key is "System.Guid" or "System.TimeSpan") return $"typeof {subj} === \"{(key == "System.Guid" ? "string" : "number")}\"";
        Issue($"type test against unmapped {key}");
        return $"{subj} != null";
    }

    private string TypeTestExpr(ExpressionSyntax subject, ITypeSymbol? t)
    {
        if (IsSimpleSubject(subject)) return TypeTest(Wrap(subject, 20), t);
        var tmp = "$p" + (++_counter);
        return $"(({tmp}: unknown) => {TypeTest(tmp, t)})({Ex(subject)})";
    }

    private string AsExpr(ExpressionSyntax subject, ITypeSymbol? t)
    {
        var s = Ex(subject);
        var typeText = Ts(t);
        if (IsSimpleSubject(subject)) return $"({TypeTest(Wrap(subject, 20), t)} ? ({s} as {typeText}) : null)";
        var tmp = "$p" + (++_counter);
        return $"(({tmp}: unknown) => {TypeTest(tmp, t)} ? ({tmp} as {typeText}) : null)({s})";
    }

    // ---------- patterns ----------
    private string Bind(VariableDesignationSyntax? d, string subj, ITypeSymbol? t)
    {
        if (d is not SingleVariableDesignationSyntax sv) return "";
        var name = Id(sv.Identifier.ValueText);
        var type = _model.GetDeclaredSymbol(sv) is ILocalSymbol ls ? ls.Type : t;
        Hoist($"let {name}: {Ts(type)};");
        return $" && (({name} = {subj} as {Ts(type)}), true)";
    }

    /// <summary>The test for `subj` against a pattern as a boolean expression; bindings are hoisted variables assigned as a side effect of the test.</summary>
    internal string PatternTest(PatternSyntax p, string subj, ITypeSymbol? type)
    {
        switch (p)
        {
            case ParenthesizedPatternSyntax pp: return "(" + PatternTest(pp.Pattern, subj, type) + ")";
            case DiscardPatternSyntax: return "true";
            case ConstantPatternSyntax cp:
                if (cp.Expression.IsKind(SyntaxKind.NullLiteralExpression)) return $"{subj} == null";
                return $"{subj} === {Ex(cp.Expression)}";
            case RelationalPatternSyntax rp:
                return $"{subj} {rp.OperatorToken.Text} {Ex(rp.Expression)}";
            case UnaryPatternSyntax up when up.IsKind(SyntaxKind.NotPattern):
                return "!(" + PatternTest(up.Pattern, subj, type) + ")";
            case BinaryPatternSyntax bp:
                return $"({PatternTest(bp.Left, subj, type)}) {(bp.IsKind(SyntaxKind.AndPattern) ? "&&" : "||")} ({PatternTest(bp.Right, subj, type)})";
            case TypePatternSyntax tp:
                return TypeTest(subj, _model.GetTypeInfo(tp.Type).Type);
            case DeclarationPatternSyntax dp:
            {
                var t = _model.GetTypeInfo(dp.Type).Type;
                return TypeTest(subj, t) + Bind(dp.Designation, subj, t);
            }
            case VarPatternSyntax vp:
            {
                if (vp.Designation is ParenthesizedVariableDesignationSyntax) throw new Unsupported("var pattern with deconstruction");
                if (vp.Designation is SingleVariableDesignationSyntax sv)
                {
                    var name = Id(sv.Identifier.ValueText);
                    var lt = (_model.GetDeclaredSymbol(sv) as ILocalSymbol)?.Type ?? type;
                    Hoist($"let {name}: {Ts(lt)};");
                    return $"(({name} = {subj}), true)";
                }
                return "true";
            }
            case RecursivePatternSyntax rp:
            {
                var t = rp.Type is not null ? _model.GetTypeInfo(rp.Type).Type : type;
                var parts = new List<string>();
                parts.Add(rp.Type is not null ? TypeTest(subj, t) : $"{subj} != null");
                if (rp.PositionalPatternClause is { } pc)
                {
                    var i = 0;
                    foreach (var sub in pc.Subpatterns)
                    {
                        parts.Add(PatternTest(sub.Pattern, $"{subj}[{i}]", null));
                        i++;
                    }
                }
                if (rp.PropertyPatternClause is { } cl)
                    foreach (var sub in cl.Subpatterns)
                    {
                        var name = sub.NameColon?.Name.Identifier.ValueText ?? throw new Unsupported("extended property pattern");
                        var prop = t?.GetMembers(name).FirstOrDefault();
                        var pt = prop switch { IPropertySymbol ps => ps.Type, IFieldSymbol fs => fs.Type, _ => null };
                        parts.Add(PatternTest(sub.Pattern, $"({subj} as any).{name}", pt));
                    }
                var test = string.Join(" && ", parts.Select(x => x.Contains("||") && !x.StartsWith('(') ? "(" + x + ")" : x));
                return test + Bind(rp.Designation, subj, t);
            }
            case ListPatternSyntax or SlicePatternSyntax: throw new Unsupported("list pattern");
            default: throw new Unsupported($"pattern {p.Kind()}");
        }
    }

    private string IsPattern(IsPatternExpressionSyntax ip)
    {
        var type = TypeOf(ip.Expression);
        if (IsSimpleSubject(ip.Expression)) return PatternTest(ip.Pattern, Wrap(ip.Expression, 20), type);
        var tmp = "$p" + (++_counter);
        return $"(({tmp}: any) => {PatternTest(ip.Pattern, tmp, type)})({Ex(ip.Expression)})";
    }

    // ---------- switch expression ----------
    private string SwitchExpr(SwitchExpressionSyntax sw)
    {
        var n = ++_counter;
        var subj = "$s" + n;
        var type = TypeOf(sw.GoverningExpression);
        var sb = new System.Text.StringBuilder();
        sb.Append($"(({subj}: any) => {{ ");
        foreach (var arm in sw.Arms)
        {
            var test = PatternTest(arm.Pattern, subj, type);
            if (arm.WhenClause is not null) test = $"({test}) && ({Ex(arm.WhenClause.Condition)})";
            if (test == "true") { sb.Append($"return {ExConv(arm.Expression)}; "); goto done; }
            sb.Append($"if ({test}) return {ExConv(arm.Expression)}; ");
        }
        sb.Append("throw new InvalidOperationException(\"no switch arm matched\"); ");
        done:
        sb.Append($"}})({Ex(sw.GoverningExpression)})");
        return sb.ToString();
    }
}
