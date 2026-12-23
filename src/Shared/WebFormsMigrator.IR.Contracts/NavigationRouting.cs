using System.Text;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>Resolves a <see cref="NavigationIr.Target"/>/<see cref="PageIr.Name"/> value into a React
/// Router path, generically, from the IR's own <c>Name</c> field only — never a hardcoded page name.
/// Used both when a batch's shared route table is emitted and when an individual control's link/navigate
/// call is generated, so the two always agree on the same path for the same target (TASK_v1-navigation.md).</summary>
public record TopLevelNavItem(string Label, string Route);

internal static class RoutePathResolver
{
    /// <summary>Builds the shared target-key -> route-path map for a batch of pages, user controls,
    /// and master pages, from each IR's name and relative path.</summary>
    public static Dictionary<string, string> BuildKnownPages(
        IEnumerable<PageIr> irs,
        IEnumerable<PageIr>? controls = null,
        IEnumerable<MasterPageIr>? masterPages = null,
        IReadOnlyDictionary<string, int>? bareNameCounts = null)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ir in irs)
        {
            var isCollision = bareNameCounts != null && bareNameCounts.GetValueOrDefault(NameCasing.SanitizePageName(ir.Name)) > 1;
            var route = isCollision ? ForQualifiedPage(ir) : ForPage(ir.Name);

            var bareKey = NormalizeKey(ir.Name);
            if (!map.ContainsKey(bareKey))
            {
                map[bareKey] = route;
            }

            if (!string.IsNullOrEmpty(ir.RelativePath))
            {
                var rel = ir.RelativePath.Replace('\\', '/').TrimStart('/', '~');
                var relWithoutExt = StripAspxExtension(rel);
                map[rel] = route;
                map[relWithoutExt] = route;
                map[relWithoutExt.ToLowerInvariant()] = route;
                map["/" + relWithoutExt.ToLowerInvariant()] = route;
                var segments = relWithoutExt.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (int i = 1; i < segments.Length; i++)
                {
                    var subPath = string.Join("/", segments.Skip(i)).ToLowerInvariant();
                    map[subPath] = route;
                    map["/" + subPath] = route;
                }
            }
        }

        foreach (var ctrl in controls ?? Enumerable.Empty<PageIr>())
        {
            var route = ForControl(ctrl, bareNameCounts);
            var bareKey = NormalizeKey(ctrl.Name);
            if (!map.ContainsKey("controls/" + bareKey))
            {
                map["controls/" + bareKey] = route;
            }

            if (!string.IsNullOrEmpty(ctrl.RelativePath))
            {
                var rel = ctrl.RelativePath.Replace('\\', '/').TrimStart('/', '~');
                var relWithoutExt = StripAspxExtension(rel);
                map[rel] = route;
                map[relWithoutExt] = route;
                map["controls/" + relWithoutExt] = route;
                map["controls/" + relWithoutExt.ToLowerInvariant()] = route;
                map["/controls/" + relWithoutExt.ToLowerInvariant()] = route;

                var segments = relWithoutExt.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (int i = 1; i < segments.Length; i++)
                {
                    var subPath = string.Join("/", segments.Skip(i)).ToLowerInvariant();
                    map["controls/" + subPath] = route;
                    map["/controls/" + subPath] = route;
                }
            }
        }

        foreach (var master in masterPages ?? Enumerable.Empty<MasterPageIr>())
        {
            var route = ForMaster(master);
            map["layouts/" + NormalizeKey(master.Name)] = route;
            map[master.Name] = route;
        }

        return map;
    }

    /// <summary>Generates a dedicated /controls/... route for an ASCX user control.</summary>
    public static string ForControl(PageIr ir, IReadOnlyDictionary<string, int>? bareNameCounts = null)
    {
        var isCollision = bareNameCounts != null && bareNameCounts.GetValueOrDefault(NameCasing.SanitizePageName(ir.Name)) > 1;
        var baseRoute = isCollision ? ForQualifiedPage(ir) : ForPage(ir.Name);
        return "/controls" + (baseRoute.StartsWith("/controls/", StringComparison.OrdinalIgnoreCase) ? baseRoute["/controls".Length..] : baseRoute);
    }

    /// <summary>Generates a dedicated /layouts/... route for a MasterPage layout preview.</summary>
    public static string ForMaster(MasterPageIr masterIr)
    {
        return "/layouts/" + NameCasing.ToKebabCase(StripAspxExtension(masterIr.Name));
    }

    /// <summary>"SomePage.aspx" -> "/some-page".</summary>
    public static string ForPage(string pageIrName) => "/" + NameCasing.ToKebabCase(StripAspxExtension(pageIrName));

    /// <summary>Folder-qualified route for a page whose bare name collides with another page in the
    /// same batch (TASK_folder-aware-routing.md) — e.g. "Order/Dashboard.aspx" -> "/order/dashboard".
    /// Falls back to the plain <see cref="ForPage"/> route if no <see cref="PageIr.RelativePath"/> is
    /// known (accepting the residual collision, never throwing).</summary>
    public static string ForQualifiedPage(PageIr ir)
    {
        var bareRoute = ForPage(ir.Name);
        if (string.IsNullOrEmpty(ir.RelativePath))
        {
            return bareRoute;
        }
        var dir = System.IO.Path.GetDirectoryName(ir.RelativePath.Replace('\\', '/'))?.Replace('\\', '/');
        if (string.IsNullOrEmpty(dir))
        {
            return bareRoute;
        }
        var segments = dir.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var folderPath = string.Join("/", segments.Select(s => NameCasing.ToKebabCase(NameCasing.SanitizePageName(s))));
        return "/" + folderPath + bareRoute;
    }

    /// <summary>Calculates alternative route paths (aliases) for an ASPX page, such as its folder paths.</summary>
    public static List<string> GetRouteAliases(PageIr ir, string primaryRoute)
    {
        var aliases = new List<string>();
        var bareRoute = ForPage(ir.Name);
        var qualifiedRoute = ForQualifiedPage(ir);

        void AddIfValid(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            if (!candidate.StartsWith('/')) candidate = "/" + candidate;
            if (!string.Equals(candidate, primaryRoute, StringComparison.OrdinalIgnoreCase)
                && !aliases.Contains(candidate, StringComparer.OrdinalIgnoreCase))
            {
                aliases.Add(candidate);
            }
        }

        AddIfValid(bareRoute);
        AddIfValid(qualifiedRoute);

        if (!string.IsNullOrEmpty(ir.RelativePath))
        {
            var rel = ir.RelativePath.Replace('\\', '/').TrimStart('/', '~');
            var relWithoutExt = StripAspxExtension(rel);
            AddIfValid(relWithoutExt.ToLowerInvariant());

            var segments = relWithoutExt.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length > 1)
            {
                var kebabPath = string.Join("/", segments.Select(s => NameCasing.ToKebabCase(NameCasing.SanitizePageName(s))));
                AddIfValid(kebabPath);

                for (int i = 1; i < segments.Length; i++)
                {
                    var subPathLower = string.Join("/", segments.Skip(i)).ToLowerInvariant();
                    AddIfValid(subPathLower);

                    var subPathKebab = string.Join("/", segments.Skip(i).Select(s => NameCasing.ToKebabCase(NameCasing.SanitizePageName(s))));
                    AddIfValid(subPathKebab);
                }
            }
        }

        return aliases;
    }

    /// <summary>Calculates alternative route paths (aliases) for an ASCX user control.</summary>
    public static List<string> GetControlRouteAliases(PageIr controlIr, string primaryRoute)
    {
        var aliases = new List<string>();
        var bareControl = "/controls" + ForPage(controlIr.Name);

        void AddIfValid(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            if (!candidate.StartsWith('/')) candidate = "/" + candidate;
            if (!string.Equals(candidate, primaryRoute, StringComparison.OrdinalIgnoreCase)
                && !aliases.Contains(candidate, StringComparer.OrdinalIgnoreCase))
            {
                aliases.Add(candidate);
            }
        }

        AddIfValid(bareControl);

        if (!string.IsNullOrEmpty(controlIr.RelativePath))
        {
            var rel = controlIr.RelativePath.Replace('\\', '/').TrimStart('/', '~');
            var relWithoutExt = StripAspxExtension(rel);
            AddIfValid("controls/" + relWithoutExt.ToLowerInvariant());

            var parts = relWithoutExt.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (int i = 1; i < parts.Length; i++)
            {
                var subPathLower = "controls/" + string.Join("/", parts.Skip(i)).ToLowerInvariant();
                AddIfValid(subPathLower);
            }

            var containerNames = new[] { "controls", "usercontrols", "widgets", "components", "uc" };
            if (parts.Any(p => containerNames.Contains(p, StringComparer.OrdinalIgnoreCase)))
            {
                var withoutControlsSubdir = "controls/" + string.Join("/", parts.Where(p => !containerNames.Contains(p, StringComparer.OrdinalIgnoreCase))).ToLowerInvariant();
                AddIfValid(withoutControlsSubdir);
            }
        }

        return aliases;
    }

    public static bool IsExternal(string target) =>
        target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
        target.StartsWith("//", StringComparison.Ordinal);

    /// <summary>Resolves a raw target string (a filename, relative URL, or
    /// page name, possibly with a query string) against the batch's known pages.</summary>
    public static string? TryResolveInternalTarget(string target, IReadOnlyDictionary<string, string> knownPages)
    {
        if (string.IsNullOrWhiteSpace(target) || IsExternal(target)) return null;

        var clean = target.TrimStart('~', '/', '\\').Split('?', '#')[0];
        var cleanWithoutExt = StripAspxExtension(clean);

        if (knownPages.TryGetValue(clean, out var p1)) return p1;
        if (knownPages.TryGetValue(cleanWithoutExt, out var p2)) return p2;
        if (knownPages.TryGetValue(NormalizeKey(target), out var p3)) return p3;

        return null;
    }

    /// <summary>Extracts priority top-level navigation items dynamically from known pages.</summary>
    public static List<TopLevelNavItem> GetTopLevelNavItems(IReadOnlyDictionary<string, string> knownPages)
    {
        var priorityLabels = new (string Label, string[] Keywords)[]
        {
            ("Home", new[] { "/default", "/home", "/index", "/main" }),
            ("Dashboard", new[] { "/dashboard" }),
            ("Live Activity", new[] { "/live", "/live-activity", "/activity" }),
            ("Orders", new[] { "/orders", "/order-list", "/order" }),
            ("Customers", new[] { "/customers", "/clients", "/companies" }),
            ("Queries", new[] { "/queries", "/query", "/search" }),
            ("Invoicing", new[] { "/invoice", "/invoices", "/invoicing", "/billing" }),
            ("Tasks", new[] { "/tasks", "/task-list", "/workflow" }),
            ("Tools", new[] { "/tools", "-tools", "/utilities", "/admin-tools" }),
            ("Reports", new[] { "/reports", "/report" }),
            ("Users", new[] { "/users", "/user-management", "/accounts" }),
        };

        var result = new List<TopLevelNavItem>();
        var usedRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (label, keywords) in priorityLabels)
        {
            foreach (var kw in keywords)
            {
                var match = knownPages.Values.FirstOrDefault(r => string.Equals(r, kw, StringComparison.OrdinalIgnoreCase) || r.EndsWith(kw, StringComparison.OrdinalIgnoreCase));
                if (match is not null && usedRoutes.Add(match))
                {
                    result.Add(new TopLevelNavItem(label, match));
                    break;
                }
            }
        }

        if (result.Count == 0)
        {
            foreach (var kv in knownPages.Take(8))
            {
                var cleanLabel = NameCasing.ToTitleCase(kv.Key.Replace("-", " ").Replace("_", " "));
                if (usedRoutes.Add(kv.Value))
                {
                    result.Add(new TopLevelNavItem(cleanLabel, kv.Value));
                }
            }
        }

        return result;
    }

    /// <summary>Returns all unique page routes (excluding controls and layout previews) formatted as navigation items.</summary>
    public static List<TopLevelNavItem> GetAllPageNavItems(IReadOnlyDictionary<string, string> knownPages)
    {
        var list = new List<TopLevelNavItem>();
        var seenRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in knownPages
            .Where(k => !k.Value.StartsWith("/controls", StringComparison.OrdinalIgnoreCase) && !k.Value.StartsWith("/layouts", StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k.Value, StringComparer.OrdinalIgnoreCase))
        {
            if (seenRoutes.Add(kv.Value))
            {
                var label = NameCasing.ToTitleCase(kv.Value.TrimStart('/').Replace("-", " ").Replace("/", " - "));
                list.Add(new TopLevelNavItem(label, kv.Value));
            }
        }
        return list;
    }

    /// <summary>Returns all user control routes formatted as navigation items.</summary>
    public static List<TopLevelNavItem> GetAllControlNavItems(IReadOnlyDictionary<string, string> knownPages)
    {
        var list = new List<TopLevelNavItem>();
        var seenRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in knownPages
            .Where(k => k.Value.StartsWith("/controls", StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k.Value, StringComparer.OrdinalIgnoreCase))
        {
            if (seenRoutes.Add(kv.Value))
            {
                var cleanRoute = kv.Value["/controls".Length..].TrimStart('/');
                var label = NameCasing.ToTitleCase(cleanRoute.Replace("-", " ").Replace("/", " - "));
                list.Add(new TopLevelNavItem(label, kv.Value));
            }
        }
        return list;
    }

    /// <summary>Returns all MasterPage layout routes formatted as navigation items.</summary>
    public static List<TopLevelNavItem> GetAllLayoutNavItems(IReadOnlyDictionary<string, string> knownPages)
    {
        var list = new List<TopLevelNavItem>();
        var seenRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in knownPages
            .Where(k => k.Value.StartsWith("/layouts", StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k.Value, StringComparer.OrdinalIgnoreCase))
        {
            if (seenRoutes.Add(kv.Value))
            {
                var cleanRoute = kv.Value["/layouts".Length..].TrimStart('/');
                var label = NameCasing.ToTitleCase(cleanRoute.Replace("-", " ").Replace("/", " - ")) + " Layout";
                list.Add(new TopLevelNavItem(label, kv.Value));
            }
        }
        return list;
    }

    /// <summary>A safe PascalCase-ish token derived from a target, for naming generated handler
    /// functions (e.g. "Detail.aspx?id=5" -> "Detail").</summary>
    public static string ToIdentifierToken(string target)
    {
        var key = NormalizeKey(target);
        var sb = new StringBuilder();
        foreach (var c in key)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
            }
        }
        return sb.Length == 0 ? "Target" : sb.ToString();
    }

    /// <summary>Every page-name key, across the whole batch, that's the <c>Target</c> of at least one
    /// <c>CrossPagePostBack</c> entry on some other page — i.e. every page that needs to consume
    /// <c>useLocation().state</c> on render (TASK_crosspagepostback-receiver.md).</summary>
    public static HashSet<string> BuildCrossPagePostBackTargetKeys(IEnumerable<PageIr> irs)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ir in irs)
        {
            foreach (var nav in ir.Navigations)
            {
                if (nav.TargetType == "CrossPagePostBack" && !IsExternal(nav.Target))
                {
                    keys.Add(NormalizeKey(nav.Target));
                }
            }
        }
        return keys;
    }

    public static string NormalizeKey(string nameOrTarget)
    {
        var withoutQuery = nameOrTarget.Split('?', '#')[0];
        var fileName = withoutQuery.Split('/').Last();
        return StripAspxExtension(fileName);
    }

    internal static string StripAspxExtension(string s)
    {
        if (s.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase)) return s[..^".aspx".Length];
        if (s.EndsWith(".ascx", StringComparison.OrdinalIgnoreCase)) return s[..^".ascx".Length];
        if (s.EndsWith(".master", StringComparison.OrdinalIgnoreCase)) return s[..^".master".Length];
        return s;
    }
}

