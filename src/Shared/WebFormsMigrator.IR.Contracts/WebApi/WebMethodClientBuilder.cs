using System.Text;
using WebFormsMigrator.Translation;

namespace WebFormsMigrator.IR.Contracts.WebApi;

/// <summary>
/// A typed TypeScript client for the <c>[WebMethod]</c> PageMethods of a page, generated from the same controller definition the
/// Web API is built from, so verb, route and parameter binding (route, query, JSON body) always match what the API serves.
/// The original call sites are client scripts (<c>$.ajax</c> to <c>Page.aspx/Method</c>, <c>PageMethods.X</c>) that the frontends keep
/// only as comments; this client is what they are rewired to.
/// </summary>
internal static class WebMethodClientBuilder
{
    /// <param name="SourcePage">The page the methods come from (file stem), used to resolve call sites by URL.</param>
    /// <param name="Methods">Original server method name to client function name, for call-site resolution.</param>
    internal sealed record Client(string ControllerBaseName, string FileName, string Source, IReadOnlyList<string> Functions,
        string SourcePage, IReadOnlyDictionary<string, string> Methods);

    public static Client? Build(ApiControllerDefinition controller)
    {
        var actions = controller.Actions.Where(a => a.IsWebMethod).ToList();
        if (actions.Count == 0) return null;

        var baseName = controller.ControllerName.EndsWith("Controller", StringComparison.Ordinal)
            ? controller.ControllerName[..^"Controller".Length]
            : controller.ControllerName;

        var sb = new StringBuilder();
        sb.Append($"// WebMethod client for {controller.SourcePageName} (V2.0). Each function calls the generated API action that replaces the\n");
        sb.Append("// page's [WebMethod]; verb, route and parameter binding come from the controller definition. Call sites in the original\n");
        sb.Append("// inline scripts ($.ajax to Page.aspx/Method, PageMethods.X) are not executed in the migrated app: rewire them to these.\n");
        sb.Append("import { apiFetch } from '../repository';\n\n");
        sb.Append("const wire = (v: unknown): string => (v instanceof Date ? v.toISOString() : String(v));\n");

        var functions = new List<string>();
        var methods = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var positional = new StringBuilder();
        foreach (var action in actions)
        {
            var fn = Camel(action.ActionName);
            functions.Add(fn);
            methods.TryAdd(action.OriginalMethodName, fn);
            var verb = action.Verb.ToString().ToUpperInvariant();
            var route = string.IsNullOrEmpty(action.RouteTemplate) ? controller.RoutePrefix : $"{controller.RoutePrefix}/{action.RouteTemplate}";

            var typed = action.Parameters.Where(p => p.BindingSource != ParameterBindingSource.FromServices).Select(p => (Param: p, Ts: ParamType(p.Type))).ToList();
            var argsType = typed.Count == 0
                ? ""
                : "args: { " + string.Join("; ", typed.Select(t => $"{Camel(t.Param.Name)}{(t.Param.DefaultValue is not null ? "?" : "")}: {t.Ts}")) + " }";

            var ret = action.ResponseDtoType is null ? "void" : CSharpTypeMapper.Map(action.ResponseDtoType).Ts;

            // Route parameters are substituted into the path, query parameters appended, the single body parameter sent as JSON.
            var path = route;
            var query = new List<string>();
            string? body = null;
            foreach (var (p, _) in typed)
            {
                var key = Camel(p.Name);
                if (p.BindingSource == ParameterBindingSource.FromRoute)
                    path = path.Replace($"{{{p.Name}}}", $"${{encodeURIComponent(wire(args.{key}))}}", StringComparison.OrdinalIgnoreCase);
                else if (p.BindingSource == ParameterBindingSource.FromBody)
                    body = $"args.{key}";
                else
                    query.Add(p.DefaultValue is not null
                        ? $"if (args.{key} !== undefined) q.set('{p.Name}', wire(args.{key}));"
                        : $"q.set('{p.Name}', wire(args.{key}));");
            }

            sb.Append('\n');
            sb.Append($"/** [WebMethod] {controller.SourcePageName}.{action.OriginalMethodName} — {verb} {route} */\n");
            sb.Append($"export async function {fn}({argsType}): Promise<{ret}> {{\n");
            if (query.Count > 0)
            {
                sb.Append("  const q = new URLSearchParams();\n");
                foreach (var line in query) sb.Append("  ").Append(line).Append('\n');
            }
            var url = query.Count > 0 ? $"`{path}?${{q.toString()}}`" : $"`{path}`";
            var init = new List<string>();
            if (verb != "GET") init.Add($"method: '{verb}'");
            if (body is not null) init.Add($"body: JSON.stringify({body})");
            sb.Append($"  return apiFetch<{ret}>({url}{(init.Count > 0 ? ", { " + string.Join(", ", init) + " }" : "")});\n");
            sb.Append("}\n");

            // Positional drop-in for `PageMethods.X(a, b, onSuccess, onError)`.
            var names = typed.Select(t => SafeIdent(Camel(t.Param.Name))).ToList();
            var sig = string.Join(", ", typed.Select((t, i) => $"{names[i]}{(t.Param.DefaultValue is not null ? "?" : "")}: {t.Ts}")
                .Concat(new[] { $"onSuccess?: (result: {ret}) => void", "onError?: (error: unknown) => void" }));
            var callArgs = typed.Count == 0 ? "" : "{ " + string.Join(", ", typed.Select((t, i) => names[i] == Camel(t.Param.Name) ? names[i] : $"{Camel(t.Param.Name)}: {names[i]}")) + " }";
            positional.Append($"  {fn}: ({sig}) =>\n");
            positional.Append($"    {fn}({callArgs}).then(\n");
            positional.Append("      (r) => { onSuccess?.(r); return r; },\n");
            positional.Append("      (e) => { if (onError) { onError(e); return undefined; } throw e; }),\n");
        }

        sb.Append("\n/** Drop-in for the original `PageMethods.X(args..., onSuccess, onError)` calls: positional arguments in the C# parameter order. */\n");
        sb.Append("export const PageMethods = {\n").Append(positional).Append("};\n");

        return new Client(baseName, baseName + ".ts", sb.ToString(), functions, Path.GetFileNameWithoutExtension(controller.SourcePageName), methods);
    }

