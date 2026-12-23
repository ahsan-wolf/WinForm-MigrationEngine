using System.Text;
using WebFormsMigrator.IR.Contracts.WebApi;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

internal static class ComponentFileBuilder
{
    public static string Build(string pageName, GenerationContext ctx, string bodyJsx)
    {
        var sb = new StringBuilder();
        sb.Append("import { useState");
        if (ctx.EntityName is not null || ctx.UsesWebFormsValidators || ctx.UsesPageLoadEffect || ctx.HookDeclarations.Any(h => h.Contains("useEffect")))
        {
            sb.Append(", useEffect");
        }
        if (ctx.UsesWebFormsControls)
        {
            sb.Append(", useMemo");
        }
        sb.Append(" } from 'react';\n");
        // The one file a different presentation template swaps (StaticFiles.ThemeConfig) — imported
        // unconditionally so every rendered control can reference theme.colors/theme.spacing tokens
        // without control-mapping code depending on which template is active (CLAUDE.md, "structure
        // vs. presentation").
        sb.Append("import { theme } from '../theme/theme.config';\n");
        // V3.0: Session/Application/Cache reads and role flags come from the statekit-backed serverState module.
        var stateHooks = new List<string>();
        if (ctx.UsesAppValues) stateHooks.Add("useAppValues");
        if (ctx.UsesRoleHooks) stateHooks.Add("useHasAnyRole");
        if (ctx.UsesSessionValues) stateHooks.Add("useSessionValues");
        if (stateHooks.Count > 0) sb.Append($"import {{ {string.Join(", ", stateHooks)} }} from '../state/serverState';\n");
        var needsLink = ctx.UsesRouterLink;
        var needsNavigate = ctx.UsesRouterNavigate;
        var needsLocation = ctx.IsCrossPagePostBackTarget;
        if (needsLink || needsNavigate || needsLocation)
        {
            var imports = new List<string>();
            if (needsLink) imports.Add("Link");
            if (needsNavigate) imports.Add("useNavigate");
            if (needsLocation) imports.Add("useLocation");
            sb.Append($"import {{ {string.Join(", ", imports)} }} from 'react-router-dom';\n");
        }
        if (ctx.EntityName is not null)
        {
            var entityCamel = ReactProjectGenerator.ToCamel(ctx.EntityName);
            sb.Append($"import type {{ {ctx.EntityName} }} from '../models/{ctx.EntityName}';\n");
            sb.Append($"import * as {entityCamel}Service from '../services/{entityCamel}Service';\n");
        }
        var formatHelpers = new List<string>();
        if (bodyJsx.Contains("formatDate")) formatHelpers.Add("formatDate");
        if (bodyJsx.Contains("formatCurrency")) formatHelpers.Add("formatCurrency");
        if (bodyJsx.Contains("formatNumber")) formatHelpers.Add("formatNumber");
        if (bodyJsx.Contains("formatPercent")) formatHelpers.Add("formatPercent");

        if (ctx.UsesWebFormsControls || ctx.UsesWebFormsValidators || formatHelpers.Count > 0)
        {
            var wfImports = new List<string>();
            if (ctx.UsesWebFormsGridView)
            {
                wfImports.Add("GridViewController");
                wfImports.Add("WebFormsGridView");
            }
            if (ctx.UsesWebFormsRepeater)
            {
                wfImports.Add("RepeaterController");
                wfImports.Add("WebFormsRepeater");
            }
            if (ctx.UsesRepeaterRows)
            {
                wfImports.Add("RepeaterRows");
            }
            if (ctx.UsesWebFormsTabs)
            {
                wfImports.Add("TabsController");
                wfImports.Add("WebFormsTabs");
            }
            if (ctx.UsesWebFormsModal)
            {
                wfImports.Add("ModalBehavior");
                wfImports.Add("WebFormsModal");
            }
            if (ctx.UsesNavigationMenu)
            {
                wfImports.Add("NavigationMenu");
            }
            if (ctx.UsesBreadcrumb)
            {
                wfImports.Add("Breadcrumb");
            }
            if (ctx.UsesTreeView)
            {
                wfImports.Add("TreeView");
            }
            if (ctx.UsesWebFormsValidators)
            {
                wfImports.Add("ValidatorManager");
                foreach (var vType in ctx.UsedValidatorTypes.OrderBy(k => k, StringComparer.Ordinal))
                {
                    wfImports.Add(vType);
                }
            }
            foreach (var fh in formatHelpers)
            {
                wfImports.Add(fh);
            }
            foreach (var extra in ctx.WfExtraImports)
            {
                wfImports.Add(extra);
            }
            if (wfImports.Count == 0)
            {
                wfImports.Add("GridViewController");
                wfImports.Add("WebFormsGridView");
            }
            var sortedImports = wfImports.Distinct().OrderBy(k => k, StringComparer.Ordinal);
            sb.Append($"import {{ {string.Join(", ", sortedImports)} }} from '../wf-controls';\n");
        }
        // Custom .ascx user-control composition (CLAUDE.md) — one import per distinct control type
        // this page actually referenced; the component itself lives alongside this one.
        foreach (var componentName in ctx.UsedUserControls.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            sb.Append($"import {componentName} from './{componentName}';\n");
        }
        sb.Append('\n');

        if (ctx.Enums.Count > 0)
        {
            foreach (var enumIr in ctx.Enums)
            {
                sb.Append($"export enum {enumIr.Name} {{\n");
                if (enumIr.EnumMembers.Count > 0)
                {
                    foreach (var m in enumIr.EnumMembers)
                    {
                        if (!string.IsNullOrWhiteSpace(m.Value))
                        {
                            sb.Append($"  {m.Name} = {m.Value},\n");
                        }
                        else
                        {
                            sb.Append($"  {m.Name} = '{m.Name}',\n");
                        }
                    }
                }
                sb.Append("}\n\n");
            }
        }

        // A generic optional-props parameter, unconditionally — this component may be used standalone
        // (a page/route) or as a custom-control composition target referenced with attributes passed
        // through from the parent's markup (CLAUDE.md composition decision); V1.0 doesn't translate
        // method bodies, so the props aren't consumed here, only accepted so the call site type-checks.
        sb.Append(ServerStateUsageDetector.BuildReviewComment(ctx.ServerStateUsages));
        sb.Append($"export default function {pageName}(props: Record<string, any> = {{}}) {{\n");

        if (needsNavigate)
        {
            sb.Append("  const navigate = useNavigate();\n");
        }
        if (needsLocation)
        {
            // V1.0 approximation of WebForms' PreviousPage cross-page-postback access: the sending
            // page passes its form-input state via router navigation state (see the sender-side
            // navigate() call), and this is where the target page picks it back up.
            sb.Append("  const location = useLocation();\n");
            sb.Append("  const receivedState = (location.state ?? null) as Record<string, unknown> | null;\n");
        }

        if (ctx.UsesSessionValues) sb.Append("  const sessionValues = useSessionValues();\n");
        if (ctx.UsesAppValues) sb.Append("  const appValues = useAppValues();\n");

        foreach (var decl in ctx.StateDeclarations)
        {
            sb.Append("  ").Append(decl).Append('\n');
        }

        if (ctx.EntityName is not null)
        {
            var entityCamel = ReactProjectGenerator.ToCamel(ctx.EntityName);
            var listVar = entityCamel + "List";
            var setter = "set" + ReactProjectGenerator.ToPascal(listVar);
            sb.Append($"  const [{listVar}, {setter}] = useState<{ctx.EntityName}[]>([]);\n");
            sb.Append('\n');
            sb.Append("  useEffect(() => {\n");
            sb.Append($"    {entityCamel}Service.getAll().then({setter});\n");
            sb.Append("  }, []);\n");
        }

        if (ctx.HookDeclarations.Count > 0)
        {
            sb.Append('\n');
            foreach (var hook in ctx.HookDeclarations)
            {
                sb.Append("  ").Append(hook).Append('\n');
            }
        }

        if (ctx.HandlerFunctions.Count > 0)
        {
            sb.Append('\n');
            foreach (var handlerFunction in ctx.HandlerFunctions)
            {
                // A handler a grid cell calls with the row's argument must accept it even when its body does not read it.
                var handler = handlerFunction;
                foreach (var clickHandler in ctx.ClickArgHandlers)
                    handler = handler.Replace($"const {clickHandler} = async () => {{", $"const {clickHandler} = async (_commandArgument?: string) => {{");
                foreach (var line in handler.Split('\n'))
                {
                    sb.Append("  ").Append(line).Append('\n');
                }
            }
        }

        if (bodyJsx.Contains("row.") || bodyJsx.Contains("row?") || bodyJsx.Contains("row[") || bodyJsx.Contains("(row as any)") || bodyJsx.Contains("(row "))
        {
            sb.Append("  const row: any = {};\n");
        }
        if (bodyJsx.Contains("index") && !ctx.StateDeclarations.Any(s => s.Contains("const index")))
        {
            sb.Append("  const index: number = 0;\n");
        }

        var declaredStubs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (methodName, _) in ctx.OriginalMethodBodies)
        {
            var camelMethod = ReactProjectGenerator.ToCamel(methodName);
            if ((bodyJsx.Contains($"{methodName}(") || bodyJsx.Contains($"{camelMethod}("))
                && !ctx.GeneratedHandlerNames.Contains(methodName)
                && !ctx.GeneratedHandlerNames.Contains(camelMethod)
                && !ctx.GeneratedComponentScopedMethods.Contains(camelMethod))
            {
                sb.Append($"  const {camelMethod} = (...args: any[]) => '';\n");
                declaredStubs.Add(camelMethod);
                if (!string.Equals(methodName, camelMethod, StringComparison.Ordinal))
                {
                    sb.Append($"  const {methodName} = {camelMethod};\n");
                    declaredStubs.Add(methodName);
                }
            }
        }

        var jsReservedKeywords = new HashSet<string>(StringComparer.Ordinal)
        {
            "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do",
            "else", "export", "extends", "finally", "for", "function", "if", "import", "in", "instanceof",
            "new", "return", "super", "switch", "this", "throw", "try", "typeof", "var", "void", "while",
            "with", "yield", "let", "static", "enum", "await", "async", "null", "true", "false", "undefined",
            "as", "from", "of", "select", "where", "Eval", "Bind"
        };
        var knownBuiltIns = new HashSet<string>(StringComparer.Ordinal)
        {
            "Number", "String", "Boolean", "Date", "Math", "RegExp", "Error", "Symbol", "Promise", "Object", "Array", "JSON",
            "formatDate", "formatCurrency", "formatNumber", "formatPercent", "alert", "confirm", "prompt", "parseInt", "parseFloat",
            "navigate", "encodeURIComponent", "decodeURIComponent", "setTimeout", "clearTimeout", "setInterval", "clearInterval", "fetch"
        };
        var exprMatches = System.Text.RegularExpressions.Regex.Matches(bodyJsx, @"\{(?<expr>[^{}]+)\}");
        foreach (System.Text.RegularExpressions.Match em in exprMatches)
        {
            var expr = em.Groups["expr"].Value;
            var callMatches = System.Text.RegularExpressions.Regex.Matches(expr, @"(?<!\.)\b(?<func>[A-Za-z_][A-Za-z0-9_]*)\s*\(");
            foreach (System.Text.RegularExpressions.Match cm in callMatches)
            {
                var funcName = cm.Groups["func"].Value;
                if (jsReservedKeywords.Contains(funcName) ||
                    knownBuiltIns.Contains(funcName) ||
                    funcName.StartsWith("set") ||
                    funcName.EndsWith("Template") ||
                    declaredStubs.Contains(funcName) ||
                    ctx.GeneratedHandlerNames.Contains(funcName) ||
                    ctx.GeneratedComponentScopedMethods.Contains(funcName) ||
                    ctx.DeclaredStateVars.Contains(funcName) ||
                    ctx.UsedUserControls.ContainsKey(funcName))
                {
                    continue;
                }

                sb.Append($"  const {funcName} = (...args: any[]) => '';\n");
                declaredStubs.Add(funcName);
            }
        }

        // Every remaining code-behind method (private helpers, WebMethods, anything no control calls) still gets a
        // marked stub with the original C# kept as a comment — nothing is silently dropped (CLAUDE.md rule 1).
        foreach (var (methodName, body) in ctx.OriginalMethodBodies)
        {
            if (string.Equals(methodName, "Page_Load", StringComparison.OrdinalIgnoreCase)) continue; // wired as mount effect
            var camelMethod = ReactProjectGenerator.ToCamel(methodName);
            if (declaredStubs.Contains(camelMethod) || declaredStubs.Contains(methodName)
                || ctx.GeneratedHandlerNames.Contains(methodName) || ctx.GeneratedHandlerNames.Contains(camelMethod)
                || ctx.GeneratedComponentScopedMethods.Contains(camelMethod)
                || ctx.DeclaredStateVars.Contains(camelMethod))
            {
                continue;
            }
            // A stub must not collide with a reserved word or with a state setter (state `x` declares `setX`).
            var collidesWithSetter = ctx.DeclaredStateVars.Any(v => string.Equals("set" + ReactProjectGenerator.ToPascal(v), camelMethod, StringComparison.Ordinal));
            var stubName = jsReservedKeywords.Contains(camelMethod) || collidesWithSetter ? camelMethod + "Method" : camelMethod;
            sb.Append($"  // TODO: wire to real API — method '{methodName}' is not called from any control; stubbed, original C# below\n");
            if (!string.IsNullOrWhiteSpace(body))
                foreach (var line in body!.Replace("\r", "").Split('\n')) sb.Append($"  // {line.TrimEnd()}\n");
            sb.Append($"  const {stubName} = (...args: any[]): any => undefined;\n");
            declaredStubs.Add(camelMethod);
        }

        sb.Append('\n');
        sb.Append("  return (\n");
        // A parent's Visible="false" arrives as props.style (display: none); the root must honour it or a hidden control shows anyway.
        sb.Append(ctx.Template == "bootstrap" ? "    <div className=\"container mt-4\" style={props.style}>\n" : "    <div style={props.style}>\n");
        if (needsLocation)
        {
            sb.Append("      {receivedState ? (\n");
            sb.Append("        <div data-section=\"received-state\">\n");
            sb.Append("          <h2>Received from previous page:</h2>\n");
            sb.Append("          <ul>\n");
            sb.Append("            {Object.entries(receivedState).map(([key, value]) => (\n");
            sb.Append("              <li key={key}>{key}: {String(value)}</li>\n");
            sb.Append("            ))}\n");
            sb.Append("          </ul>\n");
            sb.Append("        </div>\n");
            sb.Append("      ) : (\n");
            sb.Append("        <div data-section=\"received-state\">\n");
            sb.Append("          <p>No data received from a previous page.</p>\n");
            sb.Append("        </div>\n");
            sb.Append("      )}\n");
        }
        if (string.IsNullOrWhiteSpace(bodyJsx))
        {
            sb.Append("      <div className=\"card shadow-sm p-4 my-3\">\n");
            sb.Append($"        <h4>{pageName}</h4>\n");
            sb.Append("        <p className=\"text-muted mb-0\">This page did not contain static markup declarations in WebForms (handled dynamically via code-behind lifecycle).</p>\n");
            sb.Append("      </div>\n");
        }
        else
        {
            sb.Append(bodyJsx);
        }
        sb.Append("    </div>\n");
        sb.Append("  );\n");
        sb.Append("}\n");
        // A swapped database call that reached a component names a `mockService` only the service file has.
        var component = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"^(\s*)mockService\.(\w+)\([^)]*\);[ \t]*$", "$1boundaryCall('$2');", System.Text.RegularExpressions.RegexOptions.Multiline);
        // An element hidden in the markup (`visible="false"`) whose visibility code-behind changes follows its state model, not the static hide.
        foreach (var model in ctx.ControlStateModels.Values.Where(m => ctx.DeclaredStateVars.Contains(m.CamelId)))
        {
            component = System.Text.RegularExpressions.Regex.Replace(component,
                $@"(<[A-Za-z][\w:]*[^<>]*?\bid=""{System.Text.RegularExpressions.Regex.Escape(model.Id)}""[^<>]*?)style=\{{\{{ display: 'none' \}}\}}",
                $"$1style={{{{ display: {model.CamelId}.visible ? undefined : 'none' }}}}");
        }
        return ServiceBoundary.EnsureImport(component, "../services/boundary");
    }
}

