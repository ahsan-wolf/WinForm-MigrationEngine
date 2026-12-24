using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Migrator.Transpiler;

internal sealed partial class Translator
{
    private static List<string> Braced(List<string> inner)
    {
        var l = new List<string> { "{" };
        l.AddRange(Indent(inner));
        l.Add("}");
        return l;
    }

    private List<string> BlockInner(BlockSyntax b) => NotEmpty(StatementList(b.Statements, 0));

    private List<string> BodyLines(StatementSyntax s) => s is BlockSyntax b ? BlockInner(b) : NotEmpty(Stmt(s));

    /// <summary>A block with no code keeps a comment (an empty `{ }` is rejected by common lint rules).</summary>
    private static List<string> NotEmpty(List<string> lines) => lines.Count == 0 ? new List<string> { "// (empty in the original)" } : lines;

    /// <summary>A statement sequence; `using var x = …;` wraps the rest of the block in try/finally.</summary>
    private List<string> StatementList(SyntaxList<StatementSyntax> list, int from)
    {
        var lines = new List<string>();
        for (var i = from; i < list.Count; i++)
        {
            if (list[i] is LocalDeclarationStatementSyntax ld && !ld.UsingKeyword.IsKind(SyntaxKind.None))
            {
                lines.AddRange(Stmt(ld));
                var names = ld.Declaration.Variables.Select(v => Id(v.Identifier.ValueText)).ToList();
                lines.Add("try {");
                lines.AddRange(Indent(StatementList(list, i + 1)));
                lines.Add("} finally {");
                foreach (var n in names.AsEnumerable().Reverse()) lines.Add($"  {n}?.Dispose();");
                lines.Add("}");
                return lines;
            }
            lines.AddRange(Stmt(list[i]));
        }
        return lines;
    }

    private List<string> Fail(SyntaxNode s, string reason, bool wireToRealApi = false)
    {
        var line = s.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        Issue($"line {line}: {reason}");
        var lines = CommentOut(s, reason);
        if (wireToRealApi) lines[0] = $"// TODO: wire to real API — {reason}";
        return lines;
    }

    /// <summary>One statement. Expression-level helpers (out variables, pattern variables, TODO notes) are collected while it is lowered and placed in front of it.</summary>
    private List<string> Stmt(StatementSyntax s)
    {
        var savedHoist = _hoisted;
        var savedPending = _pending;
        _hoisted = new List<string>();
        _pending = new List<string>();
        List<string> lines;
        try { lines = (Host is not null ? HostStatement(s) : null) ?? StmtCore(s); }
        catch (Unsupported u) { lines = Fail(s, u.Message, u.WireToRealApi); _hoisted.Clear(); Poison(s); }
        catch (Dropped d) when (s is ExpressionStatementSyntax)
        {
            lines = new List<string> { $"// dropped (no browser equivalent: {d.Message}): {System.Text.RegularExpressions.Regex.Replace(s.ToString(), @"\s+", " ").Trim()}" };
            _hoisted.Clear();
        }
        catch (Dropped d) { lines = Fail(s, d.Message); _hoisted.Clear(); }
        var result = new List<string>(_pending);
        if (_hoisted.Count > 0)
        {
            if (s is ExpressionStatementSyntax or LocalDeclarationStatementSyntax) { result.AddRange(_hoisted); result.AddRange(lines); }
            else result.AddRange(Braced(_hoisted.Concat(lines).ToList()));
        }
        else result.AddRange(lines);
        _hoisted = savedHoist;
        _pending = savedPending;
        return result;
    }

    private void Poison(StatementSyntax s)
    {
        var declaration = s switch { LocalDeclarationStatementSyntax ld => ld.Declaration, UsingStatementSyntax { Declaration: { } d } => d, _ => null };
        if (declaration is null) return;
        foreach (var v in declaration.Variables) _poisoned.Add(v.Identifier.ValueText);
    }

