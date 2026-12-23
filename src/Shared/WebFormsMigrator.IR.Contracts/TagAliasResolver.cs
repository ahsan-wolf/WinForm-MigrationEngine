using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// Maps a vendor- or project-specific tag onto the standard control it behaves like, so the engine
/// needs no hardcoded <c>so:</c>/<c>cc:</c>/<c>csla:</c> entries (CLAUDE.md rule 4).
/// Two sources, in order:
/// <list type="number">
/// <item><b>Configured aliases</b> (<c>TagAliases</c> in <c>wfm-config.json</c>): short tag name (or full tag) → standard tag, e.g. <c>"LocalizedButton": "asp:Button"</c>. Explicit, wins over everything.</item>
/// <item><b>Structural inference</b> for a tag the engine has no rule for: a leaf element (no child controls) whose short name ends with a standard control name (<c>…Button</c>, <c>…Label</c>, <c>…DropDown</c>) or begins with <c>DropDownList…</c>. Never applied when a user control (.ascx) of that name exists in the batch.</item>
/// </list>
/// </summary>
public static class TagAliasResolver
{
    /// <summary>Short tag name (case-insensitive) or full tag → standard tag. Set once per run from <c>wfm-config.json</c>.</summary>
    public static IReadOnlyDictionary<string, string> Configured { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    // Longest suffix first so "linkbutton" wins over "button".
    private static readonly (string Suffix, string Standard)[] Suffixes =
    {
        ("radiobuttonlist", "asp:RadioButtonList"), ("checkboxlist", "asp:CheckBoxList"),
        ("dropdownlist", "asp:DropDownList"), ("linkbutton", "asp:LinkButton"), ("imagebutton", "asp:ImageButton"),
        ("dropdown", "asp:DropDownList"), ("listbox", "asp:ListBox"), ("checkbox", "asp:CheckBox"),
        ("textbox", "asp:TextBox"), ("literal", "asp:Literal"), ("button", "asp:Button"), ("label", "asp:Label"),
    };

    private static string Short(string tag)
    {
        var i = tag.IndexOf(':');
        return i >= 0 ? tag[(i + 1)..] : tag;
    }

    /// <summary>The configured standard tag for <paramref name="node"/>, or null.</summary>
    public static string? FromConfig(ControlNodeIr node)
    {
        if (Configured.Count == 0) return null;
        if (Configured.TryGetValue(node.TagName, out var full)) return full;
        return Configured.TryGetValue(Short(node.TagName), out var shortHit) ? shortHit : null;
    }

    private static bool IsInertChild(ControlNodeIr c)
    {
        var name = Short(c.TagName);
        return name.Equals("ListItem", StringComparison.OrdinalIgnoreCase) || name.Equals("option", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Parameter", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The standard tag a structurally similar unknown tag should render as, or null.</summary>
    public static string? Infer(ControlNodeIr node)
    {
        // Only inline text, list items and parameters (inert, like data-source parameters) may be nested; a tag that wraps other controls is a composite, not a lookalike.
        if (!node.TagName.Contains(':') || node.Children.Any(c => c.TagName.Length > 0 && !IsInertChild(c))) return null;
        // AJAX toolkit extenders (e.g. CascadingDropDown) are behaviours, not form controls.
        var prefix = node.TagName[..node.TagName.IndexOf(':')];
        if (prefix.StartsWith("ajax", StringComparison.OrdinalIgnoreCase)) return null;
        var name = Short(node.TagName).ToLowerInvariant();
        foreach (var (suffix, standard) in Suffixes)
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal)) return standard;
        }
        return name.StartsWith("dropdownlist", StringComparison.Ordinal) ? "asp:DropDownList" : null;
    }

    /// <summary>A copy of <paramref name="node"/> with <paramref name="standardTag"/> as its tag.</summary>
    public static ControlNodeIr WithTag(ControlNodeIr node, string standardTag) => new()
    {
        Id = node.Id,
        TagName = standardTag,
        Attributes = node.Attributes,
        Children = node.Children,
        RawContent = node.RawContent,
        Semantic = node.Semantic,
    };
}
