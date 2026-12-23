using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using WebFormsMigrator.IR.Models;
using WebFormsMigrator.Translation.Strategies;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// Describes, for every server control on a page, how its properties are held in the generated React component, so the
/// translator can resolve <c>txtName.Text</c> and <c>lblError.Text = "x"</c> against real state. The decision follows the
/// control's tag and attributes (the structural IR data) and mirrors what the renderers declare: a form input is a plain state
/// value, a control whose Text/Visible/Enabled/CssClass code-behind mutates is a <c>{ text, visible, enabled }</c> model.
/// A control the renderers hold no state for gets no binding, so a body touching it falls back instead of leaking a bare name.
/// </summary>
internal static class ControlBindingResolver
{
    private static readonly Regex Identifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    public static IReadOnlyDictionary<string, ControlBinding> Build(GenerationContext ctx)
    {
        var result = new Dictionary<string, ControlBinding>(StringComparer.Ordinal);
        foreach (var node in ctx.ControlsById.Values)
        {
            var id = node.Id;
            if (string.IsNullOrEmpty(id) || id.Contains("<%") || !Identifier.IsMatch(id)) continue;
            ctx.ControlStateModels.TryGetValue(id, out var model);
            var binding = For(node, model, ctx);
            if (binding is not null) result[id] = binding;
        }
        return result;
    }

    private static ControlBinding? For(ControlNodeIr node, ControlStateModelInfo? model, GenerationContext ctx)
    {
        var camel = ReactProjectGenerator.ToCamel(node.Id);
        var setter = "set" + ReactProjectGenerator.ToPascal(camel);
        var tag = node.TagName ?? string.Empty;
        var shortTag = (tag.Contains(':') ? tag[(tag.LastIndexOf(':') + 1)..] : tag).ToLowerInvariant();
        var type = node.Attributes.GetValueOrDefault("type", string.Empty).ToLowerInvariant();

        // What kind of value the control holds, from its tag alone.
        var kind = shortTag switch
        {
            "textbox" or "hiddenfield" or "textarea" => Held.Text,
            "input" when type is "" or "text" or "hidden" or "password" or "email" or "number" or "date" or "tel" or "url" or "search" => Held.Text,
            "input" when type == "checkbox" => Held.Checked,
            "checkbox" => Held.Checked,
            "dropdownlist" or "dropdownlistextended" or "genericdropdown" or "select" or "radiobuttonlist" => Held.Selection,
            "listbox" when !string.Equals(node.Attributes.GetValueOrDefault("SelectionMode", string.Empty), "Multiple", StringComparison.OrdinalIgnoreCase) => Held.Selection,
            "listbox" or "checkboxlist" or "radiobutton" or "fileupload" or "calendar" => Held.Other,
            _ => Held.Display
        };

        // A DropDownList/ListBox rendered through @wf-controls/lists exposes the control API itself (read live from the controller).
        if (shortTag is "dropdownlist" or "dropdownlistextended" or "genericdropdown" or "listbox" && ControlRenderer.UsesListController(node, ctx))
            return ListController(node, camel, setter, kind);

        if (shortTag is "detailsview" or "formview" && ControlRenderer.UsesFormController(node, ctx))
            return FormController(node);

        if (kind == Held.Other) return null;

        if (model is not null)
        {
            // The renderers only honour the model for display controls and the drop-down list; any other input with a model is
            // not rendered from it, so its code-behind stays untranslated rather than writing to state nothing shows.
            if (kind is Held.Text or Held.Checked) return null;
            var reads = new Dictionary<string, string>(StringComparer.Ordinal);
            var writes = new Dictionary<string, string>(StringComparer.Ordinal);
            void Prop(string cs, string field)
            {
                reads[cs] = $"{camel}.{field}";
                writes[cs] = $"{setter}(s => ({{ ...s, {field}: {{v}} }}))";
            }
            Prop("Visible", "visible");
            Prop("Enabled", "enabled");
            if (kind == Held.Selection)
            {
                // A drop-down with a model keeps its selected value in the model's text.
                Prop("SelectedValue", "text");
                Prop("Value", "text");
            }
            else
            {
                Prop("Text", "text");
                if (model.HasCssClassMutation || !string.IsNullOrEmpty(model.InitialCssClass)) Prop("CssClass", "cssClass");
            }
            return new ControlBinding(reads, writes);
        }

        switch (kind)
        {
            case Held.Text:
                return Plain(camel, setter, "Text", "Value");
            case Held.Checked:
                return Plain(camel, setter, "Checked");
            case Held.Selection:
                return Plain(camel, setter, "SelectedValue", "Value");
            default:
                // A literal declares a plain string for its text when no code-behind mutates it; other display controls hold none.
                return shortTag is "literal" or "localize" or "localizedliteral" ? Plain(camel, setter, "Text") : null;
        }
    }