    private List<string> StmtCore(StatementSyntax s)
    {
        switch (s)
        {
            case BlockSyntax b: return Braced(BlockInner(b));
            case LocalDeclarationStatementSyntax ld: return LocalDecl(ld);
            case ExpressionStatementSyntax es: return ExprStmt(es);
            case IfStatementSyntax i: return If(i);
            case WhileStatementSyntax w: return Loop($"while ({Ex(w.Condition)})", w.Statement);
            case DoStatementSyntax d:
            {
                var l = new List<string> { "do {" };
                l.AddRange(Indent(BodyLines(d.Statement)));
                l.Add($"}} while ({Ex(d.Condition)});");
                return l;
            }
            case ForStatementSyntax f: return For(f);
            case ForEachStatementSyntax fe: return Loop($"for (const {Id(fe.Identifier.ValueText)} of {Ex(fe.Expression)})", fe.Statement);
            case ForEachVariableStatementSyntax fv: return Loop($"for (const {DeconstructionTarget(fv.Variable)} of {Ex(fv.Expression)})", fv.Statement);
            case SwitchStatementSyntax sw: return Switch(sw);
            case ReturnStatementSyntax r: return Return(r);
            case BreakStatementSyntax b: return new List<string> { BreakText(b) };
            case ContinueStatementSyntax: return new List<string> { "continue;" };
            case ThrowStatementSyntax t:
                if (t.Expression is null) return new List<string> { _catchVars.Count > 0 ? $"throw {_catchVars.Peek()};" : "throw new InvalidOperationException(\"rethrow outside a catch block\");" };
                return new List<string> { $"throw {Ex(t.Expression)};" };
            case TryStatementSyntax tr: return Try(tr);
            case UsingStatementSyntax u: return Using(u);
            case LockStatementSyntax l:
            {
                var inner = new List<string> { $"// lock ({l.Expression}): no threads in the browser, the body runs as is" };
                inner.AddRange(BodyLines(l.Statement));
                return Braced(inner);
            }
            case CheckedStatementSyntax ck: return Braced(BlockInner(ck.Block));
            case LocalFunctionStatementSyntax lf: return LocalFunction(lf);
            case YieldStatementSyntax y:
                return y.IsKind(SyntaxKind.YieldBreakStatement) ? new List<string> { "return;" } : new List<string> { $"yield {ExConv(y.Expression!)};" };
            case EmptyStatementSyntax: return new List<string>();
            case LabeledStatementSyntax or GotoStatementSyntax: throw new Unsupported("goto / labels");
            default: throw new Unsupported($"{s.Kind()} is not supported");
        }
    }

    private List<string> Loop(string header, StatementSyntax body)
    {
        var l = new List<string> { header + " {" };
        l.AddRange(Indent(BodyLines(body)));
        l.Add("}");
        return l;
    }

    private List<string> LocalDecl(LocalDeclarationStatementSyntax ld)
    {
        var lines = new List<string>();
        var kw = ld.IsConst ? "const" : "let";
        foreach (var v in ld.Declaration.Variables)
        {
            if (_model.GetDeclaredSymbol(v) is not ILocalSymbol ls) throw new Unsupported("local without a symbol");
            if (v.Initializer?.Value is RefExpressionSyntax) throw new Unsupported("ref local");
            var name = Id(v.Identifier.ValueText);
            var type = Ts(ls.Type);
            lines.Add(v.Initializer is null ? $"let {name}: {type};" : $"{kw} {name}: {type} = {ExConv(v.Initializer.Value)};");
        }
        return lines;
    }

    private List<string> ExprStmt(ExpressionStatementSyntax es)
    {
        if (es.Expression is AssignmentExpressionSyntax { Left: DeclarationExpressionSyntax de } a && a.IsKind(SyntaxKind.SimpleAssignmentExpression))
            return new List<string> { $"let {DeconstructionTarget(de)} = {Ex(a.Right)};" };
        return new List<string> { Ex(es.Expression) + ";" };
    }

