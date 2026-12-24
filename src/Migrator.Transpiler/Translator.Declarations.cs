using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Migrator.Transpiler;

internal sealed partial class Translator
{
    private void LowerType(MemberDeclarationSyntax decl)
    {
        switch (decl)
        {
            case EnumDeclarationSyntax e: LowerEnum(e); break;
            case DelegateDeclarationSyntax d: LowerDelegate(d); break;
            case TypeDeclarationSyntax t: LowerClassLike(t); break;
        }
    }

    private void LowerEnum(EnumDeclarationSyntax e)
    {
        var sym = (INamedTypeSymbol)_model.GetDeclaredSymbol(e)!;
        var lines = new List<string> { $"export enum {FlatName(sym)} {{" };
        foreach (var m in e.Members)
        {
            var v = (_model.GetDeclaredSymbol(m) as IFieldSymbol)?.ConstantValue;
            lines.Add($"  {m.Identifier.ValueText} = {Convert.ToString(v, CultureInfo.InvariantCulture) ?? "0"},");
        }
        lines.Add("}");
        lines.Add("");
        Chunks.Add(new Chunk { Lines = lines });
    }

    private void LowerDelegate(DelegateDeclarationSyntax d)
    {
        var sym = (INamedTypeSymbol)_model.GetDeclaredSymbol(d)!;
        _member = new MemberReport { File = _file, Type = FlatName(sym), Member = "<delegate>" };
        var text = $"export type {FlatName(sym)}{TypeParams(sym.TypeParameters)} = {FuncType(sym.DelegateInvokeMethod!)};";
        Chunks.Add(new Chunk { Lines = new List<string> { text, "" } });
        if (_member.Issues.Count > 0) Reports.Add(_member);
    }

    private string TypeParams(IEnumerable<ITypeParameterSymbol> tps)
    {
        var parts = new List<string>();
        foreach (var p in tps)
        {
            var constraints = p.ConstraintTypes.Where(c => !(c is INamedTypeSymbol cn && _rules.Implementable.Contains(TypeKey(cn)))).Select(Ts).Where(c => c != "unknown").ToList();
            parts.Add(constraints.Count == 0 ? p.Name : $"{p.Name} extends {string.Join(" & ", constraints)}");
        }
        return parts.Count == 0 ? "" : "<" + string.Join(", ", parts) + ">";
    }

