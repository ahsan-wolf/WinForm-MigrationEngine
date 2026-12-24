using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Migrator.Transpiler;

internal sealed partial class Translator
{
    private ISymbol? SymbolOf(SyntaxNode e)
    {
        var si = _model.GetSymbolInfo(e);
        return si.Symbol ?? si.CandidateSymbols.FirstOrDefault();
    }

    private ITypeSymbol? TypeOf(ExpressionSyntax e) => _model.GetTypeInfo(e).Type;

    // ---------- precedence ----------
    private static int BinPrec(SyntaxKind k) => k switch
    {
        SyntaxKind.CoalesceExpression => 3,
        SyntaxKind.LogicalOrExpression => 4,
        SyntaxKind.LogicalAndExpression => 5,
        SyntaxKind.BitwiseOrExpression => 6,
        SyntaxKind.ExclusiveOrExpression => 7,
        SyntaxKind.BitwiseAndExpression => 8,
        SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression => 9,
        SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression or SyntaxKind.LessThanOrEqualExpression or SyntaxKind.GreaterThanOrEqualExpression
            or SyntaxKind.IsExpression or SyntaxKind.AsExpression => 10,
        SyntaxKind.LeftShiftExpression or SyntaxKind.RightShiftExpression or SyntaxKind.UnsignedRightShiftExpression => 11,
        SyntaxKind.AddExpression or SyntaxKind.SubtractExpression => 12,
        _ => 13
    };

    private static int Prec(ExpressionSyntax e) => e switch
    {
        AssignmentExpressionSyntax or LambdaExpressionSyntax or AnonymousMethodExpressionSyntax or ThrowExpressionSyntax => 1,
        ConditionalExpressionSyntax => 2,
        IsPatternExpressionSyntax or SwitchExpressionSyntax => 3,
        BinaryExpressionSyntax b => BinPrec(b.Kind()),
        PrefixUnaryExpressionSyntax or AwaitExpressionSyntax => 15,
        PostfixUnaryExpressionSyntax => 17,
        _ => 20
    };

    private string Wrap(ExpressionSyntax e, int minPrec)
    {
        var s = Ex(e);
        return Prec(e) < minPrec ? "(" + s + ")" : s;
    }

    private string RecvText(ExpressionSyntax e) => e switch
    {
        ThisExpressionSyntax => _this,
        BaseExpressionSyntax => "super",
        _ => Wrap(e, 20)
    };

    // ---------- conversions around a value ----------
    private string CharCode(ExpressionSyntax e)
    {
        var cv = _model.GetConstantValue(e);
        if (cv.HasValue && cv.Value is char c) return ((int)c).ToString(CultureInfo.InvariantCulture);
        return Wrap(e, 20) + ".charCodeAt(0)";
    }

    private static bool IsCopySource(ExpressionSyntax e) => e is IdentifierNameSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax;

    /// <summary>An expression used as a value: char -> number where the target wants a number, structs copied on assignment.</summary>
    private string ExConv(ExpressionSyntax e)
    {
        var ti = _model.GetTypeInfo(e);
        if (ti.Type?.SpecialType == SpecialType.System_Char && IsNumeric(ti.ConvertedType)) return CharCode(e);
        if (IsUserStruct(ti.Type) && IsCopySource(e) && e is not ThisExpressionSyntax) return Wrap(e, 20) + ".Clone()";
        return Ex(e);
    }

    /// <summary>An operand of string concatenation or interpolation: C# text conventions for bool, enum and objects (True/False, names, "" for null).</summary>
    private string StrOf(ExpressionSyntax e)
    {
        var t = TypeOf(e);
        if (t is null) return Ex(e);
        if (t.SpecialType == SpecialType.System_String || t.SpecialType == SpecialType.System_Char || IsNumeric(t)) return Ex(e);
        if (t.TypeKind == TypeKind.Enum && t is INamedTypeSymbol en) return $"csEnumName({EnumRef(en)}, {Ex(e)})";
        return $"csStr({Ex(e)})";
    }

    private string EnumRef(INamedTypeSymbol en)
    {
        if (IsInSource(en)) return TypeName(en);
        if (_rules.Types.TryGetValue(TypeKey(en), out var mapped)) return mapped;
        Issue($"unmapped enum {TypeKey(en)}");
        return en.Name;
    }