    /// <summary>`var (a, b)` / `(var a, var b)` as a TypeScript destructuring pattern.</summary>
    private string DeconstructionTarget(ExpressionSyntax e)
    {
        switch (e)
        {
            case DeclarationExpressionSyntax d: return DesignationText(d.Designation);
            case TupleExpressionSyntax t: return "[" + string.Join(", ", t.Arguments.Select(a => DeconstructionTarget(a.Expression))) + "]";
            case IdentifierNameSyntax id: return Id(id.Identifier.ValueText);
            default: throw new Unsupported("deconstruction target " + e.Kind());
        }
    }

    private string DesignationText(VariableDesignationSyntax d) => d switch
    {
        SingleVariableDesignationSyntax s => Id(s.Identifier.ValueText),
        DiscardDesignationSyntax => "_",
        ParenthesizedVariableDesignationSyntax p => "[" + string.Join(", ", p.Variables.Select(DesignationText)) + "]",
        _ => throw new Unsupported("designation")
    };

    private List<string> If(IfStatementSyntax i)
    {
        var lines = new List<string> { $"if ({Ex(i.Condition)}) {{" };
        lines.AddRange(Indent(BodyLines(i.Statement)));
        var els = i.Else?.Statement;
        if (els is null) { lines.Add("}"); return lines; }
        if (els is IfStatementSyntax ei)
        {
            var nested = Stmt(ei);
            if (nested.Count > 0 && nested[0].StartsWith("if (", StringComparison.Ordinal)) { lines.Add("} else " + nested[0]); lines.AddRange(nested.Skip(1)); return lines; }
            lines.Add("} else {");
            lines.AddRange(Indent(nested));
            lines.Add("}");
            return lines;
        }
        lines.Add("} else {");
        lines.AddRange(Indent(BodyLines(els)));
        lines.Add("}");
        return lines;
    }

    private List<string> For(ForStatementSyntax f)
    {
        string init;
        if (f.Declaration is not null)
            init = "let " + string.Join(", ", f.Declaration.Variables.Select(v =>
            {
                var ls = (ILocalSymbol)_model.GetDeclaredSymbol(v)!;
                return $"{Id(v.Identifier.ValueText)}: {Ts(ls.Type)}" + (v.Initializer is not null ? " = " + ExConv(v.Initializer.Value) : "");
            }));
        else init = string.Join(", ", f.Initializers.Select(Ex));
        var cond = f.Condition is not null ? Ex(f.Condition) : "";
        var incr = string.Join(", ", f.Incrementors.Select(Ex));
        return Loop($"for ({init}; {cond}; {incr})", f.Statement);
    }

    private List<string> Return(ReturnStatementSyntax r)
    {
        if (r.Expression is null)
        {
            var fn = r.Ancestors().FirstOrDefault(a => a is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax or LocalFunctionStatementSyntax or BaseMethodDeclarationSyntax or AccessorDeclarationSyntax);
            return new List<string> { fn is ConstructorDeclarationSyntax && _this == "o" ? "return o;" : "return;" };
        }
        return new List<string> { $"return {ExConv(r.Expression)};" };
    }

    private string BreakText(BreakStatementSyntax b)
    {
        for (var a = b.Parent; a is not null; a = a.Parent)
        {
            if (a is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or ForEachStatementSyntax or ForEachVariableStatementSyntax) return "break;";
            if (a is SwitchStatementSyntax sw) return _switchLabels.TryGetValue(sw, out var label) ? $"break {label};" : "break;";
        }
        return "break;";
    }