internal static class ModelFileBuilder
{
    public static string Build(GenerationContext ctx)
    {
        var sb = new StringBuilder();
        sb.Append("// Inferred from the GridView's BoundField/HeaderText/DataFormatString shape (Stage 6, V1.0).\n");
        sb.Append("// Field types are best-effort guesses — verify against the real backend contract.\n");
        sb.Append($"export interface {ctx.EntityName} {{\n");
        foreach (var field in ctx.ModelFields)
        {
            sb.Append($"  {field.CamelName}: {field.TsType};\n");
        }
        sb.Append("}\n");
        return sb.ToString();
    }
}

internal static class MockDataFileBuilder
{
    /// <summary>Written to a per-entity file (e.g. <c>actorMockData.ts</c>), not a single shared
    /// <c>mockData.ts</c> — a batch with two different entities used to silently overwrite one
    /// entity's fixture rows with the other's, since every page wrote the same fixed path (found
    /// while wiring the real in-memory repository, TASK_inmemory-repository.md requirement 2).</summary>
    public static string Build(GenerationContext ctx)
    {
        var entityCamel = ReactProjectGenerator.ToCamel(ctx.EntityName!);
        var sb = new StringBuilder();
        sb.Append($"import type {{ {ctx.EntityName} }} from '../models/{ctx.EntityName}';\n\n");
        sb.Append($"export const {entityCamel}FixtureRows: {ctx.EntityName}[] = [\n");
        for (var i = 1; i <= RowCount; i++)
        {
            sb.Append("  {\n");
            for (var f = 0; f < ctx.ModelFields.Count; f++)
            {
                var field = ctx.ModelFields[f];
                sb.Append($"    {field.CamelName}: {SampleValue(field, i, isFirstField: f == 0)},\n");
            }
            sb.Append("  },\n");
        }
        sb.Append("];\n");
        return sb.ToString();
    }

    /// <summary>Enough rows that paging, sorting and filtering demos have something to show.</summary>
    private const int RowCount = 8;

    private static readonly string[] SampleWords =
        { "Alpha", "Bravo", "Charlie", "Delta", "Echo", "Foxtrot", "Golf", "Hotel" };

    /// <summary>Values are driven only by the field's inferred TS type (structural), never by a field
    /// or entity name, so any project's model gets sensible, distinct, correctly-typed rows. The
    /// first field is the id column (same convention GridViewRenderer uses for its React `key`).</summary>
    private static string SampleValue(ModelField field, int i, bool isFirstField)
    {
        var word = SampleWords[(i - 1) % SampleWords.Length];
        return field.TsType switch
        {
            "number" => isFirstField ? i.ToString() : (i * 25 + (i % 3)).ToString(),
            "boolean" => i % 2 == 1 ? "true" : "false",
            "Date" => $"new Date('2024-{((i - 1) % 12) + 1:00}-{((i * 3 - 1) % 27) + 1:00}')",
            _ => $"'{field.HeaderText} {word}'"
        };
    }
}

internal static class ServiceFileBuilder
{
    public static string Build(GenerationContext ctx)
    {
        var entity = ctx.EntityName!;
        var entityCamel = ReactProjectGenerator.ToCamel(entity);
        // Same convention GridViewRenderer already uses for its React `key` prop: the GridView's
        // first BoundField is the id column — not re-guessed here, just reused.
        var idField = ctx.ModelFields.Count > 0 ? ctx.ModelFields[0].CamelName : "id";
        var sb = new StringBuilder();
        sb.Append($"import type {{ {entity} }} from '../models/{entity}';\n");
        sb.Append($"import {{ {entityCamel}FixtureRows }} from './{entityCamel}MockData';\n");
        sb.Append("import { createRepository, USE_MOCK_DATA, apiFetch } from './repository';\n\n");
        sb.Append("// Dual-mode service (V2.0): in-memory mock data by default (VITE_USE_MOCK_DATA unset/true),\n");
        sb.Append("// or the generated .NET Web API in ../backend when VITE_USE_MOCK_DATA=false (see .env.example).\n");
        sb.Append("// Mock mode is backed by a real generic in-memory repository (TASK_inmemory-repository.md) —\n");
        sb.Append("// search/add/update/remove genuinely mutate this shared array; nothing persists across a reload.\n\n");
        sb.Append($"const repo = createRepository<{entity}>({entityCamel}FixtureRows, '{idField}');\n\n");
        sb.Append($"export function getAll(filter?: (item: {entity}) => boolean): Promise<{entity}[]> {{\n");
        sb.Append($"  if (!USE_MOCK_DATA) {{ return apiFetch<{entity}[]>('{ApiControllerBuilder.RoutePrefixFor(ctx.PageName)}').then((rows) => (filter ? rows.filter(filter) : rows)); }}\n");
        sb.Append("  return Promise.resolve(repo.getAll(filter));\n");
        sb.Append("}\n");

        foreach (var methodName in ctx.DistinctServiceMethodNames)
        {
            var camel = ReactProjectGenerator.ToCamel(methodName);
            sb.Append('\n');

            // V2.0 opt-in path (TASK_v2-translation-wiring.md) — only taken when a caller explicitly
            // asked for it; see MethodTranslationCoordinator for the flag-off/flag-on split. Kept as
            // its own branch, rather than woven into the block below, so the flag-off path below is
            // untouched line-for-line and stays byte-for-byte identical to today's V1.0 output.
            if (ctx.EnableLogicTranslation && ctx.LogicTranslator is not null)
            {
                var body = MethodTranslationCoordinator.ResolveMethodBody(
                    ctx, methodName, ctx.OriginalMethodBodies.GetValueOrDefault(methodName),
                    ctx.MethodParameters.GetValueOrDefault(methodName) ?? Enumerable.Empty<ParameterIr>(),
                    MethodTranslationLocation.Service);
                if (ctx.MethodTranslationOutcomes.GetValueOrDefault(methodName)?.State == MethodTranslationState.DbAccessSwapped)
                {
                    // DatabaseAccessDetector.BuildMockServiceCall's own convention ends with a bare
                    // `mockService.<name>(<originalParamNames>);` statement - a placeholder for a
                    // separate service layer that doesn't exist in this generator's output shape
                    // (this exported function *is* the mock service, and its parameters are
                    // `...args: unknown[]`, not the C# method's own named parameters). Swapped for
                    // this file's own fixture-returning default so the comment/TODO markers above
                    // it are real, visible, compiling output rather than a reference to an
                    // undefined `mockService` symbol.
                    body = ReplaceMockServiceCallWithFixtureReturn(body, methodName);
                }
                sb.Append($"export async function {camel}(...args: unknown[]) {{\n");
                foreach (var line in body.Split('\n'))
                {
                    sb.Append("  ").Append(line).Append('\n');
                }
                sb.Append("}\n");
                continue;
            }

            var body2 = ctx.OriginalMethodBodies.GetValueOrDefault(methodName);
            var originalBody = ReactProjectGenerator.CommentOriginalBody(body2);
            if (originalBody is not null)
            {
                sb.Append("// Original C# (V1.0 — not translated, see CLAUDE.md):\n");
                sb.Append(originalBody).Append('\n');
            }

            var isLoadOrGet = methodName.StartsWith("Load", StringComparison.OrdinalIgnoreCase) ||
                methodName.StartsWith("Get", StringComparison.OrdinalIgnoreCase);
            var verb = SqlVerbClassifier.Classify(body2);

            // Same route the generated controller exposes for this method (ApiControllerBuilder).
            var livePath = ApiControllerBuilder.ActionPath(ctx.PageName, methodName,
                ctx.MemberIrs?.FirstOrDefault(m => m.Kind == MemberKind.Method && m.Name == methodName));

            if (verb == SqlVerb.Select && isLoadOrGet && body2 is not null)
            {
                AppendSelectFunction(sb, ctx, entity, camel, methodName, body2, livePath);
            }
            else if (verb == SqlVerb.Insert && body2 is not null)
            {
                AppendInsertFunction(sb, ctx, entity, camel, body2, idField, livePath);
            }
            else if (verb == SqlVerb.Update && body2 is not null)
            {
                AppendUpdateFunction(sb, ctx, entity, camel, body2, idField, livePath);
            }
            else if (verb == SqlVerb.Delete)
            {
                AppendDeleteFunction(sb, camel, methodName, ctx, livePath);
            }
            else if (isLoadOrGet && ctx.ApiActionMethodNames.Contains(methodName))
            {
                sb.Append($"export function {camel}(...args: unknown[]): Promise<{entity}[]> {{\n");
                sb.Append($"  if (!USE_MOCK_DATA) {{ return apiFetch<{entity}[]>('{livePath}'); }}\n");
                sb.Append("  return Promise.resolve(repo.getAll());\n");
                sb.Append("}\n");
            }
            else
            {
                AppendInertVoidStub(sb, camel);
            }
        }

        return ServiceBoundary.EnsureImport(sb.ToString(), "./boundary");
    }

    /// <summary>Real search: a WHERE ... LIKE column that fuzzy-matches a modeled string field
    /// becomes a real case-insensitive `.includes()` filter over the method's own (first, non-event)
    /// parameter. Falls back to an unfiltered <c>repo.getAll()</c> — same as before this task, just
    /// backed by the real repository instead of a frozen fixture array — when no LIKE column is
    /// parseable (a Load method whose SQL has no WHERE clause at all: a real, structurally different
    /// case from one that does, proving the fallback path too).</summary>
    private static void AppendSelectFunction(StringBuilder sb, GenerationContext ctx, string entity, string camel, string methodName, string body, string livePath)
    {
        var matchedFields = SqlFieldBindings.ExtractLikeColumns(body)
            .Select(col => ctx.ModelFields.FirstOrDefault(f => f.TsType == "string" && EntityFieldPlan.IsFuzzyMatch(f.CamelName, ReactProjectGenerator.ToCamel(col))))
            .Where(f => f is not null)
            .Select(f => f!.CamelName)
            .Distinct()
            .ToList();
        var firstParam = (ctx.MethodParameters.GetValueOrDefault(methodName) ?? new List<ParameterIr>())
            .FirstOrDefault(p => !string.Equals(p.Type, "EventArgs", StringComparison.Ordinal));

        if (matchedFields.Count > 0 && firstParam is not null)
        {
            var argName = ReactProjectGenerator.ToCamel(firstParam.Name);
            var predicate = string.Join(" || ", matchedFields.Select(f => $"item.{f}.toLowerCase().includes({argName}.toLowerCase())"));
            sb.Append($"export function {camel}({argName}?: string): Promise<{entity}[]> {{\n");
            sb.Append($"  if (!USE_MOCK_DATA) {{ return apiFetch<{entity}[]>(`{livePath}?{argName}=${{encodeURIComponent({argName} ?? '')}}`); }}\n");
            sb.Append($"  const filtered = {argName} ? repo.getAll((item) => {predicate}) : repo.getAll();\n");
            sb.Append("  return Promise.resolve(filtered);\n");
            sb.Append("}\n");
        }
        else
        {
            sb.Append($"export function {camel}(...args: unknown[]): Promise<{entity}[]> {{\n");
            sb.Append($"  if (!USE_MOCK_DATA) {{ return apiFetch<{entity}[]>('{livePath}'); }}\n");
            sb.Append("  return Promise.resolve(repo.getAll());\n");
            sb.Append("}\n");
        }
    }

    /// <summary>Real add: every `AddWithValue` binding in the original INSERT method becomes a real,
    /// typed parameter, resolved back to the form-field state var that produced it — the id column
    /// is never one of them (a real INSERT never sets its own identity column), so it's always
    /// auto-generated here instead.</summary>
    private static void AppendInsertFunction(StringBuilder sb, GenerationContext ctx, string entity, string camel, string body, string idField, string livePath)
    {
        var bindings = EntityFieldPlan.Resolve(body, ctx.DeclaredStateVars, ctx.ModelFields, ctx.DeclaredStateVarTypes);
        if (bindings is null)
        {
            AppendInertVoidStub(sb, camel);
            return;
        }
        var paramList = string.Join(", ", bindings.Select(b => $"{b.StateVar}: {TsInputType(b.TsType)}"));
        var propsList = string.Join(", ", bindings.Select(PropAssignment));
        sb.Append($"export function {camel}({paramList}): Promise<void> {{\n");
        sb.Append($"  if (!USE_MOCK_DATA) {{ return apiFetch<void>('{livePath}', {{ method: 'POST', body: JSON.stringify({{ {propsList} }}) }}); }}\n");
        sb.Append($"  const existingIds = repo.getAll().map((item) => Number((item as unknown as Record<string, unknown>).{idField}) || 0);\n");
        sb.Append("  const nextId = existingIds.length ? Math.max(...existingIds) + 1 : 1;\n");
        // A resolved SQL column that doesn't fuzzy-match any modeled field (TASK_inmemory-repository.md
        // requirement 3's documented limit) still becomes a real property here, just one the `Entity`
        // interface doesn't declare — `as unknown as Entity` is the correct escape hatch for that,
        // not `as Entity` directly, which TS rejects outright when the literal is missing a required
        // modeled field entirely (confirmed live: an insert whose bound fields don't cover every
        // modeled column, e.g. no `JoinDate` binding at all).
        sb.Append($"  repo.add({{ {idField}: nextId, {propsList} }} as unknown as {entity});\n");
        sb.Append("  return Promise.resolve();\n");
        sb.Append("}\n");
    }

    /// <summary>Real update: same binding resolution as insert, but the id column IS expected among
    /// the bindings (a real UPDATE's WHERE clause always needs it) — if it isn't there, the method
    /// can't be matched back to a row safely, so it falls back to the inert stub instead of guessing.</summary>
    private static void AppendUpdateFunction(StringBuilder sb, GenerationContext ctx, string entity, string camel, string body, string idField, string livePath)
    {
        var bindings = EntityFieldPlan.Resolve(body, ctx.DeclaredStateVars, ctx.ModelFields, ctx.DeclaredStateVarTypes);
        if (bindings is null || !bindings.Any(b => string.Equals(b.PropertyKey, idField, StringComparison.OrdinalIgnoreCase)))
        {
            AppendInertVoidStub(sb, camel);
            return;
        }
        var paramList = string.Join(", ", bindings.Select(b => $"{b.StateVar}: {TsInputType(b.TsType)}"));
        var propsList = string.Join(", ", bindings.Select(PropAssignment));
        sb.Append($"export function {camel}({paramList}): Promise<void> {{\n");
        sb.Append($"  if (!USE_MOCK_DATA) {{ return apiFetch<void>('{livePath}', {{ method: 'PUT', body: JSON.stringify({{ {propsList} }}) }}); }}\n");
        sb.Append($"  repo.update({{ {propsList} }} as unknown as {entity});\n");
        sb.Append("  return Promise.resolve();\n");
        sb.Append("}\n");
    }

    /// <summary>Real delete: the original method's own (real) parameter — e.g. `DeleteActor(int
    /// actorId)` — becomes the JS function's real, typed parameter and is passed straight to
    /// `repo.remove`. No expression-resolution needed here: unlike Insert/Update's field values,
    /// which only exist as control member-access inside the method body, a delete method's id is
    /// already a first-class C# parameter.</summary>
    private static void AppendDeleteFunction(StringBuilder sb, string camel, string methodName, GenerationContext ctx, string livePath)
    {
        var idParam = (ctx.MethodParameters.GetValueOrDefault(methodName) ?? new List<ParameterIr>()).FirstOrDefault();
        if (idParam is null)
        {
            AppendInertVoidStub(sb, camel);
            return;
        }
        var argName = ReactProjectGenerator.ToCamel(idParam.Name);
        var tsType = MapCsTypeToTs(idParam.Type);
        sb.Append($"export function {camel}({argName}: {tsType}): Promise<void> {{\n");
        sb.Append($"  if (!USE_MOCK_DATA) {{ return apiFetch<void>(`{livePath}?{argName}=${{encodeURIComponent(String({argName}))}}`, {{ method: 'DELETE' }}); }}\n");
        sb.Append($"  repo.remove({argName});\n");
        sb.Append("  return Promise.resolve();\n");
        sb.Append("}\n");
    }

    private static void AppendInertVoidStub(StringBuilder sb, string camel)
    {
        sb.Append($"export function {camel}(...args: unknown[]): Promise<void> {{\n");
        sb.Append("  return Promise.resolve();\n");
        sb.Append("}\n");
    }