    // ---------- the expression switch ----------
    internal string Ex(ExpressionSyntax e)
    {
        if (Host is not null && HostExpression(e) is { } hosted) return hosted;
        switch (e)
        {
            case LiteralExpressionSyntax l: return Literal(l);
            case IdentifierNameSyntax or GenericNameSyntax:
                if (_poisoned.Count > 0 && e is IdentifierNameSyntax poisonedName && _poisoned.Contains(poisonedName.Identifier.ValueText) && SymbolOf(poisonedName) is ILocalSymbol)
                    throw new Unsupported($"depends on '{poisonedName.Identifier.ValueText}', whose declaration was not translated");
                return Identifier((SimpleNameSyntax)e);
            case ThisExpressionSyntax: return _this;
            case BaseExpressionSyntax: return "super";
            case ParenthesizedExpressionSyntax p: return "(" + Ex(p.Expression) + ")";
            case MemberAccessExpressionSyntax m: return MemberAccess(m);
            case MemberBindingExpressionSyntax mb: return MemberCore(_nullTemps.Peek(), mb.Name, SymbolOf(mb) ?? SymbolOf(mb.Name), false, mb);
            case ConditionalAccessExpressionSyntax ca: return CondAccess(ca);
            case InvocationExpressionSyntax i: return Invocation(i);
            case ObjectCreationExpressionSyntax oc: return NewObject(oc, oc.ArgumentList, oc.Initializer);
            case ImplicitObjectCreationExpressionSyntax ioc: return NewObject(ioc, ioc.ArgumentList, ioc.Initializer);
            case AnonymousObjectCreationExpressionSyntax ao:
                return "{ " + string.Join(", ", ao.Initializers.Select(i => $"{i.NameEquals?.Name.Identifier.ValueText ?? InferredName(i.Expression)}: {ExConv(i.Expression)}")) + " }";
            case ArrayCreationExpressionSyntax ac: return NewArray(ac);
            case ImplicitArrayCreationExpressionSyntax ia: return "[" + string.Join(", ", ia.Initializer.Expressions.Select(ExConv)) + "]";
            case InitializerExpressionSyntax init when init.IsKind(SyntaxKind.ArrayInitializerExpression) || init.IsKind(SyntaxKind.ComplexElementInitializerExpression):
                return "[" + string.Join(", ", init.Expressions.Select(ExConv)) + "]";
            case ElementAccessExpressionSyntax ea: return ElementCore(RecvText(ea.Expression), TypeOf(ea.Expression), ea.ArgumentList);
            case ElementBindingExpressionSyntax eb: return ElementCore(_nullTemps.Peek(), null, eb.ArgumentList, true);
            case BinaryExpressionSyntax b: return Binary(b);
            case PrefixUnaryExpressionSyntax pu: return Prefix(pu);
            case PostfixUnaryExpressionSyntax po: return Postfix(po);
            case AssignmentExpressionSyntax a: return Assignment(a);
            case ConditionalExpressionSyntax c: return $"{Wrap(c.Condition, 3)} ? {Wrap(c.WhenTrue, 2)} : {Wrap(c.WhenFalse, 2)}";
            case CastExpressionSyntax cast: return Cast(cast);
            case InterpolatedStringExpressionSyntax s: return Interpolated(s);
            case SimpleLambdaExpressionSyntax sl: return Lambda(new[] { sl.Parameter.Identifier.ValueText }, sl.Body, sl.AsyncKeyword, sl);
            case ParenthesizedLambdaExpressionSyntax pl: return Lambda(pl.ParameterList.Parameters.Select(p => p.Identifier.ValueText), pl.Body, pl.AsyncKeyword, pl);
            case AnonymousMethodExpressionSyntax am:
                return Lambda(am.ParameterList?.Parameters.Select(p => p.Identifier.ValueText) ?? Enumerable.Empty<string>(), am.Body, am.AsyncKeyword, am);
            case TypeOfExpressionSyntax t: return TypeOfText(_model.GetTypeInfo(t.Type).Type);
            case DefaultExpressionSyntax d: return Default(_model.GetTypeInfo(d.Type).Type);
            case IsPatternExpressionSyntax ip: return IsPattern(ip);
            case SwitchExpressionSyntax sw: return SwitchExpr(sw);
            case WithExpressionSyntax w:
                return $"Object.assign(csClone({Ex(w.Expression)}), {{ {string.Join(", ", w.Initializer.Expressions.Select(x => x is AssignmentExpressionSyntax { Left: IdentifierNameSyntax n } a ? $"{n.Identifier.ValueText}: {ExConv(a.Right)}" : throw new Unsupported("with initializer")))} }})";
            case TupleExpressionSyntax tu: return "[" + string.Join(", ", tu.Arguments.Select(a => ExConv(a.Expression))) + "]";
            case AwaitExpressionSyntax aw: return "await " + Wrap(aw.Expression, 15);
            case CheckedExpressionSyntax ck: return Ex(ck.Expression);
            case ThrowExpressionSyntax th: return $"csThrow({Ex(th.Expression)})";
            case PredefinedTypeSyntax pt: return Ts(_model.GetTypeInfo(pt).Type);
            case QueryExpressionSyntax: throw new Unsupported("LINQ query syntax (use method syntax)");
            case RangeExpressionSyntax: throw new Unsupported("index / range operators");
            case RefExpressionSyntax: throw new Unsupported("ref expression");
            case DeclarationExpressionSyntax: throw new Unsupported("declaration expression outside an out argument or deconstruction");
            default: throw new Unsupported($"{e.Kind()} is not supported");
        }
    }