    private void LowerClassLike(TypeDeclarationSyntax t)
    {
        var sym = (INamedTypeSymbol)_model.GetDeclaredSymbol(t)!;
        var parts = sym.DeclaringSyntaxReferences.Where(r => r.SyntaxTree == _tree).Select(r => r.GetSyntax()).OfType<TypeDeclarationSyntax>().OrderBy(x => x.SpanStart).ToList();
        if (parts.Count > 1 && parts[0] != t) return;   // lowered together with the first part

        var name = FlatName(sym);
        var isInterface = sym.TypeKind == TypeKind.Interface;
        var isStruct = sym.TypeKind == TypeKind.Struct;
        _currentType = sym;

        // declaration line
        _member = new MemberReport { File = _file, Type = name, Member = "<declaration>" };
        var head = new StringBuilder("export ");
        if (sym.IsAbstract && !isInterface) head.Append("abstract ");
        head.Append(isInterface ? "interface " : "class ").Append(name).Append(TypeParams(sym.TypeParameters));
        if (isInterface)
        {
            var bases = sym.Interfaces.Where(i => IsInSource(i) || _rules.Implementable.Contains(TypeKey(i))).Select(Ts).ToList();
            if (bases.Count > 0) head.Append(" extends ").Append(string.Join(", ", bases));
        }
        else
        {
            if (sym.BaseType is { } b && b.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum)) head.Append(" extends ").Append(b is IErrorTypeSymbol { Name.Length: > 0 } || !IsInSource(b) && !_rules.Types.ContainsKey(TypeKey(b)) ? b.Name : Ts(b));
            var impl = sym.Interfaces.Where(i => IsInSource(i) || _rules.Implementable.Contains(TypeKey(i))).Select(Ts).ToList();
            if (impl.Count > 0) head.Append(" implements ").Append(string.Join(", ", impl));
        }
        head.Append(" {");
        if (!isInterface && sym.BaseType is { } eb && eb.Name.Length > 0 && eb.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum)
            && (eb is IErrorTypeSymbol || !IsInSource(eb) && !_rules.Types.ContainsKey(TypeKey(eb))) && _placeholders.Add(eb.Name))
        {
            // a base class that is not part of the input (a framework or library type): an open placeholder keeps the rest compiling
            _member.Issues.Add($"base class {eb.Name} is not part of the input: open placeholder, inherited members are untyped");
            Chunks.Add(new Chunk { Lines = new List<string> { $"// TODO: wire to real API — base class {eb.Name} is not part of the input (open placeholder)", $"declare class {eb.Name} {{ [member: string]: any; }}", "" } });
        }
        var headerLines = new List<string> { head.ToString() };
        if (!isInterface)
        {
            var ifaces = sym.AllInterfaces.Where(IsInSource).Select(i => Quote(FlatName(i))).ToList();
            if (ifaces.Count > 0) headerLines.Add($"  static readonly $ifaces: string[] = [{string.Join(", ", ifaces)}];");
        }
        if (sym.DeclaringSyntaxReferences.Any(r => r.SyntaxTree != _tree)) _member.Issues.Add("partial class: the parts in other files are not included here");
        if (_member.Issues.Count > 0) { _member.Status = MemberStatus.Partial; Reports.Add(_member); }
        Chunks.Add(new Chunk { Lines = headerLines });

        if (t is RecordDeclarationSyntax { ParameterList: not null } rec) LowerRecordPrimary(rec, sym, name);

        var nested = new List<MemberDeclarationSyntax>();
        foreach (var part in parts)
            foreach (var m in part.Members)
                LowerMember(m, sym, isInterface, nested);

        if (isStruct)
            EmitMember(name, "Clone", t, () => { var l = new List<string> { $"Clone(): {name}{TypeParamNames(sym)} {{", "  return csClone(this);", "}" }; return (l, l); });

        Chunks.Add(new Chunk { Lines = new List<string> { "}", "" } });
        foreach (var n in nested) LowerType(n);
    }

    /// <summary>`record R(int A, string B)`: a readonly property and constructor parameter per positional parameter, value equality.</summary>
    private void LowerRecordPrimary(RecordDeclarationSyntax r, INamedTypeSymbol sym, string name)
    {
        EmitMember(name, ".ctor (record)", r, () =>
        {
            var declared = r.Members.OfType<PropertyDeclarationSyntax>().Select(p => p.Identifier.ValueText).ToHashSet();
            var ps = r.ParameterList!.Parameters.Select(p => (Syntax: p, Sym: (IParameterSymbol)_model.GetDeclaredSymbol(p)!)).ToList();
            var lines = new List<string>();
            foreach (var (_, s) in ps)
                if (!declared.Contains(s.Name)) lines.Add($"public readonly {s.Name}: {Ts(s.Type)};");
            var pars = string.Join(", ", ps.Select(x => $"{Id(x.Sym.Name)}: {Ts(x.Sym.Type)}" + (x.Syntax.Default is not null ? " = " + ExConv(x.Syntax.Default.Value) : "")));
            lines.Add($"public constructor({pars}) {{");
            if (sym.BaseType is { } bt && bt.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType))
            {
                var pcb = r.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault();
                var baseArgs = pcb is null ? "" : string.Join(", ", Args(pcb.ArgumentList.Arguments, _model.GetSymbolInfo(pcb).Symbol as IMethodSymbol));
                lines.Add($"  super({baseArgs});");
            }
            foreach (var (_, s) in ps)
                lines.Add(declared.Contains(s.Name) ? $"  // {s.Name}: explicitly declared property, set by its initializer" : $"  this.{s.Name} = {Id(s.Name)};");
            lines.Add("}");
            var eq = string.Join(" && ", new[] { $"o instanceof {name}" }.Concat(ps.Select(x => $"csEquals(this.{x.Sym.Name}, (o as {name}).{x.Sym.Name})")));
            lines.Add($"public Equals(o: unknown): boolean {{ return {eq}; }}");
            var stub = new List<string> { $"public constructor({pars}) {{", "  // TODO: not translated — see TRANSPILE_REPORT.md", "}" };
            return (Flush(lines), stub);
        });
    }

    private static string TypeParamNames(INamedTypeSymbol sym) => sym.TypeParameters.Length == 0 ? "" : "<" + string.Join(", ", sym.TypeParameters.Select(p => p.Name)) + ">";

    private void LowerMember(MemberDeclarationSyntax m, INamedTypeSymbol owner, bool isInterface, List<MemberDeclarationSyntax> nested)
    {
        var ownerName = FlatName(owner);
        switch (m)
        {
            case FieldDeclarationSyntax f when !isInterface: LowerField(f, owner); break;
            case EventFieldDeclarationSyntax ef: LowerEventField(ef, owner, isInterface); break;
            case PropertyDeclarationSyntax p: LowerProperty(p, owner, isInterface); break;
            case IndexerDeclarationSyntax ix: LowerIndexer(ix, owner, isInterface); break;
            case MethodDeclarationSyntax md:
            {
                var ms = _model.GetDeclaredSymbol(md)!;
                EmitMember(ownerName, ms.Name, md, () => LowerMethod(md, ms, owner));
                break;
            }
            case ConstructorDeclarationSyntax c: LowerConstructor(c, owner); break;
            case OperatorDeclarationSyntax op:
            {
                var ms = _model.GetDeclaredSymbol(op)!;
                EmitMember(ownerName, ms.Name, op, () => LowerOperator(op, ms));
                break;
            }
            case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax: nested.Add(m); break;
            case DestructorDeclarationSyntax d:
                Chunks.Add(new Chunk { Lines = Indent(new List<string> { "// finalizer ~" + d.Identifier.ValueText + "(): not translated (no finalizers in TypeScript)" }) });
                break;
            default:
                EmitMember(ownerName, m.Kind().ToString(), m, () => throw new Unsupported($"{m.Kind()} is not supported"));
                break;
        }
    }

    // ---------- fields, events, properties ----------
    private List<string> Flush(List<string> lines)
    {
        var pre = new List<string>(_pending);
        _pending.Clear();
        pre.AddRange(lines);
        return pre;
    }

    private void LowerField(FieldDeclarationSyntax f, INamedTypeSymbol owner)
    {
        foreach (var v in f.Declaration.Variables)
        {
            var fs = (IFieldSymbol)_model.GetDeclaredSymbol(v)!;
            EmitMember(FlatName(owner), fs.Name, v, () =>
            {
                var lines = new List<string>();
                if (IsInternalAccess(fs)) lines.Add("/** @internal */");
                var mods = Access(fs) + (fs.IsStatic || fs.IsConst ? "static " : "") + (fs.IsConst || fs.IsReadOnly && !(fs.IsStatic && v.Initializer is null) ? "readonly " : "");   // a static readonly set in the static constructor cannot be readonly in TypeScript
                var type = Ts(fs.Type);
                var init = v.Initializer is not null ? ExConv(v.Initializer.Value) : Default(fs.Type);
                lines.Add($"{mods}{fs.Name}: {type} = {init};");
                var stub = new List<string> { "// TODO: not translated — compile error, see TRANSPILE_REPORT.md", $"{mods}{fs.Name}: unknown = null;" };
                return (Flush(lines), stub);
            });
        }
    }

    private void LowerEventField(EventFieldDeclarationSyntax ef, INamedTypeSymbol owner, bool isInterface)
    {
        foreach (var v in ef.Declaration.Variables)
        {
            var es = (IEventSymbol)_model.GetDeclaredSymbol(v)!;
            EmitMember(FlatName(owner), es.Name, v, () =>
            {
                var tuple = EventArgsTuple(es.Type);
                var mods = isInterface ? "" : Access(es) + (es.IsStatic ? "static " : "");
                var lines = new List<string> { isInterface ? $"{es.Name}: CsEvent<{tuple}>;" : $"{mods}{es.Name}: CsEvent<{tuple}> = new CsEvent<{tuple}>();" };
                var stub = new List<string> { "// TODO: not translated — compile error, see TRANSPILE_REPORT.md", $"{mods}{es.Name}: CsEvent<unknown[]> = new CsEvent<unknown[]>();" };
                return (lines, stub);
            });
        }
    }

    private void LowerProperty(PropertyDeclarationSyntax p, INamedTypeSymbol owner, bool isInterface)
    {
        var ps = (IPropertySymbol)_model.GetDeclaredSymbol(p)!;
        EmitMember(FlatName(owner), ps.Name, p, () =>
        {
            var type = Ts(ps.Type);
            var lines = new List<string>();
            if (IsInternalAccess(ps)) lines.Add("/** @internal */");
            var stat = ps.IsStatic ? "static " : "";
            var acc = isInterface ? "" : Access(ps);
            var getter = p.AccessorList?.Accessors.FirstOrDefault(a => a.IsKind(SyntaxKind.GetAccessorDeclaration));
            var setter = p.AccessorList?.Accessors.FirstOrDefault(a => a.IsKind(SyntaxKind.SetAccessorDeclaration) || a.IsKind(SyntaxKind.InitAccessorDeclaration));
            var stubField = new List<string> { "// TODO: not translated — compile error, see TRANSPILE_REPORT.md", isInterface ? $"{ps.Name}: unknown;" : $"{acc}{stat}{ps.Name}: unknown = null;" };

            if (isInterface)
            {
                lines.Add($"{(setter is null ? "readonly " : "")}{ps.Name}: {type};");
                return (lines, stubField);
            }
            if (ps.IsAbstract)
            {
                if (getter is not null) lines.Add($"{acc}abstract get {ps.Name}(): {type};");
                if (setter is not null) lines.Add($"{acc}abstract set {ps.Name}(value: {type});");
                return (lines, stubField);
            }
            var auto = p.ExpressionBody is null && p.AccessorList is not null && p.AccessorList.Accessors.All(a => a.Body is null && a.ExpressionBody is null);
            if (auto)
            {
                var readOnly = setter is null || setter.IsKind(SyntaxKind.InitAccessorDeclaration) ? "readonly " : "";
                if (setter is not null && setter.Modifiers.Any(x => x.IsKind(SyntaxKind.PrivateKeyword) || x.IsKind(SyntaxKind.ProtectedKeyword)))
                    lines.Add($"// {string.Join(" ", setter.Modifiers.Select(x => x.Text))} set: the setter's restricted access is not kept");
                var init = p.Initializer is not null ? ExConv(p.Initializer.Value) : Default(ps.Type);
                lines.Add($"{acc}{stat}{readOnly}{ps.Name}: {type} = {init};");
                return (Flush(lines), stubField);
            }
            if (p.ExpressionBody is not null)
            {
                lines.Add($"{acc}{stat}get {ps.Name}(): {type} {{");
                lines.Add($"  return {ExConv(p.ExpressionBody.Expression)};");
                lines.Add("}");
                return (Flush(lines), stubField);
            }
            foreach (var a in p.AccessorList!.Accessors)
            {
                var isGet = a.IsKind(SyntaxKind.GetAccessorDeclaration);
                if (!isGet && !a.IsKind(SyntaxKind.SetAccessorDeclaration) && !a.IsKind(SyntaxKind.InitAccessorDeclaration)) throw new Unsupported("property accessor " + a.Keyword.Text);
                var (body, _) = AccessorBody(a, isGet);
                lines.Add(isGet ? $"{acc}{stat}get {ps.Name}(): {type} {{" : $"{acc}{stat}set {ps.Name}(value: {type}) {{");
                lines.AddRange(Indent(body));
                lines.Add("}");
            }
            return (Flush(lines), stubField);
        });
    }

    private (List<string> Lines, bool Ok) AccessorBody(AccessorDeclarationSyntax a, bool isGet)
    {
        if (a.ExpressionBody is not null)
        {
            var ex = ExConv(a.ExpressionBody.Expression);
            return (new List<string> { isGet ? $"return {ex};" : $"{ex};" }, true);
        }
        return (BlockInner(a.Body!), true);
    }

    private void LowerIndexer(IndexerDeclarationSyntax ix, INamedTypeSymbol owner, bool isInterface)
    {
        var ps = (IPropertySymbol)_model.GetDeclaredSymbol(ix)!;
        EmitMember(FlatName(owner), "this[]", ix, () =>
        {
            var type = Ts(ps.Type);
            var pars = Params(ix.ParameterList.Parameters);
            var acc = isInterface ? "" : Access(ps);
            var lines = new List<string>();
            var getter = ix.AccessorList?.Accessors.FirstOrDefault(a => a.IsKind(SyntaxKind.GetAccessorDeclaration));
            var setter = ix.AccessorList?.Accessors.FirstOrDefault(a => a.IsKind(SyntaxKind.SetAccessorDeclaration));
            if (ix.ExpressionBody is not null)
            {
                lines.Add($"{acc}get_Item({pars}): {type} {{");
                lines.Add($"  return {ExConv(ix.ExpressionBody.Expression)};");
                lines.Add("}");
            }
            else
            {
                if (getter is not null)
                {
                    lines.Add(isInterface || getter.Body is null && getter.ExpressionBody is null ? $"{acc}get_Item({pars}): {type};" : $"{acc}get_Item({pars}): {type} {{");
                    if (!isInterface && (getter.Body is not null || getter.ExpressionBody is not null)) { lines.AddRange(Indent(AccessorBody(getter, true).Lines)); lines.Add("}"); }
                }
                if (setter is not null)
                {
                    lines.Add(isInterface || setter.Body is null && setter.ExpressionBody is null ? $"{acc}set_Item({pars}, value: {type}): void;" : $"{acc}set_Item({pars}, value: {type}): void {{");
                    if (!isInterface && (setter.Body is not null || setter.ExpressionBody is not null)) { lines.AddRange(Indent(AccessorBody(setter, false).Lines)); lines.Add("}"); }
                }
            }
            var stub = new List<string> { "// TODO: not translated — compile error, see TRANSPILE_REPORT.md", $"{acc}get_Item({pars}): unknown {{ throw new NotSupportedException(\"not transpiled\"); }}" };
            return (Flush(lines), stub);
        });
    }

    // ---------- methods, constructors, operators ----------
    private string Params(SeparatedSyntaxList<ParameterSyntax> list, bool bodiless = false)
    {
        var parts = new List<string>();
        foreach (var p in list)
        {
            if (_model.GetDeclaredSymbol(p) is not IParameterSymbol ps) throw new Unsupported("parameter without a symbol");
            var name = Id(ps.Name);
            var type = ps.RefKind is RefKind.Ref or RefKind.Out ? $"Ref<{Ts(ps.Type)}>" : Ts(ps.Type);
            if (ps.IsParams) { parts.Add($"...{name}: {type}"); continue; }
            if (bodiless && p.Default is not null) { parts.Add($"{name}?: {type}"); continue; }   // interface / abstract: no initializers
            var def = p.Default is not null ? " = " + ExConv(p.Default.Value) : "";
            parts.Add($"{name}: {type}{def}");
        }
        return string.Join(", ", parts);
    }

    private static bool HasYield(SyntaxNode? node) =>
        node is not null && node.DescendantNodes(n => n is not (LocalFunctionStatementSyntax or LambdaExpressionSyntax or AnonymousMethodExpressionSyntax)).OfType<YieldStatementSyntax>().Any();

    private (List<string> Lines, List<string> Stub) LowerMethod(MethodDeclarationSyntax m, IMethodSymbol ms, INamedTypeSymbol owner)
    {
        if (TryServerSplit(m, ms, owner) is { } split) return split;

        var inInterface = owner.TypeKind == TypeKind.Interface;
        var name = MethodName(ms);
        var isAsync = m.Modifiers.Any(SyntaxKind.AsyncKeyword);
        var iter = HasYield(m.Body);
        var typeParams = TypeParams(ms.TypeParameters);
        var bodiless = m.Body is null && m.ExpressionBody is null;
        var pars = Params(m.ParameterList.Parameters, bodiless);
        string ret;
        if (iter) ret = ms.ReturnType is INamedTypeSymbol { TypeArguments.Length: 1 } rn ? $"CsList<{Ts(rn.TypeArguments[0])}>" : "CsList<unknown>";
        else ret = isAsync && ms.ReturnType.SpecialType == SpecialType.System_Void ? "Promise<void>" : Ts(ms.ReturnType);

        var mods = (inInterface ? "" : Access(ms)) + (ms.IsStatic ? "static " : "") + (ms.IsAbstract && !inInterface ? "abstract " : "") + (isAsync ? "async " : "");
        var head = $"{mods}{name}{typeParams}({pars}): {ret}";
        var lines = new List<string>();
        if (IsInternalAccess(ms)) lines.Add("/** @internal */");
        if (m.ExplicitInterfaceSpecifier is not null) lines.Add($"// explicit implementation of {m.ExplicitInterfaceSpecifier.Name}");

        var stub = new List<string> { $"{mods.Replace("async ", "")}{name}{typeParams}({pars}): {(isAsync ? "Promise<void>" : ret)} {{", "  // TODO: not translated — compile error, original C# below" };
        stub.AddRange(CommentOut(m, "see TRANSPILE_REPORT.md").Skip(1).Select(l => "  " + l));
        stub.Add("  throw new NotSupportedException(\"not transpiled\");");
        stub.Add("}");

        if (bodiless)
        {
            if (!inInterface && !ms.IsAbstract) throw new Unsupported("method without a body (partial or extern)");
            lines.Add(head + ";");
            return (lines, lines);
        }
        _stubOnFail = stub;

        lines.Add(head + " {");
        if (iter)
        {
            var saved = _this;
            _this = "$self";
            lines.Add("  const $self = this;");
            lines.Add("  const $gen = function* () {");
            lines.AddRange(Indent(Indent(BlockInner(m.Body!))));
            lines.Add("  };");
            lines.Add("  return csFromGen($gen());");
            _this = saved;
        }
        else if (m.ExpressionBody is not null)
        {
            var isVoid = ms.ReturnType.SpecialType == SpecialType.System_Void || (isAsync && ms.ReturnType is INamedTypeSymbol { TypeArguments.Length: 0 });
            var ex = ExConv(m.ExpressionBody.Expression);
            var stmtLines = isVoid ? new List<string> { ex + ";" } : new List<string> { "return " + ex + ";" };
            lines.AddRange(Indent(Flush(stmtLines)));
        }
        else lines.AddRange(Indent(BlockInner(m.Body!)));
        lines.Add("}");
        return (lines, stub);
    }

    private (List<string> Lines, List<string> Stub) LowerOperator(OperatorDeclarationSyntax op, IMethodSymbol ms)
    {
        var pars = Params(op.ParameterList.Parameters);
        var head = $"{Access(ms)}static {ms.Name}({pars}): {Ts(ms.ReturnType)}";
        _stubOnFail = new List<string> { head + " {", "  // TODO: not translated — see TRANSPILE_REPORT.md", "  throw new NotSupportedException(\"not transpiled\");", "}" };
        var lines = new List<string> { head + " {" };
        if (op.ExpressionBody is not null) lines.AddRange(Indent(Flush(new List<string> { "return " + ExConv(op.ExpressionBody.Expression) + ";" })));
        else lines.AddRange(Indent(BlockInner(op.Body!)));
        lines.Add("}");
        var stub = new List<string> { head + " {", "  // TODO: not translated — see TRANSPILE_REPORT.md", "  throw new NotSupportedException(\"not transpiled\");", "}" };
        return (lines, stub);
    }

    private void LowerConstructor(ConstructorDeclarationSyntax c, INamedTypeSymbol owner)
    {
        var cs = (IMethodSymbol)_model.GetDeclaredSymbol(c)!;
        var name = FlatName(owner);
        if (cs.IsStatic)
        {
            EmitMember(name, ".cctor", c, () =>
            {
                var lines = new List<string> { "static {" };
                lines.AddRange(Indent(c.Body is not null ? BlockInner(c.Body) : Flush(new List<string> { ExConv(c.ExpressionBody!.Expression) + ";" })));
                lines.Add("}");
                return (lines, new List<string> { "// TODO: not translated — static constructor, see TRANSPILE_REPORT.md" });
            });
            return;
        }
        var factory = FactoryName(cs);
        EmitMember(name, factory is null ? ".ctor" : $".ctor ({factory})", c, () =>
        {
            var pars = Params(c.ParameterList.Parameters);
            var mods = Access(cs);
            var bodyLines = new List<string>();
            var stub = new List<string>();
            if (factory is null)
            {
                var baseCall = "";
                var hasBase = owner.BaseType is { } bt && bt.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType);
                if (c.Initializer is { } init && init.ThisOrBaseKeyword.IsKind(SyntaxKind.BaseKeyword))
                    baseCall = $"super({string.Join(", ", Args(init.ArgumentList.Arguments, _model.GetSymbolInfo(init).Symbol as IMethodSymbol))});";
                else if (hasBase) baseCall = "super();";
                if (baseCall.Length > 0) bodyLines.Add(baseCall);
                bodyLines.AddRange(c.Body is not null ? BlockInner(c.Body) : Flush(new List<string> { ExConv(c.ExpressionBody!.Expression) + ";" }));
                var lines = new List<string>();
                if (IsInternalAccess(cs)) lines.Add("/** @internal */");
                lines.Add($"{mods}constructor({pars}) {{");
                lines.AddRange(Indent(bodyLines));
                lines.Add("}");
                stub.Add($"{mods}constructor({pars}) {{");
                if (hasBase) stub.Add("  super();");
                stub.Add("  // TODO: not translated — compile error, see TRANSPILE_REPORT.md");
                stub.Add("}");
                return (lines, stub);
            }
            else
            {
                if (owner.TypeParameters.Length > 0) throw new Unsupported("constructor overloads of a generic class");
                var saved = _this;
                _this = "o";
                string create;
                if (c.Initializer is { } init && init.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword) && _model.GetSymbolInfo(init).Symbol is IMethodSymbol target)
                {
                    var targs = string.Join(", ", Args(init.ArgumentList.Arguments, target));
                    var f = FactoryName(target);
                    create = f is null ? $"new {name}({targs})" : $"{name}.{f}({targs})";
                }
                else
                {
                    var primary = owner.InstanceConstructors.Where(x => IsInSource(x) && FactoryName(x) is null && !x.IsImplicitlyDeclared).FirstOrDefault();
                    var defaults = primary is null ? "" : string.Join(", ", primary.Parameters.Select(p => Default(p.Type)));
                    create = $"new {name}({defaults})";
                    Issue("constructor overload: the root constructor ran with default arguments");
                    if (c.Initializer is not null) Issue("base(...) initializer of a constructor overload is not applied");
                }
                bodyLines.Add($"const o = {create};");
                bodyLines.AddRange(c.Body is not null ? BlockInner(c.Body) : Flush(new List<string> { ExConv(c.ExpressionBody!.Expression) + ";" }));
                bodyLines.Add("return o;");
                _this = saved;
                var lines = new List<string> { $"static {factory}({pars}): {name} {{" };
                lines.AddRange(Indent(bodyLines));
                lines.Add("}");
                stub.Add($"static {factory}({pars}): {name} {{");
                stub.Add("  throw new NotSupportedException(\"not transpiled\");");
                stub.Add("}");
                return (lines, stub);
            }
        });
    }
}
