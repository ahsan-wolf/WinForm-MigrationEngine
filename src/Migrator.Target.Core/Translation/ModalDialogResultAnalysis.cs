using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Migrator.Target.Core.Ir;
using WebFormsMigrator.IR.Models;

namespace Migrator.Target.Core.Translation;

public sealed class ModalDialogResultShape
{
    public required string TypeName { get; init; }
    public SortedDictionary<string, SortedDictionary<string, string>> Controls { get; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);
}

public static class ModalDialogResultAnalysis
{
    private static readonly Dictionary<string, string> ControlPropertyNames = new(StringComparer.Ordinal)
    {
        ["Text"] = "text",
        ["Value"] = "value",
        ["Checked"] = "checked",
        ["SelectedIndex"] = "selectedIndex",
        ["SelectedValue"] = "selectedValue",
        ["SelectedItem"] = "selected",
        ["SelectionStart"] = "selectionStart"
    };

    public static ModalDialogResultShape? Analyze(
        UnitIr target,
        IReadOnlyDictionary<string, UnitIr> units,
        IReadOnlyDictionary<string, string> components)
    {
        if (!components.TryGetValue(target.Name, out var component)) return null;

        var controls = new HashSet<string>(StringComparer.Ordinal);
        if (target.Page.RootControl is not null)
            Walk(target.Page.RootControl, node => controls.Add(node.Id));
        var members = target.Page.Members.Where(m => m.Kind is MemberKind.Field or MemberKind.Property)
            .ToDictionary(m => m.Name, StringComparer.Ordinal);
        var shape = new ModalDialogResultShape { TypeName = component + "DialogResult" };
        var openedAsDialog = false;

        foreach (var caller in units.Values)
        {
            if (caller.Name == target.Name) continue;
            foreach (var method in caller.Page.Members.Where(m => m.Kind == MemberKind.Method && !string.IsNullOrWhiteSpace(m.Body)))
            {
                var root = CSharpSyntaxTree.ParseText("class __W { void __M() " + method.Body + " }").GetRoot();
                var dialogLocals = root.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                    .Where(v => v.Initializer?.Value is ObjectCreationExpressionSyntax creation
                        && SimpleName(creation.Type) == target.Name)
                    .Select(v => v.Identifier.ValueText)
                    .ToHashSet(StringComparer.Ordinal);

                var openedLocals = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Where(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ShowDialog" })
                    .Select(i => ((MemberAccessExpressionSyntax)i.Expression).Expression)
                    .Where(e => e is IdentifierNameSyntax id && dialogLocals.Contains(id.Identifier.ValueText))
                    .Select(e => ((IdentifierNameSyntax)e).Identifier.ValueText)
                    .ToHashSet(StringComparer.Ordinal);
                var directShow = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Any(i => i.Expression is MemberAccessExpressionSyntax
                        {
                            Name.Identifier.ValueText: "ShowDialog",
                            Expression: ObjectCreationExpressionSyntax creation
                        } && SimpleName(creation.Type) == target.Name);
                if (openedLocals.Count == 0 && !directShow) continue;
                openedAsDialog = true;

                foreach (var access in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                {
                    if (!AccessPath(access, out var local, out var path) || !openedLocals.Contains(local) || path.Count == 0)
                        continue;

                    var first = path[0];
                    if (controls.Contains(first))
                    {
                        if (path.Count < 2 || !ControlPropertyNames.TryGetValue(path[1], out var modelProperty))
                            continue;
                        var valueType = ControlValueType(target, first, path[1]);
                        if (!shape.Controls.TryGetValue(first, out var properties))
                            shape.Controls[first] = properties = new SortedDictionary<string, string>(StringComparer.Ordinal);
                        properties.TryAdd(modelProperty, valueType);
                    }
                    else if (members.TryGetValue(first, out var member))
                    {
                        shape.Fields.TryAdd(first, TypeName(member.Type));
                    }
                }
            }
        }

        return openedAsDialog ? shape : null;
    }

    public static IReadOnlyDictionary<string, ModalDialogResultShape> AnalyzeAll(
        IReadOnlyDictionary<string, UnitIr> units,
        IReadOnlyDictionary<string, string> components) =>
        units.Values
            .Select(unit => (unit.Name, Shape: Analyze(unit, units, components)))
            .Where(entry => entry.Shape is not null)
            .ToDictionary(entry => entry.Name, entry => entry.Shape!, StringComparer.Ordinal);

    public static string ControlProperty(string property) =>
        ControlPropertyNames.TryGetValue(property, out var modelProperty) ? modelProperty : property;

    public static string TypeName(string? type) => type?.Trim() switch
    {
        "string" or "System.String" or "DateTime" or "System.DateTime" => "string",
        "bool" or "Boolean" or "System.Boolean" => "boolean",
        "byte" or "short" or "int" or "long" or "float" or "double" or "decimal"
            or "System.Byte" or "System.Int16" or "System.Int32" or "System.Int64"
            or "System.Single" or "System.Double" or "System.Decimal" => "number",
        _ => "unknown"
    };

    private static string ControlValueType(UnitIr target, string id, string property)
    {
        if (property == "Checked") return "boolean";
        if (property == "SelectedIndex") return "number";
        if (property is "Text" or "SelectedValue") return "string";
        if (target.Page.RootControl is null) return "unknown";
        var node = Find(target.Page.RootControl, id);
        if (node is null) return "unknown";
        var type = node.TagName.Split('.').Last();
        return type switch
        {
            "DateTimePicker" or "MonthCalendar" or "TextBox" or "RichTextBox" or "MaskedTextBox"
                or "ComboBox" or "ListBox" or "DomainUpDown" => "string",
            "NumericUpDown" or "TrackBar" or "HScrollBar" or "VScrollBar" => "number",
            _ => "unknown"
        };
    }

    private static bool AccessPath(MemberAccessExpressionSyntax access, out string local, out List<string> path)
    {
        path = new List<string>();
        local = "";
        ExpressionSyntax expression = access;
        while (expression is MemberAccessExpressionSyntax member)
        {
            path.Insert(0, member.Name.Identifier.ValueText);
            expression = member.Expression;
        }
        if (expression is not IdentifierNameSyntax identifier) return false;
        local = identifier.Identifier.ValueText;
        return true;
    }

    private static string SimpleName(TypeSyntax type) =>
        type.ToString().Split('.').Last();

    private static ControlNodeIr? Find(ControlNodeIr root, string id)
    {
        if (root.Id == id) return root;
        foreach (var child in root.Children)
            if (Find(child, id) is { } found) return found;
        return null;
    }

    private static void Walk(ControlNodeIr node, Action<ControlNodeIr> action)
    {
        action(node);
        foreach (var child in node.Children) Walk(child, action);
    }
}
