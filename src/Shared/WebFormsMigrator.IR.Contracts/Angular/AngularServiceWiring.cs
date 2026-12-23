using System.Text;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// Angular counterpart of React's <c>WorkflowHandlerWiring</c> (CLAUDE.md rule 2 still holds): a handler never carries translated
/// business logic, it calls the generated <c>services/&lt;entity&gt;Service.ts</c> (mock repository by default, Web API when
/// mock mode is off). Each workflow step is classified from its own SQL by the same <see cref="SqlVerbClassifier"/> and
/// <see cref="EntityFieldPlan"/> the service builder uses, so call site and service signature always agree.
///
/// Form values live in the component's <c>state</c> record keyed by control ID, so a resolved state var becomes
/// <c>this.state['txtName']</c>. Refreshing the page's primary list is emitted as <see cref="BindToken"/> and resolved by the page
/// builder once it knows whether the primary list is a grid controller or a repeater array (the handler may be built
/// before that control is rendered).
/// </summary>
internal static class AngularServiceWiring
{
    /// <summary>Placeholder resolved by <see cref="AngularPageBuilder"/>: <c>@@BIND(expr)@@</c> → bind rows to the primary list.</summary>
    public const string BindTokenPrefix = "@@BIND(";
    public const string BindTokenSuffix = ")@@";

    private static readonly HashSet<string> FormValueTags = new(StringComparer.Ordinal)
    {
        "textbox", "hiddenfield", "checkbox", "dropdownlist", "listbox", "radiobutton", "radiobuttonlist", "input", "select", "textarea"
    };

    /// <summary>Form-value control IDs: the names the C# bodies use (<c>txtName.Text</c>) that resolve to <c>state['txtName']</c>.</summary>
    public static HashSet<string> FormValueIds(IEnumerable<ControlNodeIr> controls) =>
        new(controls.Where(c => !string.IsNullOrEmpty(c.Id) && FormValueTags.Contains(ControlArchetypeClassifier.ShortName(c.TagName))).Select(c => c.Id!), StringComparer.Ordinal);

    /// <summary>Whether this workflow can be wired: the page has a primary entity, so the service exists and has these methods.</summary>
    public static bool CanWire(GenerationContext ctx, WorkflowIr wf) =>
        ctx.EntityName is not null && wf.Steps.Count > 0
        && wf.Steps.Any(s => !string.IsNullOrWhiteSpace(ctx.OriginalMethodBodies.GetValueOrDefault(s.MethodName)));

