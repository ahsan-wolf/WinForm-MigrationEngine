using System.Text.Json;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// Shared JSON options for the split IR files below: these are persisted, human-inspectable
/// artifacts (like the complete <c>*.ir.json</c>), not compact LLM prompt payloads, so they're
/// indented like the complete IR rather than compacted like LlmScaffoldGenerator's prompt JSON.
/// </summary>
internal static class SplitIrJson
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
}

/// <summary>
/// Derived view of a PageIr containing only the control tree's Name, Text, and ControlType per
/// node — no attributes, styling, or raw markup. This is the sole input meant for UI-only
/// generation prompts (see docs/ir-platform/UI_ONLY_IR.md) so a model designs layout and styling
/// itself instead of inheriting legacy WebForms conventions from attributes/markup.
/// </summary>
public class ControlsIrGenerator : IIrGenerator
{
    public string Target => "controls-ir";

    public void Generate(PageIr source, string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var controlsIr = new
        {
            source.Name,
            RootControl = Strip(source.RootControl)
        };
        var json = JsonSerializer.Serialize(controlsIr, SplitIrJson.Options);
        File.WriteAllText(Path.Combine(outputDirectory, "controls.ir.json"), json);
    }

    internal static object? Strip(ControlNodeIr? node)
    {
        if (node is null)
        {
            return null;
        }

        return new
        {
            Name = node.Attributes.GetValueOrDefault("ID", node.Id),
            Text = node.Attributes.GetValueOrDefault("Text"),
            ControlType = node.TagName,
            Children = node.Children.Select(Strip)
        };
    }
}

/// <summary>
/// Derived view of a PageIr containing every control's full attribute set (styling, sizing,
/// data-binding, validation, ...), flattened and keyed by the same control Id used in the
/// Controls IR, so a later pass can re-join properties onto a layout the Controls IR already
/// produced.
/// </summary>
public class ControlPropertiesIrGenerator : IIrGenerator
{
    public string Target => "control-properties-ir";

    public void Generate(PageIr source, string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var controls = new List<object>();
        Flatten(source.RootControl, controls);
        var propertiesIr = new { source.Name, Controls = controls };
        var json = JsonSerializer.Serialize(propertiesIr, SplitIrJson.Options);
        File.WriteAllText(Path.Combine(outputDirectory, "control-properties.ir.json"), json);
    }

    private static void Flatten(ControlNodeIr? node, List<object> into)
    {
        if (node is null)
        {
            return;
        }

        into.Add(new { node.Id, node.TagName, node.Attributes });
        foreach (var child in node.Children)
        {
            Flatten(child, into);
        }
    }
}

/// <summary>
/// Derived view of a PageIr containing CSS/JS assets plus each control's raw markup fragment.
/// Meant for visual reference against the legacy rendering (debugging, round-trip validation),
/// not for feeding a UI-generation prompt.
/// </summary>
public class HtmlCssIrGenerator : IIrGenerator
{
    public string Target => "html-css-ir";

    public void Generate(PageIr source, string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var fragments = new List<object>();
        CollectFragments(source.RootControl, fragments);
        var htmlCssIr = new
        {
            source.Name,
            source.CssAssets,
            source.JsAssets,
            HtmlFragments = fragments
        };
        var json = JsonSerializer.Serialize(htmlCssIr, SplitIrJson.Options);
        File.WriteAllText(Path.Combine(outputDirectory, "html-css.ir.json"), json);
    }

    private static void CollectFragments(ControlNodeIr? node, List<object> into)
    {
        if (node is null)
        {
            return;
        }

        if (!string.IsNullOrEmpty(node.RawContent))
        {
            into.Add(new { node.Id, node.RawContent });
        }

        foreach (var child in node.Children)
        {
            CollectFragments(child, into);
        }
    }
}

/// <summary>
/// Derived view of a PageIr containing only the code-behind members (properties, fields,
/// methods, events) — no control tree, markup, or asset data.
/// </summary>
public class CodeBehindIrGenerator : IIrGenerator
{
    public string Target => "code-behind-ir";

    public void Generate(PageIr source, string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var codeBehindIr = new { source.Name, source.Members };
        var json = JsonSerializer.Serialize(codeBehindIr, SplitIrJson.Options);
        File.WriteAllText(Path.Combine(outputDirectory, "code-behind.ir.json"), json);
    }
}
