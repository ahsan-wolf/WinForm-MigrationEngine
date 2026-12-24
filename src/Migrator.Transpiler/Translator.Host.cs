using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Migrator.Transpiler;

// The optional host (ITranspileHost): asked first about statements and about names, member accesses, calls, assignments and creations.
internal sealed partial class Translator
{
    /// <summary>Text input has no placeholder declarations: a name that does not resolve ends its statement as a commented original + TODO instead of emitting code that cannot compile.</summary>
    public bool StrictUnresolved { get; set; }

    SemanticModel IHostServices.Model => _model;

    string IHostServices.Translate(ExpressionSyntax expression) => Ex(expression);

    IReadOnlyList<string> IHostServices.Arguments(ArgumentListSyntax arguments, IMethodSymbol? method) => Args(arguments.Arguments, method);

    /// <summary>The host's text for an expression node, null when it leaves the node to the transpiler. A drop or failure ends the enclosing statement.</summary>
    private string? HostExpression(ExpressionSyntax e)
    {
        var host = Host!;
        HostResult? r = e switch
        {
            IdentifierNameSyntax id => host.Name(id, SymbolOf(id), this),
            MemberAccessExpressionSyntax ma => host.MemberAccess(ma, this),
            InvocationExpressionSyntax inv => host.Invocation(inv, this),
            AssignmentExpressionSyntax a => host.Assignment(a, this),
            ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax => host.Creation(e, this),
            _ => null
        };
        if (r is null) return null;
        switch (r.Type)
        {
            case HostResult.Kind.Expression: return Parenthesize(e, r.Text);
            case HostResult.Kind.Drop: throw new Dropped(r.Text);
            case HostResult.Kind.Fail: throw new Unsupported(r.Text, r.WireToRealApi);
            default: throw new Unsupported("a host answered an expression with statement lines");
        }
    }

    private static string Parenthesize(ExpressionSyntax e, string text)
    {
        if (!text.Contains(' ') || text.Length > 1 && text[0] == '(' && text[^1] == ')' && Enclosed(text)) return text;
        var needs = e.Parent switch
        {
            MemberAccessExpressionSyntax m => m.Expression == e,
            InvocationExpressionSyntax i => i.Expression == e,
            ElementAccessExpressionSyntax el => el.Expression == e,
            PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or CastExpressionSyntax or BinaryExpressionSyntax => true,
            ConditionalExpressionSyntax c => c.Condition == e,
            _ => false
        };
        return needs ? "(" + text + ")" : text;
    }

    /// <summary>True when the first parenthesis of the text closes at its end (`(a) + (b)` is not enclosed).</summary>
    private static bool Enclosed(string text)
    {
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0 && i < text.Length - 1) return false;
        }
        return true;
    }

    /// <summary>The host's lines for a statement; null when it leaves the statement to the transpiler.</summary>
    private List<string>? HostStatement(StatementSyntax s)
    {
        var r = Host!.Statement(s, this);
        if (r is null) return null;
        return r.Type switch
        {
            HostResult.Kind.Lines => r.Lines.ToList(),
            HostResult.Kind.Drop => throw new Dropped(r.Text),
            HostResult.Kind.Fail => throw new Unsupported(r.Text, r.WireToRealApi),
            _ => throw new Unsupported("a host answered a statement with an expression")
        };
    }
}
