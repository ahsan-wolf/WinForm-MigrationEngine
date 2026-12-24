using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Migrator.Transpiler;

namespace Migrator.Target.Core.Translation;

/// <summary>
/// The page's meaning of names for the transpiler: statements and expressions that touch controls, dialogs, project classes, forms, contract facades
/// or the page's own functions and fields are answered by the built-in rules (<see cref="MethodTranslator"/>); everything else stays with the transpiler.
/// One host serves a page scope; <see cref="Begin"/> points it at the member being translated.
/// </summary>
internal sealed class WinFormsTranspileHost : ITranspileHost
{
    private MethodTranslator? _rules;
    private readonly string _owner;

    public WinFormsTranspileHost(string owner) { _owner = owner; }

    /// <summary>The built-in translator of the member being translated (it carries that member's locals and counters).</summary>
    public void Begin(MethodTranslator rules) => _rules = rules;

    // ------------------------------------------------------------------------------------------------ statements

    public HostResult? Statement(StatementSyntax statement, IHostServices services)
    {
        if (_rules is not { } rules) return null;
        if (statement.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { } declaration) rules.PrepareForHost(declaration);
        if (!Claims(statement, rules)) return null;
        // Stmt handles bypass, drops, wired-in-markup and fallbacks itself and never throws for C# it cannot translate.
        return HostResult.Statement(rules.HostStatement(statement));
    }

    private static bool Claims(StatementSyntax s, MethodTranslator rules)
    {
        if (rules.HostBypass(s)) return true;
        var parts = s switch
        {
            BlockSyntax or TryStatementSyntax or LabeledStatementSyntax or EmptyStatementSyntax => Array.Empty<SyntaxNode?>(),
            IfStatementSyntax i => new SyntaxNode?[] { i.Condition },
            WhileStatementSyntax w => new SyntaxNode?[] { w.Condition },
            DoStatementSyntax d => new SyntaxNode?[] { d.Condition },
            ForStatementSyntax f => new SyntaxNode?[] { f.Declaration }.Concat(f.Initializers).Append(f.Condition).Concat(f.Incrementors).ToArray(),
            ForEachStatementSyntax fe => new SyntaxNode?[] { fe.Type, fe.Expression },
            SwitchStatementSyntax sw => new SyntaxNode?[] { sw.Expression },
            UsingStatementSyntax u => new SyntaxNode?[] { u.Declaration, u.Expression },
            LockStatementSyntax l => new SyntaxNode?[] { l.Expression },
            _ => new SyntaxNode?[] { s }
        };
        return parts.Any(p => p is not null && Touches(p, rules));
    }

    /// <summary>True when the node mentions something the page rules translate.</summary>
    private static bool Touches(SyntaxNode node, MethodTranslator rules)
    {
        foreach (var n in node.DescendantNodesAndSelf())
        {
            switch (n)
            {
                case ThisExpressionSyntax:
                    return true;
                case IdentifierNameSyntax id when IsReference(id):
                    var name = id.Identifier.ValueText;
                    if (rules.IsPageName(name)) return true;
                    if (id.Parent is InvocationExpressionSyntax { Expression: var callee } && callee == id && (rules.IsOwnFunction(name) || rules.IsFormMember(name))) return true;
                    if (id.Parent is AssignmentExpressionSyntax a && a.Left == id && rules.IsFormMember(name)) return true;
                    break;
                case ObjectCreationExpressionSyntax oc when rules.IsFormUnit(TypeName(oc.Type)):
                    return true;
            }
        }
        return false;
    }

    private static bool IsReference(IdentifierNameSyntax id) => id.Parent switch
    {
        MemberAccessExpressionSyntax ma => ma.Expression == id,
        MemberBindingExpressionSyntax => false,
        NameColonSyntax or NameEqualsSyntax => false,
        QualifiedNameSyntax q => q.Right != id,
        _ => true
    };

    private static string TypeName(TypeSyntax t) => t switch
    {
        QualifiedNameSyntax q => TypeName(q.Right),
        GenericNameSyntax g => g.Identifier.ValueText,
        IdentifierNameSyntax i => i.Identifier.ValueText,
        _ => t.ToString()
    };

    // ----------------------------------------------------------------------------------------------- expressions

    public HostResult? Name(IdentifierNameSyntax name, ISymbol? symbol, IHostServices services)
    {
        if (_rules is not { } rules || !IsReference(name)) return null;
        var text = name.Identifier.ValueText;
        if (symbol is ILocalSymbol or IParameterSymbol or IRangeVariableSymbol) return rules.IsPageName(text) ? Ask(rules, name) : null;
        if (rules.IsOwnField(text) || rules.IsPageName(text)) return Ask(rules, name);
        return null;
    }

    public HostResult? MemberAccess(MemberAccessExpressionSyntax access, IHostServices services) =>
        _rules is { } rules && RootTouches(access, rules) ? Ask(rules, access) : null;

    public HostResult? Invocation(InvocationExpressionSyntax invocation, IHostServices services)
    {
        if (_rules is not { } rules) return null;
        if (invocation.Expression is IdentifierNameSyntax bare)
            return rules.IsOwnFunction(bare.Identifier.ValueText) || rules.IsFormMember(bare.Identifier.ValueText) ? Ask(rules, invocation) : null;
        return RootTouches(invocation.Expression, rules) ? Ask(rules, invocation) : null;
    }

    public HostResult? Assignment(AssignmentExpressionSyntax assignment, IHostServices services) =>
        _rules is { } rules && RootTouches(assignment.Left, rules) ? Ask(rules, assignment) : null;

    public HostResult? Creation(ExpressionSyntax creation, IHostServices services) =>
        _rules is { } rules && creation is ObjectCreationExpressionSyntax oc && rules.IsFormUnit(TypeName(oc.Type)) ? Ask(rules, creation) : null;

    /// <summary>The leftmost name of a member chain (`txtName.Text`, `list.Items.Add(x)`, `this.Close`) is something the page rules translate.</summary>
    private static bool RootTouches(ExpressionSyntax e, MethodTranslator rules)
    {
        while (true)
        {
            switch (e)
            {
                case ThisExpressionSyntax or BaseExpressionSyntax: return true;
                case MemberAccessExpressionSyntax m: e = m.Expression; continue;
                case InvocationExpressionSyntax i: e = i.Expression; continue;
                case ElementAccessExpressionSyntax el: e = el.Expression; continue;
                case ParenthesizedExpressionSyntax p: e = p.Expression; continue;
                case PostfixUnaryExpressionSyntax { Operand: var o } when o is not null: e = o; continue;
                case IdentifierNameSyntax id: return rules.IsPageName(id.Identifier.ValueText) || rules.IsFormMember(id.Identifier.ValueText) && id.Parent is not MemberAccessExpressionSyntax;
                default: return false;
            }
        }
    }

    private static HostResult Ask(MethodTranslator rules, ExpressionSyntax e)
    {
        try { return HostResult.Expression(e is IdentifierNameSyntax id ? rules.HostIdentifier(id.Identifier.ValueText) : rules.HostExpression(e)); }
        catch (Dropped d) { return HostResult.Drop(d.Message); }
        catch (WiredInMarkup w) { return HostResult.Drop(w.Message); }
        catch (Untranslatable u) { return HostResult.Untranslatable(u.Message, u.WireToRealApi); }
    }
}
