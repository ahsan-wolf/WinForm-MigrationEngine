using System.Text;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

public sealed record AngularShellResult(string ProjectDir, int PageCount, int ControlCount, int LayoutCount,
    string DefaultRoute, IReadOnlyList<string> Warnings);

/// <summary>
/// Generates one Angular app shell for a whole WebForms project: every page and user control becomes a
/// standalone component with its own route (the "individual page view"), master pages become shared
/// layout components with a <c>&lt;router-outlet&gt;</c>, user controls are composed into the pages that
/// reference them, and an all-pages index lists every route. UI controls are the vendored
/// <c>@wf-controls</c> packages. Mirrors the React batch generator's naming, routing and layout rules by
/// reusing its resolvers (<see cref="RoutePathResolver"/>, component naming, user-control index).
/// </summary>
public sealed class AngularShellGenerator
{
    private readonly WfControlsPackageInstaller _installer;
    private readonly ThemeProfile _theme;
    private readonly Dictionary<string, string> _entitySignatures = new(StringComparer.Ordinal);
    private readonly List<string> _warnings = new();
    private readonly SortedDictionary<string, int> _unmappedTotals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _noteTotals = new(StringComparer.Ordinal);
    private string _projectDir = "";

    public AngularShellGenerator(string? wfControlsDeploymentDir = null, string template = "default")
    {
        _theme = ThemeProfile.ForTemplate(template);
        _installer = new WfControlsPackageInstaller(wfControlsDeploymentDir);
    }

    public AngularShellResult Generate(IReadOnlyList<PageIr> pages, IReadOnlyList<PageIr> userControls,
        IReadOnlyList<MasterPageIr> masterPages, string projectDir, string appName = "angular-shell", Action<string>? log = null)
    {
        if (pages.Count == 0 && userControls.Count == 0)
        {
            throw new ArgumentException("Nothing to generate: no pages or user controls.");
        }

        _projectDir = projectDir;
        foreach (var dir in new[] { "src/app", "src/components", "src/models", "src/services" })
        {
            Directory.CreateDirectory(Path.Combine(projectDir, dir));
        }
        var vendored = _installer.Install(projectDir);

        var all = pages.Concat(userControls).ToList();
        var bareNameCounts = ReactProjectGenerator.BuildBareNameCounts(all);
        var componentNameMap = ReactProjectGenerator.BuildComponentNameMap(all);
        var controlIndex = ReactProjectGenerator.BuildUserControlIndex(userControls);
        var knownRoutes = RoutePathResolver.BuildKnownPages(pages, userControls, masterPages, bareNameCounts);
        string NameOf(PageIr ir) => ReactProjectGenerator.ResolveComponentName(ir, bareNameCounts, componentNameMap);

        AngularBuildOptions Options(bool isLayout = false, string? primary = null) => new()
        {
            KnownRoutes = knownRoutes,
            UserControls = controlIndex,
            ComponentNameOf = NameOf,
            IsLayout = isLayout,
            PrimaryPlaceholderId = primary,
            Theme = _theme,
        };

        // 1. Shared layouts, one per distinct master page.
        var layouts = new List<(string Name, string MasterName)>();
        var generatedLayouts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var master in masterPages)
        {
            var layoutName = NameCasing.SanitizePageName(master.Name) + "Layout";
            if (!generatedLayouts.Add(layoutName)) continue;
            var primary = ReactProjectGenerator.DeterminePrimaryPlaceholder(pages, master.Name);
            var pseudoIr = new PageIr { Name = master.Name, RootControl = master.RootControl, Navigations = master.Navigations };
            // Same frame as React's MasterLayoutFileBuilder (Bootstrap navbar + outlet + footer) so both targets
            // look alike at first sight; the master's own markup is not replayed (React doesn't either).
            Write($"src/components/{NameCasing.ToKebabCase(layoutName)}.component.ts", AngularLayoutBuilder.Build(layoutName, master.Name, knownRoutes));
            layouts.Add((layoutName, master.Name));
        }
        var primaryLayout = layouts.Select(l => l.Name).FirstOrDefault();
        var layoutByMaster = layouts.ToDictionary(l => l.MasterName, l => l.Name, StringComparer.OrdinalIgnoreCase);