    private static string InferredName(ExpressionSyntax e) => e switch
    {
        IdentifierNameSyntax i => i.Identifier.ValueText,
        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
        _ => "item"
    };

    private string TypeOfText(ITypeSymbol? t) => t switch
    {
        INamedTypeSymbol n when IsInSource(n) => TypeName(n),
        { SpecialType: SpecialType.System_String } => "String",
        { SpecialType: SpecialType.System_Boolean } => "Boolean",
        { } when IsNumeric(t) => "Number",
        _ => Ts(t)
    };

    // ---------- literals ----------
    private string Literal(LiteralExpressionSyntax l)
    {
        switch (l.Kind())
        {
            case SyntaxKind.NullLiteralExpression: return "null";
            case SyntaxKind.TrueLiteralExpression: return "true";
            case SyntaxKind.FalseLiteralExpression: return "false";
            case SyntaxKind.StringLiteralExpression: return Quote((string)l.Token.Value!);
            case SyntaxKind.CharacterLiteralExpression: return Quote(((char)l.Token.Value!).ToString());
            case SyntaxKind.DefaultLiteralExpression: return Default(TypeOf(l));
            case SyntaxKind.NumericLiteralExpression:
            {
                var v = l.Token.Value;
                if (v is double or float or decimal)
                {
                    var text = l.Token.Text.Replace("_", "");
                    return Regex.Replace(text, "[fFdDmM]$", "");
                }
                if (v is long lv && Math.Abs(lv) > 9007199254740991L || v is ulong uv && uv > 9007199254740991UL) Issue("long literal above 2^53 loses precision");
                return Convert.ToString(v, CultureInfo.InvariantCulture) ?? "0";
            }
            default: throw new Unsupported($"literal {l.Kind()}");
        }
    }

    // ---------- names ----------
    private string Identifier(SimpleNameSyntax id)
    {
        var sym = SymbolOf(id);
        var name = id.Identifier.ValueText;
        switch (sym)
        {
            case ILocalSymbol: return Id(name);
            case IParameterSymbol p: return p.RefKind is RefKind.Ref or RefKind.Out ? Id(name) + ".value" : Id(name);
            case IRangeVariableSymbol: throw new Unsupported("query range variable");
            case IFieldSymbol f:
                if (f.ContainingType.TypeKind == TypeKind.Enum) return $"{EnumRef(f.ContainingType)}.{f.Name}";
                if (f.ContainingType.IsTupleType) return $"{_this}[{f.ContainingType.TupleElements.IndexOf(f)}]";
                if (IsInSource(f)) return f.IsStatic || f.IsConst ? $"{TypeName(f.ContainingType)}.{f.Name}" : $"{_this}.{f.Name}";
                return Bcl(f, f.IsStatic ? "" : _this, new List<string>(), false);
            case IPropertySymbol or IEventSymbol:
                if (IsInSource(sym)) return sym.IsStatic ? $"{TypeName(sym.ContainingType)}.{sym.Name}" : $"{_this}.{sym.Name}";
                return Bcl(sym, sym.IsStatic ? "" : _this, new List<string>(), false);
            case IMethodSymbol ms: return MethodGroup(ms, null, id);
            case INamedTypeSymbol t: return IsInSource(t) ? TypeName(t) : (_rules.Types.TryGetValue(TypeKey(t), out var mapped) ? mapped : t.Name);
            case ITypeParameterSymbol tp: return tp.Name;
            case null:
                if (name == "_") return "_";
                Unresolved(id);
                return $"{_this}.{name}";
            default: return name;
        }
    }

    /// <summary>A method used as a value (not called): a bound function so the delegate keeps its target.</summary>
    private string MethodGroup(IMethodSymbol ms, string? recv, SyntaxNode at)
    {
        if (ms.MethodKind == MethodKind.LocalFunction) return Id(ms.Name);
        if (!IsInSource(ms))
        {
            // a method of a mapped runtime class (list.Add, sb.Append) keeps its name: bind it to the receiver
            if (ms.ContainingType is { } ct && _rules.Types.TryGetValue(TypeKey(ct), out var runtimeType) && _rules.Member(TypeKey(ct), ms.Name, ms.Parameters.Length, false) is null)
                return ms.IsStatic ? $"{runtimeType}.{ms.Name}" : $"csBind({recv ?? _this}, {Quote(ms.Name)})";
            throw new Unsupported($"library method {ms.ContainingType?.Name}.{ms.Name} used as a delegate");
        }
        var name = MethodName(ms);
        if (ms.IsStatic) return $"{TypeName(ms.ContainingType)}.{name}";
        return $"csBind({recv ?? _this}, {Quote(name)})";
    }