    private static string ParamType(string csType)
    {
        var ts = CSharpTypeMapper.Map(csType).Ts;
        return ts == "Date" ? "Date | string" : ts;
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
        { "new", "class", "function", "var", "let", "const", "default", "delete", "in", "of", "return", "switch", "this", "void", "with", "enum", "export", "import", "null", "true", "false", "typeof" };

    private static string SafeIdent(string name) => Reserved.Contains(name) ? name + "_" : name;

    private static string Camel(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];

    /// <summary>A call site found in <paramref name="CallerBase"/>'s scripts (the qualified base name of the calling page or control).</summary>
    internal sealed record CallerSite(string CallerPage, string CallerBase, ClientCallSite Site);

    internal sealed record Resolution(CallerSite Caller, Client? Target, string? Function, string? Problem);

    /// <summary>Resolves each call site to a generated client function, by page file name (disambiguated by folder segments) and method name.</summary>
    public static IReadOnlyList<Resolution> Resolve(IReadOnlyList<CallerSite> sites, IReadOnlyList<Client> clients)
    {
        var result = new List<Resolution>();
        foreach (var cs in sites)
        {
            var site = cs.Site;
            IEnumerable<Client> candidates = site.PageStem is null
                ? clients.Where(c => string.Equals(c.ControllerBaseName, cs.CallerBase, StringComparison.OrdinalIgnoreCase))
                : clients.Where(c => string.Equals(c.SourcePage, site.PageStem, StringComparison.OrdinalIgnoreCase));
            var ranked = candidates
                .OrderByDescending(c => site.PathSegments.Count(seg => c.ControllerBaseName.Contains(seg, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (ranked.Count == 0)
            {
                result.Add(new Resolution(cs, null, null, $"no [WebMethod] page '{site.PageStem ?? cs.CallerPage}' in this batch"));
                continue;
            }
            // Several pages with the same file name: only a unique best folder match is trusted.
            if (ranked.Count > 1 && site.PathSegments.Count(seg => ranked[0].ControllerBaseName.Contains(seg, StringComparison.OrdinalIgnoreCase))
                == site.PathSegments.Count(seg => ranked[1].ControllerBaseName.Contains(seg, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(new Resolution(cs, null, null, $"page '{site.PageStem}' is ambiguous ({string.Join(", ", ranked.Select(r => r.ControllerBaseName))})"));
                continue;
            }
            var target = ranked[0];
            result.Add(target.Methods.TryGetValue(site.Method, out var fn)
                ? new Resolution(cs, target, fn, null)
                : new Resolution(cs, null, null, $"'{site.Method}' is not a [WebMethod] of {target.SourcePage}"));
        }
        return result;
    }

    /// <summary>Writes one module per page with WebMethods under <paramref name="servicesDir"/>/webMethods plus an index barrel, the
    /// <c>callPageMethod</c> dispatcher and the call-site table; returns the number of pages.</summary>
    public static int Write(IReadOnlyList<Client> clients, string servicesDir, IReadOnlyList<CallerSite>? callSites = null)
    {
        if (clients.Count == 0) return 0;
        var dir = Path.Combine(servicesDir, "webMethods");
        Directory.CreateDirectory(dir);
        var barrel = new StringBuilder("// WebMethod clients, one module per page (namespaced because different pages can define the same method name).\n");
        foreach (var c in clients)
        {
            File.WriteAllText(Path.Combine(dir, c.FileName), c.Source);
            barrel.Append($"export * as {char.ToLowerInvariant(c.ControllerBaseName[0])}{c.ControllerBaseName[1..]} from './{c.ControllerBaseName}';\n");
        }
        barrel.Append("export { callPageMethod } from './callPageMethod';\n");
        File.WriteAllText(Path.Combine(dir, "index.ts"), barrel.ToString());
        File.WriteAllText(Path.Combine(dir, "callPageMethod.ts"), BuildDispatcher(clients));

        var resolutions = Resolve(callSites ?? Array.Empty<CallerSite>(), clients);
        File.WriteAllText(Path.Combine(dir, "CALLSITES.md"), BuildCallSiteTable(resolutions));
        return clients.Count;
    }

    /// <summary>A runtime dispatcher with the shape of the original calls: <c>callPageMethod('Page.aspx/Method', payloadOrJson, callerBase)</c>
    /// resolves to the typed client and answers <c>{ d: result }</c>, as the ASP.NET AJAX endpoint did, so a ported success handler keeps reading <c>json.d</c>.</summary>
    private static string BuildDispatcher(IReadOnlyList<Client> clients)
    {
        var sb = new StringBuilder();
        sb.Append("// Dispatcher for call sites ported from the original scripts ($.ajax to Page.aspx/Method). V2.0, generated.\n");
        sb.Append("// Same call shape as the original: url + JSON payload; the answer is { d: result } like the ASP.NET AJAX endpoint.\n");
        foreach (var c in clients) sb.Append($"import * as {Local(c)} from './{c.ControllerBaseName}';\n");
        sb.Append("\ntype Fn = (args?: any) => Promise<unknown>;\n");
        sb.Append("const pages: { stem: string; base: string; fns: Record<string, Fn> }[] = [\n");
        foreach (var c in clients)
            sb.Append($"  {{ stem: '{c.SourcePage}', base: '{c.ControllerBaseName}', fns: {Local(c)} as unknown as Record<string, Fn> }},\n");
        sb.Append("];\n\n");
        sb.Append("const lower = (s: string) => s.charAt(0).toLowerCase() + s.slice(1);\n");
        sb.Append("const camelKeys = (o: unknown): unknown =>\n");
        sb.Append("  o && typeof o === 'object' && !Array.isArray(o)\n");
        sb.Append("    ? Object.fromEntries(Object.entries(o as Record<string, unknown>).map(([k, v]) => [lower(k), v]))\n");
        sb.Append("    : o;\n\n");
        sb.Append("/**\n * @param url     the original URL, e.g. '~/so/Order/View.aspx/GetFileData' or 'View.aspx/GetFileData'\n");
        sb.Append(" * @param payload the original request body: a JSON string or an object (keys are matched in camelCase)\n");
        sb.Append(" * @param from    controller base name of the calling page; resolves a URL that names no page\n */\n");
        sb.Append("export async function callPageMethod(url: string, payload?: unknown, from?: string): Promise<{ d: unknown }> {\n");
        sb.Append("  const m = /(?:([A-Za-z0-9_\\-]+)\\.aspx\\/)?([A-Za-z_][A-Za-z0-9_]*)(?:\\?.*)?$/.exec(url);\n");
        sb.Append("  if (!m) throw new Error(`callPageMethod: cannot read a page method from '${url}'`);\n");
        sb.Append("  const segments = url.split(/[/\\\\]/).filter((x) => x && x !== '~' && x !== '.' && !x.includes('.aspx'));\n");
        sb.Append("  const wanted = (m[1] ?? '').toLowerCase();\n");
        sb.Append("  const hits = pages\n");
        sb.Append("    .filter((p) => (wanted ? p.stem.toLowerCase() === wanted : p.base === from) && typeof p.fns[lower(m[2])] === 'function')\n");
        sb.Append("    .sort((a, b) => segments.filter((s) => b.base.toLowerCase().includes(s.toLowerCase())).length -\n");
        sb.Append("                    segments.filter((s) => a.base.toLowerCase().includes(s.toLowerCase())).length);\n");
        sb.Append("  if (hits.length === 0) throw new Error(`callPageMethod: no generated WebMethod client for '${url}'`);\n");
        sb.Append("  const body = typeof payload === 'string' && payload.trim() ? JSON.parse(payload) : payload;\n");
        sb.Append("  return { d: await hits[0].fns[lower(m[2])](camelKeys(body)) };\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    private static string Local(Client c) => "m_" + c.ControllerBaseName;

    private static string BuildCallSiteTable(IReadOnlyList<Resolution> resolutions)
    {
        var sb = new StringBuilder();
        sb.Append("# WebMethod call sites found in the original scripts\n\n");
        sb.Append("The inline scripts of the original pages are kept as comments and do not run. Each row is one call they made to a `[WebMethod]`,\n");
        sb.Append("with the generated client function that replaces it. Port a call with `callPageMethod(url, payload, from)` (same URL and payload as the\n");
        sb.Append("original, answers `{ d }`) or with the typed function directly; `PageMethods.X(...)` calls map to the `PageMethods` object of the page's module.\n\n");
        var resolved = resolutions.Count(r => r.Target is not null);
        sb.Append($"{resolved} of {resolutions.Count} call sites resolved.\n\n");
        if (resolutions.Count == 0) return sb.ToString();
        sb.Append("| Caller | Script function | Call | Replaced by |\n|---|---|---|---|\n");
        foreach (var r in resolutions.OrderBy(r => r.Caller.CallerBase).ThenBy(r => r.Caller.Site.ScriptFunction))
        {
            var site = r.Caller.Site;
            var call = site.Kind == "PageMethods"
                ? $"PageMethods.{site.Method}"
                : $"{(site.HttpVerb ?? "?")} {string.Join('/', site.PathSegments.Append($"{site.PageStem}.aspx/{site.Method}"))}";
            var by = r.Target is not null
                ? $"`{char.ToLowerInvariant(r.Target.ControllerBaseName[0])}{r.Target.ControllerBaseName[1..]}.{r.Function}` (`webMethods/{r.Target.FileName}`)"
                : $"// TODO: wire to real API — call to {site.PageStem ?? r.Caller.CallerPage}.{site.Method} not resolvable from IR ({r.Problem})";
            sb.Append($"| {r.Caller.CallerBase} | {site.ScriptFunction ?? "(top level)"} | `{call}` | {by} |\n");
        }
        return sb.ToString();
    }
}
