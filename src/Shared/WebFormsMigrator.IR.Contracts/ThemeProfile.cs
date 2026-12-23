using System.Text.Json;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// The single, target-neutral presentation choice for a project: base template, color/spacing tokens and
/// the @wf-controls style theme per control archetype. React and Angular both read this, so the same
/// project gets the same look in both. It knows nothing about IR shape or any framework, and no
/// control-mapping rule depends on it (CLAUDE.md: structure vs. presentation).
/// </summary>
public sealed record ThemeProfile
{
    public string Template { get; init; } = "default";
    public string Primary { get; init; } = "#2563eb";
    public string Secondary { get; init; } = "#64748b";
    public string Background { get; init; } = "#ffffff";
    public string Text { get; init; } = "#0f172a";
    public string SpacingXs { get; init; } = "0.25rem";
    public string SpacingSm { get; init; } = "0.5rem";
    public string SpacingMd { get; init; } = "1rem";
    public string SpacingLg { get; init; } = "1.5rem";

    /// <summary>@wf-controls style themes per archetype (class names shipped by @wf-controls/styles).</summary>
    public string GridTheme { get; init; } = "gv-modern";
    public string MenuTheme { get; init; } = "mn-modern";
    public string TreeTheme { get; init; } = "tv-modern";
    public string NavTheme { get; init; } = "nv-modern";
    public string LoginTheme { get; init; } = "lg-modern";
    public string ValidationTheme { get; init; } = "vl-modern";

    public bool IsBootstrap => Template == "bootstrap";

    public static ThemeProfile Default { get; } = new();

    /// <summary>The profile for a <c>--template</c> value; unknown values fall back to <c>default</c>.</summary>
    public static ThemeProfile ForTemplate(string? template) =>
        new() { Template = string.Equals(template, "bootstrap", StringComparison.OrdinalIgnoreCase) ? "bootstrap" : "default" };

    /// <summary>Serialized next to each generated project (<c>theme.profile.json</c>) so both targets can be compared and re-run.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }) + "\n";

    /// <summary>CSS custom properties for the tokens — the Angular analogue of React's <c>theme.config.ts</c>.</summary>
    public string ToCssVariables() =>
        ":root {\n" +
        $"  --wfm-primary: {Primary};\n  --wfm-secondary: {Secondary};\n  --wfm-background: {Background};\n  --wfm-text: {Text};\n" +
        $"  --wfm-space-xs: {SpacingXs};\n  --wfm-space-sm: {SpacingSm};\n  --wfm-space-md: {SpacingMd};\n  --wfm-space-lg: {SpacingLg};\n" +
        "}\n";
}