    private static string PropAssignment(ResolvedFieldBinding b)
    {
        var expr = b.TsType switch
        {
            "Date" => $"new Date({b.StateVar})",
            "number" => $"Number({b.StateVar})",
            _ => b.StateVar
        };
        return $"{b.PropertyKey}: {expr}";
    }

    /// <summary>A form field's own state is always a plain string (from an `<input>`'s
    /// `onChange`/`.value`) or boolean (a checkbox) client-side, regardless of the modeled field's
    /// eventual TS type — the conversion to `Date`/`number` happens inside the function body
    /// (<see cref="PropAssignment"/>), not in the parameter's own declared type.</summary>
    private static string TsInputType(string modelTsType) => modelTsType == "boolean" ? "boolean" : "string";

    private static string MapCsTypeToTs(string csType) => csType switch
    {
        "int" or "long" or "double" or "float" or "decimal" => "number",
        "bool" => "boolean",
        _ => "string"
    };

    private static string ReplaceMockServiceCallWithFixtureReturn(string body, string methodName)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].TrimStart().StartsWith("mockService.", StringComparison.Ordinal))
        {
            lines.RemoveAt(lines.Count - 1);
        }
        var isLoadOrGet = methodName.StartsWith("Load", StringComparison.OrdinalIgnoreCase) ||
            methodName.StartsWith("Get", StringComparison.OrdinalIgnoreCase);
        lines.Add(isLoadOrGet ? "return Promise.resolve(fixtureRows);" : "return Promise.resolve();");
        return string.Join("\n", lines);
    }
}

