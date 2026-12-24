using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WebFormsMigrator.IR.Models;

namespace Migrator.Target.Core.Translation;

// Entry points for WinFormsTranspileHost: the same rules, driven one statement or expression at a time by the transpiler. Nothing here changes the translator's own flow.
internal sealed partial class MethodTranslator : IMethodTranslator
{
    private bool _hostPrepared;

    /// <summary>Registers the parameters and locals of the member once (what <see cref="TranslateBody"/> does before its first statement).</summary>
    internal void PrepareForHost(MethodDeclarationSyntax declaration)
    {
        if (_hostPrepared) return;
        _hostPrepared = true;
        foreach (var p in _method?.Parameters ?? new List<ParameterIr>())
        {
            _locals.Add(p.Name);
            if (p.Type == "ListViewItem") _itemLocals.Add(p.Name);
            if (p.Type == "TreeNode") _nodeLocals.Add(p.Name);
        }
        CollectLocals(declaration);
    }

    internal List<string> HostStatement(StatementSyntax s) => Stmt(s);

    internal string HostExpression(ExpressionSyntax e) => Ex(e);

    internal string HostIdentifier(string name) => Identifier(name);

    /// <summary>True when the statement is a simple statement with a Windows-specific API (Stmt bypasses it).</summary>
    internal bool HostBypass(StatementSyntax s) =>
        _scope.Bypass is { } rules && s is ExpressionStatementSyntax or LocalDeclarationStatementSyntax or ReturnStatementSyntax or ThrowStatementSyntax && rules.Match(s, IsKnownName) is not null;

    /// <summary>A name the page rules give a meaning to (control, project class, form, contract facade, tracked local, dialog/application API).</summary>
    internal bool IsPageName(string name)
    {
        if (_locals.Contains(name)) return _poisoned.Contains(name) || _itemLocals.Contains(name) || _nodeLocals.Contains(name) || _itemCollections.Contains(name) || _confirmLocals.Contains(name);
        if (IsGridEventArgument(name)) return true;
        if (_formLocals.ContainsKey(name) || _supportLocals.ContainsKey(name) || _rowLocals.ContainsKey(name) || _poisoned.Contains(name)) return true;
        if (_scope.Fields.ContainsKey(name)) return false;
        return _scope.Controls.Contains(name) || name == _scope.RootId || _scope.Support.ContainsKey(name) || _scope.Units.ContainsKey(name)
               || _scope.Vocabulary.IsFacade(name) || name is "MessageBox" or "DialogResult" or "Application" or "Properties" or "Cursor" or "Cursors";
    }

    /// <summary>A bare member of the form itself (`Close()`, `Text = ...`, `Refresh()`) that is not a local, field or declared function.</summary>
    internal bool IsFormMember(string name) =>
        !_locals.Contains(name) && !_scope.Fields.ContainsKey(name) && !_scope.Functions.ContainsKey(name)
        && (name is "Close" or "Hide" or "Show" or "ShowDialog" || NoOpCalls.Contains(name) || ModelProps.Contains(name) || VisualProps.Contains(name));

    internal bool IsOwnFunction(string name) => _scope.Functions.ContainsKey(name);

    internal bool IsOwnField(string name) => _scope.Fields.ContainsKey(name);

    internal bool IsFormUnit(string typeName) => _scope.Units.ContainsKey(typeName);
}