/// <summary>One page's route entry for the shared batch router (<see cref="AppRouterBuilder"/>).
/// <see cref="LayoutComponentName"/> is null for a standalone page — set to a distinct component
/// name (TASK_master-page-layout.md Part 2b) when the page's own <c>MasterPageName</c> resolved to
/// a real <c>MasterPageIr</c> in this batch, so its route nests under that shared layout's
/// <c>&lt;Outlet /&gt;</c> instead of rendering as a top-level route.</summary>
internal record PageRouteEntry(string PageName, string RoutePath, string? LayoutComponentName, IReadOnlyList<string>? Aliases = null);

/// <summary>Emits <c>src/App.tsx</c> for a batch generation run: one React Router route per page,
/// path taken from <see cref="RoutePathResolver"/> so it agrees with every per-control Link/navigate
/// call generated for the same page (TASK_v1-navigation.md, "Target resolution"). Pages sharing a
/// <see cref="PageRouteEntry.LayoutComponentName"/> nest under one shared parent
/// <c>&lt;Route element={&lt;Layout /&gt;}&gt;</c> (TASK_master-page-layout.md Part 2b) — reusing
/// React Router's own nested-route mechanism, not a new routing concept.</summary>
internal static class AppRouterBuilder
{
    /// <summary>Byte-for-byte identical to the pre-master-page-layout output when every entry's
    /// <see cref="PageRouteEntry.LayoutComponentName"/> is null (TASK_master-page-layout.md's
    /// regression guard) — the standalone-route loop below is unchanged from the original
    /// single-loop implementation; the layout-nesting loop only ever emits anything when at least
    /// one entry actually has a layout.</summary>
    public static string Build(IReadOnlyList<PageRouteEntry> pages)
    {
        var sb = new StringBuilder();
        sb.Append("import { Routes, Route, Navigate } from 'react-router-dom';\n");
        var layoutNames = pages
            .Where(p => p.LayoutComponentName is not null)
            .Select(p => p.LayoutComponentName!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var layoutName in layoutNames)
        {
            sb.Append($"import {layoutName} from './layouts/{layoutName}';\n");
        }
        var distinctPages = pages.DistinctBy(p => p.PageName).ToList();
        foreach (var p in distinctPages)
        {
            sb.Append($"import {p.PageName} from './components/{p.PageName}';\n");
        }
        sb.Append('\n');

        var defaultPage = pages.FirstOrDefault(p => string.Equals(p.PageName, "Default", StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => string.Equals(p.PageName, "DefaultPage", StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => string.Equals(p.PageName, "Home", StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => string.Equals(p.PageName, "Index", StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => string.Equals(p.PageName, "Main", StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => string.Equals(p.PageName, "Login", StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => p.RoutePath == "/" || p.RoutePath == "/default" || p.RoutePath == "/home")
            ?? pages.FirstOrDefault();
        var defaultRoute = defaultPage?.RoutePath ?? "/";

        sb.Append("export default function App() {\n");
        sb.Append("  return (\n");
        sb.Append("    <Routes>\n");
        sb.Append($"      <Route path=\"/\" element={{<Navigate to=\"{defaultRoute}\" replace />}} />\n");
        var primaryLayout = layoutNames.FirstOrDefault();
        var seenRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string GetUniqueRoute(string r)
        {
            if (seenRoutes.Add(r)) return r;
            var counter = 2;
            while (!seenRoutes.Add($"{r}-{counter}"))
            {
                counter++;
            }
            return $"{r}-{counter}";
        }

        void EmitRoute(PageRouteEntry p, string indent)
        {
            var uniqueRoute = GetUniqueRoute(p.RoutePath);
            sb.Append($"{indent}<Route path=\"{uniqueRoute}\" element={{<{p.PageName} />}} />\n");
            if (p.Aliases != null)
            {
                foreach (var alias in p.Aliases)
                {
                    if (seenRoutes.Add(alias))
                    {
                        sb.Append($"{indent}<Route path=\"{alias}\" element={{<{p.PageName} />}} />\n");
                    }
                }
            }
        }

        if (primaryLayout is null)
        {
            foreach (var p in pages)
            {
                EmitRoute(p, "      ");
            }
        }
        else
        {
            foreach (var layoutName in layoutNames)
            {
                sb.Append($"      <Route element={{<{layoutName} />}}>\n");
                foreach (var p in pages.Where(p => p.LayoutComponentName == layoutName))
                {
                    EmitRoute(p, "        ");
                }
                if (layoutName == primaryLayout)
                {
                    foreach (var p in pages.Where(p => p.LayoutComponentName is null))
                    {
                        EmitRoute(p, "        ");
                    }
                }
                sb.Append("      </Route>\n");
            }
        }
        sb.Append($"      <Route path=\"*\" element={{<Navigate to=\"{defaultRoute}\" replace />}} />\n");
        sb.Append("    </Routes>\n");
        sb.Append("  );\n");
        sb.Append("}\n");
        return sb.ToString();
    }
}

/// <summary>Per-<see cref="NavigationIr"/>-entry generation for control-position navigation
/// (<c>Url</c> / <c>CrossPagePostBack</c>). <c>Redirect</c>/<c>ServerTransfer</c> are handled in
/// <see cref="WorkflowHandlerWiring"/> instead, since they live inside a handler body, not at a
/// control's render position.</summary>
internal static class NavigationRenderer
{
    /// <summary>An `asp:HyperLink` commonly carries its visible text as inline markup content
    /// (`&lt;asp:HyperLink ...&gt;Home&lt;/asp:HyperLink&gt;`) rather than a `Text` attribute —
    /// confirmed live against the master-page nav-link fixture (TASK_master-page-layout.md).
    /// Falls back to that inline text, then finally the raw Id, mirroring the same
    /// never-ship-the-raw-Id fix already applied to buttons (`ResolveButtonText`).</summary>
    private static string ResolveLinkText(ControlNodeIr node)
    {
        string raw;
        if (node.Attributes.TryGetValue("Text", out var text) && !string.IsNullOrWhiteSpace(text))
        {
            raw = text;
        }
        else
        {
            var innerText = node.Children
                .FirstOrDefault(c => string.IsNullOrEmpty(c.TagName) && !string.IsNullOrWhiteSpace(c.RawContent))
                ?.RawContent?.Trim();
            raw = !string.IsNullOrWhiteSpace(innerText) ? innerText : node.Id;
        }

        if (raw.Contains("<%"))
        {
            return ControlRenderer.SanitizeRawHtmlForJsx(raw);
        }
        return ControlRenderer.EscapeJsxText(raw);
    }

    public static string RenderLink(ControlNodeIr node, NavigationIr nav, GenerationContext ctx)
    {
        var text = ResolveLinkText(node);
        var navLinkStyle = ThemeStyles.NavLink(ctx);

        if (RoutePathResolver.IsExternal(nav.Target))
        {
            return $"<a {navLinkStyle} href=\"{nav.Target}\">{text}</a>";
        }

        var path = RoutePathResolver.TryResolveInternalTarget(nav.Target, ctx.KnownPageRoutes);
        if (path is null)
        {
            ctx.NavigationNotes.Add(new NavigationNote(NavigationNoteSeverity.Todo, $"`{node.Id}` links to `{nav.Target}`, which isn't in this generation batch."));
            return $"<a {navLinkStyle} href=\"#\">{text}</a>{{/* TODO: target page not found in this generation batch */}}";
        }

        ctx.UsesRouterLink = true;
        return $"<Link {navLinkStyle} to=\"{path}\">{text}</Link>";
    }

    public static string RenderCrossPagePostBack(ControlNodeIr node, NavigationIr nav, GenerationContext ctx)
    {
        var text = ResolveLinkText(node);
        var handlerName = "handleNavTo" + ReactProjectGenerator.ToPascal(RoutePathResolver.ToIdentifierToken(nav.Target));

        if (ctx.GeneratedHandlerNames.Add(handlerName))
        {
            var sb = new StringBuilder();
            sb.Append($"const {handlerName} = () => {{\n");

            var path = RoutePathResolver.IsExternal(nav.Target)
                ? null
                : RoutePathResolver.TryResolveInternalTarget(nav.Target, ctx.KnownPageRoutes);

            if (path is null)
            {
                ctx.NavigationNotes.Add(new NavigationNote(NavigationNoteSeverity.Todo, $"`{node.Id}` cross-page-posts to `{nav.Target}`, which isn't in this generation batch."));
                sb.Append("  // TODO: target page not found in this generation batch\n");
            }
            else
            {
                ctx.UsesRouterNavigate = true;
                sb.Append("  // Approximates a WebForms cross-page postback (PreviousPage-style access on the\n");
                sb.Append("  // target route) via React Router navigation state — not a faithful translation.\n");
                var fields = string.Join(", ", ctx.DeclaredStateVars);
                sb.Append($"  navigate('{path}', {{ state: {{ {fields} }} }});\n");
            }

            sb.Append("};");
            ctx.HandlerFunctions.Add(sb.ToString());
        }

        return $"<button onClick={{{handlerName}}}>{text}</button>";
    }
}
