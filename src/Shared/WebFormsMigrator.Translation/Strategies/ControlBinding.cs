using System.Collections.Generic;

namespace WebFormsMigrator.Translation.Strategies;

/// <summary>
/// How one server control's properties are held in the generated component, so the emitter can turn
/// <c>txtName.Text</c> into the right state read and <c>lblError.Text = "x"</c> into the right setter call
/// instead of guessing from the control's name. Built by the generator from the IR control tree (tag and
/// attributes), never from a control id.
/// </summary>
/// <param name="Reads">C# property name → TypeScript expression that reads it (e.g. <c>Text</c> → <c>txtName</c> or <c>lblError.text</c>).</param>
/// <param name="Writes">C# property name → TypeScript statement that writes it, with <c>{v}</c> standing for the new value.</param>
/// <param name="Methods">Optional: zero-argument control method name → TypeScript expression (e.g. <c>DataBind</c> → <c>void ddlController.dataBind()</c>);
/// absent methods keep the emitter's defaults.</param>
public sealed record ControlBinding(
    IReadOnlyDictionary<string, string> Reads,
    IReadOnlyDictionary<string, string> Writes,
    IReadOnlyDictionary<string, string>? Methods = null);
