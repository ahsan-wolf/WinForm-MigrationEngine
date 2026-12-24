using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Migrator.Transpiler;

// Entry points of the text API (TextSession): the statements of one member body, or one expression, without class or signature around them.
internal sealed partial class Translator
{
    private void BeginMember(string owner, string name)
    {
        _member = new MemberReport { File = _file, Type = owner, Member = name };
        _hoisted = new(); _pending = new(); _this = "this"; _catchVars.Clear(); _poisoned.Clear(); _nullTemps.Clear(); _stubOnFail = null;
        _currentType = _compilation.GetSymbolsWithName(owner, SymbolFilter.Type).OfType<INamedTypeSymbol>().FirstOrDefault();
    }

    public void TranslateMemberBody(MethodDeclarationSyntax method, string name, string owner, BodyResult result)
    {
        BeginMember(owner, name);
        var statements = method.Body?.Statements.ToList()
                         ?? (method.ExpressionBody is { } eb ? new List<StatementSyntax> { SyntaxFactory.ExpressionStatement(eb.Expression) } : new List<StatementSyntax>());
        try
        {
            foreach (var s in statements)
            {
                var lines = Stmt(s);
                result.Top++;
                var first = lines.FirstOrDefault(l => l.Length > 0);
                if (lines.Count > 0 && lines.All(l => l.StartsWith("//", StringComparison.Ordinal)))
                {
                    if (first is not null && first.StartsWith("// TODO", StringComparison.Ordinal)) result.Fallbacks++;
                    else if (first is not null && first.StartsWith("// dropped", StringComparison.Ordinal) || first is not null && first.StartsWith("// BYPASSED", StringComparison.Ordinal)) result.Dropped.Add(first);
                }
                result.Lines.AddRange(lines);
            }
            result.Status = _member.Status;
        }
        catch (Unsupported u)
        {
            result.Lines.Clear();
            result.Lines.AddRange(CommentOut(method, u.Message));
            result.Status = MemberStatus.NotTranslated;
            _member.Issues.Add(u.Message);
        }
        result.Issues.AddRange(_member.Issues);
        if (result.Top > 0 && result.Fallbacks == result.Top) result.Status = MemberStatus.NotTranslated;
    }

    public bool TryTranslateExpression(ExpressionSyntax expression, string owner, out string typeScript, out string reason)
    {
        BeginMember(owner, "<expression>");
        try { typeScript = Ex(expression); reason = ""; return true; }
        catch (Unsupported u) { typeScript = ""; reason = u.Message; return false; }
        catch (Dropped d) { typeScript = ""; reason = d.Message; return false; }
    }
}