        // 2. Pages and 3. user controls (each is also routable on its own).
        var entries = new List<PageRouteEntry>();
        foreach (var ir in pages)
        {
            var name = NameOf(ir);
            GenerateComponent(name, ir, Options(), runModelDiscovery: true, log);

            string? layout = !string.IsNullOrEmpty(ir.MasterPageName) && layoutByMaster.TryGetValue(ir.MasterPageName, out var l) ? l : primaryLayout;
            var collision = bareNameCounts.GetValueOrDefault(NameCasing.SanitizePageName(ir.Name)) > 1;
            var route = collision ? RoutePathResolver.ForQualifiedPage(ir) : RoutePathResolver.ForPage(ir.Name);
            entries.Add(new PageRouteEntry(name, route, layout, RoutePathResolver.GetRouteAliases(ir, route)));
        }

        var controlEntries = new List<PageRouteEntry>();
        foreach (var ir in userControls)
        {
            var name = NameOf(ir);
            GenerateComponent(name, ir, Options(), runModelDiscovery: true, log);
            var route = RoutePathResolver.ForControl(ir, bareNameCounts);
            controlEntries.Add(new PageRouteEntry(name, route, primaryLayout, RoutePathResolver.GetControlRouteAliases(ir, route)));
        }

        // 4. Routes, index, shell scaffold.
        var (routesTs, defaultRoute) = BuildRoutes(entries, controlEntries, masterPages, layouts);
        Write("src/app/app.routes.ts", routesTs);
        Write("src/components/pages-index.component.ts", BuildIndexTs(entries, controlEntries, layouts, masterPages));
        Write("src/app/app.component.ts", AngularStaticFiles.ShellAppComponentTs);
        Write("src/app/app.config.ts", AngularStaticFiles.AppConfigTs);
        Write("src/main.ts", AngularStaticFiles.MainTs);
        Write("src/index.html", AngularStaticFiles.IndexHtml(appName));
        Write("src/styles.css", AngularStaticFiles.StylesCssFor(_theme));
        Write("theme.profile.json", _theme.ToJson());
        Write("src/env.js", AngularStaticFiles.EnvJs);
        Write("src/services/repository.ts", StaticFiles.RepositoryForAngular);
        Write("src/services/format.ts", FormatHelpers.TypeScript);
        Write("src/services/control-state.ts", AngularStaticFiles.ControlStateTs);
        Write("src/state/server-state.ts", AngularStaticFiles.ServerStateTs);
        StaticFiles.WriteStateKit(_projectDir, "angular");
        Write("package.json", AngularStaticFiles.PackageJson(appName, vendored, _theme));
        Write("angular.json", AngularStaticFiles.AngularJson(appName, _theme));
        Write("tsconfig.json", AngularStaticFiles.TsConfig);
        Write("tsconfig.app.json", AngularStaticFiles.TsConfigApp);
        Write(".gitignore", AngularStaticFiles.GitIgnore);
        Write("README.md", BuildReadme(entries, controlEntries, layouts, defaultRoute, vendored));

