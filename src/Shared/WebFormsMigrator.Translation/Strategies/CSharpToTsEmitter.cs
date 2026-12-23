using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.Translation.Strategies;

/// <summary>
/// Deterministic Roslyn-based C# to TypeScript emitter for component-scoped code-behind logic. It walks the syntax tree and
/// emits every supported construct from the tree, never by rewriting source text. Anything it cannot translate faithfully
/// makes <see cref="TryEmitBody"/> return false, so the caller falls through to the next tier (LLM, then the commented stub):
/// it never leaks raw C# and never guesses. Driven by syntax only, never by method, control or page names.
/// </summary>
public static class CSharpToTsEmitter
{
    public static bool TryEmitBody(string methodBody, out string typeScript) => TryEmitBody(methodBody, null, out typeScript);

    /// <summary>
    /// Emits a getter-only property as the statements of a function body (use <c>(() => { … })()</c> to evaluate it). Returns false for
    /// properties with a setter, for plain field wrappers, and for anything the emitter cannot translate.
    /// </summary>
    public static bool TryEmitGetter(string propertyBody, EmitOptions? options, out string typeScript)
    {
        typeScript = string.Empty;
        var text = propertyBody?.Trim();
        if (string.IsNullOrEmpty(text)) return false;

        string bodyText;
        try
        {
            string wrapped;
            if (text.StartsWith("=>", StringComparison.Ordinal)) wrapped = $"class C {{ object P {text.TrimEnd(';')}; }}";
            else if (text.StartsWith("{", StringComparison.Ordinal)) wrapped = $"class C {{ object P {text} }}";
            else if (text.StartsWith("get", StringComparison.Ordinal)) wrapped = $"class C {{ object P {{ {text} }} }}";
            else return false;

            var tree = CSharpSyntaxTree.ParseText(wrapped);
            if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) return false;
            var prop = tree.GetCompilationUnitRoot().DescendantNodes().OfType<PropertyDeclarationSyntax>().FirstOrDefault();
            if (prop is null) return false;

            if (prop.ExpressionBody is not null)
            {
                bodyText = $"return {prop.ExpressionBody.Expression};";
            }
            else
            {
                var accessors = prop.AccessorList?.Accessors ?? default;
                if (accessors.Count != 1 || !accessors[0].IsKind(SyntaxKind.GetAccessorDeclaration)) return false;
                var get = accessors[0];
                if (get.ExpressionBody is not null) bodyText = $"return {get.ExpressionBody.Expression};";
                else if (get.Body is not null) bodyText = string.Join("\n", get.Body.Statements.Select(st => st.ToFullString()));
                else return false;   // auto-property
            }
        }
        catch
        {
            return false;
        }

