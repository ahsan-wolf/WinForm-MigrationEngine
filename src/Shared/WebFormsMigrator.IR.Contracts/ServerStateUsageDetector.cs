using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>The syntactic shape of one server-state access.</summary>
internal enum ServerStateAccess
{
    /// <summary><c>Store["key"]</c> (including <c>Session.Contents["key"]</c>).</summary>
    Index,
    /// <summary><c>Store.Method(...)</c> — Add/Remove/Insert/Get/Clear/Abandon...</summary>
    Call,
    /// <summary>Bare member access: <c>Session.Count</c>, <c>Session.Timeout = 30</c>, <c>Session.SessionID</c>.</summary>
    Member,
    /// <summary><c>Application.Lock()</c> / <c>UnLock()</c> — no client equivalent.</summary>
    Lock,
    /// <summary>The store itself passed along (<c>Helper(Session)</c>) — contents unknown.</summary>
    Argument
}

/// <summary>One use of an ASP.NET server-side state store inside code-behind or inline markup.</summary>
/// <param name="Store">Session, ViewState, Application or Cache.</param>
/// <param name="Key">String-literal key, or null when the key isn't a literal (or the access isn't by key).</param>
/// <param name="IsWrite">True for an assignment target or a mutating call (Add/Remove/Clear/Insert).</param>
/// <param name="MemberName">The code-behind member (or <c>markup:Id</c>) that contains the usage.</param>
/// <param name="Access">Syntactic shape of the access.</param>
/// <param name="Operation">Method or member name for <see cref="ServerStateAccess.Call"/>/<see cref="ServerStateAccess.Member"/>/<see cref="ServerStateAccess.Lock"/>.</param>
/// <param name="ClrType">Value type from a leading cast, <c>as</c>, <c>Convert.ToX</c>, <c>.ToString()</c> or an assigned literal, when visible.</param>
/// <param name="Fallback">Literal on the right of <c>??</c> when the read is null-coalesced.</param>
internal sealed record ServerStateUsage(
    string Store,
    string? Key,
    bool IsWrite,
    string MemberName,
    ServerStateAccess Access = ServerStateAccess.Index,
    string? Operation = null,
    string? ClrType = null,
    string? Fallback = null)
{
    public string Describe() => Access switch
    {
        ServerStateAccess.Member => $"{Store}.{Operation}",
        ServerStateAccess.Lock => $"{Store}.{Operation}()",
        ServerStateAccess.Argument => $"{Store} (passed as argument)",
        _ => Key is null ? $"{Store}[...]" : $"{Store}[\"{Key}\"]"
    };
}

/// <summary>A boolean code-behind member whose value comes from a Session key or a role-check call.</summary>
/// <param name="MemberName">The member (e.g. a property).</param>
/// <param name="Role">Role name — the <c>IsInRole</c> argument, or the Session key. Never derived from the member name.</param>
/// <param name="FromRoleCall">True when the role came from an <c>IsInRole("…")</c> call, false when from a Session key.</param>
internal sealed record RoleFlag(string MemberName, string Role, bool FromRoleCall);

/// <summary>
/// Finds ASP.NET server-state access (<c>Session</c>, <c>ViewState</c>, <c>Application</c>, <c>Cache</c>) in
/// code-behind member bodies and inline server blocks using Roslyn, so it can be mapped (V3.0) or disclosed
/// instead of silently ignored. Driven by the syntax tree only — never by member, page or key names.
/// </summary>
internal static class ServerStateUsageDetector
{
    private static readonly HashSet<string> Stores = new(StringComparer.Ordinal)
    {
        "Session", "ViewState", "Application", "Cache"
    };

    /// <summary>State-bag type names, so a local/field/parameter typed as one is tracked as that store.</summary>
    private static readonly Dictionary<string, string> TypeToStore = new(StringComparer.Ordinal)
    {
        ["HttpSessionState"] = "Session",
        ["HttpSessionStateBase"] = "Session",
        ["HttpApplicationState"] = "Application",
        ["HttpApplicationStateBase"] = "Application",
        ["StateBag"] = "ViewState"
    };

    private static readonly HashSet<string> MutatingCalls = new(StringComparer.Ordinal)
    {
        "Add", "Remove", "RemoveAt", "Clear", "Insert", "Abandon", "RemoveAll", "Set"
    };

    private static readonly Dictionary<string, string> ConvertTypes = new(StringComparer.Ordinal)
    {
        ["ToInt32"] = "int", ["ToInt64"] = "long", ["ToInt16"] = "short", ["ToString"] = "string",
        ["ToBoolean"] = "bool", ["ToDecimal"] = "decimal", ["ToDouble"] = "double", ["ToDateTime"] = "DateTime"
    };