    /// <summary>Statements for an ordinary (button / event) handler: writes first, then the list refresh, as React orders them.</summary>
    public static string BuildSteps(GenerationContext ctx, WorkflowIr wf, string? handlerBody, string indent)
    {
        var entityCamel = ReactProjectGenerator.ToCamel(ctx.EntityName!);
        var sb = new StringBuilder();
        // A refresh step reflects whatever else the handler just did, so it runs last regardless of its listed position.
        var ordered = wf.Steps.Where(s => !IsRefresh(ctx, s)).Concat(wf.Steps.Where(s => IsRefresh(ctx, s)));
        foreach (var step in ordered)
        {
            if (!string.IsNullOrWhiteSpace(step.Semantic)) sb.Append(indent).Append("// ").Append(step.Semantic.Replace("\n", " ").Replace("\r", " ")).Append('\n');
            sb.Append(indent).Append(StepCall(ctx, entityCamel, step, handlerBody, rowId: null)).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Statements for a GridView <c>OnRowCommand</c> handler <c>(id, commandName)</c>: a delete step only runs for a
    /// destructive command and is followed by a refresh; a single-parameter lookup gets the clicked row's id.</summary>
    public static string BuildRowCommandSteps(GenerationContext ctx, WorkflowIr wf, string? handlerBody, string indent)
    {
        var entityCamel = ReactProjectGenerator.ToCamel(ctx.EntityName!);
        var sb = new StringBuilder();
        WorkflowStepIr? destructive = null, refresh = null;
        foreach (var step in wf.Steps)
        {
            var verb = SqlVerbClassifier.Classify(ctx.OriginalMethodBodies.GetValueOrDefault(step.MethodName));
            if (IsRefresh(ctx, step)) refresh ??= step;
            if (verb == SqlVerb.Delete) { destructive ??= step; continue; }
            if (!string.IsNullOrWhiteSpace(step.Semantic)) sb.Append(indent).Append("// ").Append(step.Semantic.Replace("\n", " ").Replace("\r", " ")).Append('\n');
            sb.Append(indent).Append(StepCall(ctx, entityCamel, step, handlerBody, rowId: "id")).Append('\n');
        }
        if (destructive is not null)
        {
            var check = string.Join(" || ", ControlRenderer.DestructiveCommandNames.OrderBy(n => n, StringComparer.Ordinal).Select(n => $"commandName === '{n}'"));
            sb.Append(indent).Append($"if ({check}) {{\n");
            ctx.DistinctServiceMethodNames.Add(destructive.MethodName);
            sb.Append(indent).Append($"  await {entityCamel}Service.{ReactProjectGenerator.ToCamel(destructive.MethodName)}(id);\n");
            if (refresh is not null)
            {
                foreach (var line in StepCall(ctx, entityCamel, refresh, handlerBody, rowId: null).Split('\n')) sb.Append(indent).Append("  ").Append(line).Append('\n');
            }
            sb.Append(indent).Append("}\n");
        }
        return sb.ToString();
    }

    private static bool IsRefresh(GenerationContext ctx, WorkflowStepIr step) =>
        SqlVerbClassifier.Classify(ctx.OriginalMethodBodies.GetValueOrDefault(step.MethodName)) == SqlVerb.Select
        && (step.MethodName.StartsWith("Load", StringComparison.OrdinalIgnoreCase) || step.MethodName.StartsWith("Get", StringComparison.OrdinalIgnoreCase));

    private static string StateExpr(string stateVar) => $"this.state['{stateVar.Replace("\\", "\\\\").Replace("'", "\\'")}']";

    private static string Bind(string rowsExpr) => BindTokenPrefix + rowsExpr + BindTokenSuffix + ";";

    private static string StepCall(GenerationContext ctx, string entityCamel, WorkflowStepIr step, string? handlerBody, string? rowId)
    {
        ctx.DistinctServiceMethodNames.Add(step.MethodName);
        var svc = entityCamel + "Service";
        var fn = ReactProjectGenerator.ToCamel(step.MethodName);
        var body = ctx.OriginalMethodBodies.GetValueOrDefault(step.MethodName);
        var verb = SqlVerbClassifier.Classify(body);
        var isLoadOrGet = step.MethodName.StartsWith("Load", StringComparison.OrdinalIgnoreCase) || step.MethodName.StartsWith("Get", StringComparison.OrdinalIgnoreCase);

        if (verb == SqlVerb.Select && isLoadOrGet)
        {
            // A clicked row's id is the argument of a single-row lookup (no LIKE columns); a search-style select wants its search term.
            var isRowLookup = rowId is not null && SqlFieldBindings.ExtractLikeColumns(body ?? string.Empty).Count == 0;
            var args = isRowLookup ? new List<string> { rowId! } : (WorkflowHandlerWiring.ResolveArgsForStep(ctx, step.MethodName, handlerBody)?.Select(StateExpr).ToList() ?? new List<string>());
            return Bind($"await {svc}.{fn}({string.Join(", ", args)})");
        }
        if (verb == SqlVerb.Insert && body is not null
            && EntityFieldPlan.Resolve(body, ctx.DeclaredStateVars, ctx.ModelFields, ctx.DeclaredStateVarTypes) is { } insert)
        {
            return $"await {svc}.{fn}({string.Join(", ", insert.Select(b => StateExpr(b.StateVar)))});";
        }
        if (verb == SqlVerb.Update && body is not null)
        {
            var idField = ctx.ModelFields.Count > 0 ? ctx.ModelFields[0].CamelName : null;
            var update = EntityFieldPlan.Resolve(body, ctx.DeclaredStateVars, ctx.ModelFields, ctx.DeclaredStateVarTypes);
            if (update is not null && idField is not null && update.Any(b => string.Equals(b.PropertyKey, idField, StringComparison.OrdinalIgnoreCase)))
            {
                return $"await {svc}.{fn}({string.Join(", ", update.Select(b => StateExpr(b.StateVar)))});";
            }
        }
        if (verb == SqlVerb.Delete)
        {
            if (rowId is not null) return $"await {svc}.{fn}({rowId});";
            var resolved = WorkflowHandlerWiring.ResolveArgsForStep(ctx, step.MethodName, handlerBody);
            if (resolved is { Count: 1 }) return $"await {svc}.{fn}({StateExpr(resolved[0])});";
            return $"// TODO: wire to real API — call to {step.MethodName} needs an id argument not resolvable from this handler";
        }

        var paramCount = (ctx.MethodParameters.GetValueOrDefault(step.MethodName) ?? new List<ParameterIr>()).Count;
        if (paramCount == 0) return $"await {svc}.{fn}();";
        var fallback = rowId is not null ? new List<string> { rowId } : WorkflowHandlerWiring.ResolveArgsForStep(ctx, step.MethodName, handlerBody)?.Select(StateExpr).ToList();
        if (fallback is not null && fallback.Count == paramCount) return $"await {svc}.{fn}({string.Join(", ", fallback)});";
        return $"// TODO: wire to real API — call to {step.MethodName} needs an argument not resolvable from this handler";
    }
}
