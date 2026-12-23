using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// Universal behavioral archetypes (CLAUDE.md rule 4). Classification is driven by a control's
/// short tag name (prefix-agnostic: <c>asp:</c>, <c>so:</c>, <c>cc:</c> and no prefix all classify
/// the same) plus structural suffix rules — never by a vendor- or project-specific tag.
/// <see cref="Navigation"/>, <see cref="Display"/>, <see cref="InfrastructureNoOp"/> and
/// <see cref="Unmapped"/> extend the nine archetypes named in CLAUDE.md, because menus/labels/
/// ScriptManager don't fit any of them.
/// </summary>
public enum ControlArchetype
{
    TextualInput,
    ActionTrigger,
    SelectionList,
    TabularGrid,
    TemplateRepeater,
    Validator,
    Container,
    DataSourceNoOp,
    Auth,
    Navigation,
    Display,
    InfrastructureNoOp,
    Unmapped,
}

public static class ControlArchetypeClassifier
{
    public static string ShortName(string tagName)
    {
        var i = tagName.IndexOf(':');
        return (i >= 0 ? tagName[(i + 1)..] : tagName).ToLowerInvariant();
    }

    private static HashSet<string> Set(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> TextualInputs = Set("textbox", "hiddenfield", "textarea", "checkbox", "radiobutton");
    private static readonly HashSet<string> ActionTriggers = Set("button", "linkbutton", "imagebutton");
    private static readonly HashSet<string> SelectionLists = Set("dropdownlist", "listbox", "radiobuttonlist", "checkboxlist", "select");
    private static readonly HashSet<string> TabularGrids = Set("gridview", "datagrid");
    private static readonly HashSet<string> TemplateRepeaters = Set("repeater", "datalist", "listview");
    private static readonly HashSet<string> AuthControls = Set("login", "loginstatus", "loginname", "loginview", "changepassword", "passwordrecovery", "createuserwizard");
    private static readonly HashSet<string> NavigationControls = Set("menu", "treeview", "sitemappath");
    private static readonly HashSet<string> DisplayControls = Set("label", "literal", "localize", "hyperlink", "image");
    private static readonly HashSet<string> Infrastructure = Set("scriptmanager", "scriptmanagerproxy", "asyncpostbacktrigger", "postbacktrigger", "triggers", "timer", "head", "title");
    private static readonly HashSet<string> Containers = Set(
        "panel", "content", "placeholder", "contentplaceholder", "updatepanel", "contenttemplate", "multiview", "view", "form",
        "div", "span", "p", "section", "header", "footer", "nav", "main", "article", "aside", "fieldset", "legend", "label",
        "table", "thead", "tbody", "tfoot", "tr", "td", "th", "ul", "ol", "li", "dl", "dt", "dd",
        "h1", "h2", "h3", "h4", "h5", "h6", "pre", "blockquote", "b", "i", "u", "strong", "em", "small", "a", "br", "hr", "img", "code");

    /// <param name="overrides">Per-project overrides keyed by short tag name (the wfm-config.json hook).</param>
    public static ControlArchetype Classify(ControlNodeIr node, IReadOnlyDictionary<string, ControlArchetype>? overrides = null)
    {
        var name = ShortName(node.TagName);
        if (overrides is not null && overrides.TryGetValue(name, out var forced))
        {
            return forced;
        }

        // Native <input>: the type attribute decides, not the tag.
        if (name == "input")
        {
            var type = Attr(node, "type")?.ToLowerInvariant() ?? "text";
            return type is "button" or "submit" or "reset" or "image" ? ControlArchetype.ActionTrigger : ControlArchetype.TextualInput;
        }

        // Structural suffix rules cover any vendor's validators/data sources/parameters without naming them.
        if (name.EndsWith("validator", StringComparison.Ordinal) || name == "validationsummary") return ControlArchetype.Validator;
        if (name.EndsWith("datasource", StringComparison.Ordinal) || name == "queryextender" ||
            name.EndsWith("parameter", StringComparison.Ordinal) || name.EndsWith("parameters", StringComparison.Ordinal))
        {
            return ControlArchetype.DataSourceNoOp;
        }

        if (TextualInputs.Contains(name)) return ControlArchetype.TextualInput;
        if (ActionTriggers.Contains(name)) return ControlArchetype.ActionTrigger;
        if (SelectionLists.Contains(name)) return ControlArchetype.SelectionList;
        if (TabularGrids.Contains(name)) return ControlArchetype.TabularGrid;
        if (TemplateRepeaters.Contains(name)) return ControlArchetype.TemplateRepeater;
        if (AuthControls.Contains(name)) return ControlArchetype.Auth;
        if (NavigationControls.Contains(name)) return ControlArchetype.Navigation;
        if (Infrastructure.Contains(name)) return ControlArchetype.InfrastructureNoOp;
        if (DisplayControls.Contains(name) && !(name == "label" && !node.TagName.Contains(':'))) return ControlArchetype.Display;
        if (Containers.Contains(name)) return ControlArchetype.Container;
        return ControlArchetype.Unmapped;
    }

    /// <summary>Case-insensitive attribute lookup — attribute casing isn't guaranteed in real markup.</summary>
    public static string? Attr(ControlNodeIr node, string name)
    {
        foreach (var kv in node.Attributes)
        {
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }
        return null;
    }
}