    /// <summary>
    /// Bindings of a list control that has a page-scoped controller. The value stays component state (what the rest of the page reads), while the
    /// selection index/item and the data-source members read and write the controller directly, so they are current within one handler body.
    /// </summary>
    private static ControlBinding ListController(ControlNodeIr node, string camel, string setter, Held kind)
    {
        var c = ControlRenderer.ListControllerVar(node);
        var reads = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SelectedIndex"] = $"{c}.selectedIndex",
            ["SelectedItem"] = $"{c}.selectedItem",
            ["SelectedItem.Text"] = $"{c}.selectedText",
            ["SelectedItem.Value"] = $"{c}.selectedValue",
            ["Items.Count"] = $"{c}.count"
        };
        var writes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SelectedIndex"] = $"void {c}.setSelectedIndex({{v}}).catch(() => undefined)",
            ["DataSource"] = $"{c}.dataSource = {{v}}",
            ["DataTextField"] = $"{c}.dataTextField = {{v}}",
            ["DataValueField"] = $"{c}.dataValueField = {{v}}",
            ["DataTextFormatString"] = $"{c}.dataTextFormatString = {{v}}",
            ["AppendDataBoundItems"] = $"{c}.appendDataBoundItems = {{v}}"
        };
        if (kind == Held.Selection)
        {
            foreach (var p in new[] { "SelectedValue", "Value" })
            {
                reads[p] = camel;
                writes[p] = $"{setter}({{v}})";
            }
        }
        else
        {
            // A multi-select list keeps its value set on the controller; the first selected value is what SelectedValue reports.
            reads["SelectedValue"] = $"{c}.selectedValue";
        }
        var methods = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DataBind"] = $"void {c}.dataBind()",
            ["ClearSelection"] = $"void {c}.clearSelection()"
        };
        return new ControlBinding(reads, writes, methods);
    }

    /// <summary>
    /// Bindings of a DetailsView / FormView rendered through @wf-controls/lists. Modes are numbers in translated code (the catalog numbers enum
    /// members in declaration order: ReadOnly, Edit, Insert), so reads map the controller mode to its index and writes map it back.
    /// </summary>
    private static ControlBinding FormController(ControlNodeIr node)
    {
        var c = ControlRenderer.FormControllerVar(node);
        const string order = "['ReadOnly', 'Edit', 'Insert']";
        var reads = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CurrentMode"] = $"{order}.indexOf({c}.currentMode)",
            ["DefaultMode"] = $"{order}.indexOf({c}.defaultMode)",
            ["PageIndex"] = $"{c}.pageIndex",
            ["PageCount"] = $"{c}.pageCount",
            ["DataItemCount"] = $"{c}.dataItemCount"
        };
        var writes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CurrentMode"] = $"void {c}.changeMode(({order} as const)[{{v}}] ?? 'ReadOnly')",
            ["DefaultMode"] = $"{c}.defaultMode = ({order} as const)[{{v}}] ?? 'ReadOnly'",
            ["PageIndex"] = $"void {c}.setPageIndex({{v}}).catch(() => undefined)",
            ["DataSource"] = $"void {c}.dataBind({{v}})"
        };
        var methods = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DataBind"] = $"void {c}.dataBind()",
            ["ChangeMode/1"] = $"void {c}.changeMode(({order} as const)[{{0}}] ?? 'ReadOnly')"
        };
        return new ControlBinding(reads, writes, methods);
    }

    private static ControlBinding Plain(string camel, string setter, params string[] properties) =>
        new(properties.ToDictionary(p => p, _ => camel, StringComparer.Ordinal),
            properties.ToDictionary(p => p, _ => $"{setter}({{v}})", StringComparer.Ordinal));

    private enum Held { Text, Checked, Selection, Display, Other }
}
