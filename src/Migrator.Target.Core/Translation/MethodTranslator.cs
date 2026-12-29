using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Migrator.Target.Core.Generation;
using Migrator.Target.Core.Ir;
using WebFormsMigrator.IR.Models;

namespace Migrator.Target.Core.Translation;

/// <summary>
/// Syntax-directed C# -> TypeScript for one method body. Deterministic and conservative: any statement it cannot translate faithfully
/// stays as a commented original plus a TODO (CLAUDE.md §6) and never aborts the method. Names follow the page conventions:
/// controls are `vm.&lt;id&gt;.&lt;prop&gt;`, fields are `f.&lt;name&gt;`, dialogs are `dialog`, the service is `&lt;instance&gt;.&lt;Facade&gt;.&lt;Method&gt;`.
/// </summary>
internal sealed partial class MethodTranslator
{
    private static readonly HashSet<string> ModelProps = new(StringComparer.Ordinal) { "Text", "Enabled", "Visible", "Checked", "Value", "ReadOnly" };

    /// <summary>Appearance-only members: no behaviour to migrate. Assignments are dropped with a comment (layout comes from Dock/Location facts).</summary>
    private static readonly HashSet<string> VisualProps = new(StringComparer.Ordinal)
    {
        "Anchor", "Dock", "Size", "Location", "Font", "ForeColor", "BackColor", "BackgroundImage", "BackgroundImageLayout", "Cursor", "Icon",
        "TabIndex", "TabStop", "Padding", "Margin", "Width", "Height", "AutoSize", "Image", "ImageIndex", "ImageAlign", "TextAlign", "FlatStyle",
        "BorderStyle", "MinimumSize", "MaximumSize", "StartPosition", "WindowState", "FormBorderStyle", "ShowInTaskbar", "TopMost", "Opacity",
        "ControlBox", "MaximizeBox", "MinimizeBox", "AutoScroll", "ToolTipText", "ClientSize", "Left", "Top", "Right", "Bottom",
        "SmallImageList", "LargeImageList", "StateImageList", "View", "FullRowSelect", "GridLines", "HideSelection", "HeaderStyle", "Scrollable"
    };

    /// <summary>Calls with no behaviour in the browser (repaint, layout batching, focus): dropped with a comment.</summary>
    private static readonly HashSet<string> NoOpCalls = new(StringComparer.Ordinal)
    {
        "Refresh", "Invalidate", "Update", "BeginUpdate", "EndUpdate", "SuspendLayout", "ResumeLayout", "PerformLayout", "Focus"
    };

    private static readonly Dictionary<string, string> ListItemProps = new(StringComparer.Ordinal)
    {
        ["Text"] = "text", ["Checked"] = "checked", ["Selected"] = "selected", ["Tag"] = "tag", ["Name"] = "name", ["ImageKey"] = "imageKey", ["ImageIndex"] = "imageIndex"
    };

    private static readonly JsonSerializerOptions JsonOut = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly PageScope _scope;
    private readonly MemberIr? _method;
    private readonly bool _constantContext;
    private readonly HashSet<string> _locals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _formLocals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _dialogResultAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dialogResultVariables = new(StringComparer.Ordinal);

    /// <summary>Locals holding an instance of a project (support) class: `BankMaster m = new BankMaster();` / `var m = new BankMaster();` -> their methods are called on the instance.</summary>
    private readonly Dictionary<string, string> _supportLocals = new(StringComparer.Ordinal);
    private readonly HashSet<string> _confirmLocals = new(StringComparer.Ordinal);
    private readonly HashSet<string> _catchVars = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dataRowLocals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _dataRowColumns = new(StringComparer.Ordinal);
    private readonly HashSet<string> _nullableLocals = new(StringComparer.Ordinal);
    private readonly HashSet<string> _eventArguments = new(StringComparer.Ordinal);

    /// <summary>Locals and parameters that hold a ListViewItem (declared as one, or initialised from a ListView collection).</summary>
    private readonly HashSet<string> _itemLocals = new(StringComparer.Ordinal);

    /// <summary>Locals that hold a DataGridViewRow -> the id of the grid the row belongs to (`foreach (DataGridViewRow r in grid.Rows)`, `var r = grid.CurrentRow`).</summary>
    private readonly Dictionary<string, string> _rowLocals = new(StringComparer.Ordinal);

    /// <summary>Locals and parameters that hold a TreeNode (declared as one, or looped over a Nodes collection).</summary>
    private readonly HashSet<string> _nodeLocals = new(StringComparer.Ordinal);

    /// <summary>Locals initialised from lv.Items / lv.SelectedItems / lv.CheckedItems (arrays of items).</summary>
    private readonly HashSet<string> _itemCollections = new(StringComparer.Ordinal);

    /// <summary>The expression statement's own invocation: its value is unused, so `Items.Add(x)` can be a plain push.</summary>
    private InvocationExpressionSyntax? _statementCall;

    /// <summary>Locals whose declaration could not be translated: anything depending on them falls back too (no dangling references).</summary>
    private readonly HashSet<string> _poisoned = new(StringComparer.Ordinal);

    /// <summary>Locals declared with a type that has no TypeScript counterpart (ListViewItem, TreeNode, StringBuilder, ...): any member access falls back.</summary>
    private readonly HashSet<string> _opaqueLocals = new(StringComparer.Ordinal);
    private readonly HashSet<string> _comboItemTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DataSetMapping> _dataSetLocals = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dataTableLocals = new(StringComparer.Ordinal);

    /// <summary>Locals assigned (or incremented, or passed by ref/out) after their declaration; the rest become `const`.</summary>
    private readonly HashSet<string> _reassigned = new(StringComparer.Ordinal);
    private readonly List<string> _after = new();
    private string? _pendingResult;

    public List<string> Reasons { get; } = new();
    public List<string> Bypasses { get; } = new();
    public int Todos { get; private set; }

    public MethodTranslator(PageScope scope, MemberIr? method, bool constantContext = false)
    {
        _scope = scope;
        _method = method;
        _constantContext = constantContext;
    }

    // ------------------------------------------------------------------------------------------------- entry points

    /// <summary>Translates the method body into statement lines. top = top-level statements; fallbacks = how many of them fell back entirely.</summary>
    public List<string> TranslateBody(out int top, out int fallbacks)
    {
        top = 0;
        fallbacks = 0;
        var body = _method?.Body;
        if (string.IsNullOrWhiteSpace(body)) return new List<string>();

        var tree = CSharpSyntaxTree.ParseText("class __W { void __M() " + body + " }");
        var declaration = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().First();
        var statements = declaration.Body?.Statements.ToList()
                         ?? (declaration.ExpressionBody is { } eb ? new List<StatementSyntax> { SyntaxFactory.ExpressionStatement(eb.Expression) } : new List<StatementSyntax>());

        foreach (var p in _method!.Parameters)
        {
            _locals.Add(p.Name);
            if (p.Type == "ListViewItem") _itemLocals.Add(p.Name);
            if (p.Type == "TreeNode") _nodeLocals.Add(p.Name);
        }
        if (_method.Parameters.Count == 2 && _method.Parameters[0].Type == "object")
            _eventArguments.Add(_method.Parameters[1].Name);
        CollectLocals(declaration);

        var lines = new List<string>();
        foreach (var s in statements)
        {
            var translated = Stmt(s);
            top++;
            if (translated.Count > 0 && translated.All(l => l.StartsWith("//", StringComparison.Ordinal)) && translated[0].StartsWith("// TODO", StringComparison.Ordinal))
                fallbacks++;
            lines.AddRange(translated);
        }
        return lines;
    }

    private string UniqueGeneratedName(string preferred)
    {
        var name = preferred;
        var suffix = 2;
        while (_locals.Contains(name) || _formLocals.ContainsKey(name) || _scope.Fields.ContainsKey(name) || _scope.Controls.Contains(name))
            name = preferred + suffix++;
        _locals.Add(name);
        return name;
    }

    /// <summary>Translates a stand-alone constant expression (field initializer, parameter default). Throws <see cref="Untranslatable"/> when it is not constant-like.</summary>
    public string TranslateConstant(string expression) => Ex(SyntaxFactory.ParseExpression(expression), top: true);