    /// <summary>One TODO + report entry for the whole chain (`a.b.c(x)`) of which the unresolved name is the start.</summary>
    private void Unresolved(SyntaxNode n)
    {
        var top = n;
        while (top.Parent is MemberAccessExpressionSyntax ma && ma.Expression == top || top.Parent is InvocationExpressionSyntax inv && inv.Expression == top || top.Parent is ElementAccessExpressionSyntax ea && ea.Expression == top)
            top = top.Parent!;
        var text = Regex.Replace(top.ToString(), @"\s+", " ");
        if (text.Length > 70) text = text[..70] + "…";
        Issue($"unresolved: {text}");
        if (StrictUnresolved) throw new Unsupported($"{text} not resolvable from IR", wireToRealApi: true);
        Pending($"// TODO: wire to real API — {text} not resolvable from IR");
    }

    private string MemberAccess(MemberAccessExpressionSyntax m)
    {
        var sym = SymbolOf(m) ?? SymbolOf(m.Name);
        var recvSym = SymbolOf(m.Expression);
        var recvIsType = recvSym is INamedTypeSymbol or INamespaceSymbol;
        if (sym is INamedTypeSymbol nt) return IsInSource(nt) ? TypeName(nt) : (_rules.Types.TryGetValue(TypeKey(nt), out var mapped) ? mapped : nt.Name);
        if (sym is INamespaceSymbol) return m.ToString();
        var recv = recvIsType ? "" : RecvText(m.Expression);
        return MemberCore(recv, m.Name, sym, recvIsType, m);
    }

    private string MemberCore(string recv, SimpleNameSyntax name, ISymbol? sym, bool recvIsType, SyntaxNode at)
    {
        var text = name.Identifier.ValueText;
        switch (sym)
        {
            case null:
                Unresolved(at);
                return $"{(recvIsType ? at.ToString() : recv)}.{text}".Replace("..", ".");
            case IFieldSymbol f when f.ContainingType.TypeKind == TypeKind.Enum: return $"{EnumRef(f.ContainingType)}.{f.Name}";
            case IFieldSymbol { ContainingType.IsTupleType: true } tf:
                return $"{recv}[{tf.ContainingType.TupleElements.IndexOf(tf)}]";
            case IMethodSymbol ms: return MethodGroup(ms, recv, at);
        }
        if (IsInSource(sym))
            return sym.IsStatic || sym is IFieldSymbol { IsConst: true } ? $"{TypeName(sym.ContainingType)}.{sym.Name}" : $"{recv}.{sym.Name}";
        return Bcl(sym, recv, new List<string>(), false);
    }

    private string ElementCore(string recv, ITypeSymbol? recvType, BracketedArgumentListSyntax args, bool binding = false)
    {
        var idx = args.Arguments.Select(a => Ex(a.Expression)).ToList();
        if (recvType is IArrayTypeSymbol || (binding && false)) return recv + string.Concat(idx.Select(i => $"[{i}]"));
        if (recvType?.SpecialType == SpecialType.System_String) return $"{recv}[{idx[0]}]";
        return $"{recv}.get_Item({string.Join(", ", idx)})";
    }