        return new AngularShellResult(projectDir, pages.Count, userControls.Count, layouts.Count, defaultRoute, _warnings);
    }

    // ───────────────────────── components ─────────────────────────

    private void GenerateComponent(string name, PageIr ir, AngularBuildOptions options, bool runModelDiscovery, Action<string>? log)
    {
        var kebab = NameCasing.ToKebabCase(name);
        // WFM_TRACE=1: log each component as it starts, so a slow or stuck one is identifiable from the run log.
        if (Environment.GetEnvironmentVariable("WFM_TRACE") == "1") log?.Invoke($"   → {name}");
        try
        {
            var ctx = new GenerationContext(name) { KnownPageRoutes = options.KnownRoutes, UsesExtras = _installer.ProvidesExtras("angular"), UsesLists = _installer.ProvidesLists("angular") };
            if (runModelDiscovery && ir.RootControl is not null)
            {
                GridViewRenderer.DiscoverModel(ir.RootControl.Children, ctx);
                ModelInference.Apply(ctx);
                DisambiguateEntity(ctx, name);
            }

            var result = new AngularPageBuilder(ir, ctx, options).Build($"{name}Component", $"app-{kebab}");
            Write($"src/components/{kebab}.component.ts", result.ComponentTs);
            Write($"src/components/{kebab}.component.html", result.TemplateHtml);

            if (ctx.EntityName is not null)
            {
                var camel = ReactProjectGenerator.ToCamel(ctx.EntityName);
                Write($"src/models/{ctx.EntityName}.ts", ModelFileBuilder.Build(ctx));
                Write($"src/services/{camel}MockData.ts", MockDataFileBuilder.Build(ctx));
                Write($"src/services/{camel}Service.ts", ServiceFileBuilder.Build(ctx));
            }

            foreach (var tag in result.Unmapped) _unmappedTotals[tag] = _unmappedTotals.GetValueOrDefault(tag) + 1;
            foreach (var note in result.Notes) _noteTotals[note] = _noteTotals.GetValueOrDefault(note) + 1;
        }
        catch (Exception ex)
        {
            // "Everything must render": a page that can't be generated becomes a visibly marked placeholder.
            var message = $"{name}: generation failed ({ex.GetType().Name}: {ex.Message})";
            _warnings.Add(message);
            log?.Invoke($"   ⚠️  {message}");
            Write($"src/components/{kebab}.component.ts",
                "import { Component } from '@angular/core';\n\n" +
                $"@Component({{ selector: 'app-{kebab}', standalone: true, template: `<div data-unmapped=\"{name}\">TODO: {name} could not be generated — see the migration log.</div>` }})\n" +
                $"export class {name}Component {{}}\n");
            Write($"src/components/{kebab}.component.html", "");
        }
    }

    /// <summary>Two pages can infer the same entity name with different fields; the second gets a
    /// page-qualified name instead of silently overwriting the first's model, mock data and service.</summary>
    private void DisambiguateEntity(GenerationContext ctx, string componentName)
    {
        if (ctx.EntityName is null) return;
        var signature = string.Join(";", ctx.ModelFields.Select(f => $"{f.CamelName}:{f.TsType}"));
        var entity = ctx.EntityName;
        if (_entitySignatures.TryGetValue(entity, out var existing) && existing != signature)
        {
            entity = componentName + entity;
            var n = 2;
            while (_entitySignatures.TryGetValue(entity, out var other) && other != signature) entity = $"{componentName}{ctx.EntityName}{n++}";
        }
        _entitySignatures[entity] = signature;
        ctx.EntityName = entity;
    }

    // ───────────────────────── routing ─────────────────────────

    private static string RoutePath(string route) => route.Trim().TrimStart('/');

    private static (string Ts, string DefaultRoute) BuildRoutes(IReadOnlyList<PageRouteEntry> pages, IReadOnlyList<PageRouteEntry> controls,
        IReadOnlyList<MasterPageIr> masters, IReadOnlyList<(string Name, string MasterName)> layouts)
    {
        // Same landing-page convention as the React shell: Default → DefaultPage → Home → Index → Main → Login → root → first page.
        var landing = pages.FirstOrDefault(p => string.Equals(p.PageName, "Default", StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => string.Equals(p.PageName, "DefaultPage", StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => string.Equals(p.PageName, "Home", StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => string.Equals(p.PageName, "Index", StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => string.Equals(p.PageName, "Main", StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => string.Equals(p.PageName, "Login", StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => p.RoutePath is "/" or "/default" or "/home")
            ?? pages.FirstOrDefault();
        var defaultRoute = landing is null ? "pages" : RoutePath(landing.RoutePath);

        var all = pages.Concat(controls).ToList();
        var sb = new StringBuilder();
        sb.Append("import { Routes } from '@angular/router';\n");
        sb.Append("import { PagesIndexComponent } from '../components/pages-index.component';\n");
        foreach (var l in layouts.Select(l => l.Name).Distinct())
            sb.Append($"import {{ {l}Component }} from '../components/{NameCasing.ToKebabCase(l)}.component';\n");
        foreach (var p in all.DistinctBy(p => p.PageName))
            sb.Append($"import {{ {p.PageName}Component }} from '../components/{NameCasing.ToKebabCase(p.PageName)}.component';\n");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "", "pages" };
        var aliasRoutes = new List<string>();
        string Unique(string path)
        {
            if (seen.Add(path)) return path;
            var n = 2;
            while (!seen.Add($"{path}-{n}")) n++;
            return $"{path}-{n}";
        }
        string Entry(PageRouteEntry p, string indent)
        {
            var path = Unique(RoutePath(p.RoutePath));
            foreach (var alias in p.Aliases ?? new List<string>())
            {
                var a = RoutePath(alias);
                if (a.Length > 0 && !a.Contains(':') && !a.Contains('*') && seen.Add(a))
                    aliasRoutes.Add($"  {{ path: {Ts(a)}, pathMatch: 'full', redirectTo: '/{path}' }},");
            }
            return $"{indent}{{ path: {Ts(path)}, component: {p.PageName}Component, title: {Ts(p.PageName)} }},";
        }

        var body = new StringBuilder();
        foreach (var group in all.GroupBy(p => p.LayoutComponentName))
        {
            if (group.Key is null)
            {
                foreach (var p in group) body.Append(Entry(p, "  ")).Append('\n');
            }
            else
            {
                body.Append($"  {{\n    path: '',\n    component: {group.Key}Component,\n    children: [\n");
                foreach (var p in group) body.Append(Entry(p, "      ")).Append('\n');
                body.Append("    ],\n  },\n");
            }
        }

        sb.Append("\nexport const routes: Routes = [\n");
        sb.Append($"  {{ path: '', pathMatch: 'full', redirectTo: {Ts(defaultRoute)} }},\n");
        sb.Append("  { path: 'pages', component: PagesIndexComponent, title: 'All pages' },\n");
        foreach (var l in layouts)
        {
            var path = "layouts/" + NameCasing.ToKebabCase(NameCasing.SanitizePageName(l.MasterName));
            if (seen.Add(path)) sb.Append($"  {{ path: {Ts(path)}, component: {l.Name}Component, title: {Ts(l.Name)} }},\n");
        }
        sb.Append(body);
        foreach (var a in aliasRoutes) sb.Append(a).Append('\n');
        sb.Append("  { path: '**', redirectTo: 'pages' },\n];\n");
        return (sb.ToString(), defaultRoute);
    }

    private static string Ts(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    // ───────────────────────── index page, README ─────────────────────────

    private static string BuildIndexTs(IReadOnlyList<PageRouteEntry> pages, IReadOnlyList<PageRouteEntry> controls,
        IReadOnlyList<(string Name, string MasterName)> layouts, IReadOnlyList<MasterPageIr> masters)
    {
        string Items(IEnumerable<(string Name, string Route)> items) =>
            string.Join(",\n", items.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Select(i => $"    {{ name: {Ts(i.Name)}, route: {Ts("/" + RoutePath(i.Route))} }}"));
        var layoutItems = layouts.Select(l => (l.Name, "/layouts/" + NameCasing.ToKebabCase(NameCasing.SanitizePageName(l.MasterName))));

        return
            "import { Component } from '@angular/core';\n" +
            "import { FormsModule } from '@angular/forms';\n" +
            "import { RouterLink } from '@angular/router';\n\n" +
            "interface Entry { name: string; route: string; }\n\n" +
            "/** Lists every generated page, user control and layout so each can be opened on its own. */\n" +
            "@Component({\n  selector: 'app-pages-index',\n  standalone: true,\n  imports: [FormsModule, RouterLink],\n  template: `\n" +
            "    <h1>All pages</h1>\n" +
            "    <input type=\"search\" class=\"form-control\" placeholder=\"Filter by name…\" [(ngModel)]=\"filter\" [ngModelOptions]=\"{standalone: true}\" />\n" +
            "    @for (group of groups; track group.title) {\n" +
            "      <h2>{{ group.title }} ({{ visible(group.items).length }})</h2>\n" +
            "      <ul class=\"wfm-index\">\n" +
            "        @for (item of visible(group.items); track item.route) {\n" +
            "          <li><a [routerLink]=\"item.route\">{{ item.name }}</a> <small>{{ item.route }}</small></li>\n" +
            "        }\n" +
            "      </ul>\n" +
            "    }\n  `,\n})\n" +
            "export class PagesIndexComponent {\n  filter = '';\n\n  groups: { title: string; items: Entry[] }[] = [\n" +
            $"    {{ title: 'Pages', items: [\n{Items(pages.Select(p => (p.PageName, p.RoutePath)))}\n    ] }},\n" +
            $"    {{ title: 'User controls', items: [\n{Items(controls.Select(p => (p.PageName, p.RoutePath)))}\n    ] }},\n" +
            $"    {{ title: 'Layouts (master pages)', items: [\n{Items(layoutItems)}\n    ] }},\n" +
            "  ];\n\n  visible(items: Entry[]): Entry[] {\n    const f = this.filter.trim().toLowerCase();\n    return f ? items.filter((i) => i.name.toLowerCase().includes(f) || i.route.includes(f)) : items;\n  }\n}\n";
    }

    private string BuildReadme(IReadOnlyList<PageRouteEntry> pages, IReadOnlyList<PageRouteEntry> controls,
        IReadOnlyList<(string Name, string MasterName)> layouts, string defaultRoute, IReadOnlyDictionary<string, string> vendored)
    {
        var sb = new StringBuilder();
        sb.Append("# Angular app shell (generated)\n\n");
        sb.Append("Generated by the Angular engine (**Phase 2 — app shell**). Every page and user control is a standalone component with its own route; ");
        sb.Append("master pages are shared layouts with a `<router-outlet>`. UI controls are the vendored `@wf-controls` packages ");
        sb.Append("(" + string.Join(", ", vendored.Values.Select(v => $"`{v}`")) + ").\n\n");
        sb.Append("## Run it\n\n```\nnpm install\nnpm start\n```\n\n");
        sb.Append($"Requires Node 20+ and Angular 21.2+. The app opens on `/{defaultRoute}`; `/pages` lists every generated page, control and layout.\n\n");
        sb.Append($"## Contents\n\n- {pages.Count} page(s), {controls.Count} user control(s), {layouts.Count} layout(s)\n\n");
        sb.Append("## What's real vs. mocked vs. deferred\n\n");
        sb.Append("- Control structure, routing, layouts and user-control composition are deterministic translations of the IR.\n");
        sb.Append("- All data is in-memory mock data (`src/services/`). Set `WFM_USE_MOCK_DATA` to `'false'` in `src/env.js` to call the generated .NET Web API.\n");
        sb.Append("- Code-behind business logic is **not** translated to client TypeScript: handlers are stubs carrying the original C# as a comment.\n");
        sb.Append("- Authentication is an explicit mock (`demo` / `demo`) — not production security (real auth maps in V3.0).\n");
        sb.Append("- Attributes on a user-control tag are not passed to the component yet; `Page_Load` is a review-marked stub; grid template columns are placeholders.\n\n");

        sb.Append("## Controls that used the generic fallback wrapper\n\n");
        if (_unmappedTotals.Count == 0) sb.Append("None.\n");
        foreach (var (tag, count) in _unmappedTotals.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal))
            sb.Append($"- `{tag}` — {count} use(s), rendered as `<div data-unmapped=\"{tag}\">`.\n");

        if (_noteTotals.Count > 0)
        {
            sb.Append("\n## Known gaps\n\n");
            foreach (var (note, count) in _noteTotals.OrderByDescending(kv => kv.Value).Take(40))
                sb.Append($"- {note}{(count > 1 ? $" (×{count})" : "")}\n");
        }
        if (_warnings.Count > 0)
        {
            sb.Append("\n## Pages that failed to generate (placeholders written)\n\n");
            foreach (var w in _warnings) sb.Append($"- {w}\n");
        }
        return sb.ToString();
    }

    private void Write(string relativePath, string content)
    {
        var path = Path.Combine(_projectDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