    public static List<ServerStateUsage> Detect(PageIr ir)
    {
        var usages = new List<ServerStateUsage>();
        foreach (var member in ir.Members)
        {
            foreach (var text in new[] { member.Body, member.Initializer })
            {
                if (string.IsNullOrWhiteSpace(text)) continue;
                foreach (var usage in DetectInText(text, member.Name))
                {
                    if (!usages.Contains(usage)) usages.Add(usage);
                }
            }
        }
        foreach (var usage in DetectInMarkup(ir))
        {
            if (!usages.Contains(usage)) usages.Add(usage);
        }
        return usages;
    }

    /// <summary>Server blocks (<c>&lt;%= Session["X"] %&gt;</c>, <c>&lt;%# … %&gt;</c>) in attributes and raw markup.
    /// Blocks are located by delimiter scanning; the C# inside is analysed with Roslyn like a member body.</summary>
    internal static IEnumerable<ServerStateUsage> DetectInMarkup(PageIr ir)
    {
        if (ir.RootControl is null) yield break;
        var stack = new Stack<ControlNodeIr>();
        stack.Push(ir.RootControl);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            var owner = $"markup:{(string.IsNullOrEmpty(node.Id) ? node.TagName : node.Id)}";
            foreach (var text in node.Attributes.Values.Append(node.RawContent ?? string.Empty))
            {
                foreach (var code in ServerBlocks(text))
                    foreach (var usage in DetectInText(code, owner))
                        yield return usage;
            }
            foreach (var child in node.Children) stack.Push(child);
        }
    }

    /// <summary>The C# text of each <c>&lt;% … %&gt;</c> block in <paramref name="text"/> (directive/comment markers removed).</summary>
    internal static IEnumerable<string> ServerBlocks(string text)
    {
        var pos = 0;
        while (pos < text.Length)
        {
            var open = text.IndexOf("<%", pos, StringComparison.Ordinal);
            if (open < 0) yield break;
            var close = text.IndexOf("%>", open + 2, StringComparison.Ordinal);
            if (close < 0) yield break;
            var inner = text[(open + 2)..close];
            pos = close + 2;
            if (inner.StartsWith("--", StringComparison.Ordinal) || inner.StartsWith("@", StringComparison.Ordinal)) continue;
            if (inner.Length > 0 && inner[0] is '=' or '#' or ':') inner = inner[1..];
            if (!string.IsNullOrWhiteSpace(inner)) yield return inner;
        }
    }

    internal static IEnumerable<ServerStateUsage> DetectInText(string text, string memberName)
    {
        // A member body can be a block of statements, a bare statement list, or an expression (expression-bodied
        // properties). Wrapping it in a method and, as a fallback, an expression-bodied property covers both.
        var wrapped = $"class __C {{ void __M() {{ {text}\n}} object __P => {AsExpression(text)}; }}";
        var root = CSharpSyntaxTree.ParseText(wrapped).GetRoot();
        var aliases = CollectAliases(root);
        var seen = new HashSet<ServerStateUsage>();

        foreach (var node in root.DescendantNodes())
        {
            ServerStateUsage? usage = node switch
            {
                ElementAccessExpressionSyntax ea when StoreName(ea.Expression, aliases) is { } store =>
                    IndexUsage(store, ea, memberName),
                InvocationExpressionSyntax inv
                    when inv.Expression is MemberAccessExpressionSyntax ma && StoreName(ma.Expression, aliases) is { } store =>
                    CallUsage(store, ma.Name.Identifier.Text, inv, memberName),
                MemberAccessExpressionSyntax ma
                    when !IsInvocationTarget(ma) && !IsStorePassThrough(ma) && ma.Name.Identifier.Text != "Contents"
                         && StoreName(ma.Expression, aliases) is { } store =>
                    new ServerStateUsage(store, null, ma.Parent is AssignmentExpressionSyntax a && a.Left == ma,
                        memberName, ServerStateAccess.Member, ma.Name.Identifier.Text),
                ArgumentSyntax arg when StoreName(arg.Expression, aliases) is { } store =>
                    new ServerStateUsage(store, null, false, memberName, ServerStateAccess.Argument),
                _ => null
            };
            if (usage is not null && seen.Add(usage)) yield return usage;
        }
    }

    /// <summary>Boolean members whose getter/initializer reads a Session key or calls <c>IsInRole("…")</c>.
    /// The role is the call argument or the key — never the member name (project independence).</summary>
    public static List<RoleFlag> DetectRoleFlags(PageIr ir)
    {
        var flags = new List<RoleFlag>();
        foreach (var member in ir.Members)
        {
            if (member.Kind != MemberKind.Property || !IsBoolType(member.Type)) continue;
            foreach (var text in new[] { member.Body, member.Initializer })
            {
                if (string.IsNullOrWhiteSpace(text)) continue;
                var wrapped = $"class __C {{ void __M() {{ {text}\n}} object __P => {AsExpression(text)}; }}";
                var root = CSharpSyntaxTree.ParseText(wrapped).GetRoot();
                var aliases = CollectAliases(root);
                var found = new List<RoleFlag>();
                foreach (var node in root.DescendantNodes())
                {
                    if (node is InvocationExpressionSyntax inv
                        && inv.Expression is MemberAccessExpressionSyntax ma && ma.Name.Identifier.Text == "IsInRole"
                        && FirstLiteralArgument(inv.ArgumentList) is { } role)
                        found.Add(new RoleFlag(member.Name, role, true));
                    else if (node is ElementAccessExpressionSyntax ea && StoreName(ea.Expression, aliases) == "Session"
                             && LiteralKey(ea.ArgumentList) is { } key)
                        found.Add(new RoleFlag(member.Name, key, false));
                }
                foreach (var f in found.Distinct())
                    if (!flags.Contains(f)) flags.Add(f);
            }
        }
        return flags;
    }

    private static bool IsBoolType(string type) =>
        type is "bool" or "Boolean" or "System.Boolean" or "bool?" or "Boolean?";

    /// <summary>Locals, fields and parameters that hold a store: initialised from one (<c>var s = Session</c>) or
    /// declared with a state-bag type (<c>HttpSessionState s</c>). Single pass, name → store.</summary>
    private static Dictionary<string, string> CollectAliases(SyntaxNode root)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case VariableDeclarationSyntax decl:
                    var typeStore = TypeStore(decl.Type);
                    foreach (var v in decl.Variables)
                    {
                        var viaInit = v.Initializer is { } init ? StoreName(init.Value, aliases) : null;
                        var store = viaInit ?? typeStore;
                        if (store is not null) aliases[v.Identifier.Text] = store;
                    }
                    break;
                case ParameterSyntax p when p.Type is not null && TypeStore(p.Type) is { } ps:
                    aliases[p.Identifier.Text] = ps;
                    break;
            }
        }
        return aliases;
    }

    private static string? TypeStore(TypeSyntax type)
    {
        var name = type switch
        {
            IdentifierNameSyntax id => id.Identifier.Text,
            QualifiedNameSyntax q => q.Right.Identifier.Text,
            _ => null
        };
        return name is not null && TypeToStore.TryGetValue(name, out var store) ? store : null;
    }

    private static ServerStateUsage IndexUsage(string store, ElementAccessExpressionSyntax ea, string memberName)
    {
        var write = IsAssignmentTarget(ea);
        string? type = null, fallback = null;
        if (write && ea.Parent is AssignmentExpressionSyntax assign) type = LiteralType(assign.Right);
        else
        {
            // Climb through parentheses and a null-coalesce to find a cast / as / Convert.ToX / .ToString().
            SyntaxNode current = ea;
            if (current.Parent is BinaryExpressionSyntax bin && bin.IsKind(SyntaxKind.CoalesceExpression) && bin.Left == current)
            {
                fallback = bin.Right is LiteralExpressionSyntax lit ? lit.Token.Text : null;
                current = bin;
            }
            while (current.Parent is ParenthesizedExpressionSyntax) current = current.Parent;
            type = current.Parent switch
            {
                CastExpressionSyntax cast => cast.Type.ToString(),
                BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AsExpression) && b.Left == current => b.Right.ToString(),
                ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax conv } }
                    when conv.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "Convert" } } cm
                         && ConvertTypes.TryGetValue(cm.Name.Identifier.Text, out var ct) => ct,
                MemberAccessExpressionSyntax { Name.Identifier.Text: "ToString" } => "string",
                _ => null
            };
        }
        return new ServerStateUsage(store, LiteralKey(ea.ArgumentList), write, memberName,
            ServerStateAccess.Index, null, type, fallback);
    }

    private static ServerStateUsage CallUsage(string store, string method, InvocationExpressionSyntax inv, string memberName)
    {
        var access = method is "Lock" or "UnLock" ? ServerStateAccess.Lock : ServerStateAccess.Call;
        string? type = null;
        if (access == ServerStateAccess.Call && inv.ArgumentList.Arguments.Count > 1)
            type = LiteralType(inv.ArgumentList.Arguments[1].Expression);
        return new ServerStateUsage(store, access == ServerStateAccess.Lock ? null : FirstLiteralArgument(inv.ArgumentList),
            MutatingCalls.Contains(method), memberName, access, method, type);
    }

    private static string? LiteralType(ExpressionSyntax expr) => expr switch
    {
        LiteralExpressionSyntax l when l.IsKind(SyntaxKind.StringLiteralExpression) => "string",
        LiteralExpressionSyntax l when l.IsKind(SyntaxKind.TrueLiteralExpression) || l.IsKind(SyntaxKind.FalseLiteralExpression) => "bool",
        LiteralExpressionSyntax l when l.IsKind(SyntaxKind.NumericLiteralExpression) =>
            l.Token.ValueText.Contains('.') ? "double" : "int",
        _ => null
    };

    private static bool IsInvocationTarget(MemberAccessExpressionSyntax ma) =>
        ma.Parent is InvocationExpressionSyntax inv && inv.Expression == ma;

    /// <summary>True when <paramref name="ma"/> is only a qualifier of a store (<c>HttpContext.Current.Session</c>).</summary>
    private static bool IsStorePassThrough(MemberAccessExpressionSyntax ma) =>
        Stores.Contains(ma.Name.Identifier.Text);

    /// <summary>Name of the store when the expression is <c>Session</c>, <c>this.Session</c>, <c>Page.Session</c>,
    /// <c>HttpContext.Current.Session</c>, <c>Session.Contents</c>, an alias of one, and so on — the last identifier
    /// decides, so any qualifier works.</summary>
    private static string? StoreName(ExpressionSyntax expr, IReadOnlyDictionary<string, string> aliases) => expr switch
    {
        IdentifierNameSyntax id when Stores.Contains(id.Identifier.Text) => id.Identifier.Text,
        IdentifierNameSyntax id when aliases.TryGetValue(id.Identifier.Text, out var s) => s,
        MemberAccessExpressionSyntax ma when Stores.Contains(ma.Name.Identifier.Text) => ma.Name.Identifier.Text,
        MemberAccessExpressionSyntax { Name.Identifier.Text: "Contents" } ma => StoreName(ma.Expression, aliases),
        ParenthesizedExpressionSyntax p => StoreName(p.Expression, aliases),
        CastExpressionSyntax c => StoreName(c.Expression, aliases),
        _ => null
    };

    private static bool IsAssignmentTarget(ElementAccessExpressionSyntax ea) =>
        ea.Parent is AssignmentExpressionSyntax a && a.Left == ea
        || ea.Parent is PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax;

    private static string? LiteralKey(BracketedArgumentListSyntax args) =>
        args.Arguments.Count == 1 && args.Arguments[0].Expression is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression)
            ? lit.Token.ValueText
            : null;

    private static string? FirstLiteralArgument(ArgumentListSyntax args) =>
        args.Arguments.Count > 0 && args.Arguments[0].Expression is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression)
            ? lit.Token.ValueText
            : null;

    /// <summary>The text as an expression when it looks like one (no statement terminators or braces outside the
    /// expression); otherwise a harmless <c>null</c> so the wrapper still parses.</summary>
    private static string AsExpression(string text)
    {
        var t = text.Trim().TrimEnd(';').Trim();
        if (t.StartsWith("=>", StringComparison.Ordinal)) t = t[2..].Trim();
        return SyntaxFactory.ParseExpression(t).ContainsDiagnostics ? "null" : t;
    }

    /// <summary>Review comment block for a component, one line per distinct store/key. Same text for React and Angular.</summary>
    public static string BuildReviewComment(IReadOnlyList<ServerStateUsage> usages, string indent = "")
    {
        if (usages.Count == 0) return string.Empty;
        var sb = new System.Text.StringBuilder();
        sb.Append(indent).Append("// TODO: server state not mapped — the original read/wrote ASP.NET state; review before relying on it.\n");
        foreach (var g in usages.GroupBy(u => u.Describe()).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var kinds = string.Join("/", g.Select(u => u.IsWrite ? "write" : "read").Distinct().OrderBy(k => k, StringComparer.Ordinal));
            var where = string.Join(", ", g.Select(u => u.MemberName).Distinct(StringComparer.Ordinal));
            sb.Append(indent).Append($"//   {g.Key} ({kinds}) in {where}\n");
        }
        return sb.ToString();
    }

    public static void AppendReadmeSection(System.Text.StringBuilder sb, IReadOnlyList<ServerStateUsage> usages)
    {
        if (usages.Count == 0) return;
        sb.Append("## Unmapped server state (Session / ViewState / Application / Cache)\n\n");
        sb.Append("The code-behind uses ASP.NET server-side state that could not be mapped to a state store (non-literal key, ");
        sb.Append("passed-along store, or a shape with no client equivalent). The original C# stays as a comment and the related ");
        sb.Append("members get plain local defaults.\n\n");
        sb.Append("| Store | Key | Access | Member |\n|---|---|---|---|\n");
        foreach (var u in usages.OrderBy(u => u.Store, StringComparer.Ordinal).ThenBy(u => u.Key, StringComparer.Ordinal))
        {
            sb.Append($"| {u.Store} | {(u.Key is null ? "(non-literal)" : $"`{u.Key}`")} | {(u.IsWrite ? "write" : "read")} | `{u.MemberName}` |\n");
        }
        sb.Append('\n');
    }
}