    private string CondAccess(ConditionalAccessExpressionSyntax c)
    {
        var temp = "$n" + (++_counter);
        var recvType = TypeOf(c.Expression);
        var simple = c.Expression is IdentifierNameSyntax or ThisExpressionSyntax or MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax or ThisExpressionSyntax };
        var left = Wrap(c.Expression, 20);
        _nullTemps.Push(temp);
        string right;
        try { right = c.WhenNotNull is ElementBindingExpressionSyntax eb ? ElementCore(temp, recvType, eb.ArgumentList) : Ex(c.WhenNotNull); }
        finally { _nullTemps.Pop(); }
        var uses = Regex.Matches(right, Regex.Escape(temp) + @"(?!\d)").Count;
        if (uses == 1 && right.StartsWith(temp, StringComparison.Ordinal))
        {
            var rest = right[temp.Length..];
            if (rest.StartsWith('.')) return left + "?" + rest;
            if (rest.StartsWith('(') || rest.StartsWith('[')) return left + "?." + rest;
        }
        if (simple) return $"({left} == null ? null : {Regex.Replace(right, Regex.Escape(temp) + @"(?!\d)", left.Replace("$", "$$"))})";
        return $"(({temp}: any) => {temp} == null ? null : {right})({left})";
    }

    // ---------- operators ----------
    private string Binary(BinaryExpressionSyntax b)
    {
        var kind = b.Kind();
        if (kind == SyntaxKind.IsExpression) return TypeTestExpr(b.Left, _model.GetTypeInfo(b.Right).Type);
        if (kind == SyntaxKind.AsExpression) return AsExpr(b.Left, _model.GetTypeInfo(b.Right).Type);
        var l = b.Left;
        var r = b.Right;
        var lt = TypeOf(l);
        var rt = TypeOf(r);
        var sym = SymbolOf(b) as IMethodSymbol;
        if (sym is { MethodKind: MethodKind.UserDefinedOperator })
        {
            if (IsInSource(sym)) return $"{TypeName(sym.ContainingType)}.{sym.Name}({ExConv(l)}, {ExConv(r)})";
            var ck = TypeKey(sym.ContainingType);
            if (ck is "System.DateTime" or "System.DateTimeOffset")
            {
                if (kind == SyntaxKind.SubtractExpression) return rt is INamedTypeSymbol rn && TypeKey(rn) == "System.TimeSpan" ? $"csAddMs({Ex(l)}, -({Ex(r)}))" : $"csDateDiff({Ex(l)}, {Ex(r)})";
                if (kind == SyntaxKind.AddExpression) return $"csAddMs({Ex(l)}, {Ex(r)})";
                if (kind == SyntaxKind.EqualsExpression) return $"csEquals({Ex(l)}, {Ex(r)})";
                if (kind == SyntaxKind.NotEqualsExpression) return $"!csEquals({Ex(l)}, {Ex(r)})";
            }
            if (ck == "System.String" && kind is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression) { /* falls through to === below */ }
            else if (!(ck is "System.String" or "System.Decimal" or "System.TimeSpan" or "System.Guid" or "System.DateTime"))
                Issue($"operator {sym.Name} of {ck} is not mapped");
        }
        var prec = BinPrec(kind);
        string Left(string op, string right) => $"{Wrap(l, prec)} {op} {right}";

        switch (kind)
        {
            case SyntaxKind.AddExpression:
                if (TypeOf(b)?.SpecialType == SpecialType.System_String)
                    return $"{StrWrap(l, prec)} + {StrWrap(r, prec + 1)}";
                return $"{NumWrap(l, prec)} + {NumWrap(r, prec + 1)}";
            case SyntaxKind.SubtractExpression: return $"{NumWrap(l, prec)} - {NumWrap(r, prec + 1)}";
            case SyntaxKind.MultiplyExpression: return $"{NumWrap(l, prec)} * {NumWrap(r, prec + 1)}";
            case SyntaxKind.DivideExpression:
                if (IsIntegral(lt) && IsIntegral(rt)) return $"csIntDiv({NumWrap(l, 1)}, {NumWrap(r, 1)})";
                return $"{NumWrap(l, prec)} / {NumWrap(r, prec + 1)}";
            case SyntaxKind.ModuloExpression:
                if (IsIntegral(lt) && IsIntegral(rt)) return $"csIntMod({NumWrap(l, 1)}, {NumWrap(r, 1)})";
                return $"{NumWrap(l, prec)} % {NumWrap(r, prec + 1)}";
            case SyntaxKind.LessThanExpression: case SyntaxKind.GreaterThanExpression: case SyntaxKind.LessThanOrEqualExpression: case SyntaxKind.GreaterThanOrEqualExpression:
            {
                var op = b.OperatorToken.Text;
                var mixed = (lt?.SpecialType == SpecialType.System_Char) != (rt?.SpecialType == SpecialType.System_Char);
                return mixed ? $"{NumWrap(l, prec)} {op} {NumWrap(r, prec + 1)}" : $"{Wrap(l, prec)} {op} {Wrap(r, prec + 1)}";
            }
            case SyntaxKind.EqualsExpression: case SyntaxKind.NotEqualsExpression:
            {
                var neg = kind == SyntaxKind.NotEqualsExpression;
                var isNull = l.IsKind(SyntaxKind.NullLiteralExpression) || r.IsKind(SyntaxKind.NullLiteralExpression);
                if (isNull) return $"{Wrap(l, prec)} {(neg ? "!=" : "==")} {Wrap(r, prec + 1)}";
                if (IsUserStruct(lt) || Unwrap(lt)?.SpecialType == SpecialType.System_DateTime || lt?.SpecialType == SpecialType.System_Object && rt?.SpecialType == SpecialType.System_Object)
                    return (neg ? "!" : "") + $"csEquals({Ex(l)}, {Ex(r)})";
                var mixed = (lt?.SpecialType == SpecialType.System_Char) != (rt?.SpecialType == SpecialType.System_Char) && (IsNumeric(lt) || IsNumeric(rt));
                var a = mixed ? NumWrap(l, prec) : Wrap(l, prec);
                var c = mixed ? NumWrap(r, prec + 1) : Wrap(r, prec + 1);
                return $"{a} {(neg ? "!==" : "===")} {c}";
            }
            case SyntaxKind.LogicalAndExpression: return $"{Wrap(l, prec)} && {Wrap(r, prec + 1)}";
            case SyntaxKind.LogicalOrExpression: return $"{Wrap(l, prec)} || {Wrap(r, prec + 1)}";
            case SyntaxKind.CoalesceExpression: return $"{Wrap(l, prec + 1)} ?? {Wrap(r, prec)}";
            case SyntaxKind.BitwiseAndExpression: case SyntaxKind.BitwiseOrExpression: case SyntaxKind.ExclusiveOrExpression:
            {
                var op = b.OperatorToken.Text;
                if (Unwrap(lt)?.SpecialType == SpecialType.System_Boolean)
                    return kind == SyntaxKind.ExclusiveOrExpression ? $"({Ex(l)} !== {Ex(r)})" : $"!!({Wrap(l, prec)} {op} {Wrap(r, prec + 1)})";
                return Left(op, Wrap(r, prec + 1));
            }
            case SyntaxKind.LeftShiftExpression: case SyntaxKind.RightShiftExpression: case SyntaxKind.UnsignedRightShiftExpression:
                return Left(b.OperatorToken.Text, Wrap(r, prec + 1));
            default: throw new Unsupported($"operator {b.OperatorToken.Text}");
        }
    }

    private string NumWrap(ExpressionSyntax e, int prec) => TypeOf(e)?.SpecialType == SpecialType.System_Char ? CharCode(e) : Wrap(e, prec);

    private string StrWrap(ExpressionSyntax e, int prec)
    {
        var s = StrOf(e);
        return StrNeedsParens(e, s) && Prec(e) < prec ? "(" + s + ")" : s;
    }

    private static bool StrNeedsParens(ExpressionSyntax e, string s) => !s.StartsWith("csStr(", StringComparison.Ordinal) && !s.StartsWith("csEnumName(", StringComparison.Ordinal);

    private string Prefix(PrefixUnaryExpressionSyntax pu)
    {
        switch (pu.Kind())
        {
            case SyntaxKind.LogicalNotExpression: return "!" + Wrap(pu.Operand, 15);
            case SyntaxKind.UnaryMinusExpression: return "-" + Wrap(pu.Operand, 15);
            case SyntaxKind.UnaryPlusExpression: return "+" + Wrap(pu.Operand, 15);
            case SyntaxKind.BitwiseNotExpression: return "~" + Wrap(pu.Operand, 15);
            case SyntaxKind.PreIncrementExpression: return IncDec(pu.Operand, "++", true);
            case SyntaxKind.PreDecrementExpression: return IncDec(pu.Operand, "--", true);
            default: throw new Unsupported($"operator {pu.OperatorToken.Text}");
        }
    }

    private string Postfix(PostfixUnaryExpressionSyntax po)
    {
        switch (po.Kind())
        {
            case SyntaxKind.PostIncrementExpression: return IncDec(po.Operand, "++", false);
            case SyntaxKind.PostDecrementExpression: return IncDec(po.Operand, "--", false);
            case SyntaxKind.SuppressNullableWarningExpression: return Ex(po.Operand);
            default: throw new Unsupported($"operator {po.OperatorToken.Text}");
        }
    }

    private string IncDec(ExpressionSyntax operand, string op, bool prefix)
    {
        var t = TypeOf(operand);
        var sign = op == "++" ? "+" : "-";
        if (t?.SpecialType == SpecialType.System_Char)
        {
            if (!prefix) Issue("postfix ++/-- on a char yields the new value here");
            return $"({AssignText(operand, $"String.fromCharCode({CharCode(operand)} {sign} 1)")})";
        }
        if (operand is ElementAccessExpressionSyntax ea && TypeOf(ea.Expression) is not IArrayTypeSymbol)
        {
            if (!prefix) Issue("postfix ++/-- on an indexer yields the new value here");
            return $"({AssignText(operand, $"{Ex(operand)} {sign} 1")})";
        }
        return prefix ? op + Wrap(operand, 15) : Wrap(operand, 17) + op;
    }

    // ---------- assignment ----------
    private string AssignText(ExpressionSyntax left, string value)
    {
        if (left is ElementAccessExpressionSyntax ea && TypeOf(ea.Expression) is { } rt && rt is not IArrayTypeSymbol && rt.SpecialType != SpecialType.System_String)
            return $"{RecvText(ea.Expression)}.set_Item({string.Join(", ", ea.ArgumentList.Arguments.Select(a => Ex(a.Expression)))}, {value})";
        return $"{Ex(left)} = {value}";
    }

    private string Assignment(AssignmentExpressionSyntax a)
    {
        var kind = a.Kind();
        var left = a.Left;
        var lsym = SymbolOf(left);
        if (kind is SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression)
        {
            var add = kind == SyntaxKind.AddAssignmentExpression;
            if (lsym is IEventSymbol) return $"{Ex(left)}.{(add ? "add" : "remove")}({Ex(a.Right)})";
            if (TypeOf(left)?.TypeKind == TypeKind.Delegate)
                return AssignText(left, $"{(add ? "csCombine" : "csRemoveDelegate")}({Ex(left)}, {Ex(a.Right)})");
        }
        if (kind == SyntaxKind.SimpleAssignmentExpression) return AssignText(left, ExConv(a.Right));
        if (kind == SyntaxKind.CoalesceAssignmentExpression)
        {
            if (left is ElementAccessExpressionSyntax) throw new Unsupported("??= on an indexer");
            return $"{Ex(left)} ??= {ExConv(a.Right)}";
        }
        var lt = TypeOf(left);
        var rt = TypeOf(a.Right);
        var op = a.OperatorToken.Text[..^1];
        string value;
        switch (kind)
        {
            case SyntaxKind.DivideAssignmentExpression when IsIntegral(lt) && IsIntegral(rt):
                value = $"csIntDiv({Ex(left)}, {NumWrap(a.Right, 1)})"; break;
            case SyntaxKind.ModuloAssignmentExpression when IsIntegral(lt) && IsIntegral(rt):
                value = $"csIntMod({Ex(left)}, {NumWrap(a.Right, 1)})"; break;
            case SyntaxKind.AddAssignmentExpression when lt?.SpecialType == SpecialType.System_String:
                return left is ElementAccessExpressionSyntax ? AssignText(left, $"{Ex(left)} + {StrWrap(a.Right, 13)}") : $"{Ex(left)} += {StrOf(a.Right)}";
            case SyntaxKind.AndAssignmentExpression or SyntaxKind.OrAssignmentExpression or SyntaxKind.ExclusiveOrAssignmentExpression when Unwrap(lt)?.SpecialType == SpecialType.System_Boolean:
                value = op == "^" ? $"({Ex(left)} !== {Ex(a.Right)})" : $"!!({Ex(left)} {op} {Wrap(a.Right, 9)})"; break;
            default:
                if (left is ElementAccessExpressionSyntax) { value = $"{Ex(left)} {op} {NumWrap(a.Right, 13)}"; break; }
                return $"{Ex(left)} {a.OperatorToken.Text} {NumWrap(a.Right, 1)}";
        }
        return AssignText(left, value);
    }

    // ---------- casts ----------
    private string Cast(CastExpressionSyntax c)
    {
        var target = _model.GetTypeInfo(c.Type).Type;
        var source = TypeOf(c.Expression);
        var inner = c.Expression;
        var t = Unwrap(target);
        var s = Unwrap(source);
        if (t is null) return Ex(inner);
        if (IsNumeric(t))
        {
            if (s?.SpecialType == SpecialType.System_Char) return CharCode(inner);
            if (IsIntegral(t) && IsFloating(s)) return $"Math.trunc({Ex(inner)})";
            if (s?.SpecialType == SpecialType.System_Object || s is null) return $"({Ex(inner)} as number)";
            return Wrap(inner, 15);
        }
        if (t.SpecialType == SpecialType.System_Char)
        {
            if (IsNumeric(s)) return $"String.fromCharCode({Ex(inner)})";
            return Wrap(inner, 15);
        }
        if (t.TypeKind == TypeKind.Enum) return s?.SpecialType == SpecialType.System_Object ? $"({Ex(inner)} as number)" : Wrap(inner, 15);
        if (t.SpecialType == SpecialType.System_Object || t.TypeKind == TypeKind.TypeParameter) return Wrap(inner, 15);
        if (s is not null && SymbolEqualityComparer.Default.Equals(s, t)) return Wrap(inner, 15);
        return $"({Ex(inner)} as {Ts(target)})";
    }

    // ---------- strings ----------
    private string Interpolated(InterpolatedStringExpressionSyntax s)
    {
        var sb = new StringBuilder("`");
        foreach (var part in s.Contents)
        {
            switch (part)
            {
                case InterpolatedStringTextSyntax t:
                    sb.Append(t.TextToken.ValueText.Replace("\\", "\\\\").Replace("`", "\\`").Replace("${", "\\${").Replace("\r", "\\r").Replace("\n", "\\n"));
                    break;
                case InterpolationSyntax i:
                {
                    var fmt = i.FormatClause?.FormatStringToken.ValueText;
                    var align = i.AlignmentClause is not null ? Ex(i.AlignmentClause.Value) : null;
                    if (fmt is null && align is null) sb.Append("${").Append(StrOf(i.Expression)).Append('}');
                    else sb.Append("${csFormatValue(").Append(Ex(i.Expression)).Append(", ").Append(fmt is null ? "undefined" : Quote(fmt)).Append(align is null ? "" : ", " + align).Append(")}");
                    break;
                }
            }
        }
        return sb.Append('`').ToString();
    }

    // ---------- lambdas ----------
    private string Lambda(IEnumerable<string> names, CSharpSyntaxNode body, SyntaxToken asyncKw, ExpressionSyntax self)
    {
        var sym = _model.GetSymbolInfo(self).Symbol as IMethodSymbol;
        var ps = names.Select((n, i) =>
        {
            var type = sym is not null && i < sym.Parameters.Length && sym.Parameters[i].Type is not IErrorTypeSymbol ? sym.Parameters[i].Type : null;
            return type is null ? Id(n) : $"{Id(n)}: {Ts(type)}";
        }).ToList();
        var isAsync = !asyncKw.IsKind(SyntaxKind.None);
        var head = $"{(isAsync ? "async " : "")}({string.Join(", ", ps)}) =>";
        if (body is ExpressionSyntax ex)
        {
            var text = sym is { ReturnType.SpecialType: SpecialType.System_Void } ? Ex(ex) : ExConv(ex);
            return text.StartsWith('{') ? $"{head} ({text})" : $"{head} {text}";
        }
        var lines = BlockInner((BlockSyntax)body);
        return $"{head} {{\n{string.Join("\n", Indent(lines))}\n}}".Replace("\n", "\n");
    }

    // ---------- creation ----------
    private string NewArray(ArrayCreationExpressionSyntax ac)
    {
        var at = (IArrayTypeSymbol?)_model.GetTypeInfo(ac).Type;
        if (ac.Initializer is not null) return "[" + string.Join(", ", ac.Initializer.Expressions.Select(ExConv)) + "]";
        var elem = at?.ElementType;
        var spec = ac.Type.RankSpecifiers[0];
        var sizes = spec.Sizes.Select(x => x is OmittedArraySizeExpressionSyntax ? null : Ex(x)).ToList();
        string def;
        var dims = ac.Type.RankSpecifiers.Count > 1 ? 1 : sizes.Count;
        // jagged `new int[n][]`: the outer array of nulls; rectangular `new int[a, b]`: nested arrays of the element default
        if (ac.Type.RankSpecifiers.Count > 1) def = "null";
        else def = Default(elem);
        if (dims > 1) return $"csNewArrayND([{string.Join(", ", sizes)}], {def})";
        var size = sizes[0] ?? "0";
        return IsFresh(def) ? $"csNewArrayWith({size}, () => {def})" : $"csNewArray({size}, {def})";
    }

    private static bool IsFresh(string def) => def.StartsWith("new ", StringComparison.Ordinal);

    private string NewObject(ExpressionSyntax e, ArgumentListSyntax? argList, InitializerExpressionSyntax? init)
    {
        var type = TypeOf(e) as INamedTypeSymbol;
        if (type is null) throw new Unsupported("object creation of an unknown type");
        var ctor = SymbolOf(e) as IMethodSymbol;
        var args = Args(argList?.Arguments ?? default, ctor);
        string core;
        if (type.TypeKind == TypeKind.Delegate)
        {
            if (args.Count != 1) throw new Unsupported("delegate creation");
            core = args[0];
        }
        else if (IsInSource(type))
        {
            var f = ctor is not null ? FactoryName(ctor) : null;
            core = f is null ? $"new {Ts(type)}({string.Join(", ", args)})" : $"{TypeName(type)}.{f}({string.Join(", ", args)})";
        }
        else
        {
            var key = TypeKey(type);
            var template = _rules.Member(key, ".ctor", args.Count, false);
            if (template is not null) core = Apply(template, "", args);
            else if (type is IErrorTypeSymbol || !_rules.Types.ContainsKey(key))
            {
                Issue($"unmapped {key} constructor");
                if (StrictUnresolved) throw new Unsupported($"call to {key}..ctor not resolvable from IR", wireToRealApi: true);
                Pending($"// TODO: wire to real API — call to {key}..ctor not resolvable from IR");
                core = $"new {type.Name}({string.Join(", ", args)})";
            }
            else core = $"new {Ts(type)}({string.Join(", ", args)})";
        }
        if (init is null) return core;
        if (init.IsKind(SyntaxKind.ObjectInitializerExpression))
        {
            var props = init.Expressions.Select(x =>
            {
                if (x is AssignmentExpressionSyntax { Left: IdentifierNameSyntax n } asg && asg.Right is not InitializerExpressionSyntax) return $"{n.Identifier.ValueText}: {ExConv(asg.Right)}";
                throw new Unsupported("nested or indexer object initializer");
            });
            return $"Object.assign({core}, {{ {string.Join(", ", props)} }})";
        }
        var isDict = !IsInSource(type) && _rules.Types.TryGetValue(TypeKey(type), out var mapped) && mapped == "CsDictionary";
        var items = init.Expressions.Select(x => x switch
        {
            InitializerExpressionSyntax pair => "[" + string.Join(", ", pair.Expressions.Select(ExConv)) + "]",
            AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax ie } asg => $"[{Ex(ie.ArgumentList.Arguments[0].Expression)}, {ExConv(asg.Right)}]",
            _ => ExConv(x)
        });
        return isDict ? $"csFillDict({core}, [{string.Join(", ", items)}])" : $"csFill({core}, [{string.Join(", ", items)}])";
    }
}