internal static class ReadmeBuilder
{
    public static string Build(PageIr ir, GenerationContext ctx, string framework, string theme)
    {
        var sb = new StringBuilder();
        sb.Append($"# {ctx.PageName} (generated)\n\n");
        sb.Append($"Generated by the **V1.0** IR-to-UI React generator. Framework: {framework}. Theme: {theme}.\n\n");
        sb.Append("## What's real vs. mocked vs. deferred\n\n");
        sb.Append("- Control structure, state shape, and event wiring are real, deterministic translations of the IR.\n");
        sb.Append("- Data access is mocked by default (`src/services/`, in-memory fixtures) — no backend needed for `npm run dev`. ");
        sb.Append("Copy `.env.example` to `.env` and set `VITE_USE_MOCK_DATA=false` (plus `VITE_API_BASE_URL`) to call the generated .NET Web API instead; ");
        sb.Append("the API's controller bodies are still `TODO` stubs until wired to a real data layer.\n");
        sb.Append("- `src/state/serverState.ts` maps ASP.NET Session/Application/Cache to statekit (`src/statekit/`, V3.0); ViewState stays component-local state. The signed-in user is a mock.\n");
        sb.Append("- `src/auth/mockAuth.ts` is a mock, not production security (real auth/role mapping ships in V3.0).\n\n");

        if (!string.IsNullOrEmpty(ir.MasterPageName))
        {
            sb.Append($"This page is based on master page `{ir.MasterPageName}`. `asp:Content` regions were flattened ");
            sb.Append("into this component's body in render order — V1.0 doesn't generate a separate Layout/master ");
            sb.Append("component (see CLAUDE.md, master pages decision).\n\n");
        }

        var webMethods = ir.Members
            .Where(m => m.Kind == MemberKind.Method && m.Attributes.Any(a => a.Equals("WebMethod", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (webMethods.Count > 0)
        {
            sb.Append("## ASP.NET PageMethods (`[WebMethod]`) — moved to the REST API\n\n");
            sb.Append("This page's `[WebMethod]` methods are actions of the generated Web API controller (`backend-api/Controllers`), ");
            sb.Append("with a typed client in `src/services/webMethods/` (shell runs). The original client-side call sites ");
            sb.Append("(`$.ajax` to `Page.aspx/Method`, `PageMethods.X`) live in inline scripts that are kept only as comments, ");
            sb.Append("so they are **not executed** here. Rewire them with `callPageMethod(url, payload, from)` (same URL and JSON payload, answers `{ d }`) ");
            sb.Append("or the page module's `PageMethods` object (same positional arguments and callbacks); `src/services/webMethods/CALLSITES.md` ");
            sb.Append("lists every call the scripts make and the function that replaces it. Method(s): ");
            sb.Append(string.Join(", ", webMethods.Select(m => $"`{m.Name}`")));
            sb.Append(".\n\n");
        }

        ViewStateMapper.AppendReadmeSection(sb, ctx.ViewState, ctx.ViewStateVarName ?? "viewState");
        ServerStateMapper.AppendReadmeSection(sb, ctx.ServerState);
        ServerStateUsageDetector.AppendReadmeSection(sb, ctx.ServerStateUsages);
        AppendMethodTranslationSection(sb, ir, ctx);

        sb.Append("## Controls that used the generic fallback wrapper\n\n");
        if (ctx.UnmappedTags.Count == 0)
        {
            sb.Append("None — every control in this IR matched a known control-mapping rule.\n");
        }
        else
        {
            foreach (var tag in ctx.UnmappedTags)
            {
                sb.Append($"- `{tag}` — no rule in `control-mapping.md`; rendered as `<div data-unmapped=\"{tag}\">`. Add a mapping rule if this control type recurs.\n");
            }
        }
        sb.Append('\n');

        AppendNavigationSection(sb, ctx);

        return sb.ToString();
    }

    /// <summary>Reports what actually happened to each method **in this run** — not a blanket
    /// "resolved in V2.0" claim (TASK_v2-translation-wiring.md requirement 3). Distinguishes three
    /// states: really translated, DB-access swapped to the mock service (already "resolved," not a
    /// gap — versioned-scope.md), or still stubbed with the specific reason this run didn't produce
    /// real output for it (translation not enabled, no LLM reachable, or the control-state safety
    /// guard rejected the output — see MethodTranslationCoordinator).</summary>
    private static void AppendMethodTranslationSection(StringBuilder sb, PageIr ir, GenerationContext ctx)
    {
        var methods = ir.Members.Where(m => m.Kind == MemberKind.Method).ToList();

        if (!ctx.EnableLogicTranslation)
        {
            // Byte-for-byte identical to pre-V2.0-wiring V1.0 output (TASK_v2-translation-wiring.md's
            // non-negotiable regression guard) — do not reword this even to make it more consistent
            // with the flag-on section below.
            sb.Append("## Method bodies preserved as comments (resolved in V2.0)\n\n");
            if (methods.Count == 0)
            {
                sb.Append("None.\n\n");
            }
            else
            {
                foreach (var m in methods)
                {
                    sb.Append($"- `{m.Name}` — original C# kept as a comment; translated logic ships in V2.0 (mechanical/data-access rules) or is LLM-assisted where applicable.\n");
                }
                sb.Append('\n');
            }
            return;
        }

        sb.Append("## Method bodies\n\n");
        if (methods.Count == 0)
        {
            sb.Append("None.\n\n");
            return;
        }

        sb.Append("Logic translation (Stage 5/5a, V2.0) was enabled for this run. Per-method outcome:\n\n");
        foreach (var m in methods)
        {
            var outcome = ctx.MethodTranslationOutcomes.GetValueOrDefault(m.Name);
            sb.Append(outcome is null
                ? $"- `{m.Name}` — not referenced by any Workflow step, so this run never routed it through the translator; original C# kept as a comment.\n"
                : outcome.State switch
                {
                    MethodTranslationState.Translated => $"- `{m.Name}` — **translated for real this run, {LocationLabel(outcome.Location)}** ({outcome.Detail}).\n",
                    MethodTranslationState.DbAccessSwapped => $"- `{m.Name}` — **data-access, swapped to the mock service** (deterministic rule, already resolved — not a gap).\n",
                    MethodTranslationState.Fallback => $"- `{m.Name}` — **still stubbed this run**: {outcome.Detail}.\n",
                    _ => $"- `{m.Name}` — stubbed (logic translation not enabled for this run).\n"
                });
        }
        sb.Append('\n');
    }

    private static string LocationLabel(MethodTranslationLocation? location) => location switch
    {
        MethodTranslationLocation.Component => "component-scoped (in the .tsx, has access to this page's own form state)",
        _ => "service (src/services/, no component state access)"
    };

    private static void AppendNavigationSection(StringBuilder sb, GenerationContext ctx)
    {
        sb.Append("## Navigation\n\n");
        if (!ctx.UsesRouterLink && !ctx.UsesRouterNavigate && ctx.NavigationNotes.Count == 0)
        {
            sb.Append("None — this IR has no `Navigations` entries.\n");
            return;
        }
        sb.Append("- `Url` links use a real React Router `<Link>`.\n");
        sb.Append("- `CrossPagePostBack` navigates via `navigate(path, { state })`, approximating WebForms'\n");
        sb.Append("  `PreviousPage` cross-page-postback access — not a faithful translation.\n");
        sb.Append("- Single-step `Redirect`/`ServerTransfer` handlers call `navigate(path)` after their one action.\n");

        var fixmes = ctx.NavigationNotes.Where(n => n.Severity == NavigationNoteSeverity.Fixme).ToList();
        var todos = ctx.NavigationNotes.Where(n => n.Severity == NavigationNoteSeverity.Todo).ToList();

        if (fixmes.Count > 0)
        {
            sb.Append("\n### FIXME — currently non-functional (clicking/following does nothing)\n\n");
            foreach (var note in fixmes)
            {
                sb.Append($"- {note.Text}\n");
            }
        }
        if (todos.Count > 0)
        {
            sb.Append("\n### TODO — deferred, not broken\n\n");
            foreach (var note in todos)
            {
                sb.Append($"- {note.Text}\n");
            }
        }
    }

    /// <summary>README for a batch (multi-page) generation run — one shared app, so this summarizes
    /// routes across all pages rather than one page's own detail sections.</summary>
    public static string BuildBatchSummary(IReadOnlyList<(string PageName, string RoutePath)> pages, IReadOnlyList<string>? layoutComponentNames = null)
    {
        var sb = new StringBuilder();
        sb.Append("# Generated app (batch, V1.0)\n\n");
        sb.Append("Generated by the **V1.0** IR-to-UI React generator from a batch of pages sharing one\n");
        sb.Append("React Router app, so cross-page navigation between them actually resolves.\n\n");
        sb.Append("## Routes\n\n");
        foreach (var p in pages)
        {
            sb.Append($"- `{p.RoutePath}` -> `{p.PageName}` (see `src/components/{p.PageName}.tsx` for its own README-equivalent notes)\n");
        }
        sb.Append("\nEach page's own stubs/mocks/deferred-to-version notes are the same as a single-page V1.0\n");
        sb.Append("generation run (see CLAUDE.md) — this file only adds the cross-page routing summary.\n");

        // Only ever non-empty when at least one page's MasterPageName resolved to a real
        // MasterPageIr in this batch (TASK_master-page-layout.md Part 2b) — otherwise this section
        // doesn't exist at all, so a batch with no master pages gets byte-identical README output.
        if (layoutComponentNames is { Count: > 0 })
        {
            sb.Append("\n## Shared layouts\n\n");
            foreach (var layoutName in layoutComponentNames)
            {
                sb.Append($"- `{layoutName}` (`src/layouts/{layoutName}.tsx`) — one shared component per master page, rendering its own nav/header through the same control-mapping/theme pipeline as every other control, with an `<Outlet />` where each page below renders its own content.\n");
            }
        }
        return sb.ToString();
    }
}

internal static class StaticFiles
{
    public const string SessionState =
        "// Re-export kept for older imports. ASP.NET Session/Application/Cache now map to statekit (V3.0):\n" +
        "// see ./serverState.ts. ViewState stays component-local state.\n" +
        "export * from './serverState';\n";

    /// <summary>V3.0 server-state module (React). Mock identity: the signed-in user holds every role ('*') so
    /// role-gated UI renders; swap the SessionManager loader for a real GET /api/me when auth is wired.</summary>
    public const string ServerStateReact =
        "// V3.0: statekit-backed stand-ins for ASP.NET Session / Application / Cache.\n" +
        "// The identity below is a MOCK that holds every role so gated UI renders — not production auth.\n" +
        "import { SessionManager, AppState, createStore, webStorage } from '../statekit/core';\n" +
        "import { useStore } from '../statekit/react';\n\n" +
        "export const session = new SessionManager({ name: 'wfm' });\n" +
        "session.signIn({ id: 'mock-user', name: 'Mock User', roles: ['*'] });\n\n" +
        "/** Session[\"Key\"] values: per browser tab (sessionStorage mirror). */\n" +
        "export const sessionStore = createStore<Record<string, any>>({}, { key: 'wfm.session.values', storage: webStorage('session') });\n" +
        "/** Application[\"Key\"] / Cache[\"Key\"] values: shared in memory for the running app. */\n" +
        "export const appStore = createStore<Record<string, any>>({});\n" +
        "export const appState = new AppState({ defaultTtlMs: 60_000 });\n\n" +
        "export function useSessionValues(): Record<string, any> {\n  return useStore(sessionStore, (s) => s);\n}\n\n" +
        "export function useAppValues(): Record<string, any> {\n  return useStore(appStore, (s) => s);\n}\n\n" +
        "/** True when the session holds any of the roles (the mock user holds '*', i.e. all). */\n" +
        "export function useHasAnyRole(roles: string[]): boolean {\n" +
        "  return useStore(session.store, (s) => !!s.user && (s.user.roles.includes('*') || roles.some((r) => s.user!.roles.includes(r))));\n" +
        "}\n";

    /// <summary>Copies the embedded statekit sources (core + the requested adapter) to <c>src/statekit</c> of a generated project.</summary>
    public static void WriteStateKit(string projectDir, string adapter)
    {
        var asm = typeof(StaticFiles).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("statekit/", StringComparison.Ordinal)))
        {
            var rel = name["statekit/".Length..];
            var top = rel.Split('/', '\\')[0];
            if (top != "core" && top != adapter) continue;
            var target = Path.Combine(projectDir, "src", "statekit", rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var stream = asm.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            File.WriteAllText(target, reader.ReadToEnd());
        }
    }

    /// <summary>Generic, framework-agnostic in-memory repository factory (TASK_inmemory-repository.md)
    /// — one call site per entity in each entity's own service file, never entity-specific code here.
    /// Still no real persistence: state lives only for the life of the page (a reload re-seeds from
    /// the entity's fixture rows), same V1.0 mock-data disclaimer as everything else in this folder.</summary>
    public const string Repository =
        "// V1.0 generic in-memory repository — no real backend or persistence across a page reload,\n" +
        "// but genuinely mutates its own array, so search/add/update/remove reflect on screen.\n\n" +
        "export interface Repository<T> {\n" +
        "  getAll(filter?: (item: T) => boolean): T[];\n" +
        "  getById(id: unknown): T | undefined;\n" +
        "  add(item: T): void;\n" +
        "  update(item: T): void;\n" +
        "  remove(id: unknown): void;\n" +
        "}\n\n" +
        "export function createRepository<T>(seed: T[], idField: keyof T): Repository<T> {\n" +
        "  let rows: T[] = [...seed];\n" +
        "  return {\n" +
        "    getAll: (filter) => (filter ? rows.filter(filter) : rows),\n" +
        "    getById: (id) => rows.find((r) => r[idField] === id),\n" +
        "    add: (item) => {\n" +
        "      rows = [...rows, item];\n" +
        "    },\n" +
        "    update: (item) => {\n" +
        "      rows = rows.map((r) => (r[idField] === item[idField] ? item : r));\n" +
        "    },\n" +
        "    remove: (id) => {\n" +
        "      rows = rows.filter((r) => r[idField] !== id);\n" +
        "    },\n" +
        "  };\n" +
        "}\n\n" +
        "// V2.0 dual-mode switch: mock data (default) vs. the generated .NET Web API in ../backend.\n" +
        "// Set VITE_USE_MOCK_DATA=false and VITE_API_BASE_URL (see .env.example) to call the live API.\n" +
        "const env = ((import.meta as unknown as { env?: Record<string, string | undefined> }).env) ?? {};\n" +
        "export const USE_MOCK_DATA: boolean = env.VITE_USE_MOCK_DATA !== 'false';\n" +
        "export const API_BASE_URL: string = env.VITE_API_BASE_URL ?? 'http://localhost:5000';\n\n" +
        "export async function apiFetch<R>(path: string, init?: RequestInit): Promise<R> {\n" +
        "  const res = await fetch(`${API_BASE_URL}/${path}`, {\n" +
        "    headers: { 'Content-Type': 'application/json' },\n" +
        "    ...init,\n" +
        "  });\n" +
        "  if (!res.ok) {\n" +
        "    throw new Error(`API ${init?.method ?? 'GET'} ${path} failed: ${res.status}`);\n" +
        "  }\n" +
        "  return (res.status === 204 ? undefined : await res.json()) as R;\n" +
        "}\n";

    /// <summary>Same repository, with the env source swapped for a runtime global (<c>src/env.js</c>)
    /// because an Angular build has no Vite <c>import.meta.env</c>. Derived from <see cref="Repository"/>
    /// so the two can never drift apart.</summary>
    public static readonly string RepositoryForAngular = Repository
        .Replace(
            "const env = ((import.meta as unknown as { env?: Record<string, string | undefined> }).env) ?? {};",
            "const env = ((globalThis as unknown as { __WFM_ENV__?: Record<string, string | undefined> }).__WFM_ENV__) ?? {};")
        .Replace("VITE_USE_MOCK_DATA", "WFM_USE_MOCK_DATA")
        .Replace("VITE_API_BASE_URL", "WFM_API_BASE_URL")
        .Replace("(see .env.example)", "(see src/env.js)");

    public const string EnvExample =
        "# Generated frontend runs on in-memory mock data by default.\n" +
        "# Set to false to call the generated .NET Web API (../backend) instead.\n" +
        "VITE_USE_MOCK_DATA=true\n" +
        "VITE_API_BASE_URL=http://localhost:5000\n";

    public const string MockAuth =
        "// V1.0 mock auth — explicitly not production security. Real auth/role mapping ships in V3.0.\n" +
        "export function isAuthenticated(): boolean {\n" +
        "  return true;\n" +
        "}\n\n" +
        "export function currentUser(): { id: string; name: string } {\n" +
        "  return { id: 'mock-user', name: 'Mock User' };\n" +
        "}\n";

    /// <summary>Tokens come from the shared <see cref="ThemeProfile"/> (the same one Angular reads).</summary>
    public static string ThemeConfig(string theme, ThemeProfile? profile = null)
    {
        profile ??= ThemeProfile.Default;
        return
            "// The one file a different presentation template swaps — control mapping never depends on this.\n" +
            "// Tokens come from the shared ThemeProfile (see theme.profile.json); Angular reads the same profile.\n" +
            $"export const theme = {{\n" +
            $"  name: '{theme}',\n" +
            $"  colors: {{ primary: '{profile.Primary}', secondary: '{profile.Secondary}', background: '{profile.Background}', text: '{profile.Text}' }},\n" +
            $"  spacing: {{ xs: '{profile.SpacingXs}', sm: '{profile.SpacingSm}', md: '{profile.SpacingMd}', lg: '{profile.SpacingLg}' }},\n" +
            "};\n";
    }

    public static string IndexHtml(string pageName) =>
        "<!doctype html>\n" +
        "<html lang=\"en\">\n" +
        "  <head>\n" +
        "    <meta charset=\"UTF-8\" />\n" +
        $"    <title>{pageName}</title>\n" +
        "  </head>\n" +
        "  <body>\n" +
        "    <div id=\"root\"></div>\n" +
        "    <script type=\"module\" src=\"/src/main.tsx\"></script>\n" +
        "  </body>\n" +
        "</html>\n";

    /// <summary>Theme CSS shipped by @wf-controls/styles; imported only when the packages are vendored.</summary>
    private static string WfStylesImports(bool vendored) => vendored
        ? "import '@wf-controls/styles/css/bundles/modern-full.css';\nimport '@wf-controls/styles/css/adapters.css';\n"
        : string.Empty;

    public static string MainTsx(string pageName, bool includeBootstrap = false, bool vendored = false) =>
        "import { StrictMode } from 'react';\n" +
        "import { createRoot } from 'react-dom/client';\n" +
        (includeBootstrap ? "import 'bootstrap/dist/css/bootstrap.min.css';\n" : string.Empty) +
        WfStylesImports(vendored) +
        "import { ErrorBoundary } from './components/ErrorBoundary';\n" +
        $"import {pageName} from './components/{pageName}';\n\n" +
        "createRoot(document.getElementById('root')!).render(\n" +
        "  <StrictMode>\n" +
        "    <ErrorBoundary>\n" +
        $"      <{pageName} />\n" +
        "    </ErrorBoundary>\n" +
        "  </StrictMode>,\n" +
        ");\n";

    public static string MainTsxWithRouter(bool includeBootstrap = false, bool vendored = false) =>
        "import { StrictMode } from 'react';\n" +
        "import { createRoot } from 'react-dom/client';\n" +
        "import { BrowserRouter } from 'react-router-dom';\n" +
        (includeBootstrap ? "import 'bootstrap/dist/css/bootstrap.min.css';\n" : string.Empty) +
        WfStylesImports(vendored) +
        "import { ErrorBoundary } from './components/ErrorBoundary';\n" +
        "import App from './App';\n\n" +
        "createRoot(document.getElementById('root')!).render(\n" +
        "  <StrictMode>\n" +
        "    <ErrorBoundary>\n" +
        "      <BrowserRouter>\n" +
        "        <App />\n" +
        "      </BrowserRouter>\n" +
        "    </ErrorBoundary>\n" +
        "  </StrictMode>,\n" +
        ");\n";

    // CLAUDE.md's "everything must render" rule means a control this generator couldn't fully
    // translate (e.g. a `.ClientID` expression it degraded to inert text, see
    // InlineExpressions.TranslateExpression) must never take down the whole page if it turns out
    // there's still a residual crash the deterministic rules didn't anticipate. This boundary is
    // the last line of defense: a visible, labeled fallback instead of a blank white screen.
    public const string ErrorBoundaryTsx =
        "import { Component, type ErrorInfo, type ReactNode } from 'react';\n\n" +
        "interface Props {\n" +
        "  children: ReactNode;\n" +
        "}\n\n" +
        "interface State {\n" +
        "  error: Error | null;\n" +
        "}\n\n" +
        "// V1.0 generated safety net — this generator translates control markup deterministically,\n" +
        "// but some constructs (e.g. WebForms `.ClientID` jQuery selectors, see CLAUDE.md and\n" +
        "// versioned-scope.md) can't be fully carried over. If a component still throws while\n" +
        "// rendering, this shows a labeled fallback instead of a blank page.\n" +
        "export class ErrorBoundary extends Component<Props, State> {\n" +
        "  state: State = { error: null };\n\n" +
        "  static getDerivedStateFromError(error: Error): State {\n" +
        "    return { error };\n" +
        "  }\n\n" +
        "  componentDidCatch(error: Error, info: ErrorInfo) {\n" +
        "    console.error('Generated page crashed:', error, info.componentStack);\n" +
        "  }\n\n" +
        "  render() {\n" +
        "    if (this.state.error) {\n" +
        "      return (\n" +
        "        <div data-error-boundary=\"true\">\n" +
        "          <h1>This page failed to render</h1>\n" +
        "          <p>{this.state.error.message}</p>\n" +
        "        </div>\n" +
        "      );\n" +
        "    }\n" +
        "    return this.props.children;\n" +
        "  }\n" +
        "}\n";

    public const string ViteConfig =
        "import { defineConfig } from 'vite';\n" +
        "import react from '@vitejs/plugin-react';\n\n" +
        "export default defineConfig({\n" +
        "  plugins: [react()],\n" +
        "  server: {\n" +
        "    fs: {\n" +
        "      strict: false,\n" +
        "    },\n" +
        "  },\n" +
        "});\n";

    public const string TsConfig =
        "{\n" +
        "  \"compilerOptions\": {\n" +
        "    \"target\": \"ES2020\",\n" +
        "    \"useDefineForClassFields\": true,\n" +
        "    \"lib\": [\"ES2021\", \"DOM\", \"DOM.Iterable\"],\n" +
        "    \"module\": \"ESNext\",\n" +
        "    \"skipLibCheck\": true,\n" +
        "    \"moduleResolution\": \"bundler\",\n" +
        "    \"resolveJsonModule\": true,\n" +
        "    \"isolatedModules\": true,\n" +
        "    \"noEmit\": true,\n" +
        "    \"jsx\": \"react-jsx\",\n" +
        "    \"strict\": true\n" +
        "  },\n" +
        "  \"include\": [\"src\"]\n" +
        "}\n";

    public static string PackageJson(string pageName, bool includeRouter = false, bool includeBootstrap = false, IReadOnlyDictionary<string, string>? vendored = null)
    {
        var json = PackageJsonBase(pageName, includeRouter, includeBootstrap);
        if (vendored is null || vendored.Count == 0)
        {
            return json;
        }
        // All tarballs are direct file: deps so npm resolves @wf-controls/data (not on a registry) locally.
        var deps = string.Concat(vendored.Select(v => $"    \"@wf-controls/{v.Key}\": \"file:vendor/{v.Value}\",\n"));
        json = json.Replace("  \"dependencies\": {\n", "  \"dependencies\": {\n" + deps, StringComparison.Ordinal);
        // extras / lists are depended on by their adapters and (like data) are not on a registry.
        var extrasOverride = string.Concat(new[] { "extras", "lists" }.Where(vendored.ContainsKey)
            .Select(k => ",\n    \"@wf-controls/" + k + "\": \"$@wf-controls/" + k + "\""));
        return json.Replace("  \"devDependencies\": {",
            "  \"overrides\": {\n    \"@wf-controls/data\": \"$@wf-controls/data\",\n    \"@wf-controls/core\": \"$@wf-controls/core\"" + extrasOverride + "\n  },\n  \"devDependencies\": {",
            StringComparison.Ordinal);
    }

    private static string PackageJsonBase(string pageName, bool includeRouter, bool includeBootstrap) =>
        "{\n" +
        $"  \"name\": \"{NameCasing.ToKebabCase(pageName)}\",\n" +
        "  \"private\": true,\n" +
        "  \"version\": \"0.1.0\",\n" +
        "  \"type\": \"module\",\n" +
        "  \"scripts\": {\n" +
        "    \"dev\": \"vite\",\n" +
        "    \"build\": \"tsc && vite build\",\n" +
        "    \"preview\": \"vite preview\"\n" +
        "  },\n" +
        "  \"dependencies\": {\n" +
        "    \"react\": \"^18.3.1\",\n" +
        "    \"react-dom\": \"^18.3.1\"" +
        (includeRouter ? ",\n    \"react-router-dom\": \"^6.26.0\"" : string.Empty) +
        (includeBootstrap ? ",\n    \"bootstrap\": \"^5.3.3\"\n" : "\n") +
        "  },\n" +
        "  \"devDependencies\": {\n" +
        "    \"@types/react\": \"^18.3.1\",\n" +
        "    \"@types/react-dom\": \"^18.3.1\",\n" +
        "    \"@vitejs/plugin-react\": \"^4.3.1\",\n" +
        "    \"typescript\": \"^5.5.4\",\n" +
        "    \"vite\": \"^5.4.1\"\n" +
        "  }\n" +
        "}\n";

    public static string WfControlsEventsTs => """
export type MaybePromise<T> = T | Promise<T>;
export type EventHandler<TSender, TArgs> = (sender: TSender, args: TArgs) => MaybePromise<void>;

export class EventDispatcher<TSender, TArgs> {
  private readonly handlers = new Set<EventHandler<TSender, TArgs>>();

  subscribe(handler: EventHandler<TSender, TArgs>): () => void {
    this.handlers.add(handler);
    return () => this.handlers.delete(handler);
  }

  async emit(sender: TSender, args: TArgs): Promise<void> {
    for (const handler of [...this.handlers]) await handler(sender, args);
  }

  clear(): void { this.handlers.clear(); }
}

export interface CancelEventArgs { cancel: boolean; }
export interface DataBindingEventArgs { itemCount: number; }
export interface GridRowEventArgs<T> { rowIndex: number; dataItem: T; }
export interface GridCommandEventArgs<T> extends GridRowEventArgs<T> {
  commandName: string;
  commandArgument?: unknown;
}
export interface GridCancelableRowEventArgs<T> extends GridRowEventArgs<T>, CancelEventArgs {}
export interface GridPageEventArgs extends CancelEventArgs { oldPageIndex: number; newPageIndex: number; }
export interface GridSortEventArgs extends CancelEventArgs { sortExpression: string; direction: SortDirection; }
export interface GridUpdateEventArgs<T> extends GridCancelableRowEventArgs<T> { values: Partial<T>; }
export type RepeaterItemType = "Header" | "Item" | "AlternatingItem" | "Separator" | "Footer";
export interface RepeaterItemEventArgs<T> { itemIndex: number; itemType: RepeaterItemType; dataItem?: T; }
export interface RepeaterCommandEventArgs<T> extends RepeaterItemEventArgs<T> { commandName: string; commandArgument?: unknown; }
export interface RepeaterValueEventArgs<T> extends RepeaterItemEventArgs<T> { dataMember?: string; value?: T; }
export interface RepeaterCancelableItemEventArgs<T> extends RepeaterItemEventArgs<T>, CancelEventArgs {}
export interface RepeaterUpdateEventArgs<T> extends RepeaterCancelableItemEventArgs<T> { values: Partial<T>; }
export type SortDirection = "asc" | "desc";
""";

    public static string WfControlsGridViewTs => """
import { CancelEventArgs, DataBindingEventArgs, EventDispatcher, GridCancelableRowEventArgs, GridCommandEventArgs, GridPageEventArgs, GridRowEventArgs, GridSortEventArgs, GridUpdateEventArgs, SortDirection } from "./events";

export interface BoundColumn<T> {
  type: "bound";
  key: string;
  dataField: keyof T | (string & {});
  headerText: string;
  sortable?: boolean;
  visible?: boolean;
  format?: (value: unknown, row: T) => string;
}
export interface TemplateColumn { type: "template"; key: string; headerText: string; visible?: boolean; }
export type GridColumn<T> = BoundColumn<T> | TemplateColumn;
export interface GridViewOptions<T> {
  id: string;
  dataKeyField: keyof T | (string & {});
  columns: GridColumn<T>[];
  allowPaging?: boolean;
  allowSorting?: boolean;
  pageSize?: number;
  pageIndex?: number;
  selectedIndex?: number;
  editIndex?: number;
  emptyDataText?: string;
  showHeader?: boolean;
  showFooter?: boolean;
  cssClass?: string;
  tableCssClass?: string;
  rowCssClass?: string;
  alternatingRowCssClass?: string;
  selectedRowCssClass?: string;
  editRowCssClass?: string;
  headerCssClass?: string;
  footerCssClass?: string;
  pagerCssClass?: string;
}

export class GridViewController<T extends object> {
  private source: T[] = [];
  private sortState?: { field: keyof T | (string & {}); direction: SortDirection };
  readonly dataBinding = new EventDispatcher<this, DataBindingEventArgs>();
  readonly dataBound = new EventDispatcher<this, DataBindingEventArgs>();
  readonly rowCreated = new EventDispatcher<this, GridRowEventArgs<T>>();
  readonly rowDataBound = new EventDispatcher<this, GridRowEventArgs<T>>();
  readonly rowCommand = new EventDispatcher<this, GridCommandEventArgs<T>>();
  readonly rowEditing = new EventDispatcher<this, GridCancelableRowEventArgs<T>>();
  readonly rowUpdating = new EventDispatcher<this, GridUpdateEventArgs<T>>();
  readonly rowUpdated = new EventDispatcher<this, GridRowEventArgs<T>>();
  readonly rowCancelingEdit = new EventDispatcher<this, GridCancelableRowEventArgs<T>>();
  readonly rowDeleting = new EventDispatcher<this, GridCancelableRowEventArgs<T>>();
  readonly rowDeleted = new EventDispatcher<this, GridRowEventArgs<T>>();
  readonly selectedIndexChanging = new EventDispatcher<this, GridCancelableRowEventArgs<T>>();
  readonly selectedIndexChanged = new EventDispatcher<this, GridRowEventArgs<T>>();
  readonly pageIndexChanging = new EventDispatcher<this, GridPageEventArgs>();
  readonly pageIndexChanged = new EventDispatcher<this, GridPageEventArgs>();
  readonly sorting = new EventDispatcher<this, GridSortEventArgs>();
  readonly sorted = new EventDispatcher<this, GridSortEventArgs>();
  readonly stateChanged = new EventDispatcher<this, { reason: string }>();

  readonly options: Required<Pick<GridViewOptions<T>, "allowPaging" | "allowSorting" | "pageSize" | "pageIndex" | "selectedIndex" | "editIndex" | "emptyDataText" | "showHeader" | "showFooter">> & GridViewOptions<T>;

  constructor(options: GridViewOptions<T>) {
    this.options = { allowPaging: false, allowSorting: false, pageSize: 10, pageIndex: 0, selectedIndex: -1, editIndex: -1, emptyDataText: "No records found.", showHeader: true, showFooter: false, ...options };
  }

  get dataSource(): readonly T[] { return this.source; }
  get totalRecords(): number { return this.source.length; }
  get pageCount(): number { return this.source.length === 0 ? 0 : this.options.allowPaging ? Math.ceil(this.source.length / this.options.pageSize) : 1; }
  get visibleRows(): readonly T[] {
    if (!this.options.allowPaging) return this.source;
    const start = this.options.pageIndex * this.options.pageSize;
    return this.source.slice(start, start + this.options.pageSize);
  }
  get currentSort(): Readonly<{ field: keyof T | (string & {}); direction: SortDirection }> | undefined { return this.sortState; }

  getRowClientId(rowIndexOrItem: number | T): string {
    const index = typeof rowIndexOrItem === "number" ? rowIndexOrItem : this.resolveRowIndex(rowIndexOrItem);
    const controlName = this.options.id || "grid";
    return `${controlName}_${index >= 0 ? index : 0}`;
  }

  async dataBind(data?: readonly T[] | T): Promise<void> {
    const list: readonly T[] = Array.isArray(data)
      ? data
      : (data !== undefined && data !== null && typeof data === "object")
      ? [data as T]
      : this.source ?? [];
    await this.dataBinding.emit(this, { itemCount: list.length });
    this.source = [...list];
    this.clampPageIndex();
    for (let i = 0; i < this.source.length; i++) {
      const dataItem = this.requireRow(i);
      if (dataItem && typeof dataItem === "object") {
        const rowId = this.getRowClientId(i);
        try {
          if (!("_rowId" in (dataItem as any))) {
            Object.defineProperty(dataItem, "_rowId", {
              value: rowId,
              writable: true,
              configurable: true,
              enumerable: false,
            });
          }
        } catch {
          (dataItem as any)._rowId = rowId;
        }
      }
      const args = { rowIndex: i, dataItem };
      await this.rowCreated.emit(this, args);
      await this.rowDataBound.emit(this, args);
    }
    await this.dataBound.emit(this, { itemCount: this.source.length });
    await this.notify("dataBind");
  }

  setDataSource(data?: readonly T[] | T): void {
    void this.dataBind(data);
  }

  getDataKey(row: T, index?: number): unknown {
    const keyField = this.options.dataKeyField;
    if (keyField && (row as any)[keyField] !== undefined && (row as any)[keyField] !== null && (row as any)[keyField] !== "") {
      return (row as any)[keyField];
    }
    const r = row as any;
    if (r.id !== undefined && r.id !== null && r.id !== "") return r.id;
    if (r.ID !== undefined && r.ID !== null && r.ID !== "") return r.ID;
    if (r.iD !== undefined && r.iD !== null && r.iD !== "") return r.iD;
    if (r.Id !== undefined && r.Id !== null && r.Id !== "") return r.Id;
    if (keyField && typeof keyField === "string") {
      const lowerKey = keyField.toLowerCase();
      const matchedProp = Object.keys(r).find((k) => k.toLowerCase() === lowerKey);
      if (matchedProp && r[matchedProp] !== undefined && r[matchedProp] !== null && r[matchedProp] !== "") {
        return r[matchedProp];
      }
    }
    const anyIdProp = Object.keys(r).find((k) => k.toLowerCase().endsWith("id"));
    if (anyIdProp && r[anyIdProp] !== undefined && r[anyIdProp] !== null && r[anyIdProp] !== "") {
      return r[anyIdProp];
    }
    if (r._rowId !== undefined && r._rowId !== null && r._rowId !== "") {
      return r._rowId;
    }
    return index !== undefined ? this.getRowClientId(index) : undefined;
  }
  getAbsoluteRowIndex(visibleIndex: number): number { return this.options.allowPaging ? this.options.pageIndex * this.options.pageSize + visibleIndex : visibleIndex; }

  async executeCommand(rowIndex: number, commandName: string, commandArgument?: unknown): Promise<void> {
    const dataItem = this.requireRow(rowIndex);
    await this.rowCommand.emit(this, { rowIndex, dataItem, commandName, ...(commandArgument === undefined ? {} : { commandArgument }) });
    switch (commandName.toLowerCase()) {
      case "edit": await this.beginEdit(rowIndex); break;
      case "delete": await this.deleteRow(rowIndex); break;
      case "select": await this.selectRow(rowIndex); break;
      case "cancel": await this.cancelEdit(); break;
    }
  }

  private resolveRowIndex(rowOrIndex: number | T): number {
    if (typeof rowOrIndex === "number") return rowOrIndex;
    const directIdx = this.source.indexOf(rowOrIndex);
    if (directIdx >= 0) return directIdx;
    const targetKey = this.getDataKey(rowOrIndex);
    if (targetKey !== undefined && targetKey !== null && targetKey !== "") {
      const matchIdx = this.source.findIndex((r, idx) => this.getDataKey(r, idx) === targetKey);
      if (matchIdx >= 0) return matchIdx;
    }
    if (rowOrIndex && typeof rowOrIndex === "object" && "_rowId" in (rowOrIndex as any)) {
      const matchId = (rowOrIndex as any)._rowId;
      const matchIdx = this.source.findIndex((r) => (r as any)._rowId === matchId);
      if (matchIdx >= 0) return matchIdx;
    }
    return -1;
  }

  async beginEdit(rowOrIndex: number | T): Promise<boolean> {
    const rowIndex = this.resolveRowIndex(rowOrIndex);
    if (rowIndex < 0 || rowIndex >= this.source.length) return false;
    const args = { rowIndex, dataItem: this.requireRow(rowIndex), cancel: false };
    await this.rowEditing.emit(this, args);
    if (args.cancel) return false;
    this.options.editIndex = rowIndex;
    await this.notify("beginEdit");
    return true;
  }

  async updateRow(rowOrIndex: number | T, values: Partial<T>): Promise<boolean> {
    const rowIndex = this.resolveRowIndex(rowOrIndex);
    if (rowIndex < 0 || rowIndex >= this.source.length) return false;
    const args = { rowIndex, dataItem: this.requireRow(rowIndex), values, cancel: false };
    await this.rowUpdating.emit(this, args);
    if (args.cancel) return false;
    Object.assign(args.dataItem, values);
    this.options.editIndex = -1;
    await this.rowUpdated.emit(this, { rowIndex, dataItem: args.dataItem });
    await this.notify("updateRow");
    return true;
  }

  async cancelEdit(): Promise<boolean> {
    const rowIndex = this.options.editIndex;
    if (rowIndex < 0 || rowIndex >= this.source.length) {
      this.options.editIndex = -1;
      await this.notify("cancelEdit");
      return false;
    }
    const args = { rowIndex, dataItem: this.requireRow(rowIndex), cancel: false };
    await this.rowCancelingEdit.emit(this, args);
    if (args.cancel) return false;
    this.options.editIndex = -1;
    await this.notify("cancelEdit");
    return true;
  }

  async deleteRow(rowOrIndex: number | T): Promise<boolean> {
    const rowIndex = this.resolveRowIndex(rowOrIndex);
    if (rowIndex < 0 || rowIndex >= this.source.length) return false;
    const dataItem = this.requireRow(rowIndex);
    const args = { rowIndex, dataItem, cancel: false };
    await this.rowDeleting.emit(this, args);
    if (args.cancel) return false;
    this.source.splice(rowIndex, 1);
    this.clampPageIndex();
    await this.rowDeleted.emit(this, { rowIndex, dataItem });
    await this.notify("deleteRow");
    return true;
  }

  async selectRow(rowOrIndex: number | T): Promise<boolean> {
    const rowIndex = this.resolveRowIndex(rowOrIndex);
    if (rowIndex < 0 || rowIndex >= this.source.length) return false;
    const dataItem = this.requireRow(rowIndex);
    const args = { rowIndex, dataItem, cancel: false };
    await this.selectedIndexChanging.emit(this, args);
    if (args.cancel) return false;
    this.options.selectedIndex = rowIndex;
    await this.selectedIndexChanged.emit(this, { rowIndex, dataItem });
    await this.notify("selectRow");
    return true;
  }

  async changePage(newPageIndex: number): Promise<boolean> {
    const maximum = Math.max(0, this.pageCount - 1);
    const safeIndex = Math.min(Math.max(0, newPageIndex), maximum);
    const args = { oldPageIndex: this.options.pageIndex, newPageIndex: safeIndex, cancel: false };
    await this.pageIndexChanging.emit(this, args);
    if (args.cancel) return false;
    this.options.pageIndex = safeIndex;
    await this.pageIndexChanged.emit(this, args);
    await this.notify("changePage");
    return true;
  }

  async sort(field: keyof T | (string & {}), direction?: SortDirection): Promise<boolean> {
    if (!this.options.allowSorting) return false;
    const nextDirection = direction ?? (this.sortState?.field === field && this.sortState.direction === "asc" ? "desc" : "asc");
    const args = { sortExpression: String(field), direction: nextDirection, cancel: false };
    await this.sorting.emit(this, args);
    if (args.cancel) return false;
    this.source.sort((a, b) => compare((a as any)[field], (b as any)[field]) * (nextDirection === "asc" ? 1 : -1));
    this.sortState = { field, direction: nextDirection };
    await this.sorted.emit(this, args);
    await this.notify("sort");
    return true;
  }

  private requireRow(index: number): T {
    const row = this.source[index];
    if (!row) throw new RangeError(`Grid row ${index} does not exist.`);
    return row;
  }
  private clampPageIndex(): void { this.options.pageIndex = Math.min(this.options.pageIndex, Math.max(0, this.pageCount - 1)); }
  private async notify(reason: string): Promise<void> { await this.stateChanged.emit(this, { reason }); }
}

function compare(a: unknown, b: unknown): number {
  if (Object.is(a, b)) return 0;
  if (a == null) return 1;
  if (b == null) return -1;
  if (typeof a === "number" && typeof b === "number") return a - b;
  if (a instanceof Date && b instanceof Date) return a.getTime() - b.getTime();
  return String(a).localeCompare(String(b), undefined, { numeric: true, sensitivity: "base" });
}
""";

    public static string WfControlsRepeaterTs => """
import { DataBindingEventArgs, EventDispatcher, RepeaterCommandEventArgs, RepeaterItemEventArgs, RepeaterValueEventArgs, RepeaterCancelableItemEventArgs, RepeaterUpdateEventArgs } from "./events";

export interface RepeaterOptions<T> {
  id: string;
  dataKeyField?: keyof T | (string & {});
  cssClass?: string;
  itemCssClass?: string;
  alternatingItemCssClass?: string;
  dataMember?: string;
  itemHeaderVisible?: boolean;
  virtualMode?: boolean;
  allowUserToAddItems?: boolean;
  allowUserToDeleteItems?: boolean;
  emptyText?: string;
}

export class RepeaterController<T extends object> {
  private source: T[] = [];
  private currentIndex = -1;
  private resetDepth = 0;
  private editIndex = -1;
  readonly dataBinding = new EventDispatcher<this, DataBindingEventArgs>();
  readonly dataBound = new EventDispatcher<this, DataBindingEventArgs>();
  readonly itemCreated = new EventDispatcher<this, RepeaterItemEventArgs<T>>();
  readonly itemDataBound = new EventDispatcher<this, RepeaterItemEventArgs<T>>();
  readonly itemCommand = new EventDispatcher<this, RepeaterCommandEventArgs<T>>();
  readonly currentItemIndexChanged = new EventDispatcher<this, RepeaterItemEventArgs<T>>();
  readonly itemEditing = new EventDispatcher<this, RepeaterCancelableItemEventArgs<T>>();
  readonly itemUpdating = new EventDispatcher<this, RepeaterUpdateEventArgs<T>>();
  readonly itemUpdated = new EventDispatcher<this, RepeaterItemEventArgs<T>>();
  readonly itemCancelingEdit = new EventDispatcher<this, RepeaterCancelableItemEventArgs<T>>();
  readonly onDrawItem = new EventDispatcher<this, RepeaterItemEventArgs<T>>();
  readonly onItemCloned = new EventDispatcher<this, RepeaterItemEventArgs<T>>();
  readonly onItemValueNeeded = new EventDispatcher<this, RepeaterValueEventArgs<T>>();
  readonly onItemValuePushed = new EventDispatcher<this, RepeaterValueEventArgs<T>>();
  readonly stateChanged = new EventDispatcher<this, { reason: string }>();

  constructor(readonly options: RepeaterOptions<T>) {}
  get items(): readonly T[] { return this.source; }
  get currentItemIndex(): number { return this.currentIndex; }
  get editItemIndex(): number { return this.editIndex; }
  get itemCount(): number { return this.source.length; }
  get isResetting(): boolean { return this.resetDepth > 0; }
  getItemClientId(indexOrItem: number | T): string {
    const index = typeof indexOrItem === "number" ? indexOrItem : this.source.indexOf(indexOrItem);
    const controlName = this.options.id || "repeater";
    return `${controlName}_${index >= 0 ? index : 0}`;
  }

  getDataKey(item: T, index: number): unknown {
    const keyField = this.options.dataKeyField;
    if (keyField && (item as any)[keyField] !== undefined && (item as any)[keyField] !== null && (item as any)[keyField] !== "") {
      return (item as any)[keyField];
    }
    const r = item as any;
    if (r.id !== undefined && r.id !== null && r.id !== "") return r.id;
    if (r.ID !== undefined && r.ID !== null && r.ID !== "") return r.ID;
    if (r.iD !== undefined && r.iD !== null && r.iD !== "") return r.iD;
    if (r.Id !== undefined && r.Id !== null && r.Id !== "") return r.Id;
    if (r._rowId !== undefined && r._rowId !== null && r._rowId !== "") return r._rowId;
    return this.getItemClientId(index);
  }

  async dataBind(data?: readonly T[] | T): Promise<void> {
    const list: readonly T[] = Array.isArray(data)
      ? data
      : (data !== undefined && data !== null && typeof data === "object")
      ? [data as T]
      : this.source ?? [];
    await this.dataBinding.emit(this, { itemCount: list.length });
    this.source = [...list];
    await this.itemCreated.emit(this, { itemIndex: -1, itemType: "Header" });
    for (let i = 0; i < this.source.length; i++) {
      let dataItem = this.source[i];
      if (!dataItem) continue;
      if (typeof dataItem === "object") {
        const rowId = this.getItemClientId(i);
        try {
          if (!("_rowId" in (dataItem as any))) {
            Object.defineProperty(dataItem, "_rowId", {
              value: rowId,
              writable: true,
              configurable: true,
              enumerable: false,
            });
          }
        } catch {
          (dataItem as any)._rowId = rowId;
        }
      }
      if (this.options.virtualMode) {
        const valueArgs = { itemIndex: i, itemType: i % 2 === 0 ? "Item" as const : "AlternatingItem" as const, dataItem, ...(this.options.dataMember === undefined ? {} : { dataMember: this.options.dataMember }), value: dataItem };
        await this.onItemValueNeeded.emit(this, valueArgs);
        dataItem = valueArgs.value ?? dataItem;
      }
      const itemType = i % 2 === 0 ? "Item" as const : "AlternatingItem" as const;
      const args = { itemIndex: i, itemType, dataItem };
      await this.itemCreated.emit(this, args);
      await this.itemDataBound.emit(this, args);
      await this.onItemCloned.emit(this, args);
      await this.onDrawItem.emit(this, args);
      if (i < this.source.length - 1) await this.itemCreated.emit(this, { itemIndex: i, itemType: "Separator" });
    }
    await this.itemCreated.emit(this, { itemIndex: this.source.length, itemType: "Footer" });
    await this.dataBound.emit(this, { itemCount: this.source.length });
    if (this.currentIndex >= this.source.length) this.currentIndex = -1;
    await this.stateChanged.emit(this, { reason: "dataBind" });
  }

  setItems(data?: readonly T[] | T): void {
    void this.dataBind(data);
  }

  async setCurrentItemIndex(index: number): Promise<void> {
    if (index < -1 || index >= this.source.length) throw new RangeError(`Repeater item ${index} does not exist.`);
    this.currentIndex = index;
    await this.currentItemIndexChanged.emit(this, {
      itemIndex: index,
      itemType: index < 0 ? "Item" : index % 2 === 0 ? "Item" : "AlternatingItem",
      ...(index < 0 ? {} : { dataItem: this.source[index] })
    });
    await this.stateChanged.emit(this, { reason: "setCurrentItemIndex" });
  }

  async beginResetItemTemplate(): Promise<void> { this.resetDepth++; await this.stateChanged.emit(this, { reason: "beginResetItemTemplate" }); }
  async endResetItemTemplate(): Promise<void> { if (this.resetDepth > 0) this.resetDepth--; await this.stateChanged.emit(this, { reason: "endResetItemTemplate" }); }

  async addItem(item: T): Promise<void> {
    this.source.push(item);
    await this.onItemValuePushed.emit(this, { itemIndex: this.source.length - 1, itemType: "Item", dataItem: item, ...(this.options.dataMember === undefined ? {} : { dataMember: this.options.dataMember }), value: item });
    await this.stateChanged.emit(this, { reason: "addItem" });
  }

  async deleteItem(index: number): Promise<void> {
    const item = this.source[index];
    if (!item) throw new RangeError(`Repeater item ${index} does not exist.`);
    this.source.splice(index, 1);
    if (this.currentIndex === index) this.currentIndex = -1;
    else if (this.currentIndex > index) this.currentIndex--;
    await this.stateChanged.emit(this, { reason: "deleteItem" });
  }

  async beginEdit(index: number): Promise<boolean> {
    const dataItem = this.source[index];
    if (!dataItem) throw new RangeError(`Repeater item ${index} does not exist.`);
    const args = { itemIndex: index, itemType: index % 2 === 0 ? "Item" as const : "AlternatingItem" as const, dataItem, cancel: false };
    await this.itemEditing.emit(this, args);
    if (args.cancel) return false;
    this.editIndex = index;
    await this.stateChanged.emit(this, { reason: "beginEdit" });
    return true;
  }

  async updateItem(index: number, values: Partial<T>): Promise<boolean> {
    const dataItem = this.source[index];
    if (!dataItem) throw new RangeError(`Repeater item ${index} does not exist.`);
    const args = { itemIndex: index, itemType: index % 2 === 0 ? "Item" as const : "AlternatingItem" as const, dataItem, values, cancel: false };
    await this.itemUpdating.emit(this, args);
    if (args.cancel) return false;
    Object.assign(dataItem, values);
    this.editIndex = -1;
    await this.itemUpdated.emit(this, { itemIndex: index, itemType: args.itemType, dataItem });
    await this.stateChanged.emit(this, { reason: "updateItem" });
    return true;
  }

  async cancelEdit(): Promise<boolean> {
    if (this.editIndex < 0) return false;
    const index = this.editIndex;
    const dataItem = this.source[index];
    if (!dataItem) { this.editIndex = -1; return false; }
    const args = { itemIndex: index, itemType: index % 2 === 0 ? "Item" as const : "AlternatingItem" as const, dataItem, cancel: false };
    await this.itemCancelingEdit.emit(this, args);
    if (args.cancel) return false;
    this.editIndex = -1;
    await this.stateChanged.emit(this, { reason: "cancelEdit" });
    return true;
  }

  async executeCommand(itemIndex: number, commandName: string, commandArgument?: unknown): Promise<void> {
    const dataItem = this.source[itemIndex];
    if (!dataItem) throw new RangeError(`Repeater item ${itemIndex} does not exist.`);
    await this.itemCommand.emit(this, {
      itemIndex,
      itemType: itemIndex % 2 === 0 ? "Item" : "AlternatingItem",
      dataItem,
      commandName,
      ...(commandArgument === undefined ? {} : { commandArgument })
    });
    switch (commandName.toLowerCase()) {
      case "select": await this.setCurrentItemIndex(itemIndex); break;
      case "edit": await this.beginEdit(itemIndex); break;
      case "cancel": await this.cancelEdit(); break;
    }
  }
}
""";

    public static string WfControlsReactGridViewTsx => """
import { useEffect, useReducer, useState, type ReactNode, type CSSProperties } from "react";
import { GridColumn, GridViewController } from "./grid-view";

export interface WebFormsGridViewProps<T extends object> {
  controller: GridViewController<T>;
  className?: string;
  style?: CSSProperties;
  template?: (key: string, row: T, index: number) => ReactNode;
  editCellTemplate?: (
    key: string,
    row: T,
    index: number,
    editValues: Partial<T>,
    setEditValue: (field: string, val: unknown) => void,
    save: () => Promise<boolean>,
    cancel: () => Promise<boolean>
  ) => ReactNode;
  editTemplate?: (row: T, index: number, save: (values: Partial<T>) => Promise<boolean>, cancel: () => Promise<boolean>) => ReactNode;
}

export function WebFormsGridView<T extends object>({
  controller,
  className,
  style,
  template,
  editCellTemplate,
  editTemplate
}: WebFormsGridViewProps<T>) {
  const [, refresh] = useReducer((value: number) => value + 1, 0);
  useEffect(() => controller.stateChanged.subscribe(() => refresh()), [controller]);

  const [editRowValues, setEditRowValues] = useState<{ rowIndex: number; values: Record<string, unknown> } | null>(null);

  const columns = controller.options.columns.filter((column) => column.visible !== false);
  const tableClass = className ?? controller.options.tableCssClass ?? controller.options.cssClass;

  const currentEditIndex = controller.options.editIndex;
  const currentEditValues = (editRowValues && editRowValues.rowIndex === currentEditIndex)
    ? editRowValues.values
    : {};

  const setEditValue = (field: string, val: unknown) => {
    setEditRowValues((prev) => {
      const base = (prev && prev.rowIndex === currentEditIndex) ? prev.values : {};
      return {
        rowIndex: currentEditIndex,
        values: { ...base, [field]: val }
      };
    });
  };

  const saveEdit = (rowIndex: number) => controller.updateRow(rowIndex, currentEditValues as Partial<T>);
  const cancelEdit = () => {
    setEditRowValues(null);
    return controller.cancelEdit();
  };

  const renderCell = (column: GridColumn<T>, row: T, visibleIndex: number) => {
    if (column.type === "template") return template?.(column.key, row, controller.getAbsoluteRowIndex(visibleIndex));
    const value = (row as any)[column.dataField];
    return column.format ? column.format(value, row) : String(value ?? "");
  };

  const renderEditCell = (column: GridColumn<T>, row: T, rowIndex: number, visibleIndex: number) => {
    if (editCellTemplate) {
      const customNode = editCellTemplate(
        column.key,
        row,
        rowIndex,
        currentEditValues as Partial<T>,
        setEditValue,
        () => saveEdit(rowIndex),
        cancelEdit
      );
      if (customNode !== undefined && customNode !== null) {
        return customNode;
      }
    }

    if (column.type === "bound") {
      const fieldKey = column.dataField as string;
      const currentVal = currentEditValues[fieldKey] !== undefined
        ? currentEditValues[fieldKey]
        : ((row as any)[column.dataField] ?? "");
      return (
        <input
          type="text"
          className="form-control form-control-sm"
          value={String(currentVal ?? "")}
          onChange={(e) => setEditValue(fieldKey, e.target.value)}
        />
      );
    }

    return renderCell(column, row, visibleIndex);
  };

  return (
    <div className={controller.options.cssClass}>
      <table className={tableClass} style={style}>
        {controller.options.showHeader && (
          <thead className={controller.options.headerCssClass}>
            <tr className={controller.options.headerCssClass}>
              {columns.map((column, colIdx) => (
                <th key={`${column.key}-${colIdx}`}>
                  {column.type === "bound" && column.sortable && controller.options.allowSorting
                    ? <button type="button" onClick={() => void controller.sort(column.dataField)}>{column.headerText}</button>
                    : column.headerText}
                </th>
              ))}
            </tr>
          </thead>
        )}
        <tbody>
          {controller.visibleRows.length === 0 ? (
            <tr><td colSpan={columns.length}>{controller.options.emptyDataText}</td></tr>
          ) : (() => {
            const seenKeys = new Set<string>();
            return controller.visibleRows.map((row, visibleIndex) => {
              const rowIndex = controller.getAbsoluteRowIndex(visibleIndex);
              const isEditing = currentEditIndex === rowIndex;

              const controlName = controller.options.id || "grid";
              const internalRowId = controller.getRowClientId(rowIndex);
              const rawKey = controller.getDataKey(row, rowIndex);
              let rowKey = (rawKey !== undefined && rawKey !== null && rawKey !== "" && rawKey !== "undefined")
                ? String(rawKey)
                : internalRowId;
              if (!rowKey.startsWith(controlName)) {
                rowKey = `${controlName}_${rowKey}`;
              }
              if (seenKeys.has(rowKey)) {
                rowKey = `${rowKey}_${rowIndex}`;
              }
              seenKeys.add(rowKey);

              if (isEditing && editTemplate) {
                return (
                  <tr
                    id={internalRowId}
                    data-row-id={internalRowId}
                    key={rowKey}
                    className={controller.options.editRowCssClass}
                  >
                    <td colSpan={columns.length}>
                      {editTemplate(row, rowIndex, (values) => controller.updateRow(rowIndex, values), cancelEdit)}
                    </td>
                  </tr>
                );
              }

              const rowClass = isEditing
                ? controller.options.editRowCssClass
                : rowIndex === controller.options.selectedIndex
                ? controller.options.selectedRowCssClass
                : (visibleIndex % 2 === 1 && controller.options.alternatingRowCssClass)
                ? controller.options.alternatingRowCssClass
                : controller.options.rowCssClass;

              return (
                <tr
                  id={internalRowId}
                  data-row-id={internalRowId}
                  key={rowKey}
                  className={rowClass || undefined}
                >
                  {columns.map((column, colIdx) => (
                    <td key={`${column.key}-${colIdx}`}>
                      {isEditing
                        ? renderEditCell(column, row, rowIndex, visibleIndex)
                        : renderCell(column, row, visibleIndex)}
                    </td>
                  ))}
                </tr>
              );
            });
          })()}
        </tbody>
        {controller.options.showFooter && (
          <tfoot className={controller.options.footerCssClass}>
            <tr className={controller.options.footerCssClass}>
              {columns.map((column, colIdx) => <td key={`${column.key}-${colIdx}`} />)}
            </tr>
          </tfoot>
        )}
      </table>
      {controller.options.allowPaging && controller.pageCount > 1 && (
        <div
          className={controller.options.pagerCssClass ?? "pagination"}
          style={{ display: "flex", gap: "0.5rem", marginTop: "0.5rem", alignItems: "center" }}
        >
          <button
            type="button"
            disabled={controller.options.pageIndex === 0}
            onClick={() => void controller.changePage(controller.options.pageIndex - 1)}
          >
            Previous
          </button>
          <span>Page {controller.options.pageIndex + 1} of {controller.pageCount}</span>
          <button
            type="button"
            disabled={controller.options.pageIndex >= controller.pageCount - 1}
            onClick={() => void controller.changePage(controller.options.pageIndex + 1)}
          >
            Next
          </button>
        </div>
      )}
    </div>
  );
}
""";

    public static string WfControlsReactRepeaterTsx => """
import React, { useEffect, useReducer, Fragment, type ReactNode } from "react";
import { RepeaterController } from "./repeater";

export interface WebFormsRepeaterProps<T extends object> {
  controller: RepeaterController<T>;
  className?: string;
  as?: "div" | "table" | "tbody" | "fragment";
  createItem?: () => T | Promise<T>;
  editItemTemplate?: (item: T, index: number, save: (values: Partial<T>) => Promise<boolean>, cancel: () => Promise<boolean>) => ReactNode;
  headerTemplate?: () => ReactNode;
  itemTemplate: (item: T, index: number, command: (name: string, argument?: unknown) => Promise<void>) => ReactNode;
  alternatingItemTemplate?: (item: T, index: number, command: (name: string, argument?: unknown) => Promise<void>) => ReactNode;
  separatorTemplate?: () => ReactNode;
  footerTemplate?: () => ReactNode;
  emptyTemplate?: () => ReactNode;
}

export function WebFormsRepeater<T extends object>({
  controller,
  className,
  as,
  createItem,
  editItemTemplate,
  headerTemplate,
  itemTemplate,
  alternatingItemTemplate,
  separatorTemplate,
  footerTemplate,
  emptyTemplate
}: WebFormsRepeaterProps<T>) {
  const [, refresh] = useReducer((value: number) => value + 1, 0);
  useEffect(() => controller.stateChanged.subscribe(() => refresh()), [controller]);

  const addItem = async () => {
    if (createItem) await controller.addItem(await createItem());
  };

  if (controller.isResetting) return null;
  if (!controller.items.length) {
    if (emptyTemplate) return <>{emptyTemplate()}</>;
    if (as === "tbody" || as === "fragment") {
      return (
        <tr>
          <td colSpan={100} className="text-muted text-center py-2">
            {controller.options.emptyText ?? "No records found."}
          </td>
        </tr>
      );
    }
    return <p>{controller.options.emptyText ?? "No records found."}</p>;
  }

  const renderTemplate = (item: T, index: number) => {
    if (controller.editItemIndex === index && editItemTemplate) {
      return editItemTemplate(item, index, (values) => controller.updateItem(index, values), () => controller.cancelEdit());
    }
    if (index % 2 === 1 && alternatingItemTemplate) {
      return alternatingItemTemplate(item, index, (name, argument) => controller.executeCommand(index, name, argument));
    }
    return itemTemplate(item, index, (name, argument) => controller.executeCommand(index, name, argument));
  };

  const isTableContext = as === "tbody" || as === "fragment";

  const renderedItems = (() => {
    const seenKeys = new Set<string>();
    return controller.items.map((item, index) => {
      const controlName = controller.options.id || "repeater";
      const internalItemId = controller.getItemClientId(index);
      const rawKey = controller.getDataKey(item, index);
      let itemKey = (rawKey !== undefined && rawKey !== null && rawKey !== "" && rawKey !== "undefined")
        ? String(rawKey)
        : internalItemId;
      if (!itemKey.startsWith(controlName)) {
        itemKey = `${controlName}_${itemKey}`;
      }
      if (seenKeys.has(itemKey)) {
        itemKey = `${itemKey}_${index}`;
      }
      seenKeys.add(itemKey);

      const itemContent = renderTemplate(item, index);

      if (isTableContext) {
        if (React.isValidElement(itemContent)) {
          return React.cloneElement(itemContent as React.ReactElement<any>, {
            key: itemKey,
            id: (itemContent.props as any).id || internalItemId,
            "data-row-id": internalItemId,
          });
        }
        return <Fragment key={itemKey}>{itemContent}</Fragment>;
      }

      return (
        <div
          id={internalItemId}
          data-row-id={internalItemId}
          key={itemKey}
          className={`${index % 2 ? controller.options.alternatingItemCssClass ?? "" : controller.options.itemCssClass ?? ""}${controller.currentItemIndex === index ? " active" : ""}`}
          onClick={() => void controller.setCurrentItemIndex(index)}
        >
          {controller.options.itemHeaderVisible !== false && (
            <header>
              <span>Item {index + 1}</span>
              {controller.options.allowUserToDeleteItems && (
                <button type="button" onClick={(event) => { event.stopPropagation(); void controller.deleteItem(index); }}>
                  Delete
                </button>
              )}
            </header>
          )}
          {itemContent}
          {index < controller.items.length - 1 && separatorTemplate?.()}
        </div>
      );
    });
  })();

  if (as === "tbody") {
    return (
      <tbody className={className ?? controller.options.cssClass}>
        {headerTemplate?.()}
        {renderedItems}
        {footerTemplate?.()}
      </tbody>
    );
  }

  if (as === "fragment") {
    return (
      <>
        {headerTemplate?.()}
        {renderedItems}
        {footerTemplate?.()}
      </>
    );
  }

  return (
    <div className={className ?? controller.options.cssClass}>
      {controller.options.allowUserToAddItems && <button type="button" onClick={() => void addItem()}>Add item</button>}
      {headerTemplate?.()}
      {renderedItems}
      {footerTemplate?.()}
    </div>
  );
}
""";

    public static string WfControlsValidationTs => """
import { EventDispatcher } from "./events";

export type ValidatorDisplay = "Static" | "Dynamic" | "None";

export interface ValidationEventArgs {
  validator: BaseValidatorController;
  isValid: boolean;
  value: unknown;
}

export interface BaseValidatorOptions {
  id: string;
  controlToValidate: string;
  errorMessage?: string | undefined;
  text?: string | undefined;
  validationGroup?: string | undefined;
  enabled?: boolean | undefined;
  display?: ValidatorDisplay | undefined;
  setFocusOnError?: boolean | undefined;
}

export abstract class BaseValidatorController {
  readonly id: string;
  controlToValidate: string;
  errorMessage: string;
  text: string;
  validationGroup: string;
  enabled: boolean;
  display: ValidatorDisplay;
  setFocusOnError: boolean;
  isValid: boolean;

  readonly validating = new EventDispatcher<this, { validator: BaseValidatorController }>();
  readonly validated = new EventDispatcher<this, ValidationEventArgs>();

  constructor(options: BaseValidatorOptions) {
    this.id = options.id;
    this.controlToValidate = options.controlToValidate;
    this.errorMessage = options.errorMessage ?? "Input is invalid.";
    this.text = options.text ?? this.errorMessage;
    this.validationGroup = options.validationGroup ?? "";
    this.enabled = options.enabled ?? true;
    this.display = options.display ?? "Static";
    this.setFocusOnError = options.setFocusOnError ?? false;
    this.isValid = true;

    ValidatorManager.register(this);
  }

  dispose(): void {
    ValidatorManager.unregister(this);
  }

  getControlValue(): unknown {
    return ValidatorManager.getControlValue(this.controlToValidate);
  }

  abstract evaluateIsValid(): boolean | Promise<boolean>;

  async validate(): Promise<boolean> {
    if (!this.enabled) {
      this.isValid = true;
      return true;
    }

    await this.validating.emit(this, { validator: this });

    try {
      this.isValid = await this.evaluateIsValid();
    } catch {
      this.isValid = false;
    }

    if (typeof document !== "undefined" && this.id) {
      const el = document.getElementById(this.id);
      if (el) {
        el.style.display = this.isValid || this.display === "None" ? "none" : "inline";
      }
    }

    if (!this.isValid && this.setFocusOnError && typeof document !== "undefined" && this.controlToValidate) {
      const el = document.getElementById(this.controlToValidate);
      if (el && "focus" in el && typeof (el as HTMLElement).focus === "function") {
        (el as HTMLElement).focus();
      }
    }

    const value = this.getControlValue();
    await this.validated.emit(this, {
      validator: this,
      isValid: this.isValid,
      value
    });

    return this.isValid;
  }
}

export type ControlValueAccessor = () => unknown;
export type GlobalValueResolver = (controlId: string) => unknown;

export class ValidatorManager {
  private static readonly validators = new Set<BaseValidatorController>();
  private static readonly summaries = new Set<ValidationSummaryController>();
  private static readonly accessors = new Map<string, ControlValueAccessor>();
  static globalValueResolver?: GlobalValueResolver | undefined;

  static register(validator: BaseValidatorController): void {
    this.validators.add(validator);
  }

  static unregister(validator: BaseValidatorController): void {
    this.validators.delete(validator);
  }

  static registerSummary(summary: ValidationSummaryController): void {
    this.summaries.add(summary);
  }

  static unregisterSummary(summary: ValidationSummaryController): void {
    this.summaries.delete(summary);
  }

  static registerValueAccessor(controlId: string, accessor: ControlValueAccessor): () => void {
    this.accessors.set(controlId, accessor);
    return () => {
      this.accessors.delete(controlId);
    };
  }

  static getControlValue(controlId: string): unknown {
    const accessor = this.accessors.get(controlId);
    if (accessor) {
      return accessor();
    }

    if (this.globalValueResolver) {
      const val = this.globalValueResolver(controlId);
      if (val !== undefined) return val;
    }

    // Browser DOM fallback
    if (typeof document !== "undefined") {
      const el = document.getElementById(controlId) || document.querySelector(`[name="${controlId}"]`);
      if (el) {
        if ("type" in el && (el as HTMLInputElement).type === "checkbox") {
          return (el as HTMLInputElement).checked;
        }
        if ("value" in el) {
          return (el as HTMLInputElement).value;
        }
      }
    }

    return "";
  }

  static getValidators(validationGroup?: string | undefined): BaseValidatorController[] {
    const targetGroup = validationGroup ?? "";
    const list: BaseValidatorController[] = [];
    for (const v of this.validators) {
      if (v.validationGroup === targetGroup) {
        list.push(v);
      }
    }
    return list;
  }

  static getInvalidValidators(validationGroup?: string | undefined): BaseValidatorController[] {
    return this.getValidators(validationGroup).filter((v) => !v.isValid);
  }

  static async validate(validationGroup?: string | undefined): Promise<boolean> {
    const matching = this.getValidators(validationGroup);
    let allValid = true;

    for (const validator of matching) {
      const valid = await validator.validate();
      if (!valid) {
        allValid = false;
      }
    }

    const targetGroup = validationGroup ?? "";
    for (const s of this.summaries) {
      if (s.validationGroup === targetGroup) {
        s.updateDisplay();
      }
    }

    return allValid;
  }

  static isValid(validationGroup?: string | undefined): boolean {
    const matching = this.getValidators(validationGroup);
    return matching.every((v) => v.isValid);
  }

  static reset(validationGroup?: string | undefined): void {
    const matching = this.getValidators(validationGroup);
    for (const v of matching) {
      v.isValid = true;
      if (typeof document !== "undefined" && v.id) {
        const el = document.getElementById(v.id);
        if (el) el.style.display = "none";
      }
    }
    const targetGroup = validationGroup ?? "";
    for (const s of this.summaries) {
      if (s.validationGroup === targetGroup) {
        s.updateDisplay();
      }
    }
  }

  static clear(): void {
    this.validators.clear();
    this.summaries.clear();
    this.accessors.clear();
    this.globalValueResolver = undefined;
  }
}

export interface RequiredFieldValidatorOptions extends BaseValidatorOptions {
  initialValue?: string | undefined;
}

export class RequiredFieldValidatorController extends BaseValidatorController {
  initialValue: string;

  constructor(options: RequiredFieldValidatorOptions) {
    super(options);
    this.initialValue = options.initialValue ?? "";
    if (!options.errorMessage && !options.text) {
      this.errorMessage = "This field is required.";
      this.text = this.errorMessage;
    }
  }

  override evaluateIsValid(): boolean {
    const raw = this.getControlValue();
    if (raw === undefined || raw === null) {
      return false;
    }

    if (typeof raw === "boolean") {
      return raw;
    }

    const str = String(raw).trim();
    const init = this.initialValue.trim();

    return str !== init && str.length > 0;
  }
}

export type ValidationCompareOperator =
  | "Equal"
  | "NotEqual"
  | "GreaterThan"
  | "GreaterThanEqual"
  | "LessThan"
  | "LessThanEqual"
  | "DataTypeCheck";

export type ValidationDataType = "String" | "Integer" | "Double" | "Date" | "Currency";

export interface CompareValidatorOptions extends BaseValidatorOptions {
  controlToCompare?: string | undefined;
  valueToCompare?: string | undefined;
  operator?: ValidationCompareOperator | undefined;
  type?: ValidationDataType | undefined;
}

export class CompareValidatorController extends BaseValidatorController {
  controlToCompare?: string | undefined;
  valueToCompare?: string | undefined;
  operator: ValidationCompareOperator;
  type: ValidationDataType;

  constructor(options: CompareValidatorOptions) {
    super(options);
    this.controlToCompare = options.controlToCompare;
    this.valueToCompare = options.valueToCompare;
    this.operator = options.operator ?? "Equal";
    this.type = options.type ?? "String";
  }

  override evaluateIsValid(): boolean {
    const rawVal = this.getControlValue();
    if (rawVal === undefined || rawVal === null || String(rawVal).trim() === "") {
      return true;
    }

    if (this.operator === "DataTypeCheck") {
      return canConvert(rawVal, this.type);
    }

    let compareVal: unknown = this.valueToCompare;
    if (this.controlToCompare) {
      compareVal = ValidatorManager.getControlValue(this.controlToCompare);
    }

    if (compareVal === undefined || compareVal === null || String(compareVal).trim() === "") {
      return true;
    }

    const valA = convert(rawVal, this.type);
    const valB = convert(compareVal, this.type);

    if (valA === null || valB === null) {
      return false;
    }

    switch (this.operator) {
      case "Equal":
        return valA === valB;
      case "NotEqual":
        return valA !== valB;
      case "GreaterThan":
        return valA > valB;
      case "GreaterThanEqual":
        return valA >= valB;
      case "LessThan":
        return valA < valB;
      case "LessThanEqual":
        return valA <= valB;
      default:
        return false;
    }
  }
}

export function canConvert(val: unknown, type: ValidationDataType): boolean {
  return convert(val, type) !== null;
}

export function convert(val: unknown, type: ValidationDataType): string | number | null {
  if (val === undefined || val === null) return null;
  const str = String(val).trim();
  if (str === "") return null;

  switch (type) {
    case "Integer": {
      const parsed = parseInt(str, 10);
      return !isNaN(parsed) && String(parsed) === str ? parsed : null;
    }
    case "Double": {
      const parsed = parseFloat(str);
      return !isNaN(parsed) ? parsed : null;
    }
    case "Currency": {
      const clean = str.replace(/^[$\xA3\u20AC]/, "").replace(/,/g, "");
      const parsed = parseFloat(clean);
      return !isNaN(parsed) ? parsed : null;
    }
    case "Date": {
      const d = val instanceof Date ? val : new Date(str);
      return !isNaN(d.getTime()) ? d.getTime() : null;
    }
    case "String":
    default:
      return str;
  }
}

export interface RangeValidatorOptions extends BaseValidatorOptions {
  minimumValue: string | number | Date;
  maximumValue: string | number | Date;
  type?: ValidationDataType | undefined;
}

export class RangeValidatorController extends BaseValidatorController {
  minimumValue: string | number | Date;
  maximumValue: string | number | Date;
  type: ValidationDataType;

  constructor(options: RangeValidatorOptions) {
    super(options);
    this.minimumValue = options.minimumValue;
    this.maximumValue = options.maximumValue;
    this.type = options.type ?? "String";
  }

  override evaluateIsValid(): boolean {
    const rawVal = this.getControlValue();
    if (rawVal === undefined || rawVal === null || String(rawVal).trim() === "") {
      return true;
    }

    const val = convert(rawVal, this.type);
    const min = convert(this.minimumValue, this.type);
    const max = convert(this.maximumValue, this.type);

    if (val === null || min === null || max === null) {
      return false;
    }

    return val >= min && val <= max;
  }
}

export interface RegularExpressionValidatorOptions extends BaseValidatorOptions {
  validationExpression: string;
}

export class RegularExpressionValidatorController extends BaseValidatorController {
  validationExpression: string;

  constructor(options: RegularExpressionValidatorOptions) {
    super(options);
    this.validationExpression = options.validationExpression;
  }

  override evaluateIsValid(): boolean {
    const rawVal = this.getControlValue();
    if (rawVal === undefined || rawVal === null) {
      return true;
    }

    const str = String(rawVal);
    if (str.trim() === "") {
      return true;
    }

    try {
      let pattern = this.validationExpression;
      if (!pattern.startsWith("^") && !pattern.endsWith("$")) {
        pattern = `^(?:${pattern})$`;
      }
      const regex = new RegExp(pattern);
      return regex.test(str);
    } catch {
      return false;
    }
  }
}

export interface ServerValidateEventArgs {
  value: string;
  isValid: boolean;
}

export type ClientValidationFunction = (
  source: CustomValidatorController,
  args: ServerValidateEventArgs
) => boolean | void | undefined;

export type ServerValidateFunction = (
  source: CustomValidatorController,
  args: ServerValidateEventArgs
) => Promise<boolean | void> | boolean | void;

export interface CustomValidatorOptions extends BaseValidatorOptions {
  clientValidationFunction?: ClientValidationFunction | string | undefined;
  serverValidate?: ServerValidateFunction | undefined;
  validateEmptyText?: boolean | undefined;
}

export class CustomValidatorController extends BaseValidatorController {
  clientValidationFunction?: ClientValidationFunction | string | undefined;
  serverValidate?: ServerValidateFunction | undefined;
  validateEmptyText: boolean;

  constructor(options: CustomValidatorOptions) {
    super(options);
    this.clientValidationFunction = options.clientValidationFunction;
    this.serverValidate = options.serverValidate;
    this.validateEmptyText = options.validateEmptyText ?? false;
  }

  override async evaluateIsValid(): Promise<boolean> {
    const rawVal = this.getControlValue();
    const str = rawVal !== undefined && rawVal !== null ? String(rawVal) : "";

    if (!this.validateEmptyText && str.trim() === "") {
      return true;
    }

    const args: ServerValidateEventArgs = {
      value: str,
      isValid: true
    };

    if (this.clientValidationFunction) {
      let fn = this.clientValidationFunction;
      if (typeof fn === "string" && typeof window !== "undefined") {
        fn = (window as any)[fn];
      }
      if (typeof fn === "function") {
        const res = fn(this, args);
        if (typeof res === "boolean") {
          args.isValid = res;
        }
        if (!args.isValid) {
          return false;
        }
      }
    }

    if (this.serverValidate) {
      const res = await this.serverValidate(this, args);
      if (typeof res === "boolean") {
        args.isValid = res;
      }
      if (!args.isValid) {
        return false;
      }
    }

    return args.isValid;
  }
}

export type ValidationSummaryDisplayMode = "BulletList" | "List" | "SingleParagraph";

export interface ValidationSummaryOptions {
  id: string;
  validationGroup?: string | undefined;
  headerText?: string | undefined;
  displayMode?: ValidationSummaryDisplayMode | undefined;
  showSummary?: boolean | undefined;
  showMessageBox?: boolean | undefined;
}

export class ValidationSummaryController {
  readonly id: string;
  validationGroup: string;
  headerText: string;
  displayMode: ValidationSummaryDisplayMode;
  showSummary: boolean;
  showMessageBox: boolean;

  constructor(options: ValidationSummaryOptions) {
    this.id = options.id;
    this.validationGroup = options.validationGroup ?? "";
    this.headerText = options.headerText ?? "";
    this.displayMode = options.displayMode ?? "BulletList";
    this.showSummary = options.showSummary ?? true;
    this.showMessageBox = options.showMessageBox ?? false;

    ValidatorManager.registerSummary(this);
  }

  dispose(): void {
    ValidatorManager.unregisterSummary(this);
  }

  getErrorMessages(): string[] {
    const invalid = ValidatorManager.getInvalidValidators(this.validationGroup);
    return invalid
      .map((v) => v.errorMessage)
      .filter((msg) => Boolean(msg && msg.trim() !== ""));
  }

  getFormattedErrors(): string {
    const messages = this.getErrorMessages();
    if (messages.length === 0) return "";

    const header = this.headerText ? `${this.headerText}\n` : "";

    switch (this.displayMode) {
      case "BulletList":
        return header + messages.map((m) => `• ${m}`).join("\n");
      case "List":
        return header + messages.join("\n");
      case "SingleParagraph":
        return header + messages.join(" ");
      default:
        return header + messages.join("\n");
    }
  }

  updateDisplay(): void {
    if (typeof document === "undefined" || !this.id) return;
    const el = document.getElementById(this.id);
    if (!el) return;
    const errors = this.getErrorMessages();
    if (errors.length === 0 || !this.showSummary) {
      el.style.display = "none";
      return;
    }
    el.style.display = "";
    const headerHtml = this.headerText ? `<div class="fw-bold">${this.headerText}</div>` : "";
    if (this.displayMode === "BulletList") {
      el.innerHTML = headerHtml + `<ul class="mb-0">${errors.map((e) => `<li>${e}</li>`).join("")}</ul>`;
    } else if (this.displayMode === "List") {
      el.innerHTML = headerHtml + errors.map((e) => `<div>${e}</div>`).join("");
    } else {
      el.innerHTML = headerHtml + errors.join(" ");
    }
    this.showPopupIfConfigured();
  }

  showPopupIfConfigured(): void {
    if (this.showMessageBox && typeof window !== "undefined" && typeof window.alert === "function") {
      const text = this.getFormattedErrors();
      if (text) {
        window.alert(text);
      }
    }
  }
}
""";

    public static string WfControlsIndexTs => """
export * from "./events";
export * from "./grid-view";
export * from "./repeater";
export * from "./validation";
export * from "./WebFormsGridView";
export * from "./WebFormsRepeater";
export * from "./RepeaterRows";
export * from "./format";
""";

    /// <summary>With vendored packages, src/wf-controls/index.ts only re-exports the library (plus the
    /// engine's own format helpers), so every generated import of '../wf-controls' resolves to the
    /// published @wf-controls/core and @wf-controls/react instead of a copied fork.</summary>
    public static string WfControlsPackageIndexTs => """
export * from "@wf-controls/core";
export * from "@wf-controls/react";
export type { TreeNode } from "@wf-controls/react";
export * from "./membership";
export * from "./RepeaterRows";
export * from "./format";
""";

    /// <summary>One shared in-memory membership provider so Login, LoginStatus, LoginName, LoginView and
    /// ChangePassword see the same session. Explicitly mock (V1.0) — not production security.</summary>
    public const string MembershipTs = """
import { InMemoryAuthProvider } from "@wf-controls/core";

/** MOCK ONLY: demo user for the generated demo. Replace with a real provider in V3.0 (OAuth2/OIDC/JWT). */
export const authProvider = new InMemoryAuthProvider({
  users: [{ userName: 'demo', password: 'demo', email: 'demo@example.com', roles: ['User'] }],
});
""";

    /// <summary>Engine-owned fragment-mode repeater for templates that render table rows
    /// (<c>&lt;tr&gt;</c>): the library's WebFormsRepeater always wraps items in a div, which is invalid
    /// inside a tbody. Structurally typed so it works with either the package or the embedded controller.</summary>
    public const string RepeaterRowsTsx = """
import { Fragment, type ReactNode, useEffect, useReducer } from "react";

type Command = (name: string, argument?: unknown) => Promise<void>;

export interface RowsController<T> {
  readonly items: readonly T[];
  readonly isResetting: boolean;
  readonly editItemIndex: number;
  readonly options: { emptyText?: string | undefined };
  readonly stateChanged: { subscribe(handler: (...args: any[]) => any): () => void };
  getDataKey(item: T, index: number): unknown;
  updateItem(index: number, values: Partial<T>): Promise<boolean>;
  cancelEdit(): Promise<boolean>;
  executeCommand(itemIndex: number, commandName: string, commandArgument?: unknown): Promise<void>;
}

export interface RepeaterRowsProps<T> {
  controller: RowsController<T>;
  itemTemplate: (item: T, index: number, command: Command) => ReactNode;
  alternatingItemTemplate?: (item: T, index: number, command: Command) => ReactNode;
  editItemTemplate?: (item: T, index: number, save: (values: Partial<T>) => Promise<boolean>, cancel: () => Promise<boolean>) => ReactNode;
  headerTemplate?: () => ReactNode;
  separatorTemplate?: () => ReactNode;
  footerTemplate?: () => ReactNode;
  emptyTemplate?: () => ReactNode;
}

/** Repeater for table-row templates: renders each item as a Fragment (no wrapper element). */
export function RepeaterRows<T>({ controller, itemTemplate, alternatingItemTemplate, editItemTemplate, headerTemplate, separatorTemplate, footerTemplate, emptyTemplate }: RepeaterRowsProps<T>) {
  const [, refresh] = useReducer((n: number) => n + 1, 0);
  useEffect(() => controller.stateChanged.subscribe(() => refresh()), [controller]);
  if (controller.isResetting) return null;
  if (!controller.items.length) {
    return <>{emptyTemplate?.() ?? <tr><td colSpan={100}>{controller.options.emptyText ?? "No records found."}</td></tr>}</>;
  }
  return (
    <>
      {headerTemplate?.()}
      {controller.items.map((item, index) => {
        const command: Command = (name, argument) => controller.executeCommand(index, name, argument);
        const body = controller.editItemIndex === index && editItemTemplate
          ? editItemTemplate(item, index, (values) => controller.updateItem(index, values), () => controller.cancelEdit())
          : index % 2 === 1 && alternatingItemTemplate
            ? alternatingItemTemplate(item, index, command)
            : itemTemplate(item, index, command);
        return (
          <Fragment key={String(controller.getDataKey(item, index))}>
            {body}
            {index < controller.items.length - 1 && separatorTemplate?.()}
          </Fragment>
        );
      })}
      {footerTemplate?.()}
    </>
  );
}
""";

    /// <summary>Extra re-exports when @wf-controls/extras and extras-react are vendored.</summary>
    public const string WfControlsExtrasExportsTs = """
export * from "@wf-controls/extras";
export * from "@wf-controls/extras-react";
""";

    /// <summary>Explicit re-exports (not export *) so names shared with core/react never clash.</summary>
    public const string WfControlsListsExportsTs = """
export { DropDownListController, ListBoxController, DetailsViewController, FormViewController } from "@wf-controls/lists";
export { WebFormsDropDownList, WebFormsListBox, WebFormsDetailsView, WebFormsFormView } from "@wf-controls/lists-react";
""";

    public static void WriteWfControls(string projectDir, bool usePackages = false, bool useExtras = false, bool useLists = false)
    {
        var targetDir = Path.Combine(projectDir, "src", "wf-controls");
        Directory.CreateDirectory(targetDir);
        File.WriteAllText(Path.Combine(targetDir, "RepeaterRows.tsx"), RepeaterRowsTsx);
        if (usePackages)
        {
            File.WriteAllText(Path.Combine(targetDir, "format.ts"), FormatHelpers.TypeScript);
            File.WriteAllText(Path.Combine(targetDir, "index.ts"), WfControlsPackageIndexTs + (useExtras ? WfControlsExtrasExportsTs : string.Empty) + (useLists ? WfControlsListsExportsTs : string.Empty));
            File.WriteAllText(Path.Combine(targetDir, "membership.ts"), MembershipTs);
            File.WriteAllText(Path.Combine(projectDir, "src", "wf-format.ts"), FormatHelpers.TypeScript);
            return;
        }
        File.WriteAllText(Path.Combine(targetDir, "events.ts"), WfControlsEventsTs);
        File.WriteAllText(Path.Combine(targetDir, "grid-view.ts"), WfControlsGridViewTs);
        File.WriteAllText(Path.Combine(targetDir, "repeater.ts"), WfControlsRepeaterTs);
        File.WriteAllText(Path.Combine(targetDir, "validation.ts"), WfControlsValidationTs);
        File.WriteAllText(Path.Combine(targetDir, "WebFormsGridView.tsx"), WfControlsReactGridViewTsx);
        File.WriteAllText(Path.Combine(targetDir, "WebFormsRepeater.tsx"), WfControlsReactRepeaterTsx);
        File.WriteAllText(Path.Combine(targetDir, "format.ts"), FormatHelpers.TypeScript);
        File.WriteAllText(Path.Combine(targetDir, "index.ts"), WfControlsIndexTs);
        File.WriteAllText(Path.Combine(projectDir, "src", "wf-format.ts"), FormatHelpers.TypeScript);
    }
}

/// <summary>Assembles one shared layout component per distinct master page (TASK_master-page-layout.md
/// Part 2b) — its own controls go through the exact same <see cref="ControlBlockBuilder"/>/
/// <see cref="JsxRenderer"/> pipeline every page's body already uses, and its own nav links go
/// through the exact same <see cref="NavigationRenderer"/> (via <see cref="GenerationContext.Navigations"/>,
/// populated from <see cref="MasterPageIr.Navigations"/>) — no separate control-mapping or
/// link-rendering logic exists here, only the outer file assembly, which necessarily differs from
/// a page's own (a layout takes no props and renders an `&lt;Outlet /&gt;` slot instead of a
/// service-backed entity list).</summary>
internal static class MasterLayoutFileBuilder
{
    public static string Build(string layoutComponentName, MasterPageIr masterIr, GenerationContext ctx)
    {
        var navItems = RoutePathResolver.GetTopLevelNavItems(ctx.KnownPageRoutes);
        var allPages = RoutePathResolver.GetAllPageNavItems(ctx.KnownPageRoutes);
        var allControls = RoutePathResolver.GetAllControlNavItems(ctx.KnownPageRoutes);
        var allLayouts = RoutePathResolver.GetAllLayoutNavItems(ctx.KnownPageRoutes);
        var brandTitle = !string.IsNullOrWhiteSpace(masterIr.Name)
            ? NameCasing.ToTitleCase(RoutePathResolver.StripAspxExtension(masterIr.Name).Replace("-", " ").Replace("_", " "))
            : "WebForms Application";
        var helpRoute = ctx.KnownPageRoutes.Values.FirstOrDefault(r => r.Equals("/help", StringComparison.OrdinalIgnoreCase) || r.EndsWith("/help", StringComparison.OrdinalIgnoreCase));
        var loginRoute = ctx.KnownPageRoutes.Values.FirstOrDefault(r => r.Equals("/login", StringComparison.OrdinalIgnoreCase) || r.EndsWith("/login", StringComparison.OrdinalIgnoreCase) || r.EndsWith("/logout", StringComparison.OrdinalIgnoreCase));

        var sb = new StringBuilder();
        sb.Append("import { Outlet, Link } from 'react-router-dom';\n");
        sb.Append("import { useState } from 'react';\n\n");

        sb.Append($"export default function {layoutComponentName}() {{\n");
        sb.Append("  const [pagesDropdownOpen, setPagesDropdownOpen] = useState(false);\n");
        sb.Append("  const [controlsDropdownOpen, setControlsDropdownOpen] = useState(false);\n");
        sb.Append("  const [layoutsDropdownOpen, setLayoutsDropdownOpen] = useState(false);\n\n");

        sb.Append("  return (\n");
        sb.Append("    <div className=\"d-flex flex-column min-vh-100\">\n");
        sb.Append("      <nav className=\"navbar navbar-expand-lg navbar-dark bg-dark shadow-sm\">\n");
        sb.Append("        <div className=\"container-fluid\">\n");
        sb.Append($"          <Link className=\"navbar-brand fw-bold\" to=\"/\">{ControlRenderer.EscapeJsxText(brandTitle)}</Link>\n");
        sb.Append("          <button className=\"navbar-toggler\" type=\"button\" data-bs-toggle=\"collapse\" data-bs-target=\"#topNavbar\" aria-controls=\"topNavbar\" aria-expanded=\"false\" aria-label=\"Toggle navigation\">\n");
        sb.Append("            <span className=\"navbar-toggler-icon\"></span>\n");
        sb.Append("          </button>\n");
        sb.Append("          <div className=\"collapse navbar-collapse\" id=\"topNavbar\">\n");
        sb.Append("            <ul className=\"navbar-nav me-auto mb-2 mb-lg-0\">\n");

        foreach (var item in navItems)
        {
            sb.Append($"              <li className=\"nav-item\"><Link className=\"nav-link\" to=\"{item.Route}\">{ControlRenderer.EscapeJsxText(item.Label)}</Link></li>\n");
        }

        if (allPages.Count > 0)
        {
            sb.Append("              <li className=\"nav-item dropdown position-relative\">\n");
            sb.Append($"                <a className=\"nav-link dropdown-toggle text-info\" href=\"#\" role=\"button\" onClick={{e => {{ e.preventDefault(); setPagesDropdownOpen(!pagesDropdownOpen); setControlsDropdownOpen(false); setLayoutsDropdownOpen(false); }}}}>\n");
            sb.Append($"                  All Pages ({allPages.Count})\n");
            sb.Append("                </a>\n");
            sb.Append("                {pagesDropdownOpen && (\n");
            sb.Append("                  <ul className=\"dropdown-menu dropdown-menu-dark show position-absolute\" style={{ maxHeight: '420px', overflowY: 'auto', zIndex: 1050 }}>\n");
            foreach (var page in allPages)
            {
                sb.Append($"                    <li><Link className=\"dropdown-item\" to=\"{page.Route}\" onClick={{() => setPagesDropdownOpen(false)}}>{ControlRenderer.EscapeJsxText(page.Label)}</Link></li>\n");
            }
            sb.Append("                  </ul>\n");
            sb.Append("                )}\n");
            sb.Append("              </li>\n");
        }

        if (allControls.Count > 0)
        {
            sb.Append("              <li className=\"nav-item dropdown position-relative\">\n");
            sb.Append($"                <a className=\"nav-link dropdown-toggle text-warning\" href=\"#\" role=\"button\" onClick={{e => {{ e.preventDefault(); setControlsDropdownOpen(!controlsDropdownOpen); setPagesDropdownOpen(false); setLayoutsDropdownOpen(false); }}}}>\n");
            sb.Append($"                  Controls ({allControls.Count})\n");
            sb.Append("                </a>\n");
            sb.Append("                {controlsDropdownOpen && (\n");
            sb.Append("                  <ul className=\"dropdown-menu dropdown-menu-dark show position-absolute\" style={{ maxHeight: '420px', overflowY: 'auto', zIndex: 1050 }}>\n");
            foreach (var ctrl in allControls)
            {
                sb.Append($"                    <li><Link className=\"dropdown-item\" to=\"{ctrl.Route}\" onClick={{() => setControlsDropdownOpen(false)}}>{ControlRenderer.EscapeJsxText(ctrl.Label)}</Link></li>\n");
            }
            sb.Append("                  </ul>\n");
            sb.Append("                )}\n");
            sb.Append("              </li>\n");
        }

        if (allLayouts.Count > 0)
        {
            sb.Append("              <li className=\"nav-item dropdown position-relative\">\n");
            sb.Append($"                <a className=\"nav-link dropdown-toggle text-light\" href=\"#\" role=\"button\" onClick={{e => {{ e.preventDefault(); setLayoutsDropdownOpen(!layoutsDropdownOpen); setPagesDropdownOpen(false); setControlsDropdownOpen(false); }}}}>\n");
            sb.Append($"                  Master Layouts ({allLayouts.Count})\n");
            sb.Append("                </a>\n");
            sb.Append("                {layoutsDropdownOpen && (\n");
            sb.Append("                  <ul className=\"dropdown-menu dropdown-menu-dark show position-absolute\" style={{ maxHeight: '420px', overflowY: 'auto', zIndex: 1050 }}>\n");
            foreach (var layout in allLayouts)
            {
                sb.Append($"                    <li><Link className=\"dropdown-item\" to=\"{layout.Route}\" onClick={{() => setLayoutsDropdownOpen(false)}}>{ControlRenderer.EscapeJsxText(layout.Label)}</Link></li>\n");
            }
            sb.Append("                  </ul>\n");
            sb.Append("                )}\n");
            sb.Append("              </li>\n");
        }

        sb.Append("            </ul>\n");
        sb.Append("            <div className=\"d-flex align-items-center text-white\">\n");
        sb.Append("              <span className=\"me-3 small text-light\">Hello, <strong className=\"text-white\">Admin</strong></span>\n");
        if (helpRoute is not null)
        {
            sb.Append($"              <Link className=\"btn btn-sm btn-outline-light me-2\" to=\"{helpRoute}\">Help</Link>\n");
        }
        if (loginRoute is not null)
        {
            sb.Append($"              <Link className=\"btn btn-sm btn-outline-danger\" to=\"{loginRoute}\">Sign Out</Link>\n");
        }
        sb.Append("            </div>\n");
        sb.Append("          </div>\n");
        sb.Append("        </div>\n");
        sb.Append("      </nav>\n\n");
        sb.Append("      <main className=\"flex-grow-1 container-fluid py-4 px-4 bg-light bg-opacity-10\">\n");
        sb.Append("        <Outlet />\n");
        sb.Append("      </main>\n\n");
        sb.Append("      <footer className=\"border-top py-3 text-center text-muted small bg-light mt-auto\">\n");
        sb.Append("        <div className=\"container-fluid\">\n");
        sb.Append("          <span>Modernized Web Application &bull; Demo Environment</span>\n");
        sb.Append("        </div>\n");
        sb.Append("      </footer>\n");
        sb.Append("    </div>\n");
        sb.Append("  );\n");
        sb.Append("}\n");
        return sb.ToString();
    }
}