        // A bare `return field;` wrapper adds nothing over the state variable itself.
        if (System.Text.RegularExpressions.Regex.IsMatch(bodyText, @"^\s*return\s+_?[A-Za-z0-9_]+\s*;\s*$")) return false;
        return TryEmitBody(bodyText, options, out typeScript);
    }

    public static bool TryEmitBody(string methodBody, EmitOptions? options, out string typeScript)
    {
        typeScript = string.Empty;
        var trimmed = methodBody?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return false;

        try
        {
            var tree = CSharpSyntaxTree.ParseText($"class C {{ void M() {{ {trimmed} }} }}");
            var method = tree.GetCompilationUnitRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault();
            if (method?.Body is null || method.Body.Statements.Count == 0) return false;
            if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) return false;

            var bodyBlock = RenameCollidingLocals(method.Body, options ?? new EmitOptions());
            var emitter = new Emitter(bodyBlock, options ?? new EmitOptions());
            // A body that is one braced block (the shape a member's Body has in the IR) is emitted without the redundant outer braces.
            var statements = bodyBlock.Statements is { Count: 1 } only && only[0] is BlockSyntax inner ? inner.Statements : bodyBlock.Statements;
            var lines = statements.Select(s => emitter.Statement(s, 0)).Where(l => l.Length > 0).ToList();
            if (lines.Count == 0) return false;
            typeScript = emitter.ShadowPrologue() + string.Join("\n", lines);
            return true;
        }
        catch (UnsupportedSyntaxException ex)
        {
            TraceBail(ex.Message);
            return false;
        }
        catch (Exception ex)
        {
            TraceBail("emitter error: " + ex.GetType().Name);
            return false;
        }
    }

    /// <summary>WFM_TRACE_BAIL=1 prints why a body was left to the fallback, so gaps in the rules can be counted rather than guessed.</summary>
    private static void TraceBail(string reason)
    {
        if (Environment.GetEnvironmentVariable("WFM_TRACE_BAIL") == "1") Console.WriteLine("BAIL|" + reason);
    }

    /// <summary>
    /// A local named like a page member's state variable (<c>var currentUser = CurrentUser;</c> - the property's state is also
    /// <c>currentUser</c>) would read itself in TypeScript. Such locals get a trailing underscore throughout the body; parameters keep
    /// their names because the caller declares the function signature from them.
    /// </summary>
    private static BlockSyntax RenameCollidingLocals(BlockSyntax body, EmitOptions options)
    {
        var stateNames = new HashSet<string>(StringComparer.Ordinal);
        if (options.Members is { } members)
            foreach (var m in members.Where(m => m.Kind is MemberKind.Property or MemberKind.Field))
                stateNames.Add(m.Name.Length == 0 ? m.Name : char.ToLowerInvariant(m.Name[0]) + m.Name[1..]);
        if (options.Controls is { } controls)
            foreach (var id in controls.Keys) stateNames.Add(id.Length == 0 ? id : char.ToLowerInvariant(id[0]) + id[1..]);
        if (stateNames.Count == 0) return body;

        var parameterNames = new HashSet<string>(options.Parameters.Select(p => p.Name), StringComparer.Ordinal);
        var locals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in body.DescendantNodes().OfType<VariableDeclaratorSyntax>()) locals.Add(d.Identifier.Text);
        foreach (var f in body.DescendantNodes().OfType<ForEachStatementSyntax>()) locals.Add(f.Identifier.Text);
        foreach (var c in body.DescendantNodes().OfType<CatchDeclarationSyntax>()) if (c.Identifier.Text.Length > 0) locals.Add(c.Identifier.Text);
        locals.IntersectWith(stateNames);
        locals.ExceptWith(parameterNames);
        return locals.Count == 0 ? body : (BlockSyntax)new LocalRenamer(locals).Visit(body)!;
    }

    private sealed class LocalRenamer : CSharpSyntaxRewriter
    {
        private readonly HashSet<string> _names;
        public LocalRenamer(HashSet<string> names) { _names = names; }

        public override SyntaxToken VisitToken(SyntaxToken token)
        {
            if (!token.IsKind(SyntaxKind.IdentifierToken) || !_names.Contains(token.Text)) return token;
            // `other.currentUser` is a member of something else, not our local.
            if (token.Parent is IdentifierNameSyntax idn && idn.Parent is MemberAccessExpressionSyntax ma && ma.Name == idn) return token;
            return SyntaxFactory.Identifier(token.LeadingTrivia, token.Text + "_", token.TrailingTrivia);
        }
    }

    private sealed class UnsupportedSyntaxException : Exception
    {
        public UnsupportedSyntaxException(string what) : base(what) { }
    }

    /// <summary>Identifiers that carry server or control-tree meaning with no safe client equivalent in a bare translation.</summary>
    private static readonly HashSet<string> BlockedIdentifiers = new(StringComparer.Ordinal)
    {
        "Request", "Response", "Server", "Session", "ViewState", "Application", "Cache", "HttpContext", "Page", "Context",
        "IsPostBack", "Rows", "Columns", "Cells", "Items", "Controls", "DataSource", "DataKeys", "SelectedRow", "SelectedItem",
        "FindControl", "Eval", "Bind"
    };

    /// <summary>Server-control properties whose reads depend on the control's declared client state.</summary>
    private static readonly HashSet<string> ControlProperties = new(StringComparer.Ordinal)
    {
        "Text", "Checked", "SelectedValue", "SelectedIndex", "Value", "Visible", "Enabled", "InnerText", "InnerHtml", "CssClass"
    };

    /// <summary>.NET types with no client counterpart: any use falls back instead of leaking the C# name.</summary>
    private static readonly HashSet<string> UnmappedDotNetTypes = new(StringComparer.Ordinal)
    {
        "DayOfWeek", "TimeSpan", "StringComparison", "CultureInfo", "StringSplitOptions", "MidpointRounding", "Encoding",
        "NumberStyles", "DateTimeKind", "TimeZone", "TimeZoneInfo", "Uri", "HttpUtility", "WebUtility", "BitConverter",
        "Thread", "Task", "ConfigurationManager", "Debug", "Trace", "Process", "Assembly", "Activator", "Type", "Nullable"
    };

    /// <summary>Members that exist on .NET types but not on their JavaScript counterparts.</summary>
    private static readonly HashSet<string> DotNetOnlyMembers = new(StringComparer.Ordinal)
    {
        "TotalDays", "TotalHours", "TotalMinutes", "TotalSeconds", "TotalMilliseconds", "Ticks", "HasValue", "DayOfWeek", "DayOfYear"
    };

    private enum Kind { Unknown, List, Array, Dictionary, StringBuilder, DateTime, String }

    private sealed record VarKind(Kind Kind, string Elem);

    private static readonly HashSet<string> StaticTypes = new(StringComparer.Ordinal)
    {
        "string", "String", "Math", "Convert", "DateTime", "Guid", "Environment", "Int32", "Int64", "Double", "Decimal",
        "int", "long", "double", "decimal", "bool", "char", "Console", "Path", "File", "Directory", "Regex", "Enumerable"
    };

    private sealed class Emitter
    {
        private readonly HashSet<string> _reassigned = new(StringComparer.Ordinal);
        private readonly Stack<string?> _catchVars = new();
        private readonly Dictionary<string, VarKind> _kinds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _sbOk = new(StringComparer.Ordinal);
        private readonly EmitOptions _options;
        private readonly HashSet<string> _declared = new(StringComparer.Ordinal);          // parameters + every local/loop/catch/lambda name
        private readonly HashSet<string> _blockedParams = new(StringComparer.Ordinal);     // event-argument parameters: no client counterpart
        private readonly Dictionary<string, string> _memberState = new(StringComparer.Ordinal);   // C# member name -> component state variable
        private readonly Dictionary<string, VarKind> _memberKinds = new(StringComparer.Ordinal);

        public Emitter(BlockSyntax body, EmitOptions options)
        {
            _options = options;
            var parameters = options.Parameters.ToList();
            if (CSharpTypeMapper.AnyReserved(parameters)) throw new UnsupportedSyntaxException("parameter name is a TypeScript reserved word");
            var hasEventArgs = parameters.Any(p => IsEventArgsType(p.Type));
            foreach (var prm in parameters)
            {
                _declared.Add(prm.Name);
                _kinds[prm.Name] = KindFromTypeText(prm.Type);
                // (object sender, EventArgs e): server event plumbing that React handlers do not receive.
                if (IsEventArgsType(prm.Type) || (hasEventArgs && prm.Type.Trim() == "object")) _blockedParams.Add(prm.Name);
            }
            if (options.Members is { } members)
            {
                foreach (var m in members.Where(m => m.Kind is MemberKind.Property or MemberKind.Field))
                {
                    var state = ToCamel(m.Name);
                    // A field that only backs a property is carried by the property's state variable (same rule as the member-state mapper).
                    var owner = m.Kind == MemberKind.Field
                        ? members.FirstOrDefault(p => p.Kind == MemberKind.Property
                            && string.Equals(p.Name, m.Name.TrimStart('_'), StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(p.Name, m.Name, StringComparison.Ordinal))
                        : null;
                    _memberState[m.Name] = owner is null ? state : ToCamel(owner.Name);
                    var kind = KindFromTypeText(m.Type);
                    _memberKinds[m.Name] = kind.Kind == Kind.StringBuilder ? new VarKind(Kind.Unknown, string.Empty) : kind;
                }
            }
            CollectKinds(body);
            ComputeStaleReads(body);
            // A member that is written and then read in this body is mirrored by a local (`cur_x`) that always holds the latest value,
            // so later reads see what C# would see instead of React's previous render. Control-property targets still fall back.
            foreach (var n in _staleReadNames.Where(n => _memberState.ContainsKey(n)).ToList())
            {
                _staleReadNames.Remove(n);
                _shadow.Add(n);
            }
            foreach (var name in _kinds.Where(k => k.Value.Kind == Kind.StringBuilder).Select(k => k.Key).ToList())
            {
                // A StringBuilder becomes a plain string variable, valid only while it is used through a few methods.
                var ok = body.DescendantNodes().OfType<IdentifierNameSyntax>().Where(i => i.Identifier.Text == name).All(i =>
                    i.Parent is MemberAccessExpressionSyntax { Name.Identifier.Text: var m } ma && ma.Expression == i
                    && (m is "Append" or "AppendLine" or "ToString" or "Clear" or "Length"));
                if (ok) _sbOk.Add(name);
                _reassigned.Add(name);
            }
            foreach (var node in body.DescendantNodes())
            {
                switch (node)
                {
                    case AssignmentExpressionSyntax { Left: IdentifierNameSyntax id }:
                        _reassigned.Add(id.Identifier.Text);
                        break;
                    case PostfixUnaryExpressionSyntax { Operand: IdentifierNameSyntax pid } p
                        when p.IsKind(SyntaxKind.PostIncrementExpression) || p.IsKind(SyntaxKind.PostDecrementExpression):
                        _reassigned.Add(pid.Identifier.Text);
                        break;
                    case PrefixUnaryExpressionSyntax { Operand: IdentifierNameSyntax qid } q
                        when q.IsKind(SyntaxKind.PreIncrementExpression) || q.IsKind(SyntaxKind.PreDecrementExpression):
                        _reassigned.Add(qid.Identifier.Text);
                        break;
                }
            }
        }

        private static string Ind(int level) => new(' ', level * 2);

        /// <summary>Members written in this body and also read after the write (or anywhere in a loop that writes them). Page members are
        /// React state, which only updates on the next render, so such a read would see the old value, unlike C#. These fall back.</summary>
        private readonly HashSet<string> _staleReadNames = new(StringComparer.Ordinal);
        private readonly SortedSet<string> _shadow = new(StringComparer.Ordinal);

        private string StateOf(string member) => _memberState.TryGetValue(member, out var st) ? st : ToCamel(member);
        private string ShadowVar(string member) => "cur_" + StateOf(member);

        /// <summary>`let cur_x = x;` for every shadowed member; emitted once at the top of the body.</summary>
        public string ShadowPrologue() =>
            string.Concat(_boundary.Select(b => $"// TODO: wire to real API — call to {b} not resolvable from IR\n"))
            + string.Concat(_shadow.Select(m => $"let {ShadowVar(m)} = {StateOf(m)};\n"));

        /// <summary>Calls and constructions of project code the IR cannot resolve (a repository, helper or BLL class). They become
        /// <c>boundaryCall</c>/<c>boundaryNew</c> mock stand-ins so the surrounding logic still translates and runs.</summary>
        private readonly SortedSet<string> _boundary = new(StringComparer.Ordinal);

        private static string BoundaryName(ExpressionSyntax e) =>
            System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(e.ToString(), @"<[^<>]*>", ""), @"\s+", "");

        private string BoundaryCall(string kind, string name, IEnumerable<string> args)
        {
            _boundary.Add(name);
            var quoted = "'" + name.Replace("'", "") + "'";
            return $"{kind}({string.Join(", ", new[] { quoted }.Concat(args))})";
        }

        /// <summary>The write of a (possibly shadowed) member: `setX(value)`, or `setX(cur_x = value)` so the local tracks it.</summary>
        private string MemberWrite(string member, string op, string value)
        {
            var setter = Setter(StateOf(member));
            if (_shadow.Contains(member))
            {
                var cur = ShadowVar(member);
                return op == "=" ? $"{setter}({cur} = {value})" : $"{setter}({cur} = {cur} {op[..^1]} {value})";
            }
            return op == "=" ? $"{setter}({value})" : $"{setter}(prev => prev {op[..^1]} {value})";
        }

        private string? StateMemberName(ExpressionSyntax e) => e switch
        {
            IdentifierNameSyntax id when IsMemberRef(id) => id.Identifier.Text,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } m => m.Name.Identifier.Text,
            _ => null
        };

        private void ComputeStaleReads(BlockSyntax body)
        {
            var writes = new List<(string Name, SyntaxNode Node)>();
            foreach (var node in body.DescendantNodes())
            {
                switch (node)
                {
                    case AssignmentExpressionSyntax a when StateMemberName(a.Left) is { } an:
                        writes.Add((an, a));
                        break;
                    case AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax { Expression: var ce } cm } ca
                        when ControlOf(ce) is { } cb && ControlTarget(cb, cm.Name.Identifier.Text) is { } ct:
                        writes.Add((ct, ca));
                        break;
                    case PostfixUnaryExpressionSyntax pf when (pf.IsKind(SyntaxKind.PostIncrementExpression) || pf.IsKind(SyntaxKind.PostDecrementExpression))
                        && StateMemberName(pf.Operand) is { } pn:
                        writes.Add((pn, pf));
                        break;
                    case PrefixUnaryExpressionSyntax pr when (pr.IsKind(SyntaxKind.PreIncrementExpression) || pr.IsKind(SyntaxKind.PreDecrementExpression))
                        && StateMemberName(pr.Operand) is { } qn:
                        writes.Add((qn, pr));
                        break;
                }
            }
            if (writes.Count == 0) return;

            static bool IsWriteTarget(SyntaxNode n) =>
                n.Parent is AssignmentExpressionSyntax a && a.Left == n
                || n.Parent is PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax;

            var reads = new List<(string Name, SyntaxNode Node)>();
            foreach (var node in body.DescendantNodes())
            {
                if (node is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } tm && !IsWriteTarget(tm))
                    reads.Add((tm.Name.Identifier.Text, tm));
                else if (node is IdentifierNameSyntax id && IsMemberRef(id) && !IsWriteTarget(id)
                    && !(id.Parent is MemberAccessExpressionSyntax pm && pm.Name == id))
                    reads.Add((id.Identifier.Text, id));
                else if (node is ElementAccessExpressionSyntax fea && FormRead(fea) is { } fr && ControlTarget(fr.Binding, fr.Prop) is { } ft)
                    reads.Add((ft, fea));
                else if (node is MemberAccessExpressionSyntax { Expression: var re } rm && ControlOf(re) is { } rb
                    && ControlTarget(rb, rm.Name.Identifier.Text) is { } rt
                    && (!IsWriteTarget(rm) || (rm.Parent is AssignmentExpressionSyntax { OperatorToken.Text: not "=" })))
                    reads.Add((rt, rm));   // a compound assignment (+=) reads the value it writes
            }

            foreach (var (name, write) in writes)
            {
                var loop = write.Ancestors().FirstOrDefault(a => a is ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax or ForEachStatementSyntax);
                foreach (var (readName, read) in reads)
                {
                    if (readName != name) continue;
                    if (read.SpanStart >= write.Span.End || (loop is not null && loop.Span.Contains(read.Span))) _staleReadNames.Add(name);
                }
            }
        }

        private static bool IsEventArgsType(string type) => type.Trim().EndsWith("EventArgs", StringComparison.Ordinal);

        private static VarKind KindFromTypeText(string type) =>
            string.IsNullOrWhiteSpace(type) ? new VarKind(Kind.Unknown, string.Empty) : KindFrom(SyntaxFactory.ParseTypeName(type.Trim()), null);

        /// <summary>The kind of a plain identifier: a parameter or local first, otherwise a page member of known type.</summary>
        private VarKind? KindEntry(ExpressionSyntax e)
        {
            if (e is not IdentifierNameSyntax id) return null;
            var name = id.Identifier.Text;
            if (_kinds.TryGetValue(name, out var local)) return local;
            if (!_declared.Contains(name) && _memberKinds.TryGetValue(name, out var member)) return member;
            return null;
        }

        private Kind KindOfName(ExpressionSyntax e) => KindEntry(e)?.Kind ?? Kind.Unknown;

        private string ElemOfName(ExpressionSyntax e) => KindEntry(e)?.Elem ?? string.Empty;

        /// <summary>A bare identifier that is a page property/field (not shadowed by a parameter or local), when members are known.</summary>
        private bool IsMemberRef(ExpressionSyntax e) =>
            e is IdentifierNameSyntax id && !_declared.Contains(id.Identifier.Text) && _memberState.ContainsKey(id.Identifier.Text);

        private string Setter(string stateName) => $"set{char.ToUpperInvariant(stateName[0])}{stateName[1..]}";

        /// <summary>The binding of a bare identifier that names a server control (and is not shadowed by a parameter or local), when controls are known.</summary>
        private ControlBinding? ControlOf(ExpressionSyntax e) =>
            _options.Controls is { } controls && e is IdentifierNameSyntax id && !_declared.Contains(id.Identifier.Text)
            && controls.TryGetValue(id.Identifier.Text, out var binding) ? binding : null;

        /// <summary>Identity of the state a control property lives in, so aliases (Text/Value) of one state variable count as the same target.</summary>
        private static string? ControlTarget(ControlBinding binding, string property) =>
            binding.Writes.TryGetValue(property, out var write) ? "control:" + write : null;

        private void CollectKinds(BlockSyntax body)
        {
            var conflicts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var decl in body.DescendantNodes().OfType<VariableDeclarationSyntax>())
            {
                foreach (var v in decl.Variables)
                {
                    var kind = KindFrom(decl.Type, v.Initializer?.Value);
                    var name = v.Identifier.Text;
                    if (_kinds.TryGetValue(name, out var existing) && existing != kind) conflicts.Add(name);
                    _kinds[name] = kind;
                }
            }
            // A name that is also a foreach/catch/lambda/out variable could mean something else in another scope.
            var others = body.DescendantNodes().Select(n => n switch
            {
                ForEachStatementSyntax fe => fe.Identifier.Text,
                CatchDeclarationSyntax cd => cd.Identifier.Text,
                ParameterSyntax ps => ps.Identifier.Text,
                SingleVariableDesignationSyntax sv => sv.Identifier.Text,
                _ => null
            }).Where(n => !string.IsNullOrEmpty(n));
            foreach (var n in others)
            {
                if (n is null) continue;
                if (_kinds.ContainsKey(n)) conflicts.Add(n);
                _declared.Add(n);
            }
            foreach (var n in _kinds.Keys.ToList()) _declared.Add(n);
            if (_declared.Any(CSharpTypeMapper.IsReservedWord)) throw new UnsupportedSyntaxException("a declared name is a TypeScript reserved word");
            foreach (var c in conflicts) _kinds[c] = new VarKind(Kind.Unknown, string.Empty);
        }

        private static VarKind KindFrom(TypeSyntax type, ExpressionSyntax? init)
        {
            static string Arg(TypeSyntax t, int i) => t is GenericNameSyntax g && g.TypeArgumentList.Arguments.Count > i
                ? g.TypeArgumentList.Arguments[i].ToString() : string.Empty;

            switch (type)
            {
                case GenericNameSyntax { Identifier.Text: "List" or "IList" or "ICollection" } g:
                    return new VarKind(Kind.List, Arg(g, 0));
                case GenericNameSyntax { Identifier.Text: "Dictionary" or "IDictionary" }:
                    return new VarKind(Kind.Dictionary, string.Empty);
                case ArrayTypeSyntax { RankSpecifiers.Count: 1 } at when at.RankSpecifiers[0].Sizes.Count == 1:
                    return new VarKind(Kind.Array, at.ElementType.ToString());
                case IdentifierNameSyntax { Identifier.Text: "StringBuilder" }:
                    return new VarKind(Kind.StringBuilder, string.Empty);
                case IdentifierNameSyntax { Identifier.Text: "DateTime" }:
                    return new VarKind(Kind.DateTime, string.Empty);
                case PredefinedTypeSyntax { Keyword.Text: "string" }:
                    return new VarKind(Kind.String, string.Empty);
                case IdentifierNameSyntax { IsVar: true } when init is not null:
                    return init switch
                    {
                        ObjectCreationExpressionSyntax { Type: GenericNameSyntax { Identifier.Text: "List" } g } => new VarKind(Kind.List, Arg(g, 0)),
                        ObjectCreationExpressionSyntax { Type: GenericNameSyntax { Identifier.Text: "Dictionary" } } => new VarKind(Kind.Dictionary, string.Empty),
                        ObjectCreationExpressionSyntax { Type: IdentifierNameSyntax { Identifier.Text: "StringBuilder" } } => new VarKind(Kind.StringBuilder, string.Empty),
                        ObjectCreationExpressionSyntax { Type: IdentifierNameSyntax { Identifier.Text: "DateTime" } } => new VarKind(Kind.DateTime, string.Empty),
                        ArrayCreationExpressionSyntax { Type: var at2 } => new VarKind(Kind.Array, at2.ElementType.ToString()),
                        MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "DateTime" }, Name.Identifier.Text: "Now" or "Today" or "UtcNow" } => new VarKind(Kind.DateTime, string.Empty),
                        InterpolatedStringExpressionSyntax => new VarKind(Kind.String, string.Empty),
                        LiteralExpressionSyntax l when l.IsKind(SyntaxKind.StringLiteralExpression) => new VarKind(Kind.String, string.Empty),
                        _ => new VarKind(Kind.Unknown, string.Empty)
                    };
                default:
                    return new VarKind(Kind.Unknown, string.Empty);
            }
        }

        private static Exception No(SyntaxNode node, string why) => new UnsupportedSyntaxException($"{why}: {node.Kind()}" + (Environment.GetEnvironmentVariable("WFM_TRACE_BAIL") == "1" ? " @ " + System.Text.RegularExpressions.Regex.Replace(node.ToString(), @"\s+", " ") : ""));

        // ---------------------------------------------------------------- statements

        public string Statement(StatementSyntax stmt, int level)
        {
            var ind = Ind(level);
            switch (stmt)
            {
                case EmptyStatementSyntax:
                    return string.Empty;

                case BlockSyntax block:
                    return Wrap($"{ind}", block.Statements, level);

                case ExpressionStatementSyntax es:
                    return $"{ind}{SideEffect(es.Expression)};";

                case ReturnStatementSyntax ret:
                    return ret.Expression is null ? $"{ind}return;" : $"{ind}return {Expr(ret.Expression)};";

                case IfStatementSyntax ifs:
                    return If(ifs, level);

                case LocalDeclarationStatementSyntax decl:
                    return Declaration(decl.Declaration, ind, forceLet: false);

                case ForStatementSyntax f:
                    return For(f, level);

                case ForEachStatementSyntax fe:
                    return ForEach(fe, level);

                case WhileStatementSyntax w:
                    return Header($"{ind}while ({Expr(w.Condition)}) ", w.Statement, level);

                case DoStatementSyntax d:
                    return $"{Header($"{ind}do ", d.Statement, level)} while ({Expr(d.Condition)});";

                case BreakStatementSyntax:
                    return $"{ind}break;";

                case ContinueStatementSyntax:
                    return $"{ind}continue;";

                case SwitchStatementSyntax sw:
                    return Switch(sw, level);

                case TryStatementSyntax t:
                    return Try(t, level);

                case ThrowStatementSyntax th:
                    return Throw(th, ind);

                case UsingStatementSyntax us:
                    return Using(us, level);

                default:
                    throw No(stmt, "statement not supported");
            }
        }

        private string Body(StatementSyntax stmt, int level)
        {
            var statements = stmt is BlockSyntax b ? b.Statements : new SyntaxList<StatementSyntax>().Add(stmt);
            return string.Join("\n", statements.Select(s => Statement(s, level + 1)).Where(l => l.Length > 0));
        }

        private string Wrap(string head, IEnumerable<StatementSyntax> statements, int level)
        {
            var body = string.Join("\n", statements.Select(s => Statement(s, level + 1)).Where(l => l.Length > 0));
            return body.Length == 0 ? $"{head}{{}}" : $"{head}{{\n{body}\n{Ind(level)}}}";
        }

        /// <summary>"header { body }" where the header already carries the indent and trailing space.</summary>
        private string Header(string header, StatementSyntax body, int level)
        {
            var text = Body(body, level);
            return text.Length == 0 ? $"{header}{{}}" : $"{header}{{\n{text}\n{Ind(level)}}}";
        }

        private string If(IfStatementSyntax ifs, int level)
        {
            var ind = Ind(level);
            var result = Header($"{ind}if ({Expr(ifs.Condition)}) ", ifs.Statement, level);
            if (ifs.Else is null) return result;
            if (ifs.Else.Statement is IfStatementSyntax elseIf)
                return $"{result} else {If(elseIf, level).TrimStart()}";
            return $"{result} else {Header(string.Empty, ifs.Else.Statement, level)}";
        }

        private string Declaration(VariableDeclarationSyntax decl, string ind, bool forceLet)
        {
            var lines = new List<string>();
            foreach (var v in decl.Variables)
            {
                var name = v.Identifier.Text;
                if (v.Initializer is null)
                {
                    lines.Add($"{ind}let {name}: any;");
                    continue;
                }
                if (_kinds.TryGetValue(name, out var vk) && vk.Kind == Kind.StringBuilder)
                {
                    if (!_sbOk.Contains(name)) throw No(v, "StringBuilder used beyond Append/AppendLine/ToString/Clear/Length");
                    if (v.Initializer.Value is not ObjectCreationExpressionSyntax { Type: IdentifierNameSyntax { Identifier.Text: "StringBuilder" } } sbNew
                        || sbNew.Initializer is not null || (sbNew.ArgumentList?.Arguments.Count ?? 0) > 1)
                        throw No(v, "StringBuilder initializer");
                    var first = sbNew.ArgumentList?.Arguments.FirstOrDefault()?.Expression;
                    var seed = first is null || first is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NumericLiteralExpression } ? "\"\"" : Expr(first);
                    lines.Add($"{ind}let {name} = {seed};");
                    continue;
                }
                var keyword = forceLet || _reassigned.Contains(name) ? "let" : "const";
                // A dictionary becomes a plain object; without an index-signature type, `d["k"]` fails strict TypeScript.
                var annotation = vk is { Kind: Kind.Dictionary } && v.Initializer.Value is ObjectCreationExpressionSyntax ? ": Record<string, any>" : string.Empty;
                lines.Add($"{ind}{keyword} {name}{annotation} = {Expr(v.Initializer.Value)};");
            }
            return string.Join("\n", lines);
        }

        private string For(ForStatementSyntax f, int level)
        {
            var ind = Ind(level);
            string init;
            if (f.Declaration is not null)
            {
                var parts = f.Declaration.Variables.Select(v =>
                    v.Initializer is null ? v.Identifier.Text : $"{v.Identifier.Text} = {Expr(v.Initializer.Value)}");
                init = $"let {string.Join(", ", parts)}";
            }
            else
            {
                init = string.Join(", ", f.Initializers.Select(SideEffect));
            }
            var cond = f.Condition is null ? string.Empty : Expr(f.Condition);
            var incr = string.Join(", ", f.Incrementors.Select(SideEffect));
            return Header($"{ind}for ({init}; {cond}; {incr}) ", f.Statement, level);
        }

        private string ForEach(ForEachStatementSyntax fe, int level)
        {
            var name = fe.Identifier.Text;
            if (KindOfName(fe.Expression) == Kind.Dictionary) throw No(fe, "iterating a Dictionary yields KeyValuePair");
            var keyword = _reassigned.Contains(name) ? "let" : "const";
            return Header($"{Ind(level)}for ({keyword} {name} of {Expr(fe.Expression)}) ", fe.Statement, level);
        }

        private string Switch(SwitchStatementSyntax sw, int level)
        {
            var ind = Ind(level);
            var sb = new StringBuilder();
            sb.Append($"{ind}switch ({Expr(sw.Expression)}) {{\n");
            foreach (var section in sw.Sections)
            {
                var labels = section.Labels.Select(l => l switch
                {
                    CaseSwitchLabelSyntax c => $"{Ind(level + 1)}case {Expr(c.Value)}:",
                    DefaultSwitchLabelSyntax => $"{Ind(level + 1)}default:",
                    _ => throw No(l, "switch pattern label not supported")
                }).ToList();
                var statements = section.Statements
                    .Where(s => s is not EmptyStatementSyntax)
                    .Select(s => Statement(s, level + 2)).Where(l => l.Length > 0).ToList();
                if (statements.Count == 0)
                {
                    sb.Append(string.Join("\n", labels)).Append('\n');
                    continue;
                }
                labels[^1] += " {";
                sb.Append(string.Join("\n", labels)).Append('\n');
                sb.Append(string.Join("\n", statements)).Append('\n');
                sb.Append($"{Ind(level + 1)}}}\n");
            }
            sb.Append($"{ind}}}");
            return sb.ToString();
        }

        private string Try(TryStatementSyntax t, int level)
        {
            var ind = Ind(level);
            if (t.Catches.Count > 1 || t.Catches.Any(c => c.Filter is not null))
                throw No(t, "multiple or filtered catch clauses not supported");

            var sb = new StringBuilder();
            sb.Append(Wrap($"{ind}try ", t.Block.Statements, level));
            foreach (var c in t.Catches)
            {
                var variable = c.Declaration?.Identifier.Text;
                _catchVars.Push(string.IsNullOrEmpty(variable) ? null : variable);
                try
                {
                    var head = string.IsNullOrEmpty(variable) ? " catch " : $" catch ({variable}: any) ";
                    sb.Append(Wrap(head, c.Block.Statements, level));
                }
                finally { _catchVars.Pop(); }
            }
            if (t.Finally is not null) sb.Append(Wrap(" finally ", t.Finally.Block.Statements, level));
            return sb.ToString();
        }

        private string Throw(ThrowStatementSyntax th, string ind)
        {
            if (th.Expression is null)
            {
                if (_catchVars.Count > 0 && _catchVars.Peek() is { } v) return $"{ind}throw {v};";
                throw No(th, "rethrow without a named catch variable");
            }
            if (th.Expression is ObjectCreationExpressionSyntax oc && oc.Type is IdentifierNameSyntax { Identifier.Text: var typeName }
                && typeName.EndsWith("Exception", StringComparison.Ordinal) && oc.Initializer is null)
            {
                var args = oc.ArgumentList is null ? string.Empty : string.Join(", ", oc.ArgumentList.Arguments.Select(a => Expr(a.Expression)));
                return $"{ind}throw new Error({args});";
            }
            return $"{ind}throw {Expr(th.Expression)};";
        }

        private string Using(UsingStatementSyntax us, int level)
        {
            // IDisposable disposal has no client meaning; the resource is declared in a scope that wraps the body.
            var ind = Ind(level);
            var inner = new List<string>();
            if (us.Declaration is not null) inner.Add(Declaration(us.Declaration, Ind(level + 1), forceLet: false));
            else if (us.Expression is not null) inner.Add($"{Ind(level + 1)}{SideEffectOrExpr(us.Expression)};");
            var body = Body(us.Statement, level);
            if (body.Length > 0) inner.Add(body);
            return inner.Count == 0 ? string.Empty : $"{ind}{{\n{string.Join("\n", inner)}\n{ind}}}";
        }

        // ------------------------------------------------------- side-effect expressions

        private static readonly HashSet<string> StyleOnlyControlProperties = new(StringComparer.Ordinal)
        {
            "ForeColor", "BackColor", "BorderColor", "BorderStyle", "BorderWidth", "Width", "Height", "Font", "ToolTip", "TabIndex",
            "AccessKey", "EnableViewState", "SkinID", "Style"
        };

        private string SideEffectOrExpr(ExpressionSyntax e) => e is AssignmentExpressionSyntax or InvocationExpressionSyntax ? SideEffect(e) : Expr(e);

        /// <summary>An expression used as a statement (or for-loop initializer/incrementor), without the semicolon.</summary>
        private string SideEffect(ExpressionSyntax expr)
        {
            switch (expr)
            {
                case InvocationExpressionSyntax inv:
                    return Invocation(inv, statementLevel: true);

                case AssignmentExpressionSyntax assign:
                    return Assignment(assign);

                case PostfixUnaryExpressionSyntax pf when pf.IsKind(SyntaxKind.PostIncrementExpression) || pf.IsKind(SyntaxKind.PostDecrementExpression):
                    if (IsMemberRef(pf.Operand))
                        return MemberWrite(((IdentifierNameSyntax)pf.Operand).Identifier.Text, pf.IsKind(SyntaxKind.PostIncrementExpression) ? "+=" : "-=", "1");
                    return $"{Expr(pf.Operand)}{pf.OperatorToken.Text}";

                case PrefixUnaryExpressionSyntax pr when pr.IsKind(SyntaxKind.PreIncrementExpression) || pr.IsKind(SyntaxKind.PreDecrementExpression):
                    if (IsMemberRef(pr.Operand))
                        return MemberWrite(((IdentifierNameSyntax)pr.Operand).Identifier.Text, pr.IsKind(SyntaxKind.PreIncrementExpression) ? "+=" : "-=", "1");
                    return $"{pr.OperatorToken.Text}{Expr(pr.Operand)}";

                default:
                    throw No(expr, "expression statement not supported");
            }
        }

        private string Assignment(AssignmentExpressionSyntax assign)
        {
            var op = assign.OperatorToken.Text;
            // `e.ExceptionHandled = true` / `e.KeepInEditMode = ...`: server event-pipeline flags with no client-side meaning.
            if (assign.Left is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax flagRecv, Name.Identifier.Text: "ExceptionHandled" or "KeepInEditMode" or "Cancel" } flag
                && _blockedParams.Contains(flagRecv.Identifier.Text))
                return $"void 0 /* {flagRecv.Identifier.Text}.{flag.Name.Identifier.Text} = ...: server event-pipeline flag */";
            // `ctl.Attributes["onclick"] = ...`: markup attributes added on the server (client script hooks); not component state.
            if (assign.Left is ElementAccessExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax attrCtl, Name.Identifier.Text: "Attributes" } }
                && ControlOf(attrCtl) is not null)
                return $"void 0 /* {attrCtl.Identifier.Text}.Attributes[...] set on the server: client attribute not applied */";
            if (assign.Left is IdentifierNameSyntax leftId && IsMemberRef(leftId))
            {
                // A page property/field is component state: assignments go through its setter.
                if (op is not ("=" or "+=" or "-=" or "*=" or "/=" or "%=" or "&=" or "|=" or "^=" or "<<=" or ">>="))
                    throw No(assign, "assignment operator on a member");
                return MemberWrite(leftId.Identifier.Text, op, Expr(assign.Right));
            }
            if (assign.Left is ElementAccessExpressionSyntax { Expression: var indexed } && IsMemberRef(indexed))
                throw No(assign, "mutating a member collection in place");
            if (op is "??=" ) return $"{Expr(assign.Left)} ??= {Expr(assign.Right)}";
            if (op is not ("=" or "+=" or "-=" or "*=" or "/=" or "%=" or "&=" or "|=" or "^=" or "<<=" or ">>="))
                throw No(assign, "assignment operator not supported");

            // Control property mutation resolved through the page's real control bindings.
            if (assign.Left is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax boundId } bma && ControlOf(boundId) is { } binding)
            {
                var prop = bma.Name.Identifier.Text;
                if (!binding.Writes.TryGetValue(prop, out var template))
                {
                    // Purely visual properties (colour, size, font, tooltip) have no component state; the write is kept as a comment.
                    if (StyleOnlyControlProperties.Contains(prop) && assign.IsKind(SyntaxKind.SimpleAssignmentExpression))
                        return $"void 0 /* {boundId.Identifier.Text}.{prop} = ... (style only, not held in state) */";
                    throw No(assign, $"control property '{prop}' is not held in component state");
                }
                var right = Expr(assign.Right);
                string value;
                if (op == "=") value = right;
                else if (binding.Reads.TryGetValue(prop, out var current))
                {
                    if (ControlTarget(binding, prop) is { } compoundTarget && _staleReadNames.Contains(compoundTarget))
                        throw No(assign, "compound assignment reads a control property that is written elsewhere in this body (React state updates on the next render)");
                    value = $"{current} {op[..^1]} {right}";
                }
                else throw No(assign, "compound assignment to a control property without a readable value");
                return template.Replace("{v}", value);
            }

            // With the page's controls known, an unbound name is not a control the generator holds state for.
            if (_options.Controls is not null && assign.Left is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax unbound }
                && !_declared.Contains(unbound.Identifier.Text) && !BlockedIdentifiers.Contains(unbound.Identifier.Text)
                && !IsMemberRef(unbound))
                throw No(assign, "assignment through a name that is not a known control, member or local");

            // Control property mutation: chkActive.Checked = true -> setChkActive(true)
            if (_options.Controls is null
                && assign.Left is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax control } ma
                && !_declared.Contains(control.Identifier.Text) && !BlockedIdentifiers.Contains(control.Identifier.Text))
            {
                var setter = $"set{char.ToUpperInvariant(control.Identifier.Text[0])}{control.Identifier.Text[1..]}";
                var prop = ma.Name.Identifier.Text;
                var right = Expr(assign.Right);
                if (prop is "Checked" or "SelectedIndex" or "SelectedValue")
                {
                    if (op != "=") throw No(assign, "compound assignment to a selection property");
                    return $"{setter}({right})";
                }
                if (prop is "Text" or "Visible" or "Enabled")
                {
                    var key = prop.ToLowerInvariant();
                    var value = op == "=" ? right : $"s.{key} {op[..^1]} {right}";
                    return $"{setter}(s => ({{ ...s, {key}: {value} }}))";
                }
            }

            // this.OrderBy = column -> setOrderBy(column)
            if (assign.Left is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } thisMember)
            {
                var member = thisMember.Name.Identifier.Text;
                return MemberWrite(member, op, Expr(assign.Right));
            }

            return $"{Expr(assign.Left)} {op} {Expr(assign.Right)}";
        }

        // ----------------------------------------------------------------- expressions

        public string Expr(ExpressionSyntax e)
        {
            switch (e)
            {
                case LiteralExpressionSyntax lit:
                    return Literal(lit);

                case InterpolatedStringExpressionSyntax interp:
                    return Interpolated(interp);

                case IdentifierNameSyntax id:
                    if (BlockedIdentifiers.Contains(id.Identifier.Text)) throw No(id, "server-side identifier");
                    if (UnmappedDotNetTypes.Contains(id.Identifier.Text)) throw No(id, ".NET type with no client equivalent");
                    if (KindOfName(id) == Kind.StringBuilder) throw No(id, "StringBuilder used as a value");
                    if (_blockedParams.Contains(id.Identifier.Text)) throw No(id, "event-argument parameter");
                    if (ControlOf(id) is not null) throw No(id, "server control used as a value or method receiver");
                    if (IsMemberRef(id))
                    {
                        if (_shadow.Contains(id.Identifier.Text)) return ShadowVar(id.Identifier.Text);
                        if (_staleReadNames.Contains(id.Identifier.Text)) throw No(id, "member read after it is written (React state updates on the next render)");
                        return _memberState[id.Identifier.Text];
                    }
                    return id.Identifier.Text;

                case ObjectCreationExpressionSyntax oc:
                    return ObjectCreation(oc);

                case ArrayCreationExpressionSyntax ac:
                    return ArrayCreation(ac);

                case ImplicitArrayCreationExpressionSyntax ia:
                    return ArrayLiteral(ia.Initializer);

                case InitializerExpressionSyntax ie when ie.IsKind(SyntaxKind.ArrayInitializerExpression):
                    return ArrayLiteral(ie);

                case ThisExpressionSyntax:
                    throw No(e, "bare 'this'");

                case ParenthesizedExpressionSyntax p:
                    return $"({Expr(p.Expression)})";

                case MemberAccessExpressionSyntax ma:
                    return MemberAccess(ma);

                case InvocationExpressionSyntax inv:
                    return Invocation(inv, statementLevel: false);

                case BinaryExpressionSyntax bin:
                    return Binary(bin);

                case PrefixUnaryExpressionSyntax pre when pre.IsKind(SyntaxKind.LogicalNotExpression)
                    || pre.IsKind(SyntaxKind.UnaryMinusExpression) || pre.IsKind(SyntaxKind.UnaryPlusExpression):
                    return $"{pre.OperatorToken.Text}{Expr(pre.Operand)}";

                case ConditionalExpressionSyntax c:
                    return $"{Expr(c.Condition)} ? {Expr(c.WhenTrue)} : {Expr(c.WhenFalse)}";

                case CastExpressionSyntax cast:
                    return Cast(cast);

                case ElementAccessExpressionSyntax ea:
                    if (ea.ArgumentList.Arguments.Count != 1 || ea.ArgumentList.Arguments[0].NameColon is not null)
                        throw No(ea, "multi-argument indexer");
                    if (RequestRoot(ea.Expression) is { } reqRoot) return RequestIndexer(ea, reqRoot);
                    return $"{Expr(ea.Expression)}[{Expr(ea.ArgumentList.Arguments[0].Expression)}]";

                case ConditionalAccessExpressionSyntax ca:
                    return ConditionalAccess(ca);

                case SimpleLambdaExpressionSyntax { ExpressionBody: { } sb } sl when sl.Modifiers.Count == 0:
                    return $"({sl.Parameter.Identifier.Text}) => {Expr(sb)}";

                case IsPatternExpressionSyntax isp:
                    return IsPattern(isp);

                default:
                    throw No(e, "expression not supported");
            }
        }

        private static string Literal(LiteralExpressionSyntax lit)
        {
            switch (lit.Kind())
            {
                case SyntaxKind.TrueLiteralExpression: return "true";
                case SyntaxKind.FalseLiteralExpression: return "false";
                case SyntaxKind.NullLiteralExpression: return "null";
                case SyntaxKind.StringLiteralExpression:
                case SyntaxKind.CharacterLiteralExpression:
                    return Quote(lit.Token.ValueText);
                case SyntaxKind.NumericLiteralExpression:
                    return Convert.ToString(lit.Token.Value, CultureInfo.InvariantCulture) ?? lit.Token.Text;
                default:
                    throw new UnsupportedSyntaxException($"literal not supported: {lit.Kind()}");
            }
        }

        private static string Quote(string value)
        {
            var sb = new StringBuilder("\"");
            foreach (var ch in value)
            {
                switch (ch)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < ' ') sb.Append($"\\u{(int)ch:x4}");
                        else sb.Append(ch);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        private string Interpolated(InterpolatedStringExpressionSyntax interp)
        {
            var sb = new StringBuilder("`");
            foreach (var part in interp.Contents)
            {
                switch (part)
                {
                    case InterpolatedStringTextSyntax text:
                        sb.Append(text.TextToken.ValueText.Replace("\\", "\\\\").Replace("`", "\\`").Replace("${", "\\${")
                            .Replace("\r", "\\r").Replace("\n", "\\n"));
                        break;
                    case InterpolationSyntax i when i.AlignmentClause is null && i.FormatClause is null:
                        sb.Append("${").Append(Expr(i.Expression)).Append('}');
                        break;
                    default:
                        throw No(part, "interpolation alignment or format string");
                }
            }
            return sb.Append('`').ToString();
        }

        /// <summary>A PascalCase name that is not a parameter, local, page member, server control or known type - so, with the page's controls
        /// known, it can only be a type the IR does not describe.</summary>
        private bool IsUnresolvedTypeName(IdentifierNameSyntax id)
        {
            var text = id.Identifier.Text;
            return _options.Controls is not null && text.Length > 0 && char.IsUpper(text[0])
                && !_declared.Contains(text) && !IsMemberRef(id) && ControlOf(id) is null && !_blockedParams.Contains(text)
                && !BlockedIdentifiers.Contains(text) && !StaticTypes.Contains(text) && !UnmappedDotNetTypes.Contains(text);
        }

        /// <summary>An identifier that is not a parameter, local, page member or server control: whatever it names lives outside this body.</summary>
        private bool IsFreeName(IdentifierNameSyntax id)
        {
            var text = id.Identifier.Text;
            return !_declared.Contains(text) && !IsMemberRef(id) && ControlOf(id) is null && !_blockedParams.Contains(text) && !BlockedIdentifiers.Contains(text);
        }

        /// <summary>The event parameter an expression ultimately reads: <c>sender</c> in <c>(sender as X)</c>, <c>((X)sender)</c>, <c>sender</c>.</summary>
        private static string? EventSource(ExpressionSyntax e) => e switch
        {
            IdentifierNameSyntax id => id.Identifier.Text,
            ParenthesizedExpressionSyntax p => EventSource(p.Expression),
            CastExpressionSyntax c => EventSource(c.Expression),
            BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AsExpression) => EventSource(b.Left),
            _ => null
        };

        private string MemberAccess(MemberAccessExpressionSyntax ma)
        {
            var name = ma.Name.Identifier.Text;
            // `Page.User.Identity.Name`, `HttpContext.Current.User.Identity.IsAuthenticated`: the request's signed-in user. The migrated app has a
            // demo identity (no production auth, V3.0), so the name is a fixed demo name and the user is always authenticated.
            // The row/button argument of a command event: `(sender as LinkButton).CommandArgument`, `((Button)sender).CommandArgument`,
            // `e.CommandArgument`. The handler receives it as its `commandArgument` parameter (declared by the caller).
            if (name == "CommandArgument" && EventSource(ma.Expression) is { } cmdSource && _blockedParams.Contains(cmdSource))
                return "commandArgument";
            if (RequestRoot(ma.Expression) == "Request" && name is "RawUrl" or "UserHostAddress")
                return name == "RawUrl" ? "(window.location.pathname + window.location.search)" : "'127.0.0.1' /* Request.UserHostAddress (demo) */";
            if (ma.Expression is IdentifierNameSyntax evId && _blockedParams.Contains(evId.Identifier.Text) && name == "Exception")
                return "(null as any) /* " + evId.Identifier.Text + ".Exception: the mock data layer does not fail */";
            var chain = System.Text.RegularExpressions.Regex.Replace(ma.ToString(), @"\s+", "");
            if (System.Text.RegularExpressions.Regex.IsMatch(chain, @"^(?:this\.)?(?:Page\.|HttpContext\.Current\.|Context\.)?User\.Identity\.(?:Name|IsAuthenticated)$")
                && ma.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Identity" })
                return (name == "Name" ? "'demo.user'" : "true") + " /* " + chain + " (demo identity) */";
            // `ddl.SelectedItem.Text`, `ddl.Items.Count`: a control that holds a list controller maps the chain through its binding.
            if (ma.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax chainCtl, Name.Identifier.Text: var chainInner }
                && ControlOf(chainCtl) is { } chainBinding && chainBinding.Reads.TryGetValue(chainInner + "." + name, out var chainRead))
                return chainRead;
            if (BlockedIdentifiers.Contains(name) && !(ma.Expression is IdentifierNameSyntax && ControlOf(ma.Expression) is { } exempt && exempt.Reads.ContainsKey(name)))
                throw No(ma, "server-side member");

            // Reading a server control's property: what it maps to depends on how the page declares that control's
            // state (a plain value or a { text, visible, enabled } model), which the emitter does not know. Fall through
            // to the next tier instead of guessing. Writes are handled by Assignment.
            if (ma.Expression is IdentifierNameSyntax && ControlOf(ma.Expression) is { } binding)
            {
                if (!binding.Reads.TryGetValue(name, out var read)) throw No(ma, $"control property '{name}' is not held in component state");
                if (ControlTarget(binding, name) is { } target && _staleReadNames.Contains(target))
                    throw No(ma, "control property read after it is written (React state updates on the next render)");
                return read;
            }
            if (ControlProperties.Contains(name) && ma.Expression is IdentifierNameSyntax cpId && !_declared.Contains(cpId.Identifier.Text))
                throw No(ma, "control property read needs the page's state model");

            if (DotNetOnlyMembers.Contains(name)) throw No(ma, ".NET-only member");

            // `ActorRoleType.Admin`: a constant of a type the IR does not carry (an enum, a static class). It becomes the member's name
            // as a string, so comparisons between such constants stay consistent, and is marked for review.
            {
                ExpressionSyntax chainRoot = ma.Expression;
                while (chainRoot is MemberAccessExpressionSyntax inner) chainRoot = inner.Expression;

                // `ActorRoleType.SysAdmin`, `Domain.ActorRoleType.SysAdmin`: a known enum member becomes its real value.
                var enumType = ma.Expression switch
                {
                    IdentifierNameSyntax i => i.Identifier.Text,
                    MemberAccessExpressionSyntax q => q.Name.Identifier.Text,
                    _ => null
                };
                if (enumType is not null && chainRoot is IdentifierNameSyntax freeRoot && IsFreeName(freeRoot)
                    && WebFormsMigrator.Translation.EnumCatalog.TryGet(enumType, name, out var enumValue))
                    return $"{enumValue} /* {enumType}.{name} */";

                // `Constants.MaxRows`, `AppSettings.DefaultPage`: a constant declared anywhere in the project becomes its real value.
                if (enumType is not null && chainRoot is IdentifierNameSyntax constRoot && IsFreeName(constRoot)
                    && WebFormsMigrator.Translation.EnumCatalog.TryGetConstant(enumType, name, out var constValue))
                    return $"{constValue} /* {enumType}.{name} */";

                if (chainRoot is IdentifierNameSyntax typeRoot && IsUnresolvedTypeName(typeRoot))
                {
                    _boundary.Add(BoundaryName(ma));
                    return "('" + name + "' as any)";
                }
            }

            if (ma.Expression is PredefinedTypeSyntax { Keyword.Text: "string" } or IdentifierNameSyntax { Identifier.Text: "String" })
                return name == "Empty" ? "\"\"" : throw No(ma, "static string member");

            if (ma.Expression is IdentifierNameSyntax { Identifier.Text: "DateTime" })
                return name switch
                {
                    "Now" or "UtcNow" => "new Date()",
                    "Today" => "((__d) => new Date(__d.getFullYear(), __d.getMonth(), __d.getDate()))(new Date())",
                    _ => throw No(ma, "DateTime member")
                };

            if (ma.Expression is IdentifierNameSyntax { Identifier.Text: "Math" })
                return name switch { "PI" => "Math.PI", "E" => "Math.E", _ => throw No(ma, "Math member") };

            if (ma.Expression is IdentifierNameSyntax { Identifier.Text: "Environment" })
                return name == "NewLine" ? "\"\\n\"" : throw No(ma, "Environment member");

            if (ma.Expression is IdentifierNameSyntax { Identifier.Text: "Guid" })
                return name == "Empty" ? "\"00000000-0000-0000-0000-000000000000\"" : throw No(ma, "Guid member");

            if (ma.Expression is PredefinedTypeSyntax { Keyword.Text: "int" } && name is "MaxValue" or "MinValue")
                return name == "MaxValue" ? "2147483647" : "-2147483648";
            if (ma.Expression is PredefinedTypeSyntax { Keyword.Text: "double" } && name is "MaxValue" or "MinValue")
                return name == "MaxValue" ? "Number.MAX_VALUE" : "-Number.MAX_VALUE";

            if (IsDateTimeExpr(ma.Expression))
            {
                var recv = Expr(ma.Expression);
                return name switch
                {
                    "Year" => $"{recv}.getFullYear()",
                    "Month" => $"({recv}.getMonth() + 1)",
                    "Day" => $"{recv}.getDate()",
                    "Hour" => $"{recv}.getHours()",
                    "Minute" => $"{recv}.getMinutes()",
                    "Second" => $"{recv}.getSeconds()",
                    _ => throw No(ma, "DateTime member not mapped")
                };
            }

            switch (KindOfName(ma.Expression))
            {
                case Kind.List when name == "Count":
                case Kind.Array when name == "Length":
                    return $"{Expr(ma.Expression)}.length";
                case Kind.Dictionary when name == "Count":
                    return $"Object.keys({Expr(ma.Expression)}).length";
                case Kind.Dictionary when name == "Keys":
                    return $"Object.keys({Expr(ma.Expression)})";
                case Kind.Dictionary when name == "Values":
                    return $"Object.values({Expr(ma.Expression)})";
                case Kind.StringBuilder when name == "Length" && ma.Expression is IdentifierNameSyntax sbId && _sbOk.Contains(sbId.Identifier.Text):
                    return $"{sbId.Identifier.Text}.length";
            }

            if (ma.Expression is IdentifierNameSyntax root && StaticTypes.Contains(root.Identifier.Text))
                throw No(ma, "static member not mapped");

            if (ma.Expression is ThisExpressionSyntax)
            {
                if (_shadow.Contains(name)) return ShadowVar(name);
                if (_staleReadNames.Contains(name)) throw No(ma, "member read after it is written (React state updates on the next render)");
                return ToCamel(name);
            }

            return name switch
            {
                "Length" => $"{Expr(ma.Expression)}.length",
                "Count" => throw No(ma, "'Count' is ambiguous without type information"),
                _ => $"{Expr(ma.Expression)}.{name}"
            };
        }

        private string ConditionalAccess(ConditionalAccessExpressionSyntax ca)
        {
            if (ca.WhenNotNull is MemberBindingExpressionSyntax mb)
                return $"{Expr(ca.Expression)}?.{mb.Name.Identifier.Text}";
            if (ca.WhenNotNull is InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax imb } inv)
            {
                var receiver = Expr(ca.Expression);
                var mapped = InstanceMethod(imb.Name.Identifier.Text, receiver, inv.ArgumentList.Arguments.Select(a => a.Expression).ToList(), optional: true);
                if (mapped is not null) return mapped;
            }
            throw No(ca, "conditional access shape");
        }

        private string IsPattern(IsPatternExpressionSyntax isp)
        {
            var left = Expr(isp.Expression);
            return isp.Pattern switch
            {
                ConstantPatternSyntax { Expression: LiteralExpressionSyntax l } when l.IsKind(SyntaxKind.NullLiteralExpression) => $"{left} == null",
                UnaryPatternSyntax { Pattern: ConstantPatternSyntax { Expression: LiteralExpressionSyntax l2 } } u
                    when u.OperatorToken.IsKind(SyntaxKind.NotKeyword) && l2.IsKind(SyntaxKind.NullLiteralExpression) => $"{left} != null",
                _ => throw No(isp, "pattern not supported")
            };
        }

        private string Cast(CastExpressionSyntax cast)
        {
            var inner = Expr(cast.Expression);
            var type = cast.Type.ToString();
            return type switch
            {
                "int" or "long" or "short" or "byte" or "double" or "float" or "decimal" or "uint" or "ulong" => $"Number({inner})",
                "string" => $"String({inner})",
                "bool" => $"Boolean({inner})",
                _ => $"({inner} as any)"
            };
        }

        private string ArrayLiteral(InitializerExpressionSyntax init) =>
            $"[{string.Join(", ", init.Expressions.Select(Expr))}]";

        private string ArrayCreation(ArrayCreationExpressionSyntax ac)
        {
            if (ac.Type.RankSpecifiers.Count != 1 || ac.Type.RankSpecifiers[0].Sizes.Count != 1) throw No(ac, "multi-dimensional or jagged array");
            if (ac.Initializer is not null) return ArrayLiteral(ac.Initializer);
            var fill = ac.Type.ElementType.ToString() switch
            {
                "int" or "long" or "short" or "byte" or "double" or "float" or "decimal" => "0",
                "bool" => "false",
                _ => "null"
            };
            return $"new Array({Expr(ac.Type.RankSpecifiers[0].Sizes[0])}).fill({fill})";
        }

        private string ObjectCreation(ObjectCreationExpressionSyntax oc)
        {
            var name = oc.Type switch
            {
                GenericNameSyntax g => g.Identifier.Text,
                IdentifierNameSyntax i => i.Identifier.Text,
                _ => throw No(oc, "object creation type")
            };
            var args = oc.ArgumentList?.Arguments.Select(a => a.Expression).ToList() ?? new List<ExpressionSyntax>();
            var init = oc.Initializer;

            switch (name)
            {
                case "List":
                    if (init is not null && (args.Count > 0 || init.Expressions.Any(e => e is AssignmentExpressionSyntax || e is InitializerExpressionSyntax)))
                        throw No(oc, "list initializer shape");
                    if (init is not null) return ArrayLiteral(init);
                    if (args.Count == 0) return "[]";
                    if (args.Count == 1 && args[0] is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NumericLiteralExpression }) return "[]";
                    if (args.Count == 1) return $"[...{Expr(args[0])}]";
                    throw No(oc, "list constructor");

                case "Dictionary":
                    if (args.Count != 0) throw No(oc, "dictionary constructor arguments");
                    if (init is null) return "{}";
                    var entries = new List<string>();
                    foreach (var e in init.Expressions)
                    {
                        switch (e)
                        {
                            case InitializerExpressionSyntax { Expressions.Count: 2 } pair:
                                entries.Add(Entry(pair.Expressions[0], pair.Expressions[1]));
                                break;
                            case AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax { ArgumentList.Arguments.Count: 1 } ie } a:
                                entries.Add(Entry(ie.ArgumentList.Arguments[0].Expression, a.Right));
                                break;
                            default:
                                throw No(e, "dictionary initializer entry");
                        }
                    }
                    return entries.Count == 0 ? "{}" : $"{{ {string.Join(", ", entries)} }}";

                case "DateTime":
                    if (init is not null) throw No(oc, "DateTime initializer");
                    if (args.Count is 3 or 6)
                    {
                        var parts = args.Select(Expr).ToList();
                        parts[1] = args[1] is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NumericLiteralExpression } lit
                            ? (Convert.ToInt32(lit.Token.Value, CultureInfo.InvariantCulture) - 1).ToString(CultureInfo.InvariantCulture)
                            : $"{parts[1]} - 1";
                        return $"new Date({string.Join(", ", parts)})";
                    }
                    throw No(oc, "DateTime constructor");

                default:
                    // A data class of the project: its real members with their real defaults, object-initializer values applied.
                    if (args.Count == 0 && WebFormsMigrator.Translation.EnumCatalog.TryGetShape(name, out var shape))
                    {
                        var values = new Dictionary<string, string>(shape, StringComparer.Ordinal);
                        if (init is not null)
                        {
                            foreach (var entry in init.Expressions)
                            {
                                if (entry is not AssignmentExpressionSyntax { Left: IdentifierNameSyntax prop } assign || !values.ContainsKey(prop.Identifier.Text))
                                    throw No(entry, "object initializer entry");
                                values[prop.Identifier.Text] = Expr(assign.Right);
                            }
                        }
                        return $"{{ {string.Join(", ", values.Select(p => $"{p.Key}: {p.Value}"))} }} /* new {name} */";
                    }
                    if (init is not null) throw No(oc, "object creation not mapped");
                    return BoundaryCall("boundaryNew", "new " + name, args.Select(Expr));
            }
        }

        private string Entry(ExpressionSyntax key, ExpressionSyntax value)
        {
            var k = key is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression or (int)SyntaxKind.NumericLiteralExpression } ? Expr(key) : $"[{Expr(key)}]";
            return $"{k}: {Expr(value)}";
        }

        private bool IsDateTimeExpr(ExpressionSyntax e) => e switch
        {
            IdentifierNameSyntax => KindOfName(e) == Kind.DateTime,
            MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "DateTime" }, Name.Identifier.Text: "Now" or "Today" or "UtcNow" } => true,
            ObjectCreationExpressionSyntax { Type: IdentifierNameSyntax { Identifier.Text: "DateTime" } } => true,
            ParenthesizedExpressionSyntax p => IsDateTimeExpr(p.Expression),
            _ => false
        };

        private string Binary(BinaryExpressionSyntax bin)
        {
            // Date equality is reference equality in JS, and date +/- yields a TimeSpan in C# but a number in JS.
            if ((IsDateTimeExpr(bin.Left) || IsDateTimeExpr(bin.Right))
                && bin.OperatorToken.Text is "==" or "!=" or "+" or "-")
                throw No(bin, "DateTime equality or arithmetic");
            if (bin.IsKind(SyntaxKind.AsExpression)) return Expr(bin.Left);
            if (bin.IsKind(SyntaxKind.IsExpression)) throw No(bin, "'is' type test");

            var left = Expr(bin.Left);
            var right = Expr(bin.Right);
            var op = bin.OperatorToken.Text;
            if (op is "==" or "!=")
            {
                // x == null in C# also covers a missing value, so compare loosely against null only.
                var nullCompare = bin.Left.IsKind(SyntaxKind.NullLiteralExpression) || bin.Right.IsKind(SyntaxKind.NullLiteralExpression);
                op = nullCompare ? op : op == "==" ? "===" : "!==";
            }
            return $"{left} {op} {right}";
        }

        // --------------------------------------------------------------- invocations

        /// <summary>A method call on something this body cannot translate: project code, not ASP.NET plumbing or a server control.</summary>
        private string BoundaryInvocation(InvocationExpressionSyntax inv, MemberAccessExpressionSyntax ma, List<ExpressionSyntax> argNodes)
        {
            var root = ma.Expression;
            while (root is MemberAccessExpressionSyntax inner) root = inner.Expression;
            if (root is InvocationExpressionSyntax) throw No(inv, "call not mapped");
            if (root is IdentifierNameSyntax rid && (BlockedIdentifiers.Contains(rid.Identifier.Text) || ControlOf(rid) is not null || _blockedParams.Contains(rid.Identifier.Text)))
                throw No(inv, "call not mapped");
            return BoundaryCall("boundaryCall", BoundaryName(inv.Expression), argNodes.Select(Expr));
        }

        private string Invocation(InvocationExpressionSyntax inv, bool statementLevel)
        {
            if (inv.ArgumentList.Arguments.Any(a => a.NameColon is not null || !a.RefKindKeyword.IsKind(SyntaxKind.None)))
                throw No(inv, "named, ref or out argument");
            var argNodes = inv.ArgumentList.Arguments.Select(a => a.Expression).ToList();
            string Args() => string.Join(", ", argNodes.Select(Expr));

            // `btn.Attributes.Add("onclick", "...")`: markup attributes added on the server (client script hooks); not component state.
            if (inv.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Add" or "Remove", Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "Attributes", Expression: IdentifierNameSyntax attrId } }
                && ControlOf(attrId) is not null)
                return $"void 0 /* {attrId.Identifier.Text}.Attributes: client attribute not applied */";

            // `grid.DataBind()`: the component re-renders from state, so there is nothing to call. `ctl.Focus()`: focus the element.
            if (inv.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax ctlId, Name.Identifier.Text: var ctlMethod }
                && argNodes.Count == 0 && ControlOf(ctlId) is not null)
            {
                if (ControlOf(ctlId)!.Methods is { } bound && bound.TryGetValue(ctlMethod, out var boundCall)) return boundCall;
                if (ctlMethod == "DataBind") return $"void 0 /* {ctlId.Identifier.Text}.DataBind(): rebinds from component state */";
                if (ctlMethod == "Focus") return $"document.getElementById('{ctlId.Identifier.Text}')?.focus()";
            }

            // `dv.ChangeMode(DetailsViewMode.Edit)`: a one-argument method the control binding maps (key `Name/1`, `{0}` = the argument).
            if (inv.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax ctl1, Name.Identifier.Text: var ctlMethod1 }
                && argNodes.Count == 1 && ControlOf(ctl1)?.Methods is { } oneArg && oneArg.TryGetValue(ctlMethod1 + "/1", out var oneArgCall))
                return oneArgCall.Replace("{0}", Expr(argNodes[0]));

            if (inv.Expression is MemberAccessExpressionSyntax { Expression: var reqRecv } reqCall && RequestRoot(reqRecv) is { } callRoot)
                return RequestCall(inv, callRoot, reqCall.Name.Identifier.Text, argNodes, statementLevel);

            switch (inv.Expression)
            {
                // Own methods: Foo(x) / this.Foo(x)
                case IdentifierNameSyntax { Identifier.Text: var own } when !BlockedIdentifiers.Contains(own) && !StaticTypes.Contains(own):
                    return Call(own, Args(), statementLevel);

                case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } thisCall:
                    return Call(thisCall.Name.Identifier.Text, Args(), statementLevel);

                case MemberAccessExpressionSyntax ma:
                    return StaticOrInstance(ma, argNodes, statementLevel) ?? BoundaryInvocation(inv, ma, argNodes);

                default:
                    throw No(inv, "call shape not supported");
            }
        }

        // ------------------------------------------------------- Request / Response / Server

        /// <summary>
        /// Which ASP.NET intrinsic an expression is: "Request", "Request.QueryString", "Request.Params", "Request.Form", "Response" or
        /// "Server" - written bare, through <c>HttpContext.Current</c>, or through <c>Page</c>/<c>this</c> - or null. A local or
        /// parameter of the same name is not the intrinsic.
        /// </summary>
        private string? RequestRoot(ExpressionSyntax e)
        {
            switch (e)
            {
                case IdentifierNameSyntax { Identifier.Text: "Request" or "Response" or "Server" } id when !_declared.Contains(id.Identifier.Text):
                    return id.Identifier.Text;
                case MemberAccessExpressionSyntax ma:
                    var n = ma.Name.Identifier.Text;
                    if (n is "Request" or "Response" or "Server" && IsPageOrHttpContext(ma.Expression)) return n;
                    if (n is "QueryString" or "Params" or "Form" or "Cookies" && RequestRoot(ma.Expression) == "Request") return "Request." + n;
                    return null;
                default:
                    return null;
            }
        }

        private bool IsPageOrHttpContext(ExpressionSyntax e) =>
            e is ThisExpressionSyntax
            || e is IdentifierNameSyntax { Identifier.Text: "Page" } && !_declared.Contains("Page")
            || e is MemberAccessExpressionSyntax { Name.Identifier.Text: "Current", Expression: IdentifierNameSyntax { Identifier.Text: "HttpContext" } };

        private static string QueryParamRead(string key) => $"new URLSearchParams(window.location.search).get({key})";

        /// <summary><c>Request["k"]</c>, <c>Request.QueryString["k"]</c>, <c>Request.Params["k"]</c>, <c>Request.Form["k"]</c>.</summary>
        private string RequestIndexer(ElementAccessExpressionSyntax ea, string root)
        {
            var keyNode = ea.ArgumentList.Arguments[0].Expression;
            switch (root)
            {
                case "Request" or "Request.QueryString" or "Request.Params":
                    // null when absent, like the original; the browser URL is the SPA's query string.
                    return QueryParamRead(Expr(keyNode));
                case "Request.Cookies":
                    // The cookie object (or null when absent), like HttpCookie: `.Value` is the decoded value.
                    return $"((__c) => __c ? ({{ Value: decodeURIComponent(__c[1]) }}) : null)(document.cookie.match(new RegExp('(?:^|; )' + String({Expr(keyNode)}).replace(/[.*+?^${{}}()|[\\]\\\\]/g, '\\\\$&') + '=([^;]*)')))";
                case "Request.Form":
                    if (FormRead(ea) is { } form)
                    {
                        if (ControlTarget(form.Binding, form.Prop) is { } target && _staleReadNames.Contains(target))
                            throw No(ea, "control value read after it is written (React state updates on the next render)");
                        return form.Binding.Reads[form.Prop];
                    }
                    throw No(ea, "Request.Form key is not a control with component state");
                default:
                    throw No(ea, "request member not mapped");
            }
        }

        /// <summary><c>Request.Form["txtName"]</c> is the posted value of that control; here, its component state. The key may be a
        /// unique id (<c>ctl00$txtName</c>): the last segment is the control id.</summary>
        private (ControlBinding Binding, string Prop)? FormRead(ElementAccessExpressionSyntax ea)
        {
            if (RequestRoot(ea.Expression) != "Request.Form") return null;
            if (ea.ArgumentList.Arguments.Count != 1 || ea.ArgumentList.Arguments[0].Expression is not LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } lit) return null;
            var key = lit.Token.ValueText;
            var id = key[(key.LastIndexOfAny(new[] { '$', ':' }) + 1)..];
            if (_options.Controls is null || !_options.Controls.TryGetValue(id, out var binding)) return null;
            foreach (var prop in new[] { "Text", "Value", "SelectedValue", "Checked" })
                if (binding.Reads.ContainsKey(prop)) return (binding, prop);
            return null;
        }

        private string RequestCall(InvocationExpressionSyntax inv, string root, string method, List<ExpressionSyntax> args, bool statementLevel)
        {
            if (root == "Request.QueryString" && method == "Get" && args.Count == 1)
                return QueryParamRead(Expr(args[0]));

            if ((root == "Response" && method == "Redirect") || (root == "Server" && method == "Transfer"))
            {
                if (!statementLevel || args.Count is < 1 or > 2) throw No(inv, "redirect call shape not supported");
                if (_options.ResolveRoute is not { } resolve) throw No(inv, "navigation is handled by the caller");

                // Response.Redirect(url) ends the request: nothing after it runs unless it was told not to end the response.
                var endsRequest = !(args.Count == 2 && args[1] is LiteralExpressionSyntax { Token.Value: false });
                if (endsRequest && !IsTerminalStatement(inv)) throw No(inv, "code after a redirect would still run in the browser");

                // The target's path part must be a literal so it can be resolved to a route; a query string may be built at runtime.
                var leaf = args[0];
                while (leaf is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } add) leaf = add.Left;
                if (leaf is not LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } lit) throw No(inv, "redirect target is not a literal");
                var text = lit.Token.ValueText;
                var isFull = args[0] == leaf;
                var q = text.IndexOf('?');
                if (!isFull && q < 0) throw No(inv, "redirect target is built at runtime");
                var path = q < 0 ? text : text[..q];

                if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("//", StringComparison.Ordinal))
                    return $"window.location.assign({Expr(args[0])})";

                var route = resolve(path) ?? throw No(inv, "redirect target page is not in this batch");
                var routeLit = "\"" + route.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
                if (isFull && q < 0) return $"navigate({routeLit})";
                // Keep the original query string: everything from '?' on in the evaluated target.
                return $"navigate({routeLit} + ({Expr(args[0])}).slice({q}))";
            }

            if (root == "Server" && args.Count == 1)
            {
                switch (method)
                {
                    case "HtmlEncode":
                        return $"String({Expr(args[0])}).replace(/&/g, \"&amp;\").replace(/</g, \"&lt;\").replace(/>/g, \"&gt;\").replace(/\"/g, \"&quot;\")";
                    case "UrlEncode":
                        return $"encodeURIComponent({Expr(args[0])}).replace(/%20/g, \"+\")";
                    case "UrlDecode":
                        return $"decodeURIComponent(String({Expr(args[0])}).replace(/\\+/g, \" \"))";
                }
            }

            throw No(inv, $"{root}.{method} has no client equivalent");
        }

        /// <summary>True when nothing can run after this statement in the method: it is last in its block, and so is each
        /// enclosing block or if-branch up to the method body (a loop, try, using or lambda around it makes it non-terminal).</summary>
        private static bool IsTerminalStatement(SyntaxNode node)
        {
            SyntaxNode cur = node.AncestorsAndSelf().OfType<StatementSyntax>().First();
            while (true)
            {
                switch (cur.Parent)
                {
                    case BlockSyntax block:
                        if (block.Statements.Last() != cur) return false;
                        if (block.Parent is MethodDeclarationSyntax or AccessorDeclarationSyntax) return true;
                        if (block.Parent is BlockSyntax or IfStatementSyntax or ElseClauseSyntax) { cur = block; continue; }
                        return false;
                    case IfStatementSyntax or ElseClauseSyntax:
                        cur = cur.Parent;
                        continue;
                    default:
                        return false;
                }
            }
        }

        private string Call(string name, string args, bool statementLevel)
        {
            if (_options.CallableMethods is { } callable && !callable.Contains(name))
                throw new UnsupportedSyntaxException($"call to '{name}', which is not a function inside the component");
            var camel = ToCamel(name);
            var isAsync = statementLevel && (name.StartsWith("Reload", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Save", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Load", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Fetch", StringComparison.OrdinalIgnoreCase));
            return $"{(isAsync ? "await " : string.Empty)}{camel}({args})";
        }

        private string? StaticOrInstance(MemberAccessExpressionSyntax ma, List<ExpressionSyntax> args, bool statementLevel)
        {
            var method = ma.Name.Identifier.Text;
            var typeName = ma.Expression switch
            {
                PredefinedTypeSyntax p => p.Keyword.Text,
                IdentifierNameSyntax id => id.Identifier.Text,
                _ => null
            };

            if (typeName is "string" or "String")
            {
                if (method == "Format" && args.Count >= 1 && args[0] is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } fmt)
                    return StringFormat(fmt.Token.ValueText, args.Skip(1).ToList());
                if (method == "Join" && args.Count == 2)
                    return $"Array.from({Expr(args[1])}).join({Expr(args[0])})";
                if (method is "IsNullOrEmpty" or "IsNullOrWhiteSpace" && args.Count == 1)
                {
                    var arg = Expr(args[0]);
                    var simple = args[0] is IdentifierNameSyntax or MemberAccessExpressionSyntax;
                    var operand = simple ? arg : $"({arg})";
                    return method == "IsNullOrEmpty" ? $"!{operand}" : $"!{operand}?.trim()";
                }
                return null;
            }

            switch (typeName)
            {
                case "Convert":
                    if (args.Count != 1) return null;
                    return method switch
                    {
                        "ToInt32" or "ToInt64" or "ToInt16" or "ToDouble" or "ToDecimal" or "ToSingle" => $"Number({Expr(args[0])})",
                        "ToString" => $"String({Expr(args[0])})",
                        "ToBoolean" => $"Boolean({Expr(args[0])})",
                        "ToDateTime" => $"new Date({Expr(args[0])})",
                        _ => null
                    };
                case "int" or "long" or "double" or "decimal" or "Int32" or "Int64" or "Double" or "Decimal":
                    return method == "Parse" && args.Count == 1 ? $"Number({Expr(args[0])})" : null;
                case "Math":
                    // Math.Round is deliberately unmapped: C# rounds half to even (2.5 -> 2), JavaScript half up (2.5 -> 3).
                    var mathName = method switch
                    {
                        "Max" or "Min" when args.Count == 2 => method.ToLowerInvariant(),
                        "Abs" or "Floor" or "Sqrt" or "Sign" or "Log10" or "Exp" or "Sin" or "Cos" or "Tan" when args.Count == 1 => method.ToLowerInvariant(),
                        "Truncate" when args.Count == 1 => "trunc",
                        "Ceiling" when args.Count == 1 => "ceil",
                        "Log" when args.Count == 1 => "log",
                        "Pow" when args.Count == 2 => "pow",
                        _ => null
                    };
                    return mathName is null ? null : $"Math.{mathName}({string.Join(", ", args.Select(Expr))})";
            }

            // Regex with a literal pattern (so it is known to be a plain pattern, not built at run time) and no options.
            if (typeName == "Regex" && args.Count >= 2 && args[1] is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression })
            {
                if (method == "Replace" && args.Count == 3 && args[2] is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression })
                    return $"String({Expr(args[0])}).replace(new RegExp({Expr(args[1])}, \"g\"), {Expr(args[2])})";
                if (method == "IsMatch" && args.Count == 2)
                    return $"new RegExp({Expr(args[1])}).test(String({Expr(args[0])}))";
            }
            if (typeName == "DateTime" && method == "Parse" && args.Count == 1) return $"new Date({Expr(args[0])})";
            if (typeName == "Guid" && method == "NewGuid" && args.Count == 0) return "crypto.randomUUID()";
            if (typeName == "char" && args.Count == 1)
            {
                var c = Expr(args[0]);
                return method switch
                {
                    "IsDigit" => $"/\\d/.test({c})",
                    "IsLetter" => $"/\\p{{L}}/u.test({c})",
                    "IsWhiteSpace" => $"/\\s/.test({c})",
                    "IsLetterOrDigit" => $"/[\\p{{L}}\\d]/u.test({c})",
                    _ => null
                };
            }

            if (typeName is not null && StaticTypes.Contains(typeName)) return null;
            if (ma.Expression is IdentifierNameSyntax rootId && BlockedIdentifiers.Contains(rootId.Identifier.Text)) return null;

            var kind = KindOfName(ma.Expression);
            if (kind == Kind.StringBuilder) return StringBuilderMethod(ma, method, args, statementLevel);
            if (kind is Kind.List or Kind.Array) return ListMethod(ma, method, args, statementLevel);
            if (kind == Kind.Dictionary) return DictionaryMethod(ma, method, args, statementLevel);
            if (IsDateTimeExpr(ma.Expression)) return DateTimeMethod(ma, method, args);

            return InstanceMethod(method, Expr(ma.Expression), args, optional: false);
        }

        private string? StringBuilderMethod(MemberAccessExpressionSyntax ma, string method, List<ExpressionSyntax> args, bool statementLevel)
        {
            if (ma.Expression is not IdentifierNameSyntax id || !_sbOk.Contains(id.Identifier.Text)) return null;
            var sb = id.Identifier.Text;
            if (method == "ToString" && args.Count == 0) return sb;
            if (!statementLevel) return null;   // chained Append(...).Append(...) needs the builder as a value
            return (method, args.Count) switch
            {
                ("Append", 1) => $"{sb} += {Expr(args[0])}",
                ("AppendLine", 0) => $"{sb} += \"\\n\"",
                ("AppendLine", 1) => $"{sb} += `${{{Expr(args[0])}}}\\n`",
                ("Clear", 0) => $"{sb} = \"\"",
                _ => null
            };
        }

        private string? ListMethod(MemberAccessExpressionSyntax ma, string method, List<ExpressionSyntax> args, bool statementLevel)
        {
            var list = Expr(ma.Expression);
            switch (method, args.Count)
            {
                case ("Contains", 1): return $"{list}.includes({Expr(args[0])})";
                case ("IndexOf", 1): return $"{list}.indexOf({Expr(args[0])})";
                case ("ToArray", 0): return $"[...{list}]";
            }
            if (!statementLevel || IsMemberRef(ma.Expression)) return null;   // void in C#; and a state array is never mutated in place
            switch (method, args.Count)
            {
                case ("Add", 1): return $"{list}.push({Expr(args[0])})";
                case ("AddRange", 1): return $"{list}.push(...{Expr(args[0])})";
                case ("Clear", 0): return $"{list}.length = 0";
                case ("Insert", 2): return $"{list}.splice({Expr(args[0])}, 0, {Expr(args[1])})";
                case ("RemoveAt", 1): return $"{list}.splice({Expr(args[0])}, 1)";
                case ("Reverse", 0): return $"{list}.reverse()";
                case ("Sort", 0):
                    var elem = ElemOfName(ma.Expression);
                    if (elem == "string") return $"{list}.sort()";
                    if (elem is "int" or "long" or "short" or "double" or "float" or "decimal") return $"{list}.sort((a, b) => a - b)";
                    return null;   // default comparer for other element types is not reproducible
            }
            return null;
        }

        private string? DictionaryMethod(MemberAccessExpressionSyntax ma, string method, List<ExpressionSyntax> args, bool statementLevel)
        {
            var d = Expr(ma.Expression);
            if (method == "ContainsKey" && args.Count == 1) return $"({Expr(args[0])} in {d})";
            if (!statementLevel || IsMemberRef(ma.Expression)) return null;
            return (method, args.Count) switch
            {
                ("Add", 2) => $"{d}[{Expr(args[0])}] = {Expr(args[1])}",
                ("Remove", 1) => $"delete {d}[{Expr(args[0])}]",
                ("Clear", 0) => $"Object.keys({d}).forEach((__k) => delete {d}[__k])",
                _ => null
            };
        }

        /// <summary>DateTime methods that are exact in JavaScript. AddMonths/AddYears are unmapped: month-end overflow differs.</summary>
        private string? DateTimeMethod(MemberAccessExpressionSyntax ma, string method, List<ExpressionSyntax> args)
        {
            if (args.Count != 1) return null;
            var recv = Expr(ma.Expression);
            var n = Expr(args[0]);
            return method switch
            {
                "AddDays" => $"((__d) => new Date(__d.getFullYear(), __d.getMonth(), __d.getDate() + ({n}), __d.getHours(), __d.getMinutes(), __d.getSeconds(), __d.getMilliseconds()))({recv})",
                "AddHours" => $"new Date(({recv}).getTime() + ({n}) * 3600000)",
                "AddMinutes" => $"new Date(({recv}).getTime() + ({n}) * 60000)",
                "AddSeconds" => $"new Date(({recv}).getTime() + ({n}) * 1000)",
                _ => null
            };
        }

        /// <summary>string.Format with a literal format and plain {n} placeholders becomes a template literal.</summary>
        private string StringFormat(string format, List<ExpressionSyntax> args)
        {
            var sb = new StringBuilder("`");
            var i = 0;
            while (i < format.Length)
            {
                var ch = format[i];
                if (ch == '{' && i + 1 < format.Length && format[i + 1] == '{') { sb.Append('{'); i += 2; continue; }
                if (ch == '}' && i + 1 < format.Length && format[i + 1] == '}') { sb.Append('}'); i += 2; continue; }
                if (ch == '{')
                {
                    var end = format.IndexOf('}', i);
                    var spec = end < 0 ? string.Empty : format[(i + 1)..end];
                    if (end < 0 || !int.TryParse(spec, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= args.Count)
                        throw new UnsupportedSyntaxException("string.Format placeholder with alignment, format string or missing argument");
                    sb.Append("${").Append(Expr(args[index])).Append('}');
                    i = end + 1;
                    continue;
                }
                if (ch == '}') throw new UnsupportedSyntaxException("string.Format unmatched brace");
                sb.Append(ch switch
                {
                    '\\' => "\\\\",
                    '`' => "\\`",
                    '\n' => "\\n",
                    '\r' => "\\r",
                    '$' when i + 1 < format.Length && format[i + 1] == '{' => "\\$",
                    _ => ch.ToString()
                });
                i++;
            }
            return sb.Append('`').ToString();
        }

        /// <summary>Instance string/number methods that exist with the same meaning in JavaScript.</summary>
        private string? InstanceMethod(string method, string receiver, List<ExpressionSyntax> args, bool optional)
        {
            var dot = optional ? "?." : ".";
            string A(int i) => Expr(args[i]);
            return (method, args.Count) switch
            {
                ("ToString", 0) => $"String({receiver})",
                ("ToLower" or "ToLowerInvariant", 0) => $"{receiver}{dot}toLowerCase()",
                ("ToUpper" or "ToUpperInvariant", 0) => $"{receiver}{dot}toUpperCase()",
                ("Trim", 0) => $"{receiver}{dot}trim()",
                ("TrimStart", 0) => $"{receiver}{dot}trimStart()",
                ("TrimEnd", 0) => $"{receiver}{dot}trimEnd()",
                ("Contains", 1) => $"{receiver}{dot}includes({A(0)})",
                ("StartsWith", 1) => $"{receiver}{dot}startsWith({A(0)})",
                ("EndsWith", 1) => $"{receiver}{dot}endsWith({A(0)})",
                ("IndexOf", 1) => $"{receiver}{dot}indexOf({A(0)})",
                ("Replace", 2) => $"{receiver}{dot}replaceAll({A(0)}, {A(1)})",
                ("Split", 1) => $"{receiver}{dot}split({A(0)})",
                ("Substring", 1) => $"{receiver}{dot}substring({A(0)})",
                ("PadLeft", 2) => $"{receiver}{dot}padStart({A(0)}, {A(1)})",
                ("PadRight", 2) => $"{receiver}{dot}padEnd({A(0)}, {A(1)})",
                ("Equals", 1) => $"{receiver} === {A(0)}",
                ("Equals", 2) when Comparison(args[1]) == "exact" => $"{receiver} === {A(0)}",
                ("Equals", 2) when Comparison(args[1]) == "ignore" => $"{receiver}{dot}toLowerCase() === {A(0)}.toLowerCase()",
                ("Contains", 2) when Comparison(args[1]) == "exact" => $"{receiver}{dot}includes({A(0)})",
                ("Contains", 2) when Comparison(args[1]) == "ignore" => $"{receiver}{dot}toLowerCase().includes({A(0)}.toLowerCase())",
                ("StartsWith", 2) when Comparison(args[1]) == "exact" => $"{receiver}{dot}startsWith({A(0)})",
                ("StartsWith", 2) when Comparison(args[1]) == "ignore" => $"{receiver}{dot}toLowerCase().startsWith({A(0)}.toLowerCase())",
                ("EndsWith", 2) when Comparison(args[1]) == "exact" => $"{receiver}{dot}endsWith({A(0)})",
                ("EndsWith", 2) when Comparison(args[1]) == "ignore" => $"{receiver}{dot}toLowerCase().endsWith({A(0)}.toLowerCase())",
                ("IndexOf", 2) when Comparison(args[1]) == "exact" => $"{receiver}{dot}indexOf({A(0)})",
                ("IndexOf", 2) when Comparison(args[1]) == "ignore" => $"{receiver}{dot}toLowerCase().indexOf({A(0)}.toLowerCase())",
                ("LastIndexOf", 1) => $"{receiver}{dot}lastIndexOf({A(0)})",
                ("ToCharArray", 0) => $"Array.from({receiver})",
                ("Substring", 2) when args[0] is LiteralExpressionSyntax or IdentifierNameSyntax => $"{receiver}{dot}slice({A(0)}, {A(0)} + {A(1)})",
                _ => null
            };
        }

        private static string? Comparison(ExpressionSyntax e) =>
            e is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "StringComparison" } } m
                ? (m.Name.Identifier.Text.EndsWith("IgnoreCase", StringComparison.Ordinal) ? "ignore"
                    : m.Name.Identifier.Text is "Ordinal" or "InvariantCulture" or "CurrentCulture" ? "exact" : null)
                : null;

        private static string ToCamel(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];
    }
}