    private void CollectLocals(SyntaxNode root)
    {
        foreach (var v in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (v.Initializer?.Value is ObjectCreationExpressionSyntax oc && _scope.Units.ContainsKey(SimpleTypeName(oc.Type)))
                _formLocals[v.Identifier.ValueText] = SimpleTypeName(oc.Type);
            else
            {
                _locals.Add(v.Identifier.ValueText);
                if (v.Parent is VariableDeclarationSyntax vd)
                {
                    var declared = vd.Type.IsVar ? (v.Initializer?.Value as ObjectCreationExpressionSyntax)?.Type.ToString() : vd.Type.ToString();
                    if (declared is not null && _scope.Support.TryGetValue(declared[(declared.LastIndexOf('.') + 1)..], out var instanceClass) && !instanceClass.IsEnum && !instanceClass.Ir.IsStatic)
                        _supportLocals[v.Identifier.ValueText] = instanceClass.Name;
                    if (v.Initializer?.Value is { } rowInit && (vd.Type.IsVar || vd.Type.ToString() == "DataGridViewRow") && GridOfRow(rowInit) is { } rowGrid) _rowLocals[v.Identifier.ValueText] = rowGrid;
                    else if (IsOpaqueType(vd.Type)) _opaqueLocals.Add(v.Identifier.ValueText);
                }
                if (v.Parent is VariableDeclarationSyntax { Type: IdentifierNameSyntax { Identifier.ValueText: "ListViewItem" } }) _itemLocals.Add(v.Identifier.ValueText);
                if (v.Parent is VariableDeclarationSyntax { Type: IdentifierNameSyntax { Identifier.ValueText: "TreeNode" } }) _nodeLocals.Add(v.Identifier.ValueText);
            }
        }

        var comboItems = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (call.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Add", Expression: MemberAccessExpressionSyntax collection })
                continue;
            if (collection.Name.Identifier.ValueText == "Items"
                && ControlOf(collection.Expression) is { } comboId && _scope.Combos.Contains(comboId))
            {
                foreach (var arg in call.ArgumentList.Arguments)
                    if (arg.Expression is IdentifierNameSyntax item) comboItems.Add(item.Identifier.ValueText);
            }
        }
        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Add", Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SubItems", Expression: IdentifierNameSyntax owner } }
                && comboItems.Contains(owner.Identifier.ValueText))
            {
                foreach (var arg in call.ArgumentList.Arguments)
                    if (arg.Expression is IdentifierNameSyntax item) comboItems.Add(item.Identifier.ValueText);
            }
        }

        foreach (var v in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (!comboItems.Contains(v.Identifier.ValueText)
                || v.Initializer?.Value is not ObjectCreationExpressionSyntax { Initializer: { } initializer } creation
                || _scope.Support.ContainsKey(SimpleTypeName(creation.Type))
                || !initializer.Expressions.OfType<AssignmentExpressionSyntax>()
                    .Any(a => a.Left is IdentifierNameSyntax { Identifier.ValueText: "Text" }))
                continue;

            _itemLocals.Add(v.Identifier.ValueText);
            _opaqueLocals.Remove(v.Identifier.ValueText);
            _comboItemTypes.Add(SimpleTypeName(creation.Type));
        }

        foreach (var v in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (v.Initializer?.Value is ConditionalExpressionSyntax conditional
                && (conditional.WhenTrue.IsKind(SyntaxKind.NullLiteralExpression) || conditional.WhenFalse.IsKind(SyntaxKind.NullLiteralExpression)))
                _nullableLocals.Add(v.Identifier.ValueText);

            if (v.Initializer?.Value is ElementAccessExpressionSyntax selection && ComboSelectedSubItemAccess(selection) is not null)
            {
                _itemLocals.Add(v.Identifier.ValueText);
                _opaqueLocals.Remove(v.Identifier.ValueText);
            }
        }

        foreach (var v in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (v.Parent is not VariableDeclarationSyntax declaration || v.Initializer?.Value is not { } initialValue)
                continue;
            var declaredType = declaration.Type.IsVar
                ? (initialValue as ObjectCreationExpressionSyntax)?.Type.ToString()
                : declaration.Type.ToString();
            if (declaredType is null) continue;
            var simpleType = declaredType[(declaredType.LastIndexOf('.') + 1)..];
            var callExpression = initialValue;
            while (callExpression is ParenthesizedExpressionSyntax parenthesized) callExpression = parenthesized.Expression;
            if (simpleType == "DataTable")
            {
                _dataTableLocals.Add(v.Identifier.ValueText);
                if (DataSourceGrid(initialValue) is { } grid)
                {
                    _nullableLocals.Add(v.Identifier.ValueText);
                    if (_scope.DataTableColumns.TryGetValue(grid, out var columns))
                        _scope.DataTableColumns[v.Identifier.ValueText] = columns;
                }
            }
            if (simpleType == "DataRow")
                _dataRowLocals.Add(v.Identifier.ValueText);

            if (callExpression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call })
            {
                var supportClass = SupportInstanceOf(call.Expression) ?? SupportTypeOf(call.Expression);
                if (supportClass is not null)
                {
                    var argumentCount = ((InvocationExpressionSyntax)callExpression).ArgumentList.Arguments.Count;
                    if (simpleType == "DataSet" && _scope.Service?.DataSetResult(supportClass.Name, call.Name.Identifier.ValueText, argumentCount) is { } dataSet)
                        _dataSetLocals[v.Identifier.ValueText] = dataSet;
                    else if (simpleType == "DataTable" && _scope.Service?.DataTableResult(supportClass.Name, call.Name.Identifier.ValueText, argumentCount) is not null)
                        _dataTableLocals.Add(v.Identifier.ValueText);

                    if (call.Name.Identifier.ValueText == "NewRow"
                        && DataTableName(call.Expression) is { } tableName
                        && _scope.DataTableColumns.TryGetValue(tableName, out var columns))
                        _dataRowColumns[v.Identifier.ValueText] = columns;
                }
                else if (call.Name.Identifier.ValueText == "NewRow"
                         && DataTableName(call.Expression) is { } tableName
                         && _scope.DataTableColumns.TryGetValue(tableName, out var columns))
                    _dataRowColumns[v.Identifier.ValueText] = columns;
            }
            else if (initialValue is ElementAccessExpressionSyntax row && DataTableRowsName(row.Expression) is { } rowTable
                     && _scope.DataTableColumns.TryGetValue(rowTable, out var rowColumns))
                _dataRowColumns[v.Identifier.ValueText] = rowColumns;
        }

        foreach (var v in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (v.Initializer?.Value is not InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "NewRow" } newRow
                }
                || DataTableName(newRow.Expression) is not { } tableName
                || !_scope.DataTableColumns.TryGetValue(tableName, out var columns))
                continue;
            _dataRowLocals.Add(v.Identifier.ValueText);
            _dataRowColumns[v.Identifier.ValueText] = columns;
        }
        foreach (var assignment in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (assignment.Left is not IdentifierNameSyntax target
                || !_dataRowLocals.Contains(target.Identifier.ValueText)
                || assignment.Right is not InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "NewRow" } newRow
                }
                || DataTableName(newRow.Expression) is not { } tableName
                || !_scope.DataTableColumns.TryGetValue(tableName, out var columns))
                continue;
            _dataRowColumns[target.Identifier.ValueText] = columns;
        }

        foreach (var loop in root.DescendantNodes().OfType<ForEachStatementSyntax>())
        {
            if (loop.Type.ToString().Split('.').Last() != "DataRow") continue;
            var columns = DataTableRowsName(loop.Expression) is { } tableName
                ? _scope.DataTableColumns.GetValueOrDefault(tableName)
                : loop.Expression is MemberAccessExpressionSyntax
                    {
                        Name.Identifier.ValueText: "Rows",
                        Expression: ElementAccessExpressionSyntax dataSetTable
                    }
                    && DataSetTableMapping(dataSetTable)?.Columns is { Count: > 0 } dataSetColumns
                        ? dataSetColumns
                        : null;
            if (columns is { Count: > 0 })
            {
                _dataRowLocals.Add(loop.Identifier.ValueText);
                _dataRowColumns[loop.Identifier.ValueText] = columns;
            }
        }

        foreach (var a in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            if (a.Left is IdentifierNameSyntax target) _reassigned.Add(target.Identifier.ValueText);
        foreach (var u in root.DescendantNodes().OfType<PrefixUnaryExpressionSyntax>().Where(u => u.IsKind(SyntaxKind.PreIncrementExpression) || u.IsKind(SyntaxKind.PreDecrementExpression)))
            if (u.Operand is IdentifierNameSyntax t1) _reassigned.Add(t1.Identifier.ValueText);
        foreach (var u in root.DescendantNodes().OfType<PostfixUnaryExpressionSyntax>())
            if (u.Operand is IdentifierNameSyntax t2) _reassigned.Add(t2.Identifier.ValueText);
        foreach (var arg in root.DescendantNodes().OfType<ArgumentSyntax>().Where(x => !x.RefKindKeyword.IsKind(SyntaxKind.None)))
            if (arg.Expression is IdentifierNameSyntax t3) _reassigned.Add(t3.Identifier.ValueText);

        foreach (var f in root.DescendantNodes().OfType<ForEachStatementSyntax>())
        {
            _locals.Add(f.Identifier.ValueText);
            if (f.Type.ToString().Split('.').Last() == "DataRow") _dataRowLocals.Add(f.Identifier.ValueText);
            if ((f.Type.IsVar || f.Type.ToString() == "DataGridViewRow") && RowsCollectionGrid(f.Expression) is { } loopGrid) _rowLocals[f.Identifier.ValueText] = loopGrid;
            else if (IsOpaqueType(f.Type)) _opaqueLocals.Add(f.Identifier.ValueText);
            if (f.Type is IdentifierNameSyntax { Identifier.ValueText: "ListViewItem" }) _itemLocals.Add(f.Identifier.ValueText);
            if (f.Type is IdentifierNameSyntax { Identifier.ValueText: "TreeNode" } || f.Type.IsVar && f.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Nodes" }) _nodeLocals.Add(f.Identifier.ValueText);
        }
        foreach (var c in root.DescendantNodes().OfType<CatchDeclarationSyntax>())
            if (c.Identifier.ValueText is { Length: > 0 } name) { _locals.Add(name); _catchVars.Add(name); }
    }

    private bool IsOpaqueType(TypeSyntax type) =>
        type.ToString() != "var" && _scope.Vocabulary.MapType(type.ToString(), new HashSet<string>()) == "unknown";

    /// <summary>The name when the expression is a local/field whose declared type cannot exist in the browser.</summary>
    private string? OpaqueName(ExpressionSyntax e)
    {
        var name = e switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } m => m.Name.Identifier.ValueText,
            _ => null
        };
        if (name is null) return null;
        if (_opaqueLocals.Contains(name)) return name;
        return !_locals.Contains(name) && _scope.Fields.TryGetValue(name, out var field)
               && _scope.Vocabulary.MapType(field.Type, new HashSet<string>()) == "unknown" ? name : null;
    }

    // ------------------------------------------------------------------------------------------------- statements

    private List<string> Stmt(StatementSyntax s)
    {
        _after.Clear();

        // Windows-specific API in a simple statement: bypassed (original kept), the rest of the method still translates.
        if (_scope.Bypass is { } rules && s is ExpressionStatementSyntax or LocalDeclarationStatementSyntax or ReturnStatementSyntax or ThrowStatementSyntax
            && rules.Match(s, IsKnownName) is { } api)
        {
            Bypasses.Add(api);
            Poison(s);
            return new List<string> { $"// BYPASSED — Windows-specific API ({api}) has no browser equivalent: {Collapse(s)}" };
        }

        try
        {
            var lines = StmtCore(s);
            lines.AddRange(_after);
            _after.Clear();
            return lines;
        }
        catch (WiredInMarkup w) when (s is ExpressionStatementSyntax)
        {
            _after.Clear();
            return new List<string> { $"// wired in the markup ({w.Message}): {Collapse(s)}" };
        }
        catch (Dropped d) when (s is ExpressionStatementSyntax)
        {
            _after.Clear();
            return new List<string> { $"// dropped (no browser equivalent: {d.Message}): {Collapse(s)}" };
        }
        catch (Untranslatable u)
        {
            _after.Clear();
            Poison(s);
            return Fallback(s, u);
        }
    }

    private void Poison(StatementSyntax s)
    {
        var declaration = s switch
        {
            LocalDeclarationStatementSyntax ld => ld.Declaration,
            UsingStatementSyntax { Declaration: { } d } => d,
            _ => null
        };
        if (declaration is null) return;
        foreach (var v in declaration.Variables) _poisoned.Add(v.Identifier.ValueText);
    }

    private List<string> Fallback(StatementSyntax s, Untranslatable u)
    {
        Todos++;
        Reasons.Add(u.Message);
        var lines = new List<string>
        {
            u.WireToRealApi ? $"// TODO: wire to real API — {u.Message}" : $"// TODO: not translated — {u.Message}"
        };
        foreach (var l in s.ToFullString().Trim().Split('\n')) lines.Add("// " + l.TrimEnd('\r').TrimEnd());
        return lines;
    }

    private static string Collapse(SyntaxNode n) => Regex.Replace(n.ToString(), @"\s+", " ").Trim();

    private static List<string> Ind(IEnumerable<string> lines) => lines.Select(l => l.Length == 0 ? l : "  " + l).ToList();

    private List<string> Body(StatementSyntax s) => s is BlockSyntax b ? b.Statements.SelectMany(Stmt).ToList() : Stmt(s);

    private List<string> StmtCore(StatementSyntax s)
    {
        switch (s)
        {
            case BlockSyntax b:
                return b.Statements.SelectMany(Stmt).ToList();

            case EmptyStatementSyntax:
                return new List<string>();

            case ExpressionStatementSyntax es:
                return ExpressionStatement(es.Expression);

            case LocalDeclarationStatementSyntax ld:
                return LocalDeclaration(ld.Declaration, ld.IsConst);

            case ReturnStatementSyntax r:
                return new List<string> { r.Expression is null ? "return;" : $"return {Ex(r.Expression, top: true)};" };

            case BreakStatementSyntax: return new List<string> { "break;" };
            case ContinueStatementSyntax: return new List<string> { "continue;" };

            case ThrowStatementSyntax t:
                if (t.Expression is null) return new List<string> { _catchVars.Count > 0 ? $"throw {_catchVars.First()};" : "throw new Error();" };
                return new List<string> { $"throw {Ex(t.Expression)};" };

            case IfStatementSyntax i:
                return If(i);

            case WhileStatementSyntax w:
                return Wrap($"while ({Ex(w.Condition)}) {{", Body(w.Statement), "}");

            case DoStatementSyntax d:
                return Wrap("do {", Body(d.Statement), $"}} while ({Ex(d.Condition)});");

            case ForStatementSyntax f:
                return For(f);

            case ForEachStatementSyntax fe:
                if (fe.Type.IsVar && (ListCollectionOf(fe.Expression) is { Kind: "Items" or "SelectedItems" or "CheckedItems" }
                                      || fe.Expression is IdentifierNameSyntax fc && _itemCollections.Contains(fc.Identifier.ValueText))) _itemLocals.Add(fe.Identifier.ValueText);
                return Wrap($"for (const {fe.Identifier.ValueText} of {Ex(fe.Expression)}) {{", Body(fe.Statement), "}");

            case SwitchStatementSyntax sw:
                return Switch(sw);

            case TryStatementSyntax tr:
                return Try(tr);

            case UsingStatementSyntax u:
                return Using(u);

            case LockStatementSyntax: throw new Untranslatable("lock statement (browser code is single-threaded; restructure manually)");
            case LocalFunctionStatementSyntax: throw new Untranslatable("local function");
            case GotoStatementSyntax or LabeledStatementSyntax: throw new Untranslatable("goto / labeled statement");
            case YieldStatementSyntax: throw new Untranslatable("iterator (yield)");
            default: throw new Untranslatable($"statement kind {s.Kind()}");
        }
    }

    private static List<string> Wrap(string open, List<string> body, string close)
    {
        var lines = new List<string> { open };
        if (body.Count == 0) body = new List<string> { "// (empty in the original)" };
        lines.AddRange(Ind(body));
        lines.Add(close);
        return lines;
    }

    private List<string> If(IfStatementSyntax i)
    {
        if (TryFindShowDialog(i.Condition, out var call, out var formLocal, out _)
            && formLocal is not null)
        {
            var resultName = UniqueGeneratedName(formLocal + "DialogResult");
            _dialogResultAliases.Remove(formLocal);
            var show = Ex(call, top: true);
            _dialogResultAliases[formLocal] = resultName;
            _dialogResultVariables.Add(resultName);
            var lines = new List<string> { $"const {resultName} = {show};" };
            lines.AddRange(IfBody(i));
            return lines;
        }
        return IfBody(i);
    }

    private List<string> IfBody(IfStatementSyntax i)
    {
        var lines = Wrap($"if ({Ex(i.Condition)}) {{", Body(i.Statement), "}");
        for (var e = i.Else; e is not null;)
        {
            if (e.Statement is IfStatementSyntax chained)
            {
                lines[^1] = $"}} else if ({Ex(chained.Condition)}) {{";
                lines.AddRange(Ind(OrEmpty(Body(chained.Statement))));
                lines.Add("}");
                e = chained.Else;
            }
            else
            {
                lines[^1] = "} else {";
                lines.AddRange(Ind(OrEmpty(Body(e.Statement))));
                lines.Add("}");
                e = null;
            }
        }
        return lines;
    }

    /// <summary>An empty branch would trip `no-empty`; say so in a comment instead.</summary>
    private static List<string> OrEmpty(List<string> body) => body.Count == 0 ? new List<string> { "// (empty in the original)" } : body;

    private List<string> For(ForStatementSyntax f)
    {
        string init;
        if (f.Declaration is { } decl)
        {
            var vars = decl.Variables.Select(v => $"{v.Identifier.ValueText}{(v.Initializer is null ? "" : " = " + Ex(v.Initializer.Value))}");
            init = "let " + string.Join(", ", vars);
        }
        else init = string.Join(", ", f.Initializers.Select(x => Ex(x)));
        var cond = f.Condition is null ? "" : Ex(f.Condition);
        var inc = string.Join(", ", f.Incrementors.Select(x => Ex(x)));
        return Wrap($"for ({init}; {cond}; {inc}) {{", Body(f.Statement), "}");
    }

    private List<string> Switch(SwitchStatementSyntax sw)
    {
        var lines = new List<string> { $"switch ({Ex(sw.Expression)}) {{" };
        foreach (var section in sw.Sections)
        {
            foreach (var label in section.Labels)
            {
                switch (label)
                {
                    case CaseSwitchLabelSyntax c: lines.Add($"  case {Ex(c.Value)}:"); break;
                    case DefaultSwitchLabelSyntax: lines.Add("  default:"); break;
                    default: throw new Untranslatable("pattern-based switch label");
                }
            }
            var sectionBody = section.Statements.SelectMany(Stmt).ToList();
            // `case x: const y = ...` is a lexical declaration in a case clause: scope it with a block.
            if (section.Statements.Any(st => st is LocalDeclarationStatementSyntax))
            {
                lines[^1] += " {";
                lines.AddRange(Ind(Ind(sectionBody)));
                lines.Add("  }");
            }
            else lines.AddRange(Ind(Ind(sectionBody)));
        }
        lines.Add("}");
        return lines;
    }

    private List<string> Try(TryStatementSyntax tr)
    {
        var lines = Wrap("try {", Body(tr.Block), "}");
        if (tr.Catches.Count > 0)
        {
            var first = tr.Catches[0];
            if (first.Filter is not null) throw new Untranslatable("exception filter (catch ... when)");
            var name = first.Declaration?.Identifier.ValueText is { Length: > 0 } n ? n : "_ex";
            lines[^1] = $"}} catch ({name}) {{";
            if (tr.Catches.Count > 1)
            {
                Todos++;
                Reasons.Add("multiple catch clauses");
                lines.Add($"  // TODO: not translated — {tr.Catches.Count - 1} more catch clause(s) ({string.Join(", ", tr.Catches.Skip(1).Select(c => c.Declaration?.Type.ToString() ?? "any"))}); only the first is kept");
            }
            var catchBody = Body(first.Block);
            lines.AddRange(Ind(catchBody.Count == 0 ? new List<string> { "// (empty in the original)" } : catchBody));
            lines.Add("}");
        }
        if (tr.Finally is { } fin)
        {
            lines[^1] = "} finally {";
            var finallyBody = Body(fin.Block);
            lines.AddRange(Ind(finallyBody.Count == 0 ? new List<string> { "// (empty in the original)" } : finallyBody));
            lines.Add("}");
        }
        return lines;
    }

    private List<string> Using(UsingStatementSyntax u)
    {
        var lines = new List<string>();
        if (u.Declaration is { } decl)
        {
            lines.AddRange(LocalDeclaration(decl, isConst: false));
        }
        else if (u.Expression is not null && u.Expression is not ObjectCreationExpressionSyntax)
        {
            lines.Add(Ex(u.Expression, top: true) + ";");
        }
        lines.AddRange(Body(u.Statement)); // disposal has no meaning in the browser
        return lines;
    }

    private List<string> ExpressionStatement(ExpressionSyntax e)
    {
        _statementCall = e as InvocationExpressionSyntax;
        var text = Ex(e, top: true);
        if (text.Length == 0) return new List<string>();
        return new List<string> { text + ";" };
    }

    private List<string> LocalDeclaration(VariableDeclarationSyntax decl, bool isConst)
    {
        var lines = new List<string>();
        foreach (var v in decl.Variables)
        {
            var name = v.Identifier.ValueText;
            if (_formLocals.ContainsKey(name))
            {
                lines.Add($"// {name}: a {_formLocals[name]} dialog; it is opened where ShowDialog() is called");
                if (v.Initializer?.Value is ObjectCreationExpressionSyntax { ArgumentList.Arguments.Count: > 0 } creation && _scope.Generated.Contains(_formLocals[name]))
                    lines.Add($"// TODO: constructor arguments ({Collapse(creation.ArgumentList!)}) are not passed to {_scope.Components[_formLocals[name]]}");
                continue;
            }

            var init = v.Initializer?.Value;
            if (decl.Type.IsVar && init is not null && IsListItem(init)) _itemLocals.Add(name);
            if (init is not null && ListCollectionOf(init) is { Kind: "Items" or "SelectedItems" or "CheckedItems" }) _itemCollections.Add(name);
            var keyword = isConst || (init is not null && !_reassigned.Contains(name)) ? "const" : "let";

            // DialogResult r = MessageBox.Show(..., buttons) / frm.ShowDialog()
            if (init is not null && decl.Type.ToString() is "DialogResult" or "var" && IsMessageBoxShow(init, out var mb) && HasButtons(mb))
            {
                _confirmLocals.Add(name);
                lines.Add($"const {name} = {Ex(init, top: true)};");
                continue;
            }

            if (init is not null && TryGetShowDialog(init, out _, out var dialogLocal, out _))
            {
                if (dialogLocal is not null) _dialogResultAliases.Remove(dialogLocal);
                lines.Add($"const {name} = {Ex(init, top: true)};");
                _dialogResultVariables.Add(name);
                if (dialogLocal is not null) _dialogResultAliases[dialogLocal] = name;
                continue;
            }

            var annotation = Annotation(decl.Type, init);
            if (init is null) lines.Add($"let {name}{annotation};");
            else lines.Add($"{keyword} {name}{annotation} = {Ex(init, top: true)};");
        }
        return lines;
    }

    /// <summary>Type annotation only where inference would be wrong or impossible: empty collections, null initializers, no initializer.</summary>
    private string Annotation(TypeSyntax declared, ExpressionSyntax? init)
    {
        var typeText = declared.ToString();
        if (typeText == "var" && init is ObjectCreationExpressionSyntax oc) typeText = oc.Type.ToString();
        if (typeText == "var") return "";

        var ts = _scope.Vocabulary.MapType(typeText, _scope.Output.TypeImports);
        if (ts.Contains("unknown")) return "";

        var isCollectionCreation = init is ObjectCreationExpressionSyntax or ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax;
        if (init is null || isCollectionCreation) return ": " + ts;
        if (init is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression }) return ": " + (ts.EndsWith("| null") ? ts : ts + " | null");
        return "";
    }

    // ------------------------------------------------------------------------------------------------ expressions

    private string Ex(ExpressionSyntax e, bool top = false)
    {
        switch (e)
        {
            case LiteralExpressionSyntax lit: return Literal(lit);
            case IdentifierNameSyntax id: return Identifier(id.Identifier.ValueText);
            case ParenthesizedExpressionSyntax p: return "(" + Ex(p.Expression) + ")";
            case MemberAccessExpressionSyntax ma: return MemberAccess(ma);
            case InvocationExpressionSyntax inv: return Invoke(inv, top);
            case AssignmentExpressionSyntax a: return Assign(a);
            case BinaryExpressionSyntax b: return Binary(b);
            case PrefixUnaryExpressionSyntax pu: return pu.OperatorToken.Text + Ex(pu.Operand);
            case PostfixUnaryExpressionSyntax po: return Ex(po.Operand) + po.OperatorToken.Text;
            case ConditionalExpressionSyntax c: return $"{Ex(c.Condition)} ? {Ex(c.WhenTrue)} : {Ex(c.WhenFalse)}";
            case ElementAccessExpressionSyntax { ArgumentList.Arguments: { Count: 1 } imageArgs } images when ImageListOf(images.Expression) is { } imageList:
                _scope.Output.UsesViewModel = true;
                return $"(wfImageListUrl(vm.{imageList}, {Ex(imageArgs[0].Expression)}) ?? '')";
            case ElementAccessExpressionSyntax comboSubItem when ComboSelectedSubItemAccess(comboSubItem) is { } comboSubItemText:
                return $"wfListItem({comboSubItemText})";
            case ElementAccessExpressionSyntax table when DataSetTableAccess(table) is { } tableRows:
                return tableRows;
            case ElementAccessExpressionSyntax rowCell when DataRowCellAccess(rowCell) is { } cell:
                return cell;
            case ElementAccessExpressionSyntax gridCell when GridCellAccess(gridCell) is { } gridValue:
                _scope.Output.UsesViewModel = true;
                return gridValue;
            case ElementAccessExpressionSyntax el:
                var target = Ex(el.Expression);
                var optional = NullableLocal(el.Expression) is not null ? "?." : "";
                return $"{target}{optional}[{string.Join(", ", el.ArgumentList.Arguments.Select(a2 => Ex(a2.Expression)))}]";
            case CastExpressionSyntax cast: return Cast(cast);
            case InterpolatedStringExpressionSyntax interp: return Interpolated(interp);
            case ObjectCreationExpressionSyntax oc: return Create(oc);
            case ArrayCreationExpressionSyntax ac: return ArrayCreate(ac);
            case ImplicitArrayCreationExpressionSyntax ia: return "[" + string.Join(", ", ia.Initializer.Expressions.Select(x => Ex(x))) + "]";
            case InitializerExpressionSyntax { RawKind: (int)SyntaxKind.ArrayInitializerExpression } init: return "[" + string.Join(", ", init.Expressions.Select(x => Ex(x))) + "]";
            case AwaitExpressionSyntax aw: return ExplicitAwait(aw.Expression);
            case ConditionalAccessExpressionSyntax ca: return ConditionalAccess(ca);
            case IsPatternExpressionSyntax ip: return IsPattern(ip);
            case ThisExpressionSyntax: throw new Untranslatable("`this` used as a value");
            case DefaultExpressionSyntax or TypeOfExpressionSyntax: throw new Untranslatable("typeof/default expression");
            case SimpleLambdaExpressionSyntax simple: return Lambda(new[] { simple.Parameter.Identifier.ValueText }, simple.Body, simple.AsyncKeyword);
            case ParenthesizedLambdaExpressionSyntax paren: return Lambda(paren.ParameterList.Parameters.Select(x => x.Identifier.ValueText), paren.Body, paren.AsyncKeyword);
            case AnonymousMethodExpressionSyntax: throw new Untranslatable("lambda / anonymous method");
            case QueryExpressionSyntax: throw new Untranslatable("LINQ query expression");
            default: throw new Untranslatable($"expression kind {e.Kind()}");
        }
    }

    private static string Str(string value) => JsonSerializer.Serialize(value, JsonOut);

    private static string Literal(LiteralExpressionSyntax lit)
    {
        switch (lit.Kind())
        {
            case SyntaxKind.StringLiteralExpression: return Str((string)lit.Token.Value!);
            case SyntaxKind.CharacterLiteralExpression: return Str(((char)lit.Token.Value!).ToString());
            case SyntaxKind.TrueLiteralExpression: return "true";
            case SyntaxKind.FalseLiteralExpression: return "false";
            case SyntaxKind.NullLiteralExpression: return "null";
            case SyntaxKind.NumericLiteralExpression:
                return Regex.Replace(lit.Token.Text, @"[fFdDmMlLuU]+$", "").Replace("_", "");
            default: throw new Untranslatable($"literal {lit.Kind()}");
        }
    }

    private string Identifier(string name)
    {
        if (_poisoned.Contains(name)) throw new Untranslatable($"depends on '{name}', whose declaration was not translated");
        if (_dialogResultVariables.Contains(name)) return name + "?.dialogResult";
        if (_locals.Contains(name)) return name;
        if (_formLocals.ContainsKey(name)) throw new Untranslatable($"dialog variable '{name}' used as a value (its properties/results are not translated)");
        if (_scope.IsModule && _scope.Fields.TryGetValue(name, out var ownField))
            return (ownField.IsStatic ? _scope.OwnerName + "." : "this.") + name;
        if (_scope.Fields.ContainsKey(name))
        {
            if (_constantContext) throw new Untranslatable($"field '{name}' referenced in an initializer");
            _scope.Output.UsesFieldModel = true;
            return "f." + name;
        }
        if (name == _scope.RootId || _scope.Controls.Contains(name)) throw new Untranslatable($"control '{name}' used as a value");
        throw new Untranslatable($"{name} not resolvable from IR", wireToRealApi: true);
    }

    private string MemberAccess(MemberAccessExpressionSyntax ma)
    {
        var name = ma.Name.Identifier.ValueText;
        var left = ma.Expression;

        if (TryModalResultAccess(ma, out var modalValue)) return modalValue;

        if (name == "Date"
            && left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Value", Expression: var datePicker }
            && ControlOf(datePicker) is { } calendarId
            && (_scope.Calendars.Contains(calendarId) || _scope.DatePickers.Contains(calendarId)))
            return $"String({Ex(left)}).slice(0, 10)";

        if (name == "Rows" && DataTableName(left) is not null) return Ex(left);
        if (name == "Columns" && DataTableName(left) is not null)
            throw new Dropped("DataTable.Columns is schema metadata; row shape comes from the inferred columns");
        if (name == "Rows" && left is IdentifierNameSyntax tableName && _dataTableLocals.Contains(tableName.Identifier.ValueText))
            return tableName.Identifier.ValueText;
        if (name == "Rows" && left is ElementAccessExpressionSyntax dataSetTable && DataSetTableAccess(dataSetTable) is { } tableRows)
            return tableRows;
        if (RowsCollectionGrid(left) is { } rowCountGrid && name == "Count")
        {
            _scope.Output.UsesViewModel = true;
            return $"vm.{rowCountGrid}.rows.length";
        }
        if (left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Columns", Expression: var columnGrid }
            && GridControl(columnGrid) is { } columnCountGrid && name == "Count")
        {
            _scope.Output.UsesViewModel = true;
            return $"vm.{columnCountGrid}.columns.length";
        }
        if (name == "SubItems" && ComboSelectedSubItems(left) is { } selectedSubItems)
            return selectedSubItems;
        if (ComboSubItemText(ma) is { } comboSubItemText)
            return comboSubItemText;

        if (left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Current", Expression: var currentOwner }
            && ControlOf(currentOwner) is { } currentSource && _scope.BindingSources.Contains(currentSource))
        {
            _scope.Output.UsesViewModel = true;
            return $"vm.{currentSource}.current[{Str(name)}]";
        }

        if (ResourceImage(ma) is { } resourceImage) return resourceImage;
        if (left is IdentifierNameSyntax eventArgument && IsGridEventArgument(eventArgument.Identifier.ValueText))
        {
            if (name is "RowIndex" or "Row") return $"{eventArgument.Identifier.ValueText}.rowIndex";
            if (name is "ColumnIndex" or "Col") return $"{eventArgument.Identifier.ValueText}.columnIndex";
            if (name == "Value") return $"{eventArgument.Identifier.ValueText}.value";
        }
        if (name is "CellStyle" or "FormattingApplied" or "DesiredType" && left is IdentifierNameSyntax styleArgument && IsGridEventArgument(styleArgument.Identifier.ValueText))
            throw new Dropped($"e.{name} is appearance-only");
        if (left is IdentifierNameSyntax eventArg && _eventArguments.Contains(eventArg.Identifier.ValueText))
        {
            var payload = CurrentEventPayload();
            var property = payload switch
            {
                EventPayloadKind.Keyboard => name switch
                {
                    "KeyCode" or "KeyData" or "KeyValue" or "KeyChar" => "key",
                    "Handled" or "SuppressKeyPress" => "handled",
                    "Alt" => "altKey",
                    "Control" => "ctrlKey",
                    "Shift" => "shiftKey",
                    _ => null
                },
                EventPayloadKind.Mouse => name switch
                {
                    "X" => "x",
                    "Y" => "y",
                    "Button" => "button",
                    "Clicks" => "clicks",
                    "Delta" => "deltaY",
                    "Alt" => "altKey",
                    "Control" => "ctrlKey",
                    "Shift" => "shiftKey",
                    _ => null
                },
                _ => null
            };
            if (property is not null) return $"{eventArg.Identifier.ValueText}.{property}";
            if (name == "Cancel") return $"{eventArg.Identifier.ValueText}.cancel";
            throw new Untranslatable($"event argument member {name} has no browser mapping");
        }
        if (left.ToString() is "System.Windows.Forms.DialogResult" or "Windows.Forms.DialogResult"
            or "System.Windows.Forms.Keys" or "Windows.Forms.Keys")
            return Str(name);
        if (GridControl(left) is { } directGrid && name is "RowSel" or "Row" or "ColSel" or "Col")
        {
            _scope.Output.UsesViewModel = true;
            return $"vm.{directGrid}.{(name is "RowSel" or "Row" ? "selectedRowIndex" : "selectedColumnIndex")}";
        }
        if (GridOfRow(left) is { } visibleRowGrid && name == "Visible")
        {
            _scope.Output.UsesViewModel = true;
            return $"wfGridRowVisible(vm.{visibleRowGrid}, vm.{visibleRowGrid}.rows.indexOf({Ex(left)}))";
        }
        if (GridOfColumn(left) is { } visibleColumnGrid && name == "Visible")
        {
            _scope.Output.UsesViewModel = true;
            return $"wfGridColumnVisible(vm.{visibleColumnGrid}, vm.{visibleColumnGrid}.columns.indexOf({Ex(left)}))";
        }
        if (ImageListMember(ma) is { } imageListMember) return imageListMember;
        if (TabCount(ma) is { } tabCount) return tabCount;
        if (HostCount(ma) is { } hostCount) return hostCount;
        if (SelectedTabMember(left, name) is { } selectedTab) return selectedTab;

        // DataGridView cells and rows: row.Cells[k].Value, row.Selected, row.Index
        if (CellOf(ma, out var cellGrid, out var cellRow, out var cellKey)) { _scope.Output.UsesViewModel = true; return $"wfGridCell(vm.{cellGrid}, {cellRow}, {cellKey})"; }
        if (GridOfRow(left) is { } rowOwner && name is "Selected" or "Index")
        {
            _scope.Output.UsesViewModel = true;
            return name == "Selected" ? $"vm.{rowOwner}.selected.includes({Ex(left)})" : $"vm.{rowOwner}.rows.indexOf({Ex(left)})";
        }

        // this.X -> X
        if (left is ThisExpressionSyntax)
        {
            if (name is "DialogResult" or "Cursor") throw new Dropped(name);
            if (_scope.Controls.Contains(name)) throw new Untranslatable($"control '{name}' used as a value");
            if (_scope.Fields.ContainsKey(name))
            {
                if (_scope.IsModule) return Identifier(name);
                _scope.Output.UsesFieldModel = true;
                return $"f.{name}";
            }
            if (!_scope.Fields.ContainsKey(name) && !_scope.Functions.ContainsKey(name))
            {
                // this.Text / this.Enabled ...: properties of the form itself live in the root control's model entry.
                if (ModelProps.Contains(name))
                {
                    _scope.Output.UsesViewModel = true;
                    return $"vm.{_scope.RootId}.{char.ToLowerInvariant(name[0])}{name[1..]}";
                }
                if (VisualProps.Contains(name)) throw new Dropped($"this.{name} is appearance-only");
            }
            return Identifier(name);
        }

        // control.Property
        var controlId = ControlOf(left);
        if (controlId is not null)
        {
            if (_scope.DataBindings.TryGetValue((controlId, name), out var binding))
            {
                _scope.Output.UsesViewModel = true;
                var value = $"vm.{binding.SourceId}.current[{Str(binding.Member)}]";
                return name switch
                {
                    "Text" => $"String({value} ?? '')",
                    "Checked" => $"Boolean({value})",
                    "Value" => $"Number({value} ?? 0)",
                    _ => value
                };
            }
            if (_scope.BindingSources.Contains(controlId))
            {
                _scope.Output.UsesViewModel = true;
                return name switch
                {
                    "Current" => $"vm.{controlId}.current",
                    "Position" => $"vm.{controlId}.position",
                    "Count" => $"vm.{controlId}.rows.length",
                    "DataSource" => $"vm.{controlId}.source",
                    "DataMember" => $"vm.{controlId}.dataMember",
                    _ => throw new Untranslatable($"BindingSource member {name} is not supported")
                };
            }
            // A control rendered by a fallback component reads the replacement's member (DateTimePicker.Value -> text box state).
            if (_scope.Aliases.TryGetValue(controlId, out var aliasMap) && aliasMap.TryGetValue(name, out var aliased)) name = aliased;
            if (_scope.ListViews.Contains(controlId) && name is "Items" or "SelectedItems" or "CheckedItems" or "Columns" or "SelectedIndices")
                return ListCollection(controlId, name);
            if (_scope.Combos.Contains(controlId) && ComboMember(controlId, name) is { } comboMember) return comboMember;
            if (_scope.CheckedLists.Contains(controlId) && name is "CheckedIndices" or "CheckedItems")
            {
                _scope.Output.UsesViewModel = true;
                return name == "CheckedIndices" ? $"vm.{controlId}.checkedIndices" : $"vm.{controlId}.checkedIndices.map((i) => vm.{controlId}.items[i])";
            }
            if (_scope.Grids.Contains(controlId) && name is "Rows" or "SelectedRows" or "Columns" or "CurrentRow" or "DataSource" or "RowSel" or "Row" or "ColSel" or "Col")
            {
                _scope.Output.UsesViewModel = true;
                return name switch
                {
                    "Rows" => $"vm.{controlId}.rows",
                    "SelectedRows" => $"vm.{controlId}.selected",
                    "Columns" => $"vm.{controlId}.columns",
                    "DataSource" => $"vm.{controlId}.rows",
                    "RowSel" or "Row" => $"vm.{controlId}.selectedRowIndex",
                    "ColSel" or "Col" => $"vm.{controlId}.selectedColumnIndex",
                    _ => $"(vm.{controlId}.selected[0] ?? null)"
                };
            }
            if (_scope.TreeViews.Contains(controlId) && name is "Nodes" or "SelectedNode")
            {
                _scope.Output.UsesViewModel = true;
                return name == "Nodes" ? $"vm.{controlId}.nodes" : $"vm.{controlId}.selectedNode";
            }
            if (name is "SelectionStart" or "SelectionEnd" && _scope.Calendars.Contains(controlId))
            {
                _scope.Output.UsesViewModel = true;
                return $"vm.{controlId}.selectionStart";
            }
            if (name == "SelectedIndex" && _scope.TabControls.Contains(controlId))
            {
                _scope.Output.UsesViewModel = true;
                return $"vm.{controlId}.selectedIndex";
            }
            if (ModelProps.Contains(name))
            {
                _scope.Output.UsesViewModel = true;
                return $"vm.{controlId}.{char.ToLowerInvariant(name[0])}{name[1..]}";
            }
            if (VisualProps.Contains(name)) throw new Dropped($"{controlId}.{name} is appearance-only");
            throw new Untranslatable($"control member {controlId}.{name} (not supported by the library or the model yet)");
        }

        // Members of the project's own classes and enums (main.X, Preferences.MyPreferences, enum_Page.First).
        if (SupportTypeOf(left) is { } supportType) return SupportMember(supportType, name);

        // Static members of well-known types.
        var typeName = StaticTypeName(left);
        if (typeName is not null)
        {
            switch (typeName, name)
            {
                case ("string" or "String", "Empty"): return "\"\"";
                case ("Environment", "NewLine"): return "\"\\n\"";
                case ("DateTime", "Now" or "UtcNow"): return "new Date().toISOString()";
                case ("DateTime", "Today"): return "new Date().toISOString().slice(0, 10)";
                case ("DialogResult", _): return Str(name);
                case ("Keys", _): return Str(name);
                case ("Application", "ProductName"): return "document.title";
                case ("Application", "ProductVersion" or "StartupPath" or "ExecutablePath"):
                    throw new Untranslatable($"Application.{name} (no browser equivalent)");
                case ("Cursor", _) or ("Cursors", _): throw new Dropped("cursor");
            }
            throw new Untranslatable($"{typeName}.{name} not resolvable from IR", wireToRealApi: true);
        }

        // catch variable members.
        if (left is IdentifierNameSyntax cv && _catchVars.Contains(cv.Identifier.ValueText))
        {
            return name switch
            {
                "Message" => $"({cv.Identifier.ValueText} instanceof Error ? {cv.Identifier.ValueText}.message : String({cv.Identifier.ValueText}))",
                "StackTrace" => $"({cv.Identifier.ValueText} as Error).stack",
                _ => throw new Untranslatable($"exception member {name}")
            };
        }

        if (OpaqueName(left) is { } opaque) throw new Untranslatable($"member access on '{opaque}', whose type has no browser equivalent");

        // TreeNode members: node.Text, node.Tag, node.Nodes, node.Checked, ...
        if (IsTreeNode(left))
        {
            if (TreeNodeProps.TryGetValue(name, out var treeProp)) return $"{Ex(left)}.{treeProp}";
            if (VisualProps.Contains(name) || name is "ForeColor" or "BackColor" or "NodeFont" or "SelectedImageIndex" or "StateImageIndex" or "ImageKey" or "SelectedImageKey" or "ToolTipText")
                throw new Dropped($"node.{name} is appearance-only");
            throw new Untranslatable($"TreeNode member {name}");
        }

        // ListViewItem members: item.Text, item.SubItems[1].Text, item.SubItems.Count, ...
        if (SubItemText(ma, out var subItem, out var subIndex))
        {
            var itemText = Ex(subItem);
            if (subIndex is LiteralExpressionSyntax { Token.Value: int k }) return k == 0 ? $"{itemText}.text" : $"{itemText}.subItems[{k - 1}]";
            var index = Ex(subIndex);
            return $"({index} === 0 ? {itemText}.text : {itemText}.subItems[{index} - 1])";
        }
        if (IsListItem(left))
        {
            if (ListItemProps.TryGetValue(name, out var prop)) return $"{Ex(left)}.{prop}";
            if (name == "SubItems") return $"{Ex(left)}.subItems";
            if (VisualProps.Contains(name) || name is "ForeColor" or "BackColor" or "UseItemStyleForSubItems") throw new Dropped($"item.{name} is appearance-only");
            throw new Untranslatable($"ListViewItem member {name}");
        }
        if (left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SubItems", Expression: var subOwner } && name == "Count" && IsListItem(subOwner))
            return $"({Ex(subOwner)}.subItems.length + 1)";

        var receiver = Ex(left);
        return name switch
        {
            "Length" or "Count" => $"{receiver}.length",
            _ => $"{receiver}.{name}"
        };
    }

    private bool TryModalResultAccess(MemberAccessExpressionSyntax access, out string value)
    {
        value = "";
        var path = new List<string>();
        ExpressionSyntax expression = access;
        while (expression is MemberAccessExpressionSyntax member)
        {
            path.Insert(0, member.Name.Identifier.ValueText);
            expression = member.Expression;
        }
        if (expression is not IdentifierNameSyntax local
            || !_formLocals.TryGetValue(local.Identifier.ValueText, out var formType)
            || !_dialogResultAliases.TryGetValue(local.Identifier.ValueText, out var resultName)
            || !_scope.DialogResults.TryGetValue(formType, out var shape)
            || path.Count == 0)
            return false;

        var first = path[0];
        if (shape.Controls.TryGetValue(first, out var properties) && path.Count >= 2)
        {
            var modelProperty = ModalDialogResultAnalysis.ControlProperty(path[1]);
            if (!properties.ContainsKey(modelProperty)) return false;
            var propertyValue = $"{resultName}.values[{Str(first)}][{Str(modelProperty)}]";
            value = path.Count > 2 && path[1] == "Value" && path[2] == "Date"
                ? $"{propertyValue}.slice(0, 10)"
                : propertyValue;
            return true;
        }

        if (shape.Fields.ContainsKey(first) && path.Count == 1)
        {
            value = $"{resultName}.fields[{Str(first)}]";
            return true;
        }
        return false;
    }

    // -------------------------------------------------------------------------------------------- support classes

    /// <summary>The support class (or nested enum/struct) an expression names, unless a local, field or control shadows it.</summary>
    private SupportClassInfo? SupportTypeOf(ExpressionSyntax e)
    {
        if (_scope.Support.Count == 0) return null;
        switch (e)
        {
            case IdentifierNameSyntax id:
                var n = id.Identifier.ValueText;
                if (_locals.Contains(n) || _poisoned.Contains(n) || _scope.Fields.ContainsKey(n) || _scope.Controls.Contains(n) || _formLocals.ContainsKey(n)) return null;
                return _scope.Support.GetValueOrDefault(n);
            case MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax } m when SupportTypeOf(((MemberAccessExpressionSyntax)e).Expression) is { } outer
                && _scope.Support.TryGetValue(m.Name.Identifier.ValueText, out var nested) && nested.Ir.Container == outer.Name:
                return nested;
            default:
                return null;
        }
    }

    /// <summary>The project class a local or field holds an instance of (`ei` after `BankMaster ei = new BankMaster()`, `this.record` of that type), or null.</summary>
    private SupportClassInfo? SupportInstanceOf(ExpressionSyntax e)
    {
        if (_scope.Support.Count == 0) return null;
        if (e is ParenthesizedExpressionSyntax parenthesized) return SupportInstanceOf(parenthesized.Expression);
        if (e is ObjectCreationExpressionSyntax creation
            && _scope.Support.TryGetValue(SimpleTypeName(creation.Type), out var created)
            && !created.IsEnum && !created.Ir.IsStatic) return created;
        string? name = e switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } m => m.Name.Identifier.ValueText,
            _ => null
        };
        if (name is null) return null;
        if (_supportLocals.TryGetValue(name, out var local)) return _scope.Support.GetValueOrDefault(local);
        if (_locals.Contains(name) || _poisoned.Contains(name) || !_scope.Fields.TryGetValue(name, out var field)) return null;
        var simple = field.Type.Trim();
        simple = simple[(simple.LastIndexOf('.') + 1)..];
        return _scope.Support.TryGetValue(simple, out var type) && !type.IsEnum && !type.Ir.IsStatic ? type : null;
    }

    /// <summary>`instance.Method(args)` on a project class: the method of the generated class (async when it calls the API or something async).</summary>
    private string CallSupportInstance(SupportClassInfo type, ExpressionSyntax receiver, string method, InvocationExpressionSyntax inv, bool top)
    {
        var fn = type.Resolve(method, inv.ArgumentList.Arguments.Count) ?? throw new Untranslatable($"{type.Name}.{method}(...) not found in the extracted class", wireToRealApi: true);
        if (TryServiceCall(type, method, inv, top, receiver) is { } viaService) return viaService;
        if (fn.Member.IsStatic) return CallSupport(type, method, inv, top);
        var call = $"{Ex(receiver)}.{fn.TsName}({string.Join(", ", Args(inv))})";
        return fn.IsAsync ? Await(call, top) : call;
    }

    private static string SupportMember(SupportClassInfo type, string name)
    {
        var exists = type.IsEnum ? type.Ir.EnumValues.Any(v => v.Name == name) : type.Fields.ContainsKey(name) || type.Functions.ContainsKey(name);
        if (!exists) throw new Untranslatable($"{type.Name}.{name} not found in the extracted class");
        return $"{type.Name}.{name}";
    }

    private string CallSupport(SupportClassInfo type, string method, InvocationExpressionSyntax inv, bool top)
    {
        var fn = type.Resolve(method, inv.ArgumentList.Arguments.Count) ?? throw new Untranslatable($"{type.Name}.{method}(...) not found in the extracted class", wireToRealApi: true);
        if (TryServiceCall(type, method, inv, top) is { } viaService) return viaService;
        var call = $"{type.Name}.{fn.TsName}({string.Join(", ", Args(inv))})";
        return fn.IsAsync ? Await(call, top) : call;
    }

    private string CreateSupport(SupportClassInfo type, ObjectCreationExpressionSyntax oc)
    {
        var args = oc.ArgumentList?.Arguments ?? default;
        var ctors = type.Constructors.ToList();
        var chosen = ctors.OrderByDescending(c => c.Parameters.Count).FirstOrDefault();
        var min = ctors.Count == 0 ? 0 : ctors.Min(c => c.Parameters.Count(p => p.DefaultValue == null));
        var max = chosen?.Parameters.Count ?? 0;
        if (!type.Ir.External && (args.Count < min || args.Count > max)) throw new Untranslatable($"constructor of {type.Name} with {args.Count} argument(s) is not available");
        var creation = $"new {type.Name}({string.Join(", ", Args(oc.ArgumentList ?? SyntaxFactory.ArgumentList()))})";
        if (oc.Initializer is not { } init) return creation;

        var fields = init.Expressions.Select(x => x is AssignmentExpressionSyntax { Left: IdentifierNameSyntax n } a
            ? $"{n.Identifier.ValueText}: {Ex(a.Right)}" : throw new Untranslatable("collection initializer on a project class"));
        return $"Object.assign({creation}, {{ {string.Join(", ", fields)} }})";
    }

    // ------------------------------------------------------------------------------------------------- ListView

    private string ListCollection(string id, string kind)
    {
        _scope.Output.UsesViewModel = true;
        var items = $"vm.{id}.items";
        return kind switch
        {
            "Items" => items,
            "SelectedItems" => $"{items}.filter((it) => it.selected)",
            "CheckedItems" => $"{items}.filter((it) => it.checked)",
            "SelectedIndices" => $"{items}.flatMap((it, i) => (it.selected ? [i] : []))",
            _ => $"vm.{id}.columns"
        };
    }

    /// <summary>`lv.Items`, `lv.SelectedItems`, `lv.Columns`, ... on a ListView control of this page.</summary>
    private (string Id, string Kind)? ListCollectionOf(ExpressionSyntax e) =>
        e is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Items" or "SelectedItems" or "CheckedItems" or "Columns" or "SelectedIndices" } m
        && ControlOf(m.Expression) is { } id && _scope.ListViews.Contains(id)
            ? (id, m.Name.Identifier.ValueText) : null;

    /// <summary>True when the expression is a ListViewItem: a typed local, or an element of Items/SelectedItems/CheckedItems.</summary>
    private bool IsListItem(ExpressionSyntax e) => e switch
    {
        IdentifierNameSyntax id => _itemLocals.Contains(id.Identifier.ValueText) && !_poisoned.Contains(id.Identifier.ValueText),
        ParenthesizedExpressionSyntax p => IsListItem(p.Expression),
        ElementAccessExpressionSyntax el => ListCollectionOf(el.Expression) is { Kind: "Items" or "SelectedItems" or "CheckedItems" }
                                            || el.Expression is IdentifierNameSyntax coll && _itemCollections.Contains(coll.Identifier.ValueText),
        InvocationExpressionSyntax { Expression: IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } } call =>
            _scope.Functions.TryGetValue(call.Expression is IdentifierNameSyntax fn ? fn.Identifier.ValueText : ((MemberAccessExpressionSyntax)call.Expression).Name.Identifier.ValueText, out var fs)
            && fs.Any(x => x.Member.Type == "ListViewItem"),
        _ => false
    };

    /// <summary>`item.SubItems[k].Text`: the item expression and index k.</summary>
    private bool SubItemText(MemberAccessExpressionSyntax ma, out ExpressionSyntax item, out ExpressionSyntax index)
    {
        item = index = null!;
        if (ma.Name.Identifier.ValueText != "Text"
            || ma.Expression is not ElementAccessExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SubItems" } subs, ArgumentList.Arguments.Count: 1 } el
            || !IsListItem(subs.Expression)) return false;
        item = subs.Expression;
        index = el.ArgumentList.Arguments[0].Expression;
        return true;
    }

    /// <summary>Calls on lv.Items / lv.SelectedItems / lv.Columns / item.SubItems, translated onto the model arrays.</summary>
    /// <summary>ComboBox members kept in the page model: `Items`, `SelectedIndex`, `SelectedItem` / `SelectedValue` (the selected text, null when none).</summary>
    private string? ComboMember(string id, string name)
    {
        string? key = name switch { "Items" => "items", "SelectedIndex" => "selectedIndex", "Selected" or "SelectedItem" or "SelectedValue" => "selected", _ => null };
        if (key is null) return null;
        _scope.Output.UsesViewModel = true;
        return $"vm.{id}.{key}";
    }

    private string? ComboSelectedSubItems(ExpressionSyntax selected)
    {
        if (selected is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Selected" or "SelectedItem" or "SelectedValue", Expression: var owner }
            || ControlOf(owner) is not { } id || !_scope.Combos.Contains(id)) return null;
        _scope.Output.UsesViewModel = true;
        return $"(vm.{id}.itemSubItems[vm.{id}.selectedIndex] ?? [])";
    }

    private string? ComboSubItemText(MemberAccessExpressionSyntax member)
    {
        if (member.Name.Identifier.ValueText != "Text"
            || member.Expression is not ElementAccessExpressionSyntax item
            || ComboSelectedSubItemAccess(item) is not { } subItemText) return null;
        return $"({subItemText} ?? '')";
    }

    private string? ComboSelectedSubItemAccess(ElementAccessExpressionSyntax item)
    {
        if (item.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SubItems", Expression: var selected }
            || item.ArgumentList.Arguments.Count != 1
            || ComboSelectedSubItems(selected) is not { } subItems) return null;
        return $"{subItems}[{Ex(item.ArgumentList.Arguments[0].Expression)}]";
    }

    private string? DataSetTableAccess(ElementAccessExpressionSyntax table)
    {
        if (DataSetTableMapping(table) is not { } mapping
            || table.Expression is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax dataSet })
            return null;
        return $"({dataSet.Identifier.ValueText}?.[{Str(mapping.ResponseKey)}] ?? [])";
    }

    private DataSetMapping? DataSetTableMapping(ElementAccessExpressionSyntax table)
    {
        if (table.Expression is not MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "Tables",
                Expression: IdentifierNameSyntax dataSet
            }
            || !_dataSetLocals.TryGetValue(dataSet.Identifier.ValueText, out var mapping)
            || table.ArgumentList.Arguments.Count != 1
            || table.ArgumentList.Arguments[0].Expression is not LiteralExpressionSyntax { Token.Value: int index }
            || index != 0) return null;
        return mapping;
    }

    /// <summary>Calls on `combo.Items`: Add, AddRange, Insert, RemoveAt, Remove, Clear, Contains, IndexOf over the model's string items.</summary>
    private string? ComboItemsMethod(ExpressionSyntax receiver, string method, InvocationExpressionSyntax inv)
    {
        if (receiver is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Items", Expression: var owner } || ControlOf(owner) is not { } id || !_scope.Combos.Contains(id)) return null;
        _scope.Output.UsesViewModel = true;
        var items = $"vm.{id}.items";
        var subItems = $"vm.{id}.itemSubItems";
        var args = inv.ArgumentList.Arguments;
        string Arg(int i) => Ex(args[i].Expression);
        return (method, args.Count) switch
        {
            ("Add", 1) when IsListItem(args[0].Expression) => ReferenceEquals(inv, _statementCall)
                ? $"((item) => {{ {items}.push(item.text); {subItems}.push(item.subItems); }})({Arg(0)})"
                : $"((item) => ({items}.push(item.text), {subItems}.push(item.subItems), {items}.length - 1))({Arg(0)})",
            ("Add", 1) => ReferenceEquals(inv, _statementCall)
                ? $"((value) => {{ {items}.push(String(value)); {subItems}.push([]); }})({Arg(0)})"
                : $"((value) => ({items}.push(String(value)), {subItems}.push([]), {items}.length - 1))({Arg(0)})",
            ("AddRange", 1) =>
                $"((values) => {{ {items}.push(...values.map(String)); {subItems}.push(...values.map(() => [])); }})({Arg(0)})",
            ("Insert", 2) =>
                $"((index, value) => {{ {items}.splice(index, 0, String(value)); {subItems}.splice(index, 0, []); }})({Arg(0)}, {Arg(1)})",
            ("RemoveAt", 1) =>
                $"((index) => {{ {items}.splice(index, 1); {subItems}.splice(index, 1); }})({Arg(0)})",
            ("Remove", 1) =>
                $"((index) => {{ if (index >= 0) {{ {items}.splice(index, 1); {subItems}.splice(index, 1); }} }})({items}.indexOf(String({Arg(0)})))",
            ("Clear", 0) => $"vm.{id}.clear()",
            ("Contains", 1) => $"{items}.includes(String({Arg(0)}))",
            ("IndexOf", 1) => $"{items}.indexOf(String({Arg(0)}))",
            _ => throw new Untranslatable($"call to {id}.Items.{method}(...) is not translated")
        };
    }

    private string? ListMethod(ExpressionSyntax receiver, string method, InvocationExpressionSyntax inv)
    {
        if (ComboItemsMethod(receiver, method, inv) is { } comboCall) return comboCall;
        var argList = inv.ArgumentList.Arguments;
        if (receiver is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SubItems", Expression: var owner } && IsListItem(owner))
        {
            var sub = $"{Ex(owner)}.subItems";
            return (method, argList.Count) switch
            {
                ("Add", 1) => $"{sub}.push({(IsListItem(argList[0].Expression) ? Ex(argList[0].Expression) + ".text" : Ex(argList[0].Expression))})",
                ("Clear", 0) => $"{sub}.splice(0)",
                _ => throw new Untranslatable($"SubItems.{method}(...)")
            };
        }

        if (ListCollectionOf(receiver) is not { } coll) return null;
        var target = ListCollection(coll.Id, coll.Kind);
        switch (coll.Kind, method, argList.Count)
        {
            case ("Items", "Add", 1):
                var item = ListItemArgument(argList[0].Expression);
                // As a statement the new item is not used; otherwise return the (proxied) item so later writes are observed.
                return ReferenceEquals(inv, _statementCall) ? $"{target}.push({item})" : $"{target}[{target}.push({item}) - 1]";
            case ("Items", "Insert", 2): return $"{target}.splice({Ex(argList[0].Expression)}, 0, {ListItemArgument(argList[1].Expression)})";
            case ("Items", "RemoveAt", 1): return $"{target}.splice({Ex(argList[0].Expression)}, 1)";
            case ("Items" or "Columns", "Clear", 0): return $"{target}.splice(0)";
            case ("SelectedItems", "Clear", 0): return $"vm.{coll.Id}.items.forEach((it) => {{ it.selected = false; }})";
            case ("Columns", "Add", 1 or 2 or 3) when argList[0].Expression is not ObjectCreationExpressionSyntax and not IdentifierNameSyntax:
                var width = argList.Count >= 2 ? $", width: {Ex(argList[1].Expression)}" : "";
                return $"{target}.push({{ header: {Ex(argList[0].Expression)}{width} }})";
        }
        throw new Untranslatable($"call to {coll.Id}.{coll.Kind}.{method}(...) is not translated");
    }

    /// <summary>An argument of Items.Add / Insert: an item (new ListViewItem, a local) or plain text that becomes a new item.</summary>
    private string ListItemArgument(ExpressionSyntax arg) =>
        IsListItem(arg) || arg is ObjectCreationExpressionSyntax { Type: IdentifierNameSyntax { Identifier.ValueText: "ListViewItem" } }
            ? Ex(arg)
            : $"wfListItem({Ex(arg)})";

    private string CreateListItem(ObjectCreationExpressionSyntax oc)
    {
        var args = oc.ArgumentList?.Arguments ?? default;
        if (args.Count == 0) return "wfListItem()";
        var first = args[0].Expression;
        var isArray = first is ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax
                      || first is IdentifierNameSyntax id && _method?.Parameters.FirstOrDefault(p => p.Name == id.Identifier.ValueText)?.Type == "string[]";
        if (args.Count == 1) return isArray ? $"wfListItemFromArray({Ex(first)})" : $"wfListItem({Ex(first)})";
        if (args.Count == 2 && !isArray && args[1].Expression is LiteralExpressionSyntax { Token.Value: string }) return $"wfListItem({Ex(first)}, [], {Ex(args[1].Expression)})";
        throw new Untranslatable("ListViewItem constructor overload");
    }

    /// <summary>`clb.GetItemChecked(i)` / `clb.SetItemChecked(i, on)` over the model's checked indices.</summary>
    private string? CheckedListMethod(ExpressionSyntax receiver, string method, InvocationExpressionSyntax inv)
    {
        if (ControlOf(receiver) is not { } id || !_scope.CheckedLists.Contains(id)) return null;
        var args = inv.ArgumentList.Arguments;
        _scope.Output.UsesViewModel = true;
        return (method, args.Count) switch
        {
            ("GetItemChecked", 1) => $"vm.{id}.checkedIndices.includes({Ex(args[0].Expression)})",
            ("SetItemChecked", 2) => $"wfSetItemChecked(vm.{id}.checkedIndices, {Ex(args[0].Expression)}, {Ex(args[1].Expression)})",
            _ => null
        };
    }

    // ------------------------------------------------------------------------------------------------- DataGridView rows

    /// <summary>The `e` of a handler wired to a grid cell event: `e.RowIndex` / `e.ColumnIndex` read the grid's cell event.</summary>
    private bool IsGridEventArgument(string name) =>
        _method is { Parameters.Count: 2 } m && m.Parameters[1].Name == name && _scope.Functions.TryGetValue(m.Name, out var functions) && functions.Any(f => f.Member == m && f.GridEvent);

    private EventPayloadKind CurrentEventPayload() =>
        _method is not null && _scope.Functions.TryGetValue(_method.Name, out var functions)
            ? functions.FirstOrDefault(f => f.Member == _method)?.EventPayload ?? EventPayloadKind.None
            : EventPayloadKind.None;

    private string? GridControl(ExpressionSyntax e) => ControlOf(e) is { } id && _scope.Grids.Contains(id) ? id : null;

    /// <summary>`grid.Rows` or `grid.SelectedRows`: the grid id.</summary>
    private string? RowsCollectionGrid(ExpressionSyntax e) => e is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Rows" or "SelectedRows" } m ? GridControl(m.Expression) : null;

    private string? GridOfColumn(ExpressionSyntax e) => e switch
    {
        ParenthesizedExpressionSyntax p => GridOfColumn(p.Expression),
        ElementAccessExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Columns" } columns }
            => GridControl(columns.Expression),
        _ => null
    };

    private (string Grid, string Row, string Column)? GridCellParts(ElementAccessExpressionSyntax access)
    {
        if (access.ArgumentList.Arguments.Count != 2 || GridControl(access.Expression) is not { } grid)
            return null;
        return (grid, Ex(access.ArgumentList.Arguments[0].Expression), Ex(access.ArgumentList.Arguments[1].Expression));
    }

    private string? GridCellAccess(ElementAccessExpressionSyntax access) =>
        GridCellParts(access) is { } parts
            ? $"wfGridCellAt(vm.{parts.Grid}, {parts.Row}, {parts.Column})"
            : null;

    /// <summary>The grid a row expression belongs to: a row local, `grid.CurrentRow`, `grid.Rows[i]`, `grid.SelectedRows[i]`.</summary>
    private string? GridOfRow(ExpressionSyntax e) => e switch
    {
        ParenthesizedExpressionSyntax p => GridOfRow(p.Expression),
        IdentifierNameSyntax id when _rowLocals.TryGetValue(id.Identifier.ValueText, out var g) && !_poisoned.Contains(id.Identifier.ValueText) => g,
        MemberAccessExpressionSyntax { Name.Identifier.ValueText: "CurrentRow" } m => GridControl(m.Expression),
        ElementAccessExpressionSyntax { Expression: var rows } => RowsCollectionGrid(rows),
        _ => null
    };

    /// <summary>`row.Cells[key].Value` (also EditedFormattedValue / FormattedValue): the grid, the row expression and the key (a column index, or a column name).</summary>
    private bool CellOf(MemberAccessExpressionSyntax ma, out string grid, out string row, out string key)
    {
        grid = row = key = "";
        if (ma.Name.Identifier.ValueText is not ("Value" or "EditedFormattedValue" or "FormattedValue")
            || ma.Expression is not ElementAccessExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Cells" } cells, ArgumentList.Arguments: { Count: 1 } keyArgs }
            || GridOfRow(cells.Expression) is not { } owner) return false;
        grid = owner;
        row = Ex(cells.Expression);
        key = Ex(keyArgs[0].Expression);
        return true;
    }

    /// <summary>`grid.Rows.Add / Clear / RemoveAt / Remove` and `grid.Columns.Add / Clear` over the grid model.</summary>
    private string? GridMethod(ExpressionSyntax receiver, string method, InvocationExpressionSyntax inv)
    {
        if (receiver is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Rows" or "Columns" } collection || GridControl(collection.Expression) is not { } id) return null;
        var isRows = collection.Name.Identifier.ValueText == "Rows";
        var args = inv.ArgumentList.Arguments;
        _scope.Output.UsesViewModel = true;
        string Arg(int i) => Ex(args[i].Expression);

        if (isRows)
        {
            switch (method, args.Count)
            {
                case ("Add", 0): return $"wfGridAddRow(vm.{id})";
                case ("Add", 1) when args[0].Expression is ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax: return $"wfGridAddRow(vm.{id}, {Arg(0)})";
                case ("Add", >= 1): return $"wfGridAddRow(vm.{id}, [{string.Join(", ", args.Select(x => Ex(x.Expression)))}])";
                case ("Insert", >= 2): return $"wfGridInsertRow(vm.{id}, {Arg(0)}, [{string.Join(", ", args.Skip(1).Select(x => Ex(x.Expression)))}])";
                case ("Clear", 0): return $"wfGridClearRows(vm.{id})";
                case ("RemoveAt", 1): return $"wfGridRemoveRowAt(vm.{id}, {Arg(0)})";
                case ("Remove", 1) when GridOfRow(args[0].Expression) is not null || args[0].Expression is IdentifierNameSyntax: return $"wfGridRemoveRow(vm.{id}, {Arg(0)})";
            }
            throw new Untranslatable($"call to {id}.Rows.{method}(...) is not translated");
        }

        switch (method, args.Count)
        {
            case ("Add", 2) or ("Add", 1) when args[0].Expression is LiteralExpressionSyntax or IdentifierNameSyntax or InterpolatedStringExpressionSyntax or BinaryExpressionSyntax:
                return args.Count == 1 ? $"wfGridAddColumn(vm.{id}, {Arg(0)})" : $"wfGridAddColumn(vm.{id}, {Arg(0)}, {Arg(1)})";
            case ("Clear", 0): return $"vm.{id}.columns.splice(0)";
            case ("RemoveAt", 1): return $"wfGridRemoveColumn(vm.{id}, {Arg(0)})";
            case ("Remove", 1): return $"wfGridRemoveColumn(vm.{id}, {Arg(0)})";
        }
        throw new Untranslatable($"call to {id}.Columns.{method}(...) is not translated (a column object is not supported yet)");
    }

    // ------------------------------------------------------------------------------------------------- TreeView

    private static readonly Dictionary<string, string> TreeNodeProps = new(StringComparer.Ordinal)
    {
        ["Text"] = "text", ["Name"] = "name", ["Tag"] = "tag", ["Checked"] = "checked", ["Nodes"] = "nodes", ["IsExpanded"] = "expanded",
        ["ImageKey"] = "imageKey", ["ImageIndex"] = "imageIndex"
    };

    /// <summary>True when the expression is a TreeNode: a typed local, the tree's SelectedNode, an element of a Nodes collection, or the node a Nodes.Add call returns.</summary>
    private bool IsTreeNode(ExpressionSyntax e) => e switch
    {
        IdentifierNameSyntax id => _nodeLocals.Contains(id.Identifier.ValueText) && !_poisoned.Contains(id.Identifier.ValueText),
        ParenthesizedExpressionSyntax p => IsTreeNode(p.Expression),
        ElementAccessExpressionSyntax el => IsNodesCollection(el.Expression),
        MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SelectedNode" } m => ControlOf(m.Expression) is { } id && _scope.TreeViews.Contains(id),
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Add" } add } => IsNodesCollection(add.Expression),
        _ => false
    };

    /// <summary>`tv.Nodes` on a tree of this page, or `node.Nodes` on a TreeNode.</summary>
    private bool IsNodesCollection(ExpressionSyntax e) =>
        e is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Nodes" } m && (ControlOf(m.Expression) is { } id && _scope.TreeViews.Contains(id) || IsTreeNode(m.Expression));

    /// <summary>An argument of Nodes.Add / Insert: a node (new TreeNode, a local) or plain text that becomes a new node.</summary>
    private string TreeNodeArgument(ExpressionSyntax arg) =>
        IsTreeNode(arg) || arg is ObjectCreationExpressionSyntax { Type: IdentifierNameSyntax { Identifier.ValueText: "TreeNode" } }
            ? Ex(arg)
            : $"wfTreeNode({Ex(arg)})";

    private string CreateTreeNode(ObjectCreationExpressionSyntax oc)
    {
        var args = oc.ArgumentList?.Arguments ?? default;
        return args.Count switch
        {
            0 => "wfTreeNode()",
            1 => $"wfTreeNode({Ex(args[0].Expression)})",
            2 => $"wfTreeNode({Ex(args[0].Expression)}, {Ex(args[1].Expression)})",
            _ => throw new Untranslatable("TreeNode constructor overload")
        };
    }

    /// <summary>`Nodes.Add/AddRange/Insert/RemoveAt/Remove/Clear/Contains/IndexOf`, `ExpandAll/CollapseAll` on a tree, `Expand/Collapse/Toggle/ExpandAll/CollapseAll` on a node.</summary>
    private string? TreeMethod(ExpressionSyntax receiver, string method, InvocationExpressionSyntax inv)
    {
        var args = inv.ArgumentList.Arguments;
        if (IsNodesCollection(receiver))
        {
            var list = Ex(receiver);
            switch (method, args.Count)
            {
                case ("Add", 1):
                    var node = TreeNodeArgument(args[0].Expression);
                    return ReferenceEquals(inv, _statementCall) ? $"{list}.push({node})" : $"{list}[{list}.push({node}) - 1]";
                case ("AddRange", 1): return $"{list}.push(...({Ex(args[0].Expression)}))";
                case ("Insert", 2): return $"{list}.splice({Ex(args[0].Expression)}, 0, {TreeNodeArgument(args[1].Expression)})";
                case ("RemoveAt", 1): return $"{list}.splice({Ex(args[0].Expression)}, 1)";
                case ("Remove", 1): return $"{list}.splice({list}.indexOf({Ex(args[0].Expression)}) >>> 0, 1)";
                case ("Clear", 0): return $"{list}.splice(0)";
                case ("Contains", 1): return $"{list}.includes({Ex(args[0].Expression)})";
                case ("IndexOf", 1): return $"{list}.indexOf({Ex(args[0].Expression)})";
            }
            throw new Untranslatable($"call to Nodes.{method}(...) is not translated");
        }

        if (ControlOf(receiver) is { } id && _scope.TreeViews.Contains(id) && args.Count == 0 && method is "ExpandAll" or "CollapseAll")
        {
            _scope.Output.UsesViewModel = true;
            return $"wfSetExpanded(vm.{id}.nodes, {(method == "ExpandAll" ? "true" : "false")})";
        }
        if (IsTreeNode(receiver) && args.Count == 0)
        {
            var node = Ex(receiver);
            switch (method)
            {
                case "Expand": return $"({node}.expanded = true)";
                case "Collapse": return $"({node}.expanded = false)";
                case "Toggle": return $"({node}.expanded = !{node}.expanded)";
                case "ExpandAll": return $"wfSetExpanded([{node}], true)";
                case "CollapseAll": return $"wfSetExpanded([{node}], false)";
                case "EnsureVisible": throw new Dropped("EnsureVisible() has no effect on the rendered tree");
            }
        }
        return null;
    }

    /// <summary>The control id when the expression is `ctl` or `this.ctl` and names a control of this page.</summary>
    private string? ControlOf(ExpressionSyntax e)
    {
        if (e is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } thisMember)
        {
            var control = thisMember.Name.Identifier.ValueText;
            return _scope.Controls.Contains(control) || control == _scope.RootId ? control : null;
        }
        var name = e switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            _ => null
        };
        if (name is null || _locals.Contains(name) || _scope.Fields.ContainsKey(name)) return null;
        return _scope.Controls.Contains(name) || name == _scope.RootId ? name : null;
    }

    private static string? ControlName(ExpressionSyntax e) => e switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member => member.Name.Identifier.ValueText,
        _ => null
    };

    private string? DataTableName(ExpressionSyntax expression)
    {
        if (expression is ParenthesizedExpressionSyntax parenthesized) return DataTableName(parenthesized.Expression);
        if (expression is CastExpressionSyntax cast) return DataTableName(cast.Expression);
        var name = expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member => member.Name.Identifier.ValueText,
            _ => null
        };
        if (name is null) return null;
        if (_dataTableLocals.Contains(name)) return name;
        return _scope.Fields.TryGetValue(name, out var field)
               && field.Type.Trim().TrimEnd('?').Split('.').Last() == "DataTable" ? name : null;
    }

    private string? DataTableRowsName(ExpressionSyntax expression) =>
        expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Rows", Expression: var table }
            ? DataTableName(table)
            : null;

    private string? DataSourceGrid(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized) expression = parenthesized.Expression;
        if (expression is CastExpressionSyntax cast) expression = cast.Expression;
        if (expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "DataSource", Expression: var owner }) return null;
        var id = ControlOf(owner);
        if (id is null) id = owner switch
        {
            IdentifierNameSyntax name when _scope.Controls.Contains(name.Identifier.ValueText) => name.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member when _scope.Controls.Contains(member.Name.Identifier.ValueText) => member.Name.Identifier.ValueText,
            _ => null
        };
        return id is not null && _scope.Grids.Contains(id) ? id : null;
    }

    private string? DataRowCellAccess(ElementAccessExpressionSyntax access)
    {
        if (DataRowCellParts(access) is not { } parts) return null;
        return $"wfDataRowCell({Ex(parts.Row)}, {Ex(parts.Key)}, [{string.Join(", ", parts.Columns.Select(Str))}])";
    }

    private (ExpressionSyntax Row, ExpressionSyntax Key, IReadOnlyList<string> Columns)? DataRowCellParts(ElementAccessExpressionSyntax access)
    {
        if (access.ArgumentList.Arguments.Count != 1) return null;
        IReadOnlyList<string>? columns = null;
        var isDataRow = false;
        if (access.Expression is IdentifierNameSyntax row && _dataRowLocals.Contains(row.Identifier.ValueText))
        {
            isDataRow = true;
            _dataRowColumns.TryGetValue(row.Identifier.ValueText, out columns);
        }
        else if (access.Expression is ElementAccessExpressionSyntax rowAccess
                 && DataTableRowsName(rowAccess.Expression) is { } rowTable)
        {
            isDataRow = true;
            _scope.DataTableColumns.TryGetValue(rowTable, out columns);
        }
        else if (access.Expression is ElementAccessExpressionSyntax
                 {
                     Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Rows", Expression: ElementAccessExpressionSyntax tableAccess }
                 }
                 && DataSetTableMapping(tableAccess) is { } dataSetMapping)
        {
            isDataRow = true;
            columns = dataSetMapping.Columns;
        }
        if (!isDataRow) return null;

        var key = access.ArgumentList.Arguments[0].Expression;
        if (key is LiteralExpressionSyntax { Token.Value: int ordinal })
        {
            if (columns is not { Count: > 0 })
                throw new Untranslatable("DataRow numeric column access without inferred column order");
            if (ordinal < 0 || ordinal >= columns.Count)
                throw new Untranslatable($"DataRow column index {ordinal} is outside the inferred table columns");
        }
        return (access.Expression, key, columns ?? Array.Empty<string>());
    }

    private string NullableAccess(ExpressionSyntax expression, string key)
    {
        var target = Ex(expression);
        return $"{target}{(NullableLocal(expression) is null ? "" : "?.")}[{key}]";
    }

    private string? NullableLocal(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => NullableLocal(parenthesized.Expression),
        IdentifierNameSyntax id when _nullableLocals.Contains(id.Identifier.ValueText) => id.Identifier.ValueText,
        ElementAccessExpressionSyntax element => NullableLocal(element.Expression),
        MemberAccessExpressionSyntax member => NullableLocal(member.Expression),
        _ => null
    };

    private string? DataTableMethod(ExpressionSyntax receiver, string method, InvocationExpressionSyntax invocation)
    {
        if (receiver is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Columns", Expression: var table }
            && DataTableName(table) is not null)
        {
            if (method == "Add") throw new Dropped("DataTable.Columns.Add defines schema metadata; the inferred grid columns carry the schema");
            return null;
        }

        if (DataTableName(receiver) is { } dataTable)
        {
            if (method == "NewRow" && invocation.ArgumentList.Arguments.Count == 0) return "{} as Record<string, unknown>";
            if (method == "Clear" && invocation.ArgumentList.Arguments.Count == 0) return $"{Identifier(dataTable)}.splice(0)";
            if (method == "Dispose" && invocation.ArgumentList.Arguments.Count == 0) throw new Dropped("DataTable.Dispose has no browser resource to release");
        }

        if (DataTableRowsName(receiver) is { } rows)
        {
            var args = invocation.ArgumentList.Arguments;
            return (method, args.Count) switch
            {
                ("Add", 1) => $"{Identifier(rows)}.push({Ex(args[0].Expression)})",
                ("Clear", 0) => $"{Identifier(rows)}.splice(0)",
                ("RemoveAt", 1) => $"{Identifier(rows)}.splice({Ex(args[0].Expression)}, 1)",
                ("Remove", 1) => $"((index) => {{ if (index >= 0) {Identifier(rows)}.splice(index, 1); }})({Identifier(rows)}.indexOf({Ex(args[0].Expression)}))",
                _ => throw new Untranslatable($"DataTable.Rows.{method}(...) is not translated")
            };
        }

        if (method == "Delete" && invocation.ArgumentList.Arguments.Count == 0
            && receiver is ElementAccessExpressionSyntax row
            && DataTableRowsName(row.Expression) is { } owner)
            return $"{Identifier(owner)}.splice({Ex(row.ArgumentList.Arguments[0].Expression)}, 1)";
        return null;
    }

    /// <summary>Simple type name for `string`, `Math`, `Vendor.Api`, ... when the expression denotes a type, not a variable.</summary>
    private string? StaticTypeName(ExpressionSyntax e)
    {
        switch (e)
        {
            case PredefinedTypeSyntax p: return p.Keyword.Text;
            case IdentifierNameSyntax id:
                var n = id.Identifier.ValueText;
                if (_locals.Contains(n) || _scope.Fields.ContainsKey(n) || _scope.Controls.Contains(n) || _formLocals.ContainsKey(n)) return null;
                return char.IsUpper(n[0]) || n is "string" or "int" ? n : null;
            case MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax ns } m when m.Name.Identifier.ValueText.Length > 0 && char.IsUpper(m.Name.Identifier.ValueText[0]) && _scope.Vocabulary.IsNamespaceRoot(ns.Identifier.ValueText):
                return m.Name.Identifier.ValueText;
            default: return null;
        }
    }

    private static string SimpleTypeName(TypeSyntax t) => t switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.ValueText,
        GenericNameSyntax g => g.Identifier.ValueText,
        IdentifierNameSyntax i => i.Identifier.ValueText,
        _ => t.ToString()
    };

    /// <summary>
    /// An expression-bodied lambda (`x => x.Id == id`) as an arrow function; its parameters are locals of the body. Block bodies and async lambdas are not translated
    /// (a block would need the statement translator, with its own scope).
    /// </summary>
    private string Lambda(IEnumerable<string> parameters, CSharpSyntaxNode body, SyntaxToken asyncKeyword)
    {
        if (body is not ExpressionSyntax expression || !asyncKeyword.IsKind(SyntaxKind.None)) throw new Untranslatable("lambda / anonymous method");
        var names = parameters.ToList();
        var added = names.Where(n => _locals.Add(n)).ToList();
        try
        {
            var text = Ex(expression);
            return $"{(text.Contains("await ", StringComparison.Ordinal) ? "async " : "")}({string.Join(", ", names)}) => {text}";
        }
        finally
        {
            foreach (var n in added) _locals.Remove(n);
        }
    }

    private string Cast(CastExpressionSyntax cast)
    {
        var inner = Ex(cast.Expression);
        return cast.Type.ToString() switch
        {
            "int" or "long" or "short" or "byte" or "double" or "float" or "decimal" or "uint" or "ulong" => $"Number({inner})",
            "string" => $"String({inner})",
            "bool" => $"Boolean({inner})",
            _ => inner
        };
    }

    private string Interpolated(InterpolatedStringExpressionSyntax s)
    {
        var sb = new StringBuilder("`");
        foreach (var part in s.Contents)
        {
            switch (part)
            {
                case InterpolatedStringTextSyntax t: sb.Append(EscapeTemplate(t.TextToken.ValueText)); break;
                case InterpolationSyntax i:
                    if (i.AlignmentClause is not null || i.FormatClause is not null) throw new Untranslatable("interpolation with alignment/format specifier");
                    sb.Append("${").Append(Ex(i.Expression)).Append('}');
                    break;
            }
        }
        return sb.Append('`').ToString();
    }

    private static string EscapeTemplate(string text) => text.Replace("\\", "\\\\").Replace("`", "\\`").Replace("${", "\\${").Replace("\r", "\\r").Replace("\n", "\\n");

    private string IsPattern(IsPatternExpressionSyntax ip) => ip.Pattern switch
    {
        ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } } => $"{Ex(ip.Expression)} === null",
        UnaryPatternSyntax { Pattern: ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } } } => $"{Ex(ip.Expression)} !== null",
        _ => throw new Untranslatable("type/pattern test (is)")
    };

    private string ConditionalAccess(ConditionalAccessExpressionSyntax ca)
    {
        var recv = Ex(ca.Expression);
        return ca.WhenNotNull switch
        {
            MemberBindingExpressionSyntax mb => $"{recv}?.{mb.Name.Identifier.ValueText}",
            InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax mb2 } inv when InstanceSuffix(mb2.Name.Identifier.ValueText, inv.ArgumentList.Arguments.Select(a => Ex(a.Expression)).ToList()) is { } suffix
                => $"{recv}?{suffix}",
            _ => throw new Untranslatable("conditional access (?.)")
        };
    }

    // -------------------------------------------------------------------------------------------- binary / assignment

    private string Binary(BinaryExpressionSyntax b)
    {
        var op = b.OperatorToken.Text;
        if (b.IsKind(SyntaxKind.AsExpression)) return Ex(b.Left);
        if (b.IsKind(SyntaxKind.IsExpression)) throw new Untranslatable("type test (is)");

        if (op is "==" or "!=" && TryTabCompare(b, out var tabCompare)) return tabCompare;
        if (op is "==" or "!=" && TryDialogCompare(b, out var dialog)) return dialog;
        if (op is "==" or "!=" && DataSetTableNullCheck(b) is { } tableNullCheck) return tableNullCheck;

        var left = Ex(b.Left);
        var right = Ex(b.Right);
        // Non-short-circuit boolean `&` / `|` (both sides are conditions): `&&` / `||` (same result; a side effect on the right of a false `&` is skipped).
        if (op is "&" or "|" && IsConditionLike(b.Left) && IsConditionLike(b.Right)) op = op == "&" ? "&&" : "||";
        op = op switch { "==" => "===", "!=" => "!==", _ => op };
        return $"{left} {op} {right}";
    }

    private string? DataSetTableNullCheck(BinaryExpressionSyntax expression)
    {
        var tableAccess = expression.Right.IsKind(SyntaxKind.NullLiteralExpression) ? expression.Left
            : expression.Left.IsKind(SyntaxKind.NullLiteralExpression) ? expression.Right
            : null;
        if (tableAccess is not ElementAccessExpressionSyntax table
            || DataSetTableMapping(table) is null
            || table.Expression is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax dataSet })
            return null;

        var isNotNull = expression.OperatorToken.IsKind(SyntaxKind.ExclamationEqualsToken);
        return $"{dataSet.Identifier.ValueText} {(isNotNull ? "!==" : "===")} null";
    }

    /// <summary>Syntactically a boolean: a comparison, a logical operation, `!x`, `true`/`false`, or a parenthesised one.</summary>
    private static bool IsConditionLike(ExpressionSyntax e) => e switch
    {
        ParenthesizedExpressionSyntax p => IsConditionLike(p.Expression),
        PrefixUnaryExpressionSyntax u => u.IsKind(SyntaxKind.LogicalNotExpression),
        LiteralExpressionSyntax l => l.IsKind(SyntaxKind.TrueLiteralExpression) || l.IsKind(SyntaxKind.FalseLiteralExpression),
        BinaryExpressionSyntax b => b.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression or SyntaxKind.LessThanExpression
            or SyntaxKind.LessThanOrEqualExpression or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression
            or SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalOrExpression,
        _ => false
    };

    private bool TryDialogCompare(BinaryExpressionSyntax b, out string result)
    {
        result = "";
        var negate = b.OperatorToken.Text == "!=";
        var (value, constant) = IsDialogResultMember(b.Right, out var rightName) ? (b.Left, rightName)
            : IsDialogResultMember(b.Left, out var leftName) ? (b.Right, leftName) : (null, null);
        if (value is null || constant is null) return false;

        // MessageBox.Show(..., YesNo) == DialogResult.Yes  ->  (await dialog.confirm(...))
        var isConfirmValue = (IsMessageBoxShow(value, out var mb) && HasButtons(mb))
                             || (value is IdentifierNameSyntax id && _confirmLocals.Contains(id.Identifier.ValueText));
        if (isConfirmValue)
        {
            var positive = constant is "Yes" or "OK";
            var text = value is IdentifierNameSyntax idv && _confirmLocals.Contains(idv.Identifier.ValueText) ? idv.Identifier.ValueText : Ex(value);
            var asBool = positive != negate ? text : $"!{text}";
            result = asBool;
            return true;
        }
        result = $"{Ex(value)} {(negate ? "!==" : "===")} {Str(constant)}";
        return true;
    }

    private static bool IsDialogResultMember(ExpressionSyntax e, out string name)
    {
        name = "";
        if (e is MemberAccessExpressionSyntax m
            && (m.Expression is IdentifierNameSyntax { Identifier.ValueText: "DialogResult" }
                || m.Expression.ToString() is "System.Windows.Forms.DialogResult" or "Windows.Forms.DialogResult"))
        {
            name = m.Name.Identifier.ValueText;
            return true;
        }
        return false;
    }

    private string Assign(AssignmentExpressionSyntax a)
    {
        var op = a.OperatorToken.Text;

        if (a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Left is MemberAccessExpressionSyntax bindingSourceLeft
            && ControlOf(bindingSourceLeft.Expression) is { } bindingSourceId && _scope.BindingSources.Contains(bindingSourceId))
        {
            _scope.Output.UsesViewModel = true;
            var target = bindingSourceLeft.Name.Identifier.ValueText switch
            {
                "DataSource" => "source",
                "DataMember" => "dataMember",
                "Position" => "position",
                _ => null
            };
            if (target is not null) return $"vm.{bindingSourceId}.{target} = {Ex(a.Right, top: true)}";
            throw new Untranslatable($"BindingSource assignment to {bindingSourceLeft.Name.Identifier.ValueText} is not supported");
        }

        if (a.Left is MemberAccessExpressionSyntax bindingLeft
            && ControlOf(bindingLeft.Expression) is { } boundControlId
            && _scope.DataBindings.TryGetValue((boundControlId, bindingLeft.Name.Identifier.ValueText), out var bindingTarget))
        {
            if (!a.IsKind(SyntaxKind.SimpleAssignmentExpression))
                throw new Untranslatable($"compound assignment to bound property {boundControlId}.{bindingLeft.Name.Identifier.ValueText}");
            _scope.Output.UsesViewModel = true;
            return $"vm.{bindingTarget.SourceId}.current[{Str(bindingTarget.Member)}] = {Ex(a.Right, top: true)}";
        }

        // grid.DataSource = list: the rows of the grid (a null source empties it)
        if (a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "DataSource" } sourceLeft && GridControl(sourceLeft.Expression) is { } sourceGrid)
        {
            _scope.Output.UsesViewModel = true;
            return $"wfGridSetDataSource(vm.{sourceGrid}, {Ex(a.Right)})";
        }

        if (a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Left is ElementAccessExpressionSyntax dataRowCell
            && DataRowCellParts(dataRowCell) is { } dataRowParts)
        {
            return $"wfDataRowSetCell({Ex(dataRowParts.Row)}, {Ex(dataRowParts.Key)}, [{string.Join(", ", dataRowParts.Columns.Select(Str))}], {Ex(a.Right)})";
        }

        if (a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Left is ElementAccessExpressionSyntax gridCell
            && GridCellParts(gridCell) is { } parts)
        {
            _scope.Output.UsesViewModel = true;
            return $"wfGridSetCellAt(vm.{parts.Grid}, {parts.Row}, {parts.Column}, {Ex(a.Right)})";
        }

        if (a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Left is MemberAccessExpressionSyntax gridProperty)
        {
            var property = gridProperty.Name.Identifier.ValueText;
            if (GridControl(gridProperty.Expression) is { } grid
                && property is "RowSel" or "Row" or "ColSel" or "Col")
            {
                _scope.Output.UsesViewModel = true;
                return property is "RowSel" or "Row"
                    ? $"wfGridSetSelectedRow(vm.{grid}, {Ex(a.Right)})"
                    : $"vm.{grid}.selectedColumnIndex = {Ex(a.Right)}";
            }
            if (property == "Visible" && GridOfRow(gridProperty.Expression) is { } rowGrid)
            {
                _scope.Output.UsesViewModel = true;
                return $"wfGridSetRowVisible(vm.{rowGrid}, vm.{rowGrid}.rows.indexOf({Ex(gridProperty.Expression)}), {Ex(a.Right)})";
            }
            if (property == "Visible" && GridOfColumn(gridProperty.Expression) is { } columnGrid)
            {
                _scope.Output.UsesViewModel = true;
                return $"wfGridSetColumnVisible(vm.{columnGrid}, vm.{columnGrid}.columns.indexOf({Ex(gridProperty.Expression)}), {Ex(a.Right)})";
            }
            if (property == "Selected" && GridOfRow(gridProperty.Expression) is { } selectedGrid)
            {
                _scope.Output.UsesViewModel = true;
                return $"wfGridSetRowSelected(vm.{selectedGrid}, {Ex(gridProperty.Expression)}, {Ex(a.Right)})";
            }
        }

        // row.Cells[k].Value = x
        if (a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Left is MemberAccessExpressionSyntax cellLeft && CellOf(cellLeft, out var setGrid, out var setRow, out var setKey))
        {
            _scope.Output.UsesViewModel = true;
            return $"wfGridSetCell(vm.{setGrid}, {setRow}, {setKey}, {Ex(a.Right)})";
        }

        if (TryTabAssign(a, out var tabAssign)) return tabAssign;

        // node.ImageKey / item.ImageIndex = x: the image comes from the control's image list; a computed key (a call on an unresolvable helper) is appearance only.
        if (a.IsKind(SyntaxKind.SimpleAssignmentExpression) && a.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ImageKey" or "ImageIndex" } imageLeft
            && (IsTreeNode(imageLeft.Expression) || IsListItem(imageLeft.Expression)))
        {
            string imageValue;
            try { imageValue = Ex(a.Right); }
            catch (Untranslatable) { throw new Dropped($"{imageLeft.Name.Identifier.ValueText} is appearance-only (the image is chosen by a computed key)"); }
            return $"{Ex(imageLeft.Expression)}.{(imageLeft.Name.Identifier.ValueText == "ImageKey" ? "imageKey" : "imageIndex")} = {imageValue}";
        }

        // Event subscription in code: the source engine records it as wiring (`Wired.<Event> = "code"`), so the markup binds the handler.
        if (a.IsKind(SyntaxKind.AddAssignmentExpression) && a.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var wiredEvent } wiredLeft
            && (wiredLeft.Expression is ThisExpressionSyntax ? _scope.RootId : ControlOf(wiredLeft.Expression)) is { } wiredId && _scope.CodeWired.Contains($"{wiredId}.{wiredEvent}"))
            throw new WiredInMarkup($"{wiredId}.{wiredEvent}");

        // Event subscription in code: x.Click += handler
        if (a.IsKind(SyntaxKind.AddAssignmentExpression) && a.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var evt }
            && evt is "Click" or "TextChanged" or "SelectedIndexChanged" or "CheckedChanged" or "DoubleClick" or "KeyDown" or "KeyPress" or "Tick")
            throw new Untranslatable($"event subscription in code ({evt} += ...)");

        // this.DialogResult = DialogResult.OK / DialogResult = ...: remembered for the next Close()
        if (a.Left is IdentifierNameSyntax { Identifier.ValueText: "DialogResult" } || a.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "DialogResult", Expression: ThisExpressionSyntax })
        {
            _pendingResult = a.Right is MemberAccessExpressionSyntax rm ? rm.Name.Identifier.ValueText : null;
            throw new Dropped("DialogResult is passed to dialog.close(result)");
        }
        if (a.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Current", Expression: IdentifierNameSyntax { Identifier.ValueText: "Cursor" } })
            throw new Dropped("cursor");
        if (a.Left is IdentifierNameSyntax { Identifier.ValueText: "Cursor" } || a.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Cursor", Expression: ThisExpressionSyntax })
            throw new Dropped("cursor");

        if (a.Left is MemberAccessExpressionSyntax lm && SubItemText(lm, out _, out var subIdx) && subIdx is not LiteralExpressionSyntax)
            throw new Untranslatable("assignment to SubItems[<expression>].Text");

        return $"{Ex(a.Left)} {op} {NullBang(a.Right, Ex(a.Right, top: true))}";
    }

    /// <summary>A literal null passed or assigned to a typed target: `null!` has type never, so it type-checks like C# does.</summary>
    private static string NullBang(ExpressionSyntax source, string text) =>
        source is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.NullLiteralExpression) ? "null!" : text;

    // ------------------------------------------------------------------------------------------------ object creation

    private string Create(ObjectCreationExpressionSyntax oc)
    {
        var type = SimpleTypeName(oc.Type);
        var args = oc.ArgumentList?.Arguments.ToList() ?? new List<ArgumentSyntax>();

        if (type is "List" or "ArrayList" or "HashSet" or "Queue" or "Stack")
        {
            if (oc.Initializer is { } init) return "[" + string.Join(", ", init.Expressions.Select(x => Ex(x))) + "]";
            return args.Count == 1 ? $"[...{Ex(args[0].Expression)}]" : "[]";
        }
        if (type is "Dictionary" or "SortedDictionary" or "Hashtable" && args.Count == 0 && oc.Initializer is null) return "{}";
        if (type == "DataTable") return "[] as Record<string, unknown>[]";
        if (type == "ListViewItem") return CreateListItem(oc);
        if (type == "TreeNode") return CreateTreeNode(oc);
        if (_scope.Support.TryGetValue(type, out var supportNew) && !supportNew.IsEnum && !supportNew.Ir.IsStatic) return CreateSupport(supportNew, oc);
        if (_comboItemTypes.Contains(type) && oc.Initializer is { } itemInitializer)
        {
            var fields = itemInitializer.Expressions.OfType<AssignmentExpressionSyntax>()
                .Where(a => a.Left is IdentifierNameSyntax && a.IsKind(SyntaxKind.SimpleAssignmentExpression))
                .ToList();
            if (fields.Count == itemInitializer.Expressions.Count
                && fields.Any(a => a.Left is IdentifierNameSyntax { Identifier.ValueText: "Text" })
                && fields.All(a => a.Left is IdentifierNameSyntax field && ListItemProps.ContainsKey(field.Identifier.ValueText)))
            {
                var text = fields.First(a => a.Left is IdentifierNameSyntax { Identifier.ValueText: "Text" });
                var extras = fields.Where(a => !ReferenceEquals(a, text))
                    .Select(a => $"{ListItemProps[((IdentifierNameSyntax)a.Left).Identifier.ValueText]}: {Ex(a.Right)}")
                    .ToList();
                var item = $"wfListItem({Ex(text.Right)})";
                return extras.Count == 0 ? item : $"Object.assign({item}, {{ {string.Join(", ", extras)} }})";
            }
        }
        if (type.EndsWith("Exception", StringComparison.Ordinal) || type == "Exception")
            return $"new Error({string.Join(", ", args.Take(1).Select(x => Ex(x.Expression)))})";
        if (type == "Guid" && args.Count == 0) return "crypto.randomUUID()";
        if (args.Count == 0 && _scope.Vocabulary.DtoTypeName(type) is { } dto)
        {
            // A contract data type: an object literal asserted to the generated interface (properties not listed stay undefined).
            _scope.Output.TypeImports.Add(dto);
            var fields = (oc.Initializer?.Expressions ?? default).Select(x => x is AssignmentExpressionSyntax { Left: IdentifierNameSyntax n } a
                ? $"{n.Identifier.ValueText}: {Ex(a.Right)}" : throw new Untranslatable("collection initializer on a data type"));
            var list = string.Join(", ", fields);
            return list.Length == 0 ? $"{{}} as {dto}" : $"{{ {list} }} as {dto}";
        }
        throw new Untranslatable($"construction of {oc.Type} not resolvable from IR", wireToRealApi: true);
    }

    private string ArrayCreate(ArrayCreationExpressionSyntax ac)
    {
        if (ac.Initializer is { } init) return "[" + string.Join(", ", init.Expressions.Select(x => Ex(x))) + "]";
        if (ac.Type.RankSpecifiers.Count == 1 && ac.Type.RankSpecifiers[0].Sizes.Count == 1)
            return $"new Array({Ex(ac.Type.RankSpecifiers[0].Sizes[0])})";
        throw new Untranslatable("array creation");
    }

    // ---------------------------------------------------------------------------------------------------- invocation

    private static bool IsMessageBoxShow(ExpressionSyntax e, out InvocationExpressionSyntax inv)
    {
        inv = null!;
        if (e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Show", Expression: var recv } } i
            && recv.ToString() is "MessageBox" or "System.Windows.Forms.MessageBox")
        {
            inv = i;
            return true;
        }
        return false;
    }

    /// <summary>The MessageBoxButtons member named by the call (`OK` when none is given).</summary>
    private static string ButtonSet(InvocationExpressionSyntax mb)
    {
        var args = mb.ArgumentList.Arguments;
        if (args.Count < 3) return "OK";
        var text = args[2].Expression.ToString();
        return text[(text.LastIndexOf('.') + 1)..];
    }

    /// <summary>Yes/No and OK/Cancel are a boolean (`dialog.confirm`); the other button sets answer with a DialogResult name (`dialog.message`).</summary>
    private static bool HasButtons(InvocationExpressionSyntax mb) => ButtonSet(mb) is "YesNo" or "OKCancel";

    private static string? MessageIcon(InvocationExpressionSyntax mb)
    {
        var args = mb.ArgumentList.Arguments;
        if (args.Count < 4) return null;
        var icon = args[3].Expression.ToString();
        icon = icon[(icon.LastIndexOf('.') + 1)..];
        return icon switch
        {
            "Error" or "Hand" or "Stop" => "error",
            "Warning" or "Exclamation" => "warning",
            "Question" => "question",
            "Information" or "Asterisk" => "info",
            _ => null
        };
    }

    private static string Await(string call, bool top) => top ? $"await {call}" : $"(await {call})";

    private string ExplicitAwait(ExpressionSyntax expression)
    {
        var translated = Ex(expression);
        if (translated.StartsWith("(await ", StringComparison.Ordinal) && translated.EndsWith(")", StringComparison.Ordinal))
            return translated[1..^1];
        return translated.StartsWith("await ", StringComparison.Ordinal) ? translated : $"await {translated}";
    }

    private List<string> Args(InvocationExpressionSyntax inv) => Args(inv.ArgumentList);

    private List<string> Args(ArgumentListSyntax arguments, MemberFunction? callee = null)
    {
        var list = new List<string>();
        var position = 0;
        foreach (var arg in arguments.Arguments)
        {
            // `ref x` to a method that never assigns that parameter is plain pass-by-value in the browser (an object is shared either way).
            if (!arg.RefKindKeyword.IsKind(SyntaxKind.None) && !(arg.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) && callee is not null && ParameterNotAssigned(callee.Member, position)))
                throw new Untranslatable("ref/out argument");
            position++;
            if (arg.NameColon is not null) throw new Untranslatable("named argument");
            list.Add(NullBang(arg.Expression, Ex(arg.Expression)));
        }
        return list;
    }

    private string Invoke(InvocationExpressionSyntax inv, bool top)
    {
        if (_constantContext) throw new Untranslatable("method call in an initializer or default value");

        // Bare call: own method.
        if (inv.Expression is IdentifierNameSyntax bare)
        {
            if (bare.Identifier.ValueText is "Close" or "Hide" && !_scope.Functions.ContainsKey(bare.Identifier.ValueText)) return CloseCall();
            return CallOwn(bare.Identifier.ValueText, inv, top);
        }

        if (inv.Expression is not MemberAccessExpressionSyntax ma) throw new Untranslatable("call through an expression");
        var method = ma.Name.Identifier.ValueText;
        var receiver = ma.Expression;
        // `(new frmX() { MdiParent = this }).Show()`: the parentheses (and the initializer, which only sets a window property) do not change what is opened.
        if (method is "Show" or "ShowDialog") while (receiver is ParenthesizedExpressionSyntax paren) receiver = paren.Expression;

        if (receiver is ThisExpressionSyntax)
        {
            if (method is "Close" or "Hide" && !_scope.Functions.ContainsKey(method)) return CloseCall();
            if (method is "Show" or "ShowDialog" or "Activate" or "Focus") throw new Untranslatable($"this.{method}()");
            return CallOwn(method, inv, top);
        }

        if (method == "PerformClick" && inv.ArgumentList.Arguments.Count == 0
            && ControlName(receiver) is { } clicked && _scope.ClickHandlers.TryGetValue(clicked, out var handler))
            return CallOwn(handler, inv, top);

        if (ControlOf(receiver) is { } bindingSourceId && _scope.BindingSources.Contains(bindingSourceId))
        {
            _scope.Output.UsesViewModel = true;
            var position = $"vm.{bindingSourceId}.position";
            var count = $"vm.{bindingSourceId}.rows.length";
            return method switch
            {
                "MoveNext" => $"{position} = Math.min({position} + 1, Math.max(0, {count} - 1))",
                "MovePrevious" => $"{position} = Math.max(0, {position} - 1)",
                "MoveFirst" => $"{position} = 0",
                "MoveLast" => $"{position} = Math.max(0, {count} - 1)",
                "ResetBindings" or "ResetCurrentItem" or "EndEdit" => throw new Dropped($"BindingSource.{method} has no separate browser operation"),
                _ => throw new Untranslatable($"BindingSource.{method}(...) is not supported")
            };
        }

        // MessageBox.Show(...)
        if (IsMessageBoxShow(inv, out _)) return MessageBox(inv, top);

        // Forms: new frmX(...).ShowDialog() / f.ShowDialog()
        if (method is "ShowDialog" or "Show")
        {
            var formType = receiver switch
            {
                ObjectCreationExpressionSyntax oc when _scope.Units.ContainsKey(SimpleTypeName(oc.Type)) => SimpleTypeName(oc.Type),
                IdentifierNameSyntax id when _formLocals.TryGetValue(id.Identifier.ValueText, out var t) => t,
                _ => null
            };
            if (formType is not null) return ShowForm(formType, receiver, receiver is ObjectCreationExpressionSyntax { ArgumentList.Arguments.Count: > 0 }, top);
        }

        if (method == "Dispose" && receiver is IdentifierNameSyntax form && _formLocals.ContainsKey(form.Identifier.ValueText))
            throw new Dropped("form disposal has no browser equivalent");

        if (SupportTypeOf(receiver) is { IsEnum: false } supportClass) return CallSupport(supportClass, method, inv, top);
        if (SupportInstanceOf(receiver) is { } instanceType) return CallSupportInstance(instanceType, receiver, method, inv, top);
        if (DataTableMethod(receiver, method, inv) is { } dataTableCall) return dataTableCall;

        var typeName = StaticTypeName(receiver);
        if (typeName is not null) return StaticCall(typeName, method, inv, top);

        if (ListMethod(receiver, method, inv) is { } listCall) return listCall;
        if (TreeMethod(receiver, method, inv) is { } treeCall) return treeCall;
        if (GridMethod(receiver, method, inv) is { } gridCall) return gridCall;
        if (ImageListMethod(receiver, method, inv) is { } imageCall) return imageCall;
        if (TabPagesMethod(receiver, method, inv) is { } tabCall) return tabCall;
        if (HostMethod(receiver, method, inv) is { } hostCall) return hostCall;
        if (CheckedListMethod(receiver, method, inv) is { } checkedCall) return checkedCall;
        if (ControlOf(receiver) is not null && NoOpCalls.Contains(method)) throw new Dropped($"{method}() has no browser equivalent");

        // control.Method(...) is not translated (Select, Sort, ...)
        if (ControlOf(receiver) is { } cid) throw new Untranslatable($"call to control member {cid}.{method}(...) (not supported by the library or the model yet)");
        if (receiver is MemberAccessExpressionSyntax { Expression: var innerOwner, Name.Identifier.ValueText: var innerMember } && ControlOf(innerOwner) is { } ownerId && method == "ToString"
            && (inv.ArgumentList.Arguments.Count == 0 || (inv.ArgumentList.Arguments.Count == 1 && _scope.Calendars.Contains(ownerId) && innerMember == "SelectionStart"
                && inv.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax { Token.ValueText: "yyyy-MM-dd" })))
            return $"String({Ex(receiver)})"; // model-backed value (selected text, ISO date): already text
        if (receiver is MemberAccessExpressionSyntax { Expression: var inner } && ControlOf(inner) is { } cid2)
            throw new Untranslatable($"call to {cid2}.{((MemberAccessExpressionSyntax)receiver).Name.Identifier.ValueText}.{method}(...) (collection UI such as ListView/grid is not translated yet)");

        // main.WriteErrorLog(MethodBase.GetCurrentMethod(), ex): a call on an app-level helper we cannot see; error logging maps to the console.
        if (IsLoggingMethod(method) && receiver is IdentifierNameSyntax unresolved && !IsKnownName(unresolved.Identifier.ValueText))
            return $"console.error({string.Join(", ", Args(inv))})";

        if (OpaqueName(receiver) is { } opaqueRecv) throw new Untranslatable($"call on '{opaqueRecv}', whose type has no browser equivalent");

        // Instance method on a value.
        var args = Args(inv);
        var recv = Ex(receiver);
        if (method == "ToString" && args.Count == 0)
            return NullableLocal(receiver) is null ? $"String({recv})" : $"String({recv} ?? '')";
        if (method == "ToShortDateString" && args.Count == 0) return $"String({recv}).slice(0, 10)";
        if (method == "Equals" && args.Count == 1)
            return $"({Binary(SyntaxFactory.BinaryExpression(SyntaxKind.EqualsExpression, receiver, inv.ArgumentList.Arguments[0].Expression))})";
        if (method == "ContainsKey" && args.Count == 1) return $"({args[0]} in {recv})";
        if (InstanceSuffix(method, args) is { } suffix) return suffix.Contains(" ?? ", StringComparison.Ordinal) ? $"({recv}{suffix})" : recv + suffix;
        throw new Untranslatable($"call to {Collapse(receiver)}.{method}(...) not resolvable from IR", wireToRealApi: true);
    }

    private static bool IsLoggingMethod(string method) => method is "WriteErrorLog" or "LogError" or "WriteLog" or "LogException" or "WriteError" or "LogMessage";

    private bool IsKnownName(string name) =>
        _locals.Contains(name) || _poisoned.Contains(name) || _scope.Fields.ContainsKey(name) || _scope.Controls.Contains(name) || _formLocals.ContainsKey(name);

    private string CloseCall()
    {
        if (_scope.IsModule) throw new Untranslatable("closing the form from a non-form class");
        _scope.Output.UsesDialog = true;
        var result = _pendingResult is null ? "" : Str(_pendingResult);
        _pendingResult = null;
        if (_scope.Output.DialogResultShape is not null) return $"closeForm({(result.Length == 0 ? "undefined" : result)})";
        return $"dialog.close({result})";
    }

    private string CallOwn(string name, InvocationExpressionSyntax inv, bool top)
    {
        var argc = inv.ArgumentList.Arguments.Count;
        var fn = _scope.Resolve(name, argc) ?? throw new Untranslatable($"call to {name}(...) not resolvable from IR", wireToRealApi: true);
        var args = fn.IgnoresArgs ? new List<string>() : Args(inv.ArgumentList, fn);
        var call = $"{fn.Prefix}{fn.TsName}({string.Join(", ", args)})";
        return fn.IsAsync ? Await(call, top) : call;
    }

    /// <summary>True when the method's body never assigns, increments or passes on (`ref`/`out`) the parameter at that position.</summary>
    private static bool ParameterNotAssigned(MemberIr method, int position)
    {
        if (position >= method.Parameters.Count || method.Body is null) return false;
        var name = Regex.Escape(method.Parameters[position].Name);
        return !Regex.IsMatch(method.Body, $@"(?<![\w.]){name}\s*(=(?!=)|\+=|-=|\*=|/=|\+\+|--|\?\?=)|(\+\+|--){name}\b|\b(ref|out)\s+{name}\b");
    }

    private string MessageBox(InvocationExpressionSyntax inv, bool top)
    {
        if (_scope.IsModule) throw new Untranslatable("MessageBox in a non-form class (dialogs are a React hook of the page)");
        var args = inv.ArgumentList.Arguments;
        if (args.Count == 0) throw new Untranslatable("MessageBox.Show()");
        _scope.Output.UsesDialog = true;

        var text = Ex(args[0].Expression);
        var title = args.Count >= 2 ? Ex(args[1].Expression) : null;
        var icon = MessageIcon(inv);
        var set = ButtonSet(inv);

        if (set is "YesNoCancel" or "RetryCancel" or "AbortRetryIgnore")
        {
            var buttons = char.ToLowerInvariant(set[0]) + set[1..];
            var options = new List<string>();
            if (title is not null) options.Add($"title: {title}");
            options.Add($"buttons: '{buttons}'");
            if (icon is not null) options.Add($"icon: '{icon}'");
            return Await($"dialog.message({text}, {{ {string.Join(", ", options)} }})", top);
        }

        var call = $"dialog.{(HasButtons(inv) ? "confirm" : "alert")}({text}{(title is null && icon is null ? "" : ", " + (title ?? "undefined"))}{(icon is null ? "" : $", '{icon}'")})";
        return Await(call, top);
    }

    private string ShowForm(string formType, ExpressionSyntax receiver, bool hasArgs, bool top)
    {
        if (_scope.IsModule) throw new Untranslatable("opening a form from a non-form class");
        _scope.Output.UsesDialog = true;
        if (receiver is IdentifierNameSyntax local && _dialogResultAliases.TryGetValue(local.Identifier.ValueText, out var resultName))
            return resultName + "?.dialogResult";
        if (!_scope.Generated.Contains(formType))
        {
            _after.Add($"// TODO: form {formType} is outside the generated scope (see MIGRATION_REPORT.md)");
            return Await($"dialog.alert({Str($"Form {formType} is not part of this generated app.")})", top);
        }

        var component = _scope.Components[formType];
        _scope.Output.PageImports.Add(component);
        var resultType = _scope.DialogResults.TryGetValue(formType, out var shape) ? shape.TypeName : "unknown";
        if (resultType != "unknown") _scope.Output.DialogResultImports[resultType] = component;
        if (hasArgs) _after.Add($"// TODO: constructor arguments of {formType} are not passed to {component}");
        var title = Str(_scope.Units[formType].Title);
        return Await($"dialog.show<{resultType}>(() => <{component} />, {{ title: {title} }})", top);
    }

    private bool TryGetShowDialog(ExpressionSyntax expression, out InvocationExpressionSyntax call, out string? local, out string formType)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized) expression = parenthesized.Expression;
        if (expression is InvocationExpressionSyntax invocation
            && invocation.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ShowDialog", Expression: var receiver })
        {
            var type = receiver switch
            {
                ObjectCreationExpressionSyntax creation when _scope.Units.ContainsKey(SimpleTypeName(creation.Type)) => SimpleTypeName(creation.Type),
                IdentifierNameSyntax identifier when _formLocals.TryGetValue(identifier.Identifier.ValueText, out var found) => found,
                _ => null
            };
            if (type is not null)
            {
                call = invocation;
                local = receiver is IdentifierNameSyntax formLocal ? formLocal.Identifier.ValueText : null;
                formType = type;
                return true;
            }
        }
        call = null!;
        local = null;
        formType = "";
        return false;
    }

    private bool TryFindShowDialog(ExpressionSyntax condition, out InvocationExpressionSyntax call, out string? local, out string formType)
    {
        foreach (var invocation in condition.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            if (TryGetShowDialog(invocation, out call, out local, out formType)) return true;
        call = null!;
        local = null;
        formType = "";
        return false;
    }

    private string StaticCall(string type, string method, InvocationExpressionSyntax inv, bool top)
    {
        // External contract facade -> generated service
        if (_scope.Vocabulary.IsFacade(type))
        {
            var sig = _scope.Vocabulary.FindCall(type, method, inv.ArgumentList.Arguments.Count)
                      ?? throw new Untranslatable($"call to {type}.{method}(...) not resolvable from IR", wireToRealApi: true);
            var all = Args(inv);
            var kept = string.Join(", ", sig.Keep.Select(i => all[i]));
            _scope.Output.UsesService = true;
            return Await($"{_scope.Vocabulary.InstanceName}.{type}.{method}({kept})", top);
        }

        // int.TryParse(text, out value): value takes the parsed number (0 when it is not one) and the call is true when it parsed.
        if (method == "TryParse" && type is "int" or "Int32" or "long" or "Int64" or "short" or "Int16" or "double" or "Double" or "decimal" or "Decimal" or "float" or "Single"
            && inv.ArgumentList.Arguments.Count == 2 && inv.ArgumentList.Arguments[1] is { RefKindKeyword.RawKind: (int)SyntaxKind.OutKeyword, Expression: IdentifierNameSyntax outTarget }
            && !_poisoned.Contains(outTarget.Identifier.ValueText))
        {
            var parser = type is "int" or "Int32" or "long" or "Int64" or "short" or "Int16" ? "tryParseInt" : "tryParseNumber";
            var source = Ex(inv.ArgumentList.Arguments[0].Expression);
            var target = Ex(outTarget);
            if (ReferenceEquals(inv, _statementCall)) return $"{target} = {parser}(String({source})) ?? 0"; // the result is unused: only the assignment
            return $"(({target} = {parser}(String({source})) ?? 0), {parser}(String({source})) !== null)";
        }

        if (IsLoggingMethod(method)) return $"console.error({string.Join(", ", Args(inv))})";

        switch (type, method)
        {
            case ("Application", "DoEvents"): throw new Dropped("Application.DoEvents");
            case ("MethodBase", "GetCurrentMethod"): return Str(_method?.Name ?? ""); // used only to label log entries
            case ("Application", "Exit"): throw new Untranslatable("Application.Exit() has no browser equivalent");
            case ("Cursor", _): throw new Dropped("cursor");
        }

        var args = Args(inv);
        switch (type, method)
        {
            case ("string" or "String", "IsNullOrEmpty") when args.Count == 1: return $"!{Operand(args[0])}";
            case ("string" or "String", "IsNullOrWhiteSpace") when args.Count == 1: return $"!{Operand(args[0])}?.trim()";
            case ("string" or "String", "Join") when args.Count == 2: return $"{Operand(args[1])}.join({args[0]})";
            case ("string" or "String", "Concat"):
                return args.Count switch
                {
                    0 => "\"\"",
                    1 => $"String({args[0]})",
                    _ => $"[{string.Join(", ", args)}].map(value => value == null ? \"\" : String(value)).join(\"\")"
                };
            case ("string" or "String", "Format"): return Format(inv);
            case ("Convert", "ToInt32" or "ToInt64" or "ToInt16" or "ToByte") or ("int" or "Int32" or "long" or "Int64", "Parse") when args.Count == 1:
                return $"Number.parseInt(String({args[0]}), 10)";
            case ("Convert", "ToDouble" or "ToDecimal" or "ToSingle") or ("double" or "Double" or "decimal" or "Decimal" or "float", "Parse") when args.Count == 1:
                return $"Number.parseFloat(String({args[0]}))";
            case ("Convert", "ToDateTime") when args.Count == 1: return $"String({args[0]})";
            case ("Convert", "ToString") when args.Count == 1:
                return NullableLocal(inv.ArgumentList.Arguments[0].Expression) is null
                    ? $"String({args[0]})"
                    : $"String({args[0]} ?? '')";
            case ("Convert", "ToBoolean") when args.Count == 1: return $"Boolean({args[0]})";
            case ("Math", "Max" or "Min" or "Abs" or "Round" or "Floor" or "Pow" or "Sqrt"): return $"Math.{char.ToLowerInvariant(method[0])}{method[1..]}({string.Join(", ", args)})";
            case ("Math", "Ceiling"): return $"Math.ceil({string.Join(", ", args)})";
            case ("DateTime", "Parse") when args.Count == 1: return $"new Date({args[0]}).toISOString()";
            case ("Guid", "NewGuid"): return "crypto.randomUUID()";
            case ("Path", "Combine") when args.Count >= 2: return $"pathCombine({string.Join(", ", args)})";
            case ("Path", "GetFileName") when args.Count == 1: return $"getFileName({args[0]})";
            case ("Path", "GetFileNameWithoutExtension") when args.Count == 1: return $"getFileNameWithoutExtension({args[0]})";
            case ("Path", "GetDirectoryName") when args.Count == 1: return $"getDirectoryName({args[0]})";
            case ("Path", "GetExtension") when args.Count == 1: return $"getExtension({args[0]})";
            case ("Path" or "File" or "Directory" or "Process" or "Registry", _):
                throw new Untranslatable($"{type}.{method}: file system / process access has no browser equivalent (needs a server-side service)");
        }
        throw new Untranslatable($"call to {type}.{method}(...) not resolvable from IR", wireToRealApi: true);
    }

    /// <summary>Wraps an operand for a prefix operator when it is not a simple access chain.</summary>
    private static string Operand(string text) => Regex.IsMatch(text, @"^[\w.\[\]""?]+$") ? text : $"({text})";

    private string Format(InvocationExpressionSyntax inv)
    {
        var args = inv.ArgumentList.Arguments;
        if (args.Count == 0) throw new Untranslatable("string.Format()");
        if (args[0].Expression is not LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } fmt)
        {
            // Format string held in a constant/field: resolved at run time by a tiny helper (format specifiers are ignored).
            _scope.Output.UsesFormat = true;
            return $"formatString({string.Join(", ", args.Select(a => Ex(a.Expression)))})";
        }

        var values = args.Skip(1).Select(a => Ex(a.Expression)).ToList();
        var text = (string)fmt.Token.Value!;
        var sb = new StringBuilder("`");
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{' && i + 1 < text.Length && text[i + 1] == '{') { sb.Append('{'); i++; continue; }
            if (text[i] == '}' && i + 1 < text.Length && text[i + 1] == '}') { sb.Append('}'); i++; continue; }
            if (text[i] == '{')
            {
                var end = text.IndexOf('}', i);
                var spec = end < 0 ? "" : text[(i + 1)..end];
                if (end < 0 || !int.TryParse(spec, out var index) || index >= values.Count) throw new Untranslatable("string.Format placeholder with a format specifier or missing argument");
                sb.Append("${").Append(values[index]).Append('}');
                i = end;
                continue;
            }
            sb.Append(EscapeTemplate(text[i].ToString()));
        }
        return sb.Append('`').ToString();
    }

    /// <summary>`.method(args)` for string/array instance methods with a direct JavaScript counterpart; null when there is none.</summary>
    private static string? InstanceSuffix(string method, List<string> a) => (method, a.Count) switch
    {
        ("Trim", 0) => ".trim()",
        ("TrimStart", 0) => ".trimStart()",
        ("TrimEnd", 0) => ".trimEnd()",
        ("ToUpper" or "ToUpperInvariant", 0) => ".toUpperCase()",
        ("ToLower" or "ToLowerInvariant", 0) => ".toLowerCase()",
        ("Contains", 1) => $".includes({a[0]})",
        ("StartsWith", 1) => $".startsWith({a[0]})",
        ("EndsWith", 1) => $".endsWith({a[0]})",
        ("Substring", 1) => $".substring({a[0]})",
        ("Substring", 2) => $".substring({a[0]}, ({a[0]}) + ({a[1]}))",
        ("IndexOf", 1) => $".indexOf({a[0]})",
        ("LastIndexOf", 1) => $".lastIndexOf({a[0]})",
        ("Replace", 2) => $".replaceAll({a[0]}, {a[1]})",
        ("Split", 1) => $".split({a[0]})",
        ("PadLeft", 1) => $".padStart({a[0]})",
        ("PadLeft", 2) => $".padStart({a[0]}, {a[1]})",
        ("PadRight", 1) => $".padEnd({a[0]})",
        ("PadRight", 2) => $".padEnd({a[0]}, {a[1]})",
        ("Add", 1) => $".push({a[0]})",
        ("Insert", 2) => $".splice({a[0]}, 0, {a[1]})",
        ("RemoveAt", 1) => $".splice({a[0]}, 1)",
        ("Clear", 0) => ".length = 0",
        ("ToArray" or "ToList", 0) => ".slice()",
        // LINQ over arrays: the lambda arrives translated as an arrow function.
        ("Where" or "FindAll", 1) => $".filter({a[0]})",
        ("Select", 1) => $".map({a[0]})",
        ("FirstOrDefault", 0) => ".at(0) ?? null",
        ("FirstOrDefault" or "Find", 1) => $".find({a[0]}) ?? null",
        ("First", 0) => ".at(0)!",
        ("First", 1) => $".find({a[0]})!",
        ("LastOrDefault", 0) => ".at(-1) ?? null",
        ("Last", 0) => ".at(-1)!",
        ("Any", 0) => ".some(() => true)",
        ("Any" or "Exists", 1) => $".some({a[0]})",
        ("All", 1) => $".every({a[0]})",
        ("Count", 0) => ".length",
        ("Count", 1) => $".filter({a[0]}).length",
        ("Take", 1) => $".slice(0, {a[0]})",
        ("Skip", 1) => $".slice({a[0]})",
        ("ForEach", 1) => $".forEach({a[0]})",
        ("Sum", 1) => $".reduce((total, item) => total + ({a[0]})(item), 0)",
        ("OrderBy", 1) => $".slice().sort((x, y) => {{ const kx = ({a[0]})(x), ky = ({a[0]})(y); return kx < ky ? -1 : kx > ky ? 1 : 0; }})",
        ("OrderByDescending", 1) => $".slice().sort((x, y) => {{ const kx = ({a[0]})(x), ky = ({a[0]})(y); return kx < ky ? 1 : kx > ky ? -1 : 0; }})",
        _ => null
    };
}