    private List<string> Try(TryStatementSyntax t)
    {
        var lines = new List<string> { "try {" };
        lines.AddRange(Indent(BlockInner(t.Block)));
        if (t.Catches.Count > 0)
        {
            lines.Add("} catch ($err) {");
            lines.Add("  const $x = csCatch($err);");
            _catchVars.Push("$err");
            try
            {
                var anyFilter = t.Catches.Any(c => c.Filter is not null);
                var first = true;
                var closed = false;
                var label = "$c" + (++_counter);
                if (anyFilter) lines.Add($"  {label}: {{");
                foreach (var c in t.Catches)
                {
                    var typeSym = c.Declaration is not null ? _model.GetTypeInfo(c.Declaration.Type).Type : null;
                    var catchAll = typeSym is null || typeSym.SpecialType == SpecialType.System_Object || TypeKey((INamedTypeSymbol)typeSym) == "System.Exception";
                    var nm = c.Declaration?.Identifier.ValueText is { Length: > 0 } n0 ? Id(n0) : null;
                    var body = new List<string>();
                    if (anyFilter)
                    {
                        // labeled block: each clause in order, a matching filter leaves the block, no match rethrows
                        if (nm is not null) body.Add($"const {nm} = $x as {(catchAll ? "Exception" : Ts(typeSym))};");
                        if (c.Filter is not null)
                        {
                            body.Add($"if ({Ex(c.Filter.FilterExpression)}) {{");
                            body.AddRange(Indent(BlockInner(c.Block)));
                            body.Add($"  break {label};");
                            body.Add("}");
                        }
                        else { body.AddRange(BlockInner(c.Block)); body.Add($"break {label};"); }
                        lines.Add($"    if ({(catchAll ? "true" : $"$x instanceof {Ts(typeSym)}")}) {{");
                        lines.AddRange(Indent(Indent(Indent(body))));
                        lines.Add("    }");
                        if (catchAll && c.Filter is null) closed = true;
                        continue;
                    }
                    if (nm is not null) body.Add($"const {nm} = $x;");
                    body.AddRange(BlockInner(c.Block));
                    if (catchAll)
                    {
                        if (first) lines.AddRange(Indent(body));
                        else { lines.Add("  } else {"); lines.AddRange(Indent(Indent(body))); lines.Add("  }"); }
                        closed = true;
                        break;
                    }
                    lines.Add((first ? "  if (" : "  } else if (") + $"$x instanceof {Ts(typeSym)}) {{");
                    lines.AddRange(Indent(Indent(body)));
                    first = false;
                }
                if (anyFilter) { if (!closed) lines.Add("    throw $err;"); lines.Add("  }"); }
                else if (!closed) { lines.Add("  } else {"); lines.Add("    throw $err;"); lines.Add("  }"); }
            }
            finally { _catchVars.Pop(); }
        }
        if (t.Finally is not null)
        {
            lines.Add("} finally {");
            lines.AddRange(Indent(BlockInner(t.Finally.Block)));
        }
        lines.Add("}");
        return lines;
    }

    private List<string> Using(UsingStatementSyntax u)
    {
        var inner = new List<string>();
        string resource;
        if (u.Declaration is not null)
        {
            var names = new List<string>();
            foreach (var v in u.Declaration.Variables)
            {
                var ls = (ILocalSymbol)_model.GetDeclaredSymbol(v)!;
                var n = Id(v.Identifier.ValueText);
                names.Add(n);
                inner.Add($"const {n}: {Ts(ls.Type)} = {(v.Initializer is not null ? ExConv(v.Initializer.Value) : "null")};");
            }
            resource = string.Join("|", names);
        }
        else
        {
            var n = "$u" + (++_counter);
            inner.Add($"const {n} = {Ex(u.Expression!)};");
            resource = n;
        }
        inner.Add("try {");
        inner.AddRange(Indent(BodyLines(u.Statement)));
        inner.Add("} finally {");
        foreach (var n in resource.Split('|').Reverse()) inner.Add($"  {n}?.Dispose();");
        inner.Add("}");
        return Braced(inner);
    }

    private List<string> LocalFunction(LocalFunctionStatementSyntax lf)
    {
        if (HasYield(lf.Body)) throw new Unsupported("iterator local function");
        var sym = (IMethodSymbol)_model.GetDeclaredSymbol(lf)!;
        var isAsync = lf.Modifiers.Any(SyntaxKind.AsyncKeyword);
        var pars = Params(lf.ParameterList.Parameters);
        var ret = isAsync && sym.ReturnType.SpecialType == SpecialType.System_Void ? "Promise<void>" : Ts(sym.ReturnType);
        var lines = new List<string> { $"const {Id(lf.Identifier.ValueText)} = {(isAsync ? "async " : "")}{TypeParams(sym.TypeParameters)}({pars}): {ret} => {{" };
        if (lf.ExpressionBody is not null)
            lines.AddRange(Indent(sym.ReturnType.SpecialType == SpecialType.System_Void ? new List<string> { Ex(lf.ExpressionBody.Expression) + ";" } : new List<string> { "return " + ExConv(lf.ExpressionBody.Expression) + ";" }));
        else lines.AddRange(Indent(BlockInner(lf.Body!)));
        lines.Add("};");
        return lines;
    }

    // ---------- switch ----------
    private bool IsSimpleCaseConstant(ExpressionSyntax e) =>
        _model.GetConstantValue(e).HasValue || _model.GetSymbolInfo(e).Symbol is IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum };

    private List<string> Switch(SwitchStatementSyntax sw)
    {
        var simple = sw.Sections.All(sec => sec.Labels.All(l => l is DefaultSwitchLabelSyntax || (l is CaseSwitchLabelSyntax c && IsSimpleCaseConstant(c.Value))));
        return simple ? SimpleSwitch(sw) : PatternSwitch(sw);
    }

    private List<string> SimpleSwitch(SwitchStatementSyntax sw)
    {
        var lines = new List<string> { $"switch ({Ex(sw.Expression)}) {{" };
        foreach (var sec in sw.Sections)
        {
            foreach (var l in sec.Labels)
                lines.Add(l is CaseSwitchLabelSyntax c ? $"  case {Ex(c.Value)}:" : "  default:");
            foreach (var st in sec.Statements) lines.AddRange(Indent(Indent(Stmt(st))));
        }
        lines.Add("}");
        return lines;
    }

    private List<string> PatternSwitch(SwitchStatementSyntax sw)
    {
        var n = ++_counter;
        var label = "$sw" + n;
        var subj = "$s" + n;
        _switchLabels[sw] = label;
        var type = _model.GetTypeInfo(sw.Expression).Type;
        var lines = new List<string> { $"{label}: {{", $"  const {subj} = {Ex(sw.Expression)};" };
        SwitchSectionSyntax? defaultSection = null;
        var first = true;
        foreach (var sec in sw.Sections)
        {
            var conds = new List<string>();
            var hasDefault = false;
            foreach (var l in sec.Labels)
            {
                switch (l)
                {
                    case DefaultSwitchLabelSyntax: hasDefault = true; break;
                    case CaseSwitchLabelSyntax c: conds.Add($"{subj} === {Ex(c.Value)}"); break;
                    case CasePatternSwitchLabelSyntax p:
                        conds.Add(PatternTest(p.Pattern, subj, type) + (p.WhenClause is not null ? $" && ({Ex(p.WhenClause.Condition)})" : ""));
                        break;
                    default: throw new Unsupported("switch label " + l.Kind());
                }
            }
            if (hasDefault)
            {
                if (conds.Count > 0) throw new Unsupported("default label combined with case labels");
                defaultSection = sec;
                continue;
            }
            lines.Add((first ? "  if (" : "  } else if (") + string.Join(" || ", conds.Select(c => "(" + c + ")")) + ") {");
            first = false;
            foreach (var st in sec.Statements) lines.AddRange(Indent(Indent(Stmt(st))));
        }
        if (defaultSection is not null)
        {
            lines.Add(first ? "  {" : "  } else {");
            foreach (var st in defaultSection.Statements) lines.AddRange(Indent(Indent(Stmt(st))));
            lines.Add("  }");
        }
        else if (!first) lines.Add("  }");
        lines.Add("}");
        return lines;
    }
}
