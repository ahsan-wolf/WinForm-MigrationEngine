using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// V1.0 React generator (versioned-scope.md, stages 1-4/6-8). Deterministic, rule-based — no LLM
/// involved. Drives entirely off <see cref="ControlNodeIr.TagName"/>/<see cref="ControlNodeIr.Attributes"/>
/// and generic naming/type-inference heuristics, never off a specific control Id or page name, so
/// the same code path works for any <see cref="PageIr"/> matching the schema in CLAUDE.md.
/// Stage 5/5a (method-body/database translation) never runs here — every method is a
/// preserved-comment stub, unconditionally, per V1.0 scope.
/// </summary>
public class ReactProjectGenerator
{
    public string Theme { get; }

    /// <summary>Presentation template selector (TASK_bootstrap-template.md) — `"default"` (today's
    /// bare-HTML + inline-style theme, unchanged) or `"bootstrap"`. Orthogonal to <see cref="Theme"/>:
    /// theme.config.ts's color/spacing tokens still apply on top of whichever template is active.
    /// Never let control-mapping code branch on this directly — only the small set of Template*
    /// style helpers do, so swapping templates never requires touching structure code.</summary>
    public string Template { get; }

    /// <summary>Opt-in Stage 5/5a switch (versioned-scope.md, TASK_v2-translation-wiring.md).
    /// Default <see langword="false"/> — V1.0's unconditional preserved-comment stub behavior is
    /// unchanged unless a caller explicitly asks for this. Never flip this default.</summary>
    private readonly bool _enableLogicTranslation;

    /// <summary>Explicit translator instance for callers that want to control its <see cref="LlmRegistry"/>
    /// (e.g. tests, or a caller pointed at a non-default config directory). When
    /// <see cref="_enableLogicTranslation"/> is on and this is null, one is lazily built from
    /// <c>llm-config/</c> at the repo root the first time it's needed.</summary>
    private readonly MethodBodyTranslator? _logicTranslator;
    private MethodBodyTranslator? _resolvedLogicTranslator;

    /// <summary>Path to a webforms-ts-controls <c>deployment</c> folder (or null to use the
    /// <c>WFM_WFCONTROLS_DEPLOYMENT</c> env var). When resolvable, the tarballs are vendored into the
    /// output and generated code imports the published library; otherwise the engine's embedded copy
    /// is written instead, with a warning — a run never fails only because the package is missing.</summary>
    public string? WfControlsDeployment { get; init; }

    /// <summary>Template columns that share a header (or have none) must still get distinct keys: the
    /// library keys header cells and dispatches template renderers by column key.</summary>
    internal static string UniqueTemplateKey(HashSet<string> used, string key)
    {
        var candidate = key;
        for (var n = 2; !used.Add(candidate); n++)
        {
            candidate = key + n;
        }
        return candidate;
    }

    private WfControlsPackageInstaller? _installer;
    private bool _installerResolved;

    /// <summary>Whether the packages can be vendored (deployment folder resolvable). Resolved once per generator.</summary>
    private bool PackagesAvailable
    {
        get
        {
            if (!_installerResolved)
            {
                _installerResolved = true;
                try { _installer = new WfControlsPackageInstaller(WfControlsDeployment); }
                catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException)
                {
                    Console.WriteLine($"⚠️  @wf-controls packages not used ({ex.Message}) — writing the embedded copy under src/wf-controls instead.");
                }
            }
            return _installer is not null;
        }
    }

    /// <summary>Whether the deployment also ships @wf-controls/extras + extras-react (DualList, SqlWhereBuilder).</summary>
    private bool ExtrasAvailable => PackagesAvailable && _installer!.ProvidesExtras("react");

    /// <summary>Whether the deployment also ships @wf-controls/lists + lists-react (DropDownList, ListBox, DetailsView, FormView).</summary>
    private bool ListsAvailable => PackagesAvailable && _installer!.ProvidesLists("react");

    /// <summary>Vendors the packages into <paramref name="projectDir"/>, or returns null (embedded fallback).</summary>
    private IReadOnlyDictionary<string, string>? TryVendorWfControls(string projectDir)
    {
        if (!PackagesAvailable)
        {
            return null;
        }
        try
        {
            return _installer!.InstallReact(projectDir);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException or FileNotFoundException)
        {
            Console.WriteLine($"⚠️  @wf-controls packages not used ({ex.Message}) — writing the embedded copy under src/wf-controls instead.");
            return null;
        }
    }

    public ReactProjectGenerator(string theme = "default", bool enableLogicTranslation = false, MethodBodyTranslator? logicTranslator = null, string template = "default")
    {
        Theme = theme;
        _enableLogicTranslation = enableLogicTranslation;
        _logicTranslator = logicTranslator;
        Template = template;
    }

    /// <summary>Lazily resolves the translator to use for this run. Never throws — an unreachable
    /// Ollama endpoint or missing llm-config directory degrades to MethodBodyTranslator's own
    /// guaranteed fallback (original C# as a comment), not a generation failure (CLAUDE.md's
    /// "everything must render" rule applies here too).</summary>
    private MethodBodyTranslator? ResolveLogicTranslator()
    {
        if (!_enableLogicTranslation)
        {
            return null;
        }
        if (_logicTranslator is not null)
        {
            return _logicTranslator;
        }
        return _resolvedLogicTranslator ??= new MethodBodyTranslator(
            new LlmRegistry().RegisterClient(new OllamaLlmClient()).LoadFromDirectory(ResolveLlmConfigDir()));
    }

    private static string ResolveLlmConfigDir()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "WebFormsMigrator.sln")))
        {
            dir = Directory.GetParent(dir)?.FullName;
        }
        return Path.Combine(dir ?? Directory.GetCurrentDirectory(), "llm-config");
    }

    public static PageIr LoadIr(string irFilePath)
    {
        var json = File.ReadAllText(irFilePath);
        return JsonSerializer.Deserialize<PageIr>(json)
            ?? throw new InvalidOperationException($"'{irFilePath}' did not deserialize to a PageIr.");
    }

    /// <summary>Loads a `.master`-derived <see cref="MasterPageIr"/> (TASK_master-page-layout.md
    /// Part 2b), symmetric with <see cref="LoadIr"/> — the generator only ever consumes committed
    /// IR JSON, never raw markup or <c>AspxParser</c> directly.</summary>
    public static MasterPageIr LoadMasterPageIr(string irFilePath)
    {
        var json = File.ReadAllText(irFilePath);
        return JsonSerializer.Deserialize<MasterPageIr>(json)
            ?? throw new InvalidOperationException($"'{irFilePath}' did not deserialize to a MasterPageIr.");
    }

    /// <summary>Generates a runnable React project for <paramref name="ir"/> under
    /// <paramref name="outputRootDir"/>/&lt;PageName&gt;/. Single-page entry point — the only "other
    /// page" this run knows about is <paramref name="ir"/> itself, so any navigation targeting a page
    /// outside this call degrades to the "not found in this generation batch" TODO (see
    /// <see cref="GenerateBatch"/> for the multi-page case where cross-page links actually resolve).
    /// <paramref name="userControls"/> — other .ascx IR documents available for custom-control
    /// composition (CLAUDE.md); a referenced control not present here falls back to the generic
    /// unmapped wrapper rather than guessing.</summary>
    public string Generate(PageIr ir, string outputRootDir, IReadOnlyList<PageIr>? userControls = null, IReadOnlyDictionary<string, int>? bareNameCounts = null)
    {
        var pageName = bareNameCounts is null ? NameCasing.SanitizePageName(ir.Name) : ResolveComponentName(ir, bareNameCounts);
        var projectDir = Path.Combine(outputRootDir, pageName);
        var availableUserControls = BuildUserControlIndex(userControls ?? Array.Empty<PageIr>());
        var generatedComponentNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var ctx = GeneratePageArtifacts(ir, projectDir, RoutePathResolver.BuildKnownPages(new[] { ir }), false, availableUserControls, generatedComponentNames, bareNameCounts);

        File.WriteAllText(Path.Combine(projectDir, "src", "state", "sessionState.ts"), StaticFiles.SessionState);
        Directory.CreateDirectory(Path.Combine(projectDir, "src", "state"));
        File.WriteAllText(Path.Combine(projectDir, "src", "state", "serverState.ts"), StaticFiles.ServerStateReact);
        StaticFiles.WriteStateKit(projectDir, "react");
        File.WriteAllText(Path.Combine(projectDir, "src", "auth", "mockAuth.ts"), StaticFiles.MockAuth);
        File.WriteAllText(Path.Combine(projectDir, "src", "theme", "theme.config.ts"), StaticFiles.ThemeConfig(Theme, ThemeProfile.ForTemplate(Template)));
        File.WriteAllText(Path.Combine(projectDir, "theme.profile.json"), ThemeProfile.ForTemplate(Template).ToJson());
        File.WriteAllText(Path.Combine(projectDir, "src", "components", "ErrorBoundary.tsx"), StaticFiles.ErrorBoundaryTsx);
        var vendored = TryVendorWfControls(projectDir);
        StaticFiles.WriteWfControls(projectDir, usePackages: vendored is not null, useExtras: vendored?.ContainsKey("extras-react") == true, useLists: vendored?.ContainsKey("lists-react") == true);
        Directory.CreateDirectory(Path.Combine(projectDir, "src", "services"));
        File.WriteAllText(Path.Combine(projectDir, "src", "services", "repository.ts"), StaticFiles.Repository);
        File.WriteAllText(Path.Combine(projectDir, "src", "services", "boundary.ts"), ServiceBoundary.TypeScript);
        File.WriteAllText(Path.Combine(projectDir, ".env.example"), StaticFiles.EnvExample);
        var includeBootstrap = Template == "bootstrap";
        File.WriteAllText(Path.Combine(projectDir, "src", "main.tsx"), StaticFiles.MainTsx(pageName, includeBootstrap, vendored is not null));
        File.WriteAllText(Path.Combine(projectDir, "index.html"), StaticFiles.IndexHtml(pageName));
        File.WriteAllText(Path.Combine(projectDir, "vite.config.ts"), StaticFiles.ViteConfig);
        File.WriteAllText(Path.Combine(projectDir, "tsconfig.json"), StaticFiles.TsConfig);
        File.WriteAllText(Path.Combine(projectDir, "package.json"), StaticFiles.PackageJson(pageName, ctx.UsesRouterLink || ctx.UsesRouterNavigate, includeBootstrap, vendored));
        File.WriteAllText(Path.Combine(projectDir, "README.md"), ReadmeBuilder.Build(ir, ctx, "React", Theme));
        if (_enableLogicTranslation) WebFormsMigrator.Translation.HelperModuleBuilder.Apply(projectDir);

        return projectDir;
    }

    /// <summary>Generates one shared React Router app covering every page in <paramref name="irs"/> —
    /// the "folder-of-.aspx" scenario (SKILL.md Step 1). A single project is required, not one project
    /// per page, because React Router routes only make sense within one running app: a
    /// <c>CrossPagePostBack</c>/<c>Url</c> navigation from page A has to land on a route that page B's
    /// own component is actually mounted on. Route paths are derived once via
    /// <see cref="RoutePathResolver"/> and shared by every page's per-control navigation rendering, so
    /// route generation (this method) and per-entry link/navigate generation always agree.</summary>
    public string GenerateBatch(IReadOnlyList<PageIr> irs, string outputRootDir, IReadOnlyList<PageIr>? userControls = null, IReadOnlyList<MasterPageIr>? masterPages = null)
    {
        if (irs.Count == 0)
        {
            throw new ArgumentException("GenerateBatch requires at least one PageIr.", nameof(irs));
        }

        var allUserControls = (userControls ?? Array.Empty<PageIr>()).ToList();
        var allMasterPages = (masterPages ?? Array.Empty<MasterPageIr>()).ToList();
        var allIrs = irs.Concat(allUserControls).ToList();

        var bareNameCounts = BuildBareNameCounts(allIrs);
        var componentNameMap = BuildComponentNameMap(allIrs);
        var knownPageRoutes = RoutePathResolver.BuildKnownPages(irs, allUserControls, allMasterPages, bareNameCounts);
        var postBackTargetKeys = RoutePathResolver.BuildCrossPagePostBackTargetKeys(irs);
        var availableUserControls = BuildUserControlIndex(allUserControls);
        var generatedComponentNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var masterPagesByName = new Dictionary<string, MasterPageIr>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in allMasterPages)
        {
            masterPagesByName[m.Name] = m;
        }
        var layoutComponentNames = new List<string>();
        var generatedLayoutNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var masterIr in allMasterPages)
        {
            var layoutComponentName = NameCasing.SanitizePageName(masterIr.Name) + "Layout";
            if (generatedLayoutNames.Add(layoutComponentName))
            {
                var primaryPlaceholderId = DeterminePrimaryPlaceholder(irs, masterIr.Name);
                GenerateMasterLayoutArtifacts(masterIr, layoutComponentName, outputRootDir, knownPageRoutes, primaryPlaceholderId);
                layoutComponentNames.Add(layoutComponentName);
            }
        }
        var primaryLayout = layoutComponentNames.FirstOrDefault();

        var pageEntries = new List<PageRouteEntry>();

        // 1. Generate all ASPX pages
        foreach (var ir in irs)
        {
            var pageName = ResolveComponentName(ir, bareNameCounts, componentNameMap);
            var isPostBackTarget = postBackTargetKeys.Contains(RoutePathResolver.NormalizeKey(ir.Name));
            var ctx = GeneratePageArtifacts(ir, outputRootDir, knownPageRoutes, isPostBackTarget, availableUserControls, generatedComponentNames, bareNameCounts, componentNameMap);

            string? layoutComponentName = null;
            if (!string.IsNullOrEmpty(ir.MasterPageName) && masterPagesByName.TryGetValue(ir.MasterPageName, out var masterIr))
            {
                layoutComponentName = NameCasing.SanitizePageName(masterIr.Name) + "Layout";
            }
            else if (primaryLayout is not null)
            {
                layoutComponentName = primaryLayout;
            }

            var isCollision = bareNameCounts.GetValueOrDefault(NameCasing.SanitizePageName(ir.Name)) > 1;
            var routePath = isCollision ? RoutePathResolver.ForQualifiedPage(ir) : RoutePathResolver.ForPage(ir.Name);
            var aliases = RoutePathResolver.GetRouteAliases(ir, routePath);
            pageEntries.Add(new PageRouteEntry(pageName, routePath, layoutComponentName, aliases));
        }

        // 2. Generate all ASCX User Controls into src/components/ and register routes
        foreach (var controlIr in allUserControls)
        {
            var controlName = ResolveComponentName(controlIr, bareNameCounts, componentNameMap);
            if (generatedComponentNames.Add(controlName))
            {
                GeneratePageArtifacts(controlIr, outputRootDir, knownPageRoutes, false, availableUserControls, generatedComponentNames, bareNameCounts, componentNameMap);
            }

            var controlRoute = RoutePathResolver.ForControl(controlIr, bareNameCounts);
            var controlAliases = RoutePathResolver.GetControlRouteAliases(controlIr, controlRoute);
            pageEntries.Add(new PageRouteEntry(controlName, controlRoute, primaryLayout, controlAliases));
        }

        // 3. Generate Master Page layout preview components and routes
        foreach (var masterIr in allMasterPages)
        {
            var layoutComponentName = NameCasing.SanitizePageName(masterIr.Name) + "Layout";
            var masterRoute = RoutePathResolver.ForMaster(masterIr);
            var previewComponentName = NameCasing.SanitizePageName(masterIr.Name) + "Preview";
            if (generatedComponentNames.Add(previewComponentName))
            {
                GenerateMasterPreviewComponent(masterIr, previewComponentName, outputRootDir);
            }
            pageEntries.Add(new PageRouteEntry(previewComponentName, masterRoute, layoutComponentName));
        }

        File.WriteAllText(Path.Combine(outputRootDir, "src", "state", "sessionState.ts"), StaticFiles.SessionState);
        Directory.CreateDirectory(Path.Combine(outputRootDir, "src", "state"));
        File.WriteAllText(Path.Combine(outputRootDir, "src", "state", "serverState.ts"), StaticFiles.ServerStateReact);
        StaticFiles.WriteStateKit(outputRootDir, "react");
        File.WriteAllText(Path.Combine(outputRootDir, "src", "auth", "mockAuth.ts"), StaticFiles.MockAuth);
        File.WriteAllText(Path.Combine(outputRootDir, "src", "theme", "theme.config.ts"), StaticFiles.ThemeConfig(Theme, ThemeProfile.ForTemplate(Template)));
        File.WriteAllText(Path.Combine(outputRootDir, "theme.profile.json"), ThemeProfile.ForTemplate(Template).ToJson());
        File.WriteAllText(Path.Combine(outputRootDir, "src", "App.tsx"), AppRouterBuilder.Build(pageEntries));
        File.WriteAllText(Path.Combine(outputRootDir, "src", "components", "ErrorBoundary.tsx"), StaticFiles.ErrorBoundaryTsx);
        var batchVendored = TryVendorWfControls(outputRootDir);
        StaticFiles.WriteWfControls(outputRootDir, usePackages: batchVendored is not null, useExtras: batchVendored?.ContainsKey("extras-react") == true, useLists: batchVendored?.ContainsKey("lists-react") == true);
        Directory.CreateDirectory(Path.Combine(outputRootDir, "src", "services"));
        File.WriteAllText(Path.Combine(outputRootDir, "src", "services", "repository.ts"), StaticFiles.Repository);
        File.WriteAllText(Path.Combine(outputRootDir, "src", "services", "boundary.ts"), ServiceBoundary.TypeScript);
        File.WriteAllText(Path.Combine(outputRootDir, ".env.example"), StaticFiles.EnvExample);
        var batchIncludeBootstrap = Template == "bootstrap";
        File.WriteAllText(Path.Combine(outputRootDir, "src", "main.tsx"), StaticFiles.MainTsxWithRouter(batchIncludeBootstrap, batchVendored is not null));
        File.WriteAllText(Path.Combine(outputRootDir, "index.html"), StaticFiles.IndexHtml("App"));
        File.WriteAllText(Path.Combine(outputRootDir, "vite.config.ts"), StaticFiles.ViteConfig);
        File.WriteAllText(Path.Combine(outputRootDir, "tsconfig.json"), StaticFiles.TsConfig);
        // A batch always contains cross-page navigation by definition (that's the point of routing
        // more than one page together), so react-router-dom is always a dependency here.
        File.WriteAllText(Path.Combine(outputRootDir, "package.json"), StaticFiles.PackageJson("App", includeRouter: true, includeBootstrap: batchIncludeBootstrap, vendored: batchVendored));
        var summaryPageEntries = pageEntries.Select(p => (p.PageName, p.RoutePath)).ToList();
        File.WriteAllText(Path.Combine(outputRootDir, "README.md"), ReadmeBuilder.BuildBatchSummary(summaryPageEntries, layoutComponentNames));
        if (_enableLogicTranslation) WebFormsMigrator.Translation.HelperModuleBuilder.Apply(outputRootDir);

        return outputRootDir;
    }

    private static void GenerateMasterPreviewComponent(MasterPageIr masterIr, string previewComponentName, string outputRootDir)
    {
        var sb = new StringBuilder();
        sb.Append("import React from 'react';\n\n");
        sb.Append($"export default function {previewComponentName}() {{\n");
        sb.Append("  return (\n");
        sb.Append("    <div className=\"container py-4\">\n");
        sb.Append("      <div className=\"card shadow-sm border-0\">\n");
        sb.Append("        <div className=\"card-body\">\n");
        sb.Append($"          <h2 className=\"card-title text-primary\">Master Page: {masterIr.Name}</h2>\n");
        sb.Append("          <p className=\"text-muted\">This layout provides the top navigation bar, side bars, and shared footer for nested content pages.</p>\n");
        sb.Append("          <hr />\n");
        sb.Append("          <div className=\"row\">\n");
        sb.Append("            <div className=\"col-md-6\">\n");
        sb.Append("              <h5>Declared ContentPlaceHolders:</h5>\n");
        sb.Append("              <ul className=\"list-group mb-3\">\n");
        foreach (var ph in masterIr.ContentPlaceHolderIds)
        {
            sb.Append($"                <li className=\"list-group-item d-flex justify-content-between align-items-center\"><code>{ph}</code></li>\n");
        }
        if (masterIr.ContentPlaceHolderIds.Count == 0)
        {
            sb.Append("                <li className=\"list-group-item text-muted\">None declared</li>\n");
        }
        sb.Append("              </ul>\n");
        sb.Append("            </div>\n");
        sb.Append("            <div className=\"col-md-6\">\n");
        sb.Append("              <h5>Navigation Links Extracted:</h5>\n");
        sb.Append("              <ul className=\"list-group mb-3\">\n");
        foreach (var nav in masterIr.Navigations.Take(10))
        {
            sb.Append($"                <li className=\"list-group-item small\"><strong>{nav.SourceControlId}</strong> &rarr; <code>{nav.Target}</code></li>\n");
        }
        if (masterIr.Navigations.Count == 0)
        {
            sb.Append("                <li className=\"list-group-item text-muted\">None extracted</li>\n");
        }
        sb.Append("              </ul>\n");
        sb.Append("            </div>\n");
        sb.Append("          </div>\n");
        sb.Append("        </div>\n");
        sb.Append("      </div>\n");
        sb.Append("    </div>\n");
        sb.Append("  );\n");
        sb.Append("}\n");
        var previewSource = TagValidator.HealAndValidateJsx(sb.ToString());
        File.WriteAllText(Path.Combine(outputRootDir, "src", "components", $"{previewComponentName}.tsx"), previewSource);
    }

    /// <summary>Writes one shared layout component for a distinct master page (TASK_master-page-layout.md
    /// Part 2b) — its own controls go through the exact same rendering pipeline as any page's
    /// (<see cref="MasterLayoutFileBuilder"/>), including the exact same <see cref="NavigationRenderer"/>
    /// for its nav links, via a <see cref="GenerationContext"/> populated from
    /// <see cref="MasterPageIr.Navigations"/> the same way <see cref="GeneratePageArtifacts"/> already
    /// populates one from <see cref="PageIr.Navigations"/>.</summary>
    private void GenerateMasterLayoutArtifacts(MasterPageIr masterIr, string layoutComponentName, string outputRootDir, IReadOnlyDictionary<string, string> knownPageRoutes, string? primaryContentPlaceHolderId)
    {
        Directory.CreateDirectory(Path.Combine(outputRootDir, "src", "layouts"));
        var ctx = new GenerationContext(layoutComponentName)
        {
            UsesPackages = PackagesAvailable,
            UsesExtras = ExtrasAvailable,
            UsesLists = ListsAvailable,
            KnownPageRoutes = knownPageRoutes,
            Template = Template,
            HasPlaceholderFillInfo = true,
            PrimaryContentPlaceHolderId = primaryContentPlaceHolderId
        };
        foreach (var nav in masterIr.Navigations)
        {
            if (!ctx.Navigations.TryGetValue(nav.SourceControlId, out var list))
            {
                list = new List<NavigationIr>();
                ctx.Navigations[nav.SourceControlId] = list;
            }
            list.Add(nav);
        }

        var layoutSource = MasterLayoutFileBuilder.Build(layoutComponentName, masterIr, ctx);
        layoutSource = TagValidator.HealAndValidateJsx(layoutSource);
        File.WriteAllText(Path.Combine(outputRootDir, "src", "layouts", $"{layoutComponentName}.tsx"), layoutSource);
    }

    /// <summary>For each distinct master page name referenced in this batch, the one ContentPlaceHolder
    /// ID that should become the shared layout's real <c>&lt;Outlet /&gt;</c>, or <see langword="null"/>
    /// if none qualifies. A shared layout is a single generated file rendered once for every page on
    /// that master — react-router's <c>&lt;Outlet /&gt;</c> can only ever represent one such slot (it
    /// always renders the whole matched page element, not a named region of it), so at most one
    /// placeholder can correctly become a real Outlet, however many <c>ContentPlaceHolder</c>s the
    /// master markup declares.
    ///
    /// The placeholder chosen is whichever one the most pages on this master actually fill via real
    /// <c>asp:Content</c> — not a stricter "every page must fill it" requirement (confirmed live: a
    /// large real project's pages vary in which placeholders they override at all — 45 of a 60-page
    /// batch's pages filled the obvious body placeholder, not all of them — so requiring unanimity
    /// left *no* placeholder qualifying and silently dropped every page's body content). A tie on
    /// fill count is broken by whichever placeholder carries the most actual content across pages —
    /// a structural signal derived from the IR itself, not a guess based on any placeholder's name
    /// (CLAUDE.md's genericity rule).</summary>
    internal static string? DeterminePrimaryPlaceholder(IReadOnlyList<PageIr> irs, string masterName)
    {
        var pagesForMaster = irs.Where(ir => string.Equals(ir.MasterPageName, masterName, StringComparison.OrdinalIgnoreCase) && ir.RootControl is not null).ToList();
        if (pagesForMaster.Count == 0)
        {
            return null;
        }

        var fillCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var contentWeights = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var ir in pagesForMaster)
        {
            foreach (var child in ir.RootControl!.Children)
            {
                if (!string.Equals(child.TagName, "asp:content", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var placeholderId = child.Attributes
                    .FirstOrDefault(kv => string.Equals(kv.Key, "ContentPlaceHolderID", StringComparison.OrdinalIgnoreCase))
                    .Value;
                if (string.IsNullOrEmpty(placeholderId))
                {
                    continue;
                }
                fillCounts[placeholderId] = fillCounts.GetValueOrDefault(placeholderId) + 1;
                contentWeights[placeholderId] = contentWeights.GetValueOrDefault(placeholderId) + CountNodes(child);
            }
        }

        if (fillCounts.Count == 0)
        {
            return null;
        }
        var maxCount = fillCounts.Values.Max();
        return fillCounts.Where(kv => kv.Value == maxCount)
            .Select(kv => kv.Key)
            .OrderByDescending(id => contentWeights.GetValueOrDefault(id))
            .First();
    }

    private static int CountNodes(ControlNodeIr node)
    {
        var count = 1;
        foreach (var child in node.Children)
        {
            count += CountNodes(child);
        }
        return count;
    }

    /// <summary>Runs Stages 1-4/6 for a single page and writes only its component/model/service
    /// files into <paramref name="projectDir"/>/src/... — shared by both <see cref="Generate"/>
    /// (one page, one project) and <see cref="GenerateBatch"/> (many pages, one shared project).
    /// Also recursively generates any custom .ascx user-control component this page references
    /// (CLAUDE.md composition decision), deduplicated across the whole run via
    /// <paramref name="generatedComponentNames"/> so a control referenced from multiple pages is only
    /// written once, and guarded against reference cycles by marking a name generated before
    /// recursing into it.</summary>
    private GenerationContext GeneratePageArtifacts(
        PageIr ir,
        string projectDir,
        IReadOnlyDictionary<string, string> knownPageRoutes,
        bool isCrossPagePostBackTarget,
        IReadOnlyDictionary<string, PageIr> availableUserControls,
        HashSet<string> generatedComponentNames,
        IReadOnlyDictionary<string, int>? bareNameCounts = null,
        IReadOnlyDictionary<string, string>? componentNameMap = null)
    {
        var pageName = ResolveComponentName(ir, bareNameCounts, componentNameMap);
        generatedComponentNames.Add(pageName);
        ir = OverloadNormalizer.Normalized(ir);
        Directory.CreateDirectory(Path.Combine(projectDir, "src", "components"));
        Directory.CreateDirectory(Path.Combine(projectDir, "src", "models"));
        Directory.CreateDirectory(Path.Combine(projectDir, "src", "services"));
        Directory.CreateDirectory(Path.Combine(projectDir, "src", "state"));
        Directory.CreateDirectory(Path.Combine(projectDir, "src", "auth"));
        Directory.CreateDirectory(Path.Combine(projectDir, "src", "theme"));

        var ctx = new GenerationContext(pageName)
        {
            UsesPackages = PackagesAvailable,
            UsesExtras = ExtrasAvailable,
            UsesLists = ListsAvailable,
            KnownPageRoutes = knownPageRoutes,
            IsCrossPagePostBackTarget = isCrossPagePostBackTarget,
            AvailableUserControls = availableUserControls,
            EnableLogicTranslation = _enableLogicTranslation,
            LogicTranslator = ResolveLogicTranslator(),
            Template = Template,
            BareNameCounts = bareNameCounts,
            ComponentNameMap = componentNameMap
        };
        ctx.ApplyServerStateAnalysis(ir);
        foreach (var method in ir.Members.Where(m => m.Kind == MemberKind.Method))
        {
            ctx.OriginalMethodBodies[method.Name] = method.Body;
            ctx.MethodParameters[method.Name] = method.Parameters;
            ctx.MethodReturnTypes[method.Name] = method.Type;
        }
        foreach (var method in ir.Members.Where(m => m.Kind == MemberKind.Method && WebApi.ApiControllerBuilder.IsApiCandidateMethod(m, ir)))
        {
            ctx.ApiActionMethodNames.Add(method.Name);
        }
        // Context for the mechanical translator: the page's members, and which methods really exist as functions inside the component
        // (a workflow handler is declared by the handler wiring; a database-access method lives in a service, not the component).
        ctx.MemberIrs = ir.Members;
        foreach (var wf in ir.Workflows) if (!string.IsNullOrEmpty(wf.HandlerMethod)) ctx.WorkflowHandlerNames.Add(wf.HandlerMethod);
        if (_enableLogicTranslation)
        {
            var handlerNames = new HashSet<string>(ir.Workflows.Select(w => w.HandlerMethod), StringComparer.Ordinal);
            foreach (var method in ir.Members.Where(m => m.Kind == MemberKind.Method
                && !string.IsNullOrWhiteSpace(m.Body) && !handlerNames.Contains(m.Name) && !DatabaseAccessDetector.IsDatabaseAccess(m.Body)))
            {
                ctx.CallableMethodNames.Add(method.Name);
            }
        }
        foreach (var member in ir.Members.Where(m => m.Kind == MemberKind.Enum))
        {
            ctx.Enums.Add(member);
        }
        foreach (var nav in ir.Navigations)
        {
            if (!ctx.Navigations.TryGetValue(nav.SourceControlId, out var list))
            {
                list = new List<NavigationIr>();
                ctx.Navigations[nav.SourceControlId] = list;
            }
            list.Add(nav);
        }
        // Populated from the whole tree, not just the chosen main-content subtree — an inline
        // expression can reference a control (e.g. a hidden field or a button) declared in a
        // sibling asp:Content region, mirroring the same "don't assume it's reachable" lesson
        // already learned from orphaned <script> blocks below.
        if (ir.RootControl is not null)
        {
            CollectControlsById(ir.RootControl, ctx.ControlsById);
            ApplyExtenders(ir.RootControl, ctx);
        }

        // Only use FindMainContentRoot for full pages (.aspx) with Master Pages.
        // For User Controls (.ascx), the control root itself IS the component body — never discard outer siblings!
        var isAscx = (ir.Name?.EndsWith(".ascx", StringComparison.OrdinalIgnoreCase) ?? false)
            || (ir.RelativePath?.EndsWith(".ascx", StringComparison.OrdinalIgnoreCase) ?? false);

        var contentNodes = (!isAscx && ir.RootControl is not null)
            ? ir.RootControl.Children.Where(c => string.Equals(c.TagName, "asp:content", StringComparison.OrdinalIgnoreCase)).ToList()
            : new List<ControlNodeIr>();

        ControlNodeIr? mainContentRoot = null;
        var mainContentChildren = new List<ControlNodeIr>();
        var sidebarChildren = new List<ControlNodeIr>();
        var titleChildren = new List<ControlNodeIr>();
        var auxChildren = new List<ControlNodeIr>();
        var allDiscoveredNodes = new List<ControlNodeIr>();

        if (isAscx || contentNodes.Count <= 1)
        {
            mainContentRoot = isAscx ? ir.RootControl : FindMainContentRoot(ir.RootControl);
            mainContentChildren = mainContentRoot?.Children ?? new List<ControlNodeIr>();
            allDiscoveredNodes.AddRange(mainContentChildren);
        }
        else
        {
            mainContentRoot = FindMainContentRoot(ir.RootControl);
            mainContentChildren = mainContentRoot?.Children ?? new List<ControlNodeIr>();

            foreach (var content in contentNodes)
            {
                if (content == mainContentRoot) continue;
                var phId = content.Attributes.GetValueOrDefault("ContentPlaceHolderID", string.Empty);

                if (SidebarPlaceholderNames.Contains(phId))
                {
                    sidebarChildren.AddRange(content.Children);
                }
                else if (TitlePlaceholderNames.Contains(phId))
                {
                    titleChildren.AddRange(content.Children);
                }
                else if (!HeadPlaceholderNames.Contains(phId))
                {
                    auxChildren.AddRange(content.Children);
                }
            }

            allDiscoveredNodes.AddRange(mainContentChildren);
            allDiscoveredNodes.AddRange(sidebarChildren);
            allDiscoveredNodes.AddRange(titleChildren);
            allDiscoveredNodes.AddRange(auxChildren);
        }

        // A bare inline-expression identifier (e.g. an `<%= CurrentUserName %>` condition/interpolation)
        // needs to know a Members-derived state var will exist by the time the JSX render pass below
        // reaches it — MemberStateMapper.Apply itself doesn't run until after that pass (its actual
        // `useState` declaration order depends on running after control-derived state), so this is a
        // cheap, separate name-only pre-pass, not a declaration.
        foreach (var member in ir.Members)
        {
            if (member.Kind is MemberKind.Property or MemberKind.Field)
            {
                ctx.KnownMemberStateNames.Add(ReactProjectGenerator.ToCamel(member.Name));
            }
        }

        // Entity name must be known before the JSX render pass (the GridView's own markup refers
        // to it, e.g. "actorList"), so discover the GridView/model shape first across all regions.
        GridViewRenderer.DiscoverModel(allDiscoveredNodes, ctx);
        if (ctx.GridViewId is null && ir.RootControl is not null)
        {
            GridViewRenderer.DiscoverModel(ir.RootControl.Children, ctx);
        }
        ModelInference.Apply(ctx);
        DiscoverControlStateModels(ir, ctx);

        string bodyJsx;
        var reachable = new HashSet<ControlNodeIr>(ReferenceEqualityComparer.Instance);

        if (isAscx || contentNodes.Count <= 1)
        {
            var blocks = ControlBlockBuilder.Build(mainContentChildren, ctx);
            if (mainContentRoot is not null)
            {
                CollectReachable(mainContentRoot, reachable);
            }
            if (ir.RootControl is not null)
            {
                blocks.AddRange(CollectOrphanedScripts(ir.RootControl, reachable));
            }
            bodyJsx = JsxRenderer.RenderBlocks(blocks, ctx, indent: 3);
        }
        else
        {
            var mainBlocks = ControlBlockBuilder.Build(mainContentChildren, ctx);
            var sidebarBlocks = sidebarChildren.Count > 0 ? ControlBlockBuilder.Build(sidebarChildren, ctx) : new List<Block>();
            var titleBlocks = titleChildren.Count > 0 ? ControlBlockBuilder.Build(titleChildren, ctx) : new List<Block>();
            var auxBlocks = auxChildren.Count > 0 ? ControlBlockBuilder.Build(auxChildren, ctx) : new List<Block>();

            foreach (var n in allDiscoveredNodes)
            {
                CollectReachable(n, reachable);
            }

            var orphanedScripts = ir.RootControl is not null ? CollectOrphanedScripts(ir.RootControl, reachable) : new List<Block>();

            var mainJsx = JsxRenderer.RenderBlocks(mainBlocks, ctx, indent: 5).TrimEnd('\n');
            var sidebarJsx = sidebarBlocks.Count > 0 ? JsxRenderer.RenderBlocks(sidebarBlocks, ctx, indent: 5).TrimEnd('\n') : string.Empty;
            var titleJsx = titleBlocks.Count > 0 ? JsxRenderer.RenderBlocks(titleBlocks, ctx, indent: 3).TrimEnd('\n') : string.Empty;
            var auxJsx = auxBlocks.Count > 0 ? JsxRenderer.RenderBlocks(auxBlocks, ctx, indent: 3).TrimEnd('\n') : string.Empty;
            var scriptJsx = orphanedScripts.Count > 0 ? JsxRenderer.RenderBlocks(orphanedScripts, ctx, indent: 3).TrimEnd('\n') : string.Empty;

            var sb = new StringBuilder();
            if (sidebarChildren.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(titleJsx))
                {
                    sb.AppendLine("      <div className=\"mb-3 pb-2 border-bottom\">");
                    sb.AppendLine($"        {titleJsx.Trim()}");
                    sb.AppendLine("      </div>");
                }
                sb.AppendLine("      <div className=\"row g-4\">");
                sb.AppendLine("        <aside className=\"col-12 col-md-3 col-xl-2\">");
                sb.AppendLine($"          {sidebarJsx.Trim()}");
                sb.AppendLine("        </aside>");
                sb.AppendLine("        <main className=\"col-12 col-md-9 col-xl-10\">");
                sb.AppendLine($"          {mainJsx.Trim()}");
                sb.AppendLine("        </main>");
                sb.AppendLine("      </div>");
                if (!string.IsNullOrWhiteSpace(auxJsx))
                {
                    sb.AppendLine("      <div className=\"mt-4\">");
                    sb.AppendLine($"        {auxJsx.Trim()}");
                    sb.AppendLine("      </div>");
                }
                if (!string.IsNullOrWhiteSpace(scriptJsx))
                {
                    sb.AppendLine($"      {scriptJsx.Trim()}");
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(titleJsx))
                {
                    sb.AppendLine("      <div className=\"mb-3 pb-2 border-bottom\">");
                    sb.AppendLine($"        {titleJsx.Trim()}");
                    sb.AppendLine("      </div>");
                }
                sb.AppendLine($"      {mainJsx.Trim()}");
                if (!string.IsNullOrWhiteSpace(auxJsx))
                {
                    sb.AppendLine("      <div className=\"mt-4\">");
                    sb.AppendLine($"        {auxJsx.Trim()}");
                    sb.AppendLine("      </div>");
                }
                if (!string.IsNullOrWhiteSpace(scriptJsx))
                {
                    sb.AppendLine($"      {scriptJsx.Trim()}");
                }
            }
            bodyJsx = sb.ToString();
        }

        MemberStateMapper.Apply(ir.Members, ctx);
        WorkflowHandlerWiring.Apply(ir.Workflows, ir.Navigations, ctx);
        PageLoadWiring.Apply(ir.Members, ctx);

        bodyJsx = TagValidator.HealAndValidateJsxMarkup(bodyJsx);
        var componentSource = ComponentFileBuilder.Build(pageName, ctx, bodyJsx);
        componentSource = TagValidator.HealAndValidateJsx(componentSource);
        File.WriteAllText(Path.Combine(projectDir, "src", "components", $"{pageName}.tsx"), componentSource);

        if (ctx.EntityName is not null)
        {
            File.WriteAllText(
                Path.Combine(projectDir, "src", "models", $"{ctx.EntityName}.ts"),
                ModelFileBuilder.Build(ctx));
            File.WriteAllText(
                Path.Combine(projectDir, "src", "services", $"{ToCamel(ctx.EntityName)}MockData.ts"),
                MockDataFileBuilder.Build(ctx));
            File.WriteAllText(
                Path.Combine(projectDir, "src", "services", $"{ToCamel(ctx.EntityName)}Service.ts"),
                ServiceFileBuilder.Build(ctx));
        }

        foreach (var used in ctx.UsedUserControls.Values.DistinctBy(u => u.Name))
        {
            var childName = ResolveComponentName(used, bareNameCounts, componentNameMap);
            if (generatedComponentNames.Add(childName))
            {
                GeneratePageArtifacts(used, projectDir, knownPageRoutes, false, availableUserControls, generatedComponentNames, bareNameCounts, componentNameMap);
            }
        }

        return ctx;
    }

    /// <summary>How many IR documents in this batch (pages and/or user controls together — they
    /// share one output namespace under <c>src/components/</c>) sanitize to the same bare component
    /// name, keyed by that bare name (TASK_folder-aware-routing.md).</summary>
    public static Dictionary<string, int> BuildBareNameCounts(IEnumerable<PageIr> irs)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var ir in irs)
        {
            var bare = NameCasing.SanitizePageName(ir.Name);
            counts[bare] = counts.GetValueOrDefault(bare) + 1;
        }
        return counts;
    }

    /// <summary>Builds a deterministic, unique component name map covering every IR document in this batch
    /// (pages, user controls, etc.), keyed by (ir.RelativePath ?? ir.Name), preventing collisions across folders.</summary>
    public static Dictionary<string, string> BuildComponentNameMap(IEnumerable<PageIr> irs)
    {
        var irList = irs.ToList();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var bareCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var ir in irList)
        {
            var bare = NameCasing.SanitizePageName(ir.Name);
            bareCounts[bare] = bareCounts.GetValueOrDefault(bare) + 1;
        }

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pass 1: IRs with unique bare names
        foreach (var ir in irList)
        {
            var key = ir.RelativePath ?? ir.Name;
            var bare = NameCasing.SanitizePageName(ir.Name);
            if (bareCounts.GetValueOrDefault(bare) <= 1)
            {
                map[key] = bare;
                usedNames.Add(bare);
            }
        }

        // Pass 2: Colliding bare names resolved with path segments
        foreach (var ir in irList)
        {
            var key = ir.RelativePath ?? ir.Name;
            if (map.ContainsKey(key)) continue;

            var bare = NameCasing.SanitizePageName(ir.Name);
            var normalizedRel = (ir.RelativePath ?? ir.Name).Replace('\\', '/');
            var dir = Path.GetDirectoryName(normalizedRel)?.Replace('\\', '/');
            var segments = string.IsNullOrEmpty(dir)
                ? Array.Empty<string>()
                : dir.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            string candidate = bare;
            var resolved = false;

            for (int segCount = 1; segCount <= segments.Length; segCount++)
            {
                var folderTokens = segments.TakeLast(segCount).Select(NameCasing.SanitizePageName);
                candidate = string.Concat(folderTokens) + bare;
                if (!usedNames.Contains(candidate))
                {
                    resolved = true;
                    break;
                }
            }

            if (!resolved)
            {
                var typeSuffix = ir.Name.EndsWith(".ascx", StringComparison.OrdinalIgnoreCase) ? "Control" : "Page";
                candidate = candidate + typeSuffix;
                if (usedNames.Contains(candidate))
                {
                    var suffix = 2;
                    while (usedNames.Contains($"{candidate}_{suffix}"))
                    {
                        suffix++;
                    }
                    candidate = $"{candidate}_{suffix}";
                }
            }

            map[key] = candidate;
            usedNames.Add(candidate);
        }

        return map;
    }

    /// <summary>The bare name, unless it collides with another IR document in this batch — real,
    /// confirmed live (TASK_folder-aware-routing.md): two different pages, e.g. "Order/Dashboard.aspx"
    /// and "Admin/Dashboard.aspx", both sanitize to "Dashboard", which previously produced two
    /// identical `import Dashboard from './components/Dashboard'` lines (a real compile error) and
    /// silently let one page's generated file overwrite the other's. Qualified with the immediate
    /// parent folder name — always enough to disambiguate, since a filesystem can't have two files
    /// with the same name in the same folder. Falls back to the bare name (accepting the residual
    /// collision) only if <see cref="PageIr.RelativePath"/> isn't known at all.</summary>
    public static string ResolveComponentName(PageIr ir, IReadOnlyDictionary<string, int>? bareNameCounts = null, IReadOnlyDictionary<string, string>? componentNameMap = null)
    {
        if (componentNameMap is not null)
        {
            var key = ir.RelativePath ?? ir.Name;
            if (componentNameMap.TryGetValue(key, out var mappedName))
            {
                return mappedName;
            }
        }

        var bare = NameCasing.SanitizePageName(ir.Name);
        if (bareNameCounts is null || bareNameCounts.GetValueOrDefault(bare) <= 1)
        {
            return bare;
        }
        if (string.IsNullOrEmpty(ir.RelativePath))
        {
            return bare;
        }
        var dir = Path.GetDirectoryName(ir.RelativePath.Replace('\\', '/'))?.Replace('\\', '/');
        if (string.IsNullOrEmpty(dir))
        {
            return "Root" + bare;
        }
        var folderToken = NameCasing.SanitizePageName(dir.Split('/').Last());
        return folderToken + bare;
    }

    private static readonly Dictionary<string, string> WellKnownControlAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        { "Query", "QueryViewer" },
        { "OrderWiz", "OrderWizard" },
        { "Login", "UserLogin" },
        { "CostList", "ProductCostList" },
        { "PartyList", "OrderPartyList" },
    };

    /// <summary>The user control a Register directive's <c>Src</c> (e.g. <c>~/Controls/OrderPartyList.ascx</c>) points at:
    /// matched by project-relative path first (two controls may share a file name), then by file name when it is unique.</summary>
    internal static PageIr? ResolveRegisteredControl(IEnumerable<PageIr> controls, string src)
    {
        static string Norm(string v)
        {
            v = v.Replace('\\', '/').Trim().TrimStart('~').TrimStart('/');
            var dot = v.LastIndexOf('.');
            return (dot > v.LastIndexOf('/') ? v[..dot] : v).ToLowerInvariant();
        }
        var wanted = Norm(src);
        var all = controls.ToList();
        var byPath = all.Where(c => c.RelativePath is not null && Norm(c.RelativePath) == wanted).ToList();
        if (byPath.Count == 1) return byPath[0];
        var file = wanted[(wanted.LastIndexOf('/') + 1)..];
        var byName = all.Where(c => string.Equals(NameCasing.SanitizePageName(c.Name), NameCasing.SanitizePageName(file), StringComparison.OrdinalIgnoreCase)).ToList();
        return byName.Count == 1 ? byName[0] : null;
    }

    /// <summary>Local-name (no tag prefix) -> IR document, for resolving custom-control references
    /// (CLAUDE.md composition decision). Keyed by the .ascx document's own sanitized <c>Name</c>, as well
    /// as common prefix/suffix abbreviations and well-known @Register TagName aliases.</summary>
    internal static Dictionary<string, PageIr> BuildUserControlIndex(IEnumerable<PageIr> userControls)
    {
        var index = new Dictionary<string, PageIr>(StringComparer.OrdinalIgnoreCase);
        foreach (var control in userControls)
        {
            var sanitized = NameCasing.SanitizePageName(control.Name);
            index[sanitized] = control;

            // Also index without common prefixes/suffixes for registered TagName aliases
            if (sanitized.StartsWith("User", StringComparison.OrdinalIgnoreCase) && sanitized.Length > 4)
            {
                index.TryAdd(sanitized[4..], control);
            }
            if (sanitized.StartsWith("Order", StringComparison.OrdinalIgnoreCase) && sanitized.Length > 5)
            {
                index.TryAdd(sanitized[5..], control);
            }
            if (sanitized.StartsWith("ControlsOrder", StringComparison.OrdinalIgnoreCase) && sanitized.Length > 13)
            {
                index.TryAdd(sanitized[13..], control);
            }
            if (sanitized.StartsWith("Controls", StringComparison.OrdinalIgnoreCase) && sanitized.Length > 8)
            {
                index.TryAdd(sanitized[8..], control);
            }
            if (sanitized.EndsWith("Viewer", StringComparison.OrdinalIgnoreCase) && sanitized.Length > 6)
            {
                index.TryAdd(sanitized[..^6], control);
            }
            if (sanitized.EndsWith("Wizard", StringComparison.OrdinalIgnoreCase) && sanitized.Length > 6)
            {
                index.TryAdd(sanitized[..^6] + "Wiz", control);
                index.TryAdd(sanitized[..^6], control);
            }
        }

        // Apply well-known aliases if the target control exists
        foreach (var (alias, targetName) in WellKnownControlAliases)
        {
            if (index.TryGetValue(targetName, out var targetControl))
            {
                index.TryAdd(alias, targetControl);
            }
        }

        return index;
    }

    private static readonly HashSet<string> SidebarPlaceholderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SideNav", "SideBar", "SideBarContent", "LeftNav", "LeftContent"
    };

    private static readonly HashSet<string> TitlePlaceholderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Title", "TitleContent", "HeaderContent", "PageTitle"
    };

    private static readonly HashSet<string> HeadPlaceholderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Head", "HeadContent", "Scripts", "Styles"
    };

    private static readonly HashSet<string> AuxiliaryPlaceholderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "HeadContent", "TitleContent", "Head", "Scripts", "Styles", "Title",
        "HeaderContent", "SideNav", "SideBar", "SideBarContent", "LeftNav",
        "LeftContent", "RightContent", "Links", "FooterContent", "Footer", "BottomContent"
    };

    private static readonly string[] PrimaryPlaceholderCandidates = new[]
    {
        "MainContent", "BodyContent", "ContentPlaceHolder1", "cphMain", "plcMain", "Content", "Main", "PageBody", "PageContent"
    };

    /// <summary>Finds the node that represents the page's primary content region.
    /// Selects the primary asp:Content placeholder (e.g. MainContent, BodyContent, ContentPlaceHolder1),
    /// omitting auxiliary master placeholders like SideNav, Links, HeadContent from being dumped sequentially into the page.</summary>
    private static ControlNodeIr? FindMainContentRoot(ControlNodeIr? root)
    {
        if (root is null)
        {
            return null;
        }

        var contentNodes = root.Children
            .Where(c => string.Equals(c.TagName, "asp:content", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (contentNodes.Count == 0)
        {
            return root;
        }

        if (contentNodes.Count == 1)
        {
            return contentNodes[0];
        }

        // 1. Try matching well-known primary placeholder names
        foreach (var candidate in PrimaryPlaceholderCandidates)
        {
            var match = contentNodes.FirstOrDefault(c =>
                string.Equals(c.Attributes.GetValueOrDefault("ContentPlaceHolderID"), candidate, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        // 2. Filter out known auxiliary placeholders (HeadContent, SideNav, Links, etc.)
        var nonAuxCandidates = contentNodes.Where(c =>
        {
            var id = c.Attributes.GetValueOrDefault("ContentPlaceHolderID", string.Empty);
            return !AuxiliaryPlaceholderNames.Contains(id);
        }).ToList();

        if (nonAuxCandidates.Count == 1)
        {
            return nonAuxCandidates[0];
        }

        if (nonAuxCandidates.Count > 1)
        {
            return nonAuxCandidates.OrderByDescending(CountNodes).First();
        }

        return contentNodes.OrderByDescending(CountNodes).First();
    }

    private static void CollectReachable(ControlNodeIr node, HashSet<ControlNodeIr> reachable)
    {
        reachable.Add(node);
        foreach (var child in node.Children)
        {
            CollectReachable(child, reachable);
        }
    }

    internal static void CollectControlsById(ControlNodeIr node, Dictionary<string, ControlNodeIr> byId)
    {
        if (!string.IsNullOrEmpty(node.Id))
        {
            byId[node.Id] = node;
        }
        foreach (var child in node.Children)
        {
            CollectControlsById(child, byId);
        }
    }

    /// <summary>Scans method bodies and workflows for control-property mutations (e.g. lblTitle.Text,
    /// pnlSearch.Visible, btnSave.Enabled) and registers reactive ControlStateModelInfo objects.</summary>
    internal static void DiscoverControlStateModels(PageIr ir, GenerationContext ctx)
    {
        var allCodeText = new StringBuilder();
        foreach (var member in ir.Members)
        {
            if (!string.IsNullOrWhiteSpace(member.Body))
            {
                allCodeText.AppendLine(member.Body);
            }
        }
        foreach (var wf in ir.Workflows)
        {
            if (ctx.OriginalMethodBodies.TryGetValue(wf.HandlerMethod, out var wfBody) && !string.IsNullOrWhiteSpace(wfBody))
            {
                allCodeText.AppendLine(wfBody);
            }
        }
        var combinedCode = allCodeText.ToString();
        if (string.IsNullOrWhiteSpace(combinedCode))
        {
            return;
        }

        var pattern = new Regex(@"\b(?<id>[A-Za-z_][A-Za-z0-9_]*)\.(?<prop>Text|Visible|Enabled|CssClass)\b", RegexOptions.Compiled);
        foreach (Match m in pattern.Matches(combinedCode))
        {
            var id = m.Groups["id"].Value;
            var prop = m.Groups["prop"].Value;
            if (ctx.ControlsById.TryGetValue(id, out var node))
            {
                var tag = node.TagName?.ToLowerInvariant() ?? string.Empty;
                var isFormInput = tag is "asp:textbox" or "asp:dropdownlist" or "asp:checkbox" or "asp:listbox" or "asp:radiobutton" or "input" or "select";
                if (isFormInput && string.Equals(prop, "Text", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!ctx.ControlStateModels.TryGetValue(id, out var model))
                {
                    var initText = string.Empty;
                    if (string.Equals(tag, "asp:button", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(tag, "asp:linkbutton", StringComparison.OrdinalIgnoreCase))
                    {
                        initText = ControlRenderer.ResolveButtonText(node);
                    }
                    else if (node.Attributes.TryGetValue("Text", out var textAttr))
                    {
                        initText = textAttr;
                    }
                    else if ((tag is "asp:label" or "asp:literal") && !string.IsNullOrWhiteSpace(node.RawContent))
                    {
                        var trimmed = node.RawContent.Trim();
                        if (!trimmed.StartsWith("<") && !trimmed.Contains("<script", StringComparison.OrdinalIgnoreCase) && !trimmed.Contains("<style", StringComparison.OrdinalIgnoreCase))
                        {
                            initText = trimmed;
                        }
                    }

                    var initVis = !(node.Attributes.TryGetValue("Visible", out var v) && string.Equals(v, "false", StringComparison.OrdinalIgnoreCase));
                    var initEn = !(node.Attributes.TryGetValue("Enabled", out var e) && string.Equals(e, "false", StringComparison.OrdinalIgnoreCase));
                    var initCss = node.Attributes.GetValueOrDefault("CssClass", node.Attributes.GetValueOrDefault("class", string.Empty));

                    model = new ControlStateModelInfo
                    {
                        Id = id,
                        CamelId = ToCamel(id),
                        TagName = tag,
                        InitialText = initText,
                        InitialVisible = initVis,
                        InitialEnabled = initEn,
                        InitialCssClass = initCss
                    };
                    ctx.ControlStateModels[id] = model;
                }

                if (string.Equals(prop, "Text", StringComparison.OrdinalIgnoreCase)) model.HasTextMutation = true;
                if (string.Equals(prop, "Visible", StringComparison.OrdinalIgnoreCase)) model.HasVisibleMutation = true;
                if (string.Equals(prop, "Enabled", StringComparison.OrdinalIgnoreCase)) model.HasEnabledMutation = true;
                if (string.Equals(prop, "CssClass", StringComparison.OrdinalIgnoreCase)) model.HasCssClassMutation = true;

                ctx.KnownMemberStateNames.Add(model.CamelId);
            }
        }
    }

    private static void ApplyExtenders(ControlNodeIr root, GenerationContext ctx)
    {
        void Walk(ControlNodeIr node)
        {
            var tag = node.TagName?.ToLowerInvariant() ?? string.Empty;
            if (tag == "ajax:textboxwatermarkextender" || tag.EndsWith(":textboxwatermarkextender", StringComparison.OrdinalIgnoreCase))
            {
                var targetId = GetAttrValue(node, "TargetControlID");
                var watermark = GetAttrValue(node, "WatermarkText");
                if (!string.IsNullOrEmpty(targetId) && !string.IsNullOrEmpty(watermark) && ctx.ControlsById.TryGetValue(targetId, out var target))
                {
                    target.Attributes["placeholder"] = watermark;
                }
            }
            else if (tag == "ajax:calendarextender" || tag.EndsWith(":calendarextender", StringComparison.OrdinalIgnoreCase))
            {
                var targetId = GetAttrValue(node, "TargetControlID");
                if (!string.IsNullOrEmpty(targetId) && ctx.ControlsById.TryGetValue(targetId, out var target))
                {
                    target.Attributes["TextMode"] = "Date";
                }
            }

            foreach (var child in node.Children)
            {
                Walk(child);
            }
        }

        Walk(root);
    }

    private static string? GetAttrValue(ControlNodeIr node, string key)
    {
        if (node.Attributes.TryGetValue(key, out var val))
        {
            return val;
        }
        var match = node.Attributes.FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.OrdinalIgnoreCase));
        return match.Value;
    }

    /// <summary>Walks the whole page (not just the chosen main-content subtree) for any raw
    /// &lt;script&gt; block <see cref="ControlBlockBuilder"/> hasn't already turned into a
    /// <see cref="PreservedScriptBlock"/> as part of rendering the main body — i.e. one that lived
    /// in a discarded sibling asp:Content region (see <see cref="FindMainContentRoot"/>'s own
    /// "single best region" simplification). Emitted as extra trailing blocks so the original
    /// behavior is still visible to a reviewer instead of silently vanishing.</summary>
    private static readonly Regex OrphanScriptPattern = new(
        @"<script(?:\s+(?:""[^""]*""|'[^']*'|[^>""'])*?)?(?:/>|>(?<body>.*?)</script\s*>)",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static List<Block> CollectOrphanedScripts(ControlNodeIr node, HashSet<ControlNodeIr> reachable)
    {
        var extra = new List<Block>();
        void Walk(ControlNodeIr n)
        {
            if (reachable.Contains(n))
            {
                return;
            }
            if (!string.IsNullOrEmpty(n.RawContent))
            {
                foreach (Match m in OrphanScriptPattern.Matches(n.RawContent))
                {
                    var body = m.Groups["body"].Value;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        extra.Add(new PreservedScriptBlock(body));
                    }
                }
            }
            foreach (var child in n.Children)
            {
                Walk(child);
            }
        }
        Walk(node);
        return extra;
    }

    // Column/field-definition tags (a GridView/DetailsView's own Columns/Fields shape) have
    // non-empty TagName but are never independently "content" — they're rendered by
    // GridViewRenderer's own dedicated logic, not by generically walking into a parent. Counting
    // them here let a GridView's own field list (often 10+ BoundField/TemplateField/CommandField
    // entries) out-score its actual container (e.g. an asp:Panel search form wrapping the grid),
    // so FindMainContentRoot would lock onto the GridView and discard everything above it —
    // including the GridView's own real rendering, since only its children got walked as blocks.
    private static readonly HashSet<string> ColumnFieldTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "asp:BoundField", "asp:TemplateField", "asp:CommandField", "asp:CheckBoxField",
        "asp:HyperLinkField", "asp:ImageField", "asp:ButtonField", "asp:ListItem",
        "asp:BoundColumn", "asp:TemplateColumn", "asp:EditCommandColumn", "asp:ButtonColumn", "asp:HyperLinkColumn"
    };

    private static int CountRenderableChildren(ControlNodeIr node) =>
        node.Children.Count(c => !string.IsNullOrEmpty(c.TagName) && !ColumnFieldTags.Contains(c.TagName) && !c.TagName.EndsWith("Template", StringComparison.OrdinalIgnoreCase));

    internal static string ToCamel(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "field";
        }
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    internal static string ToPascal(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "Field";
        }
        return char.ToUpperInvariant(name[0]) + name[1..];
    }

    /// <summary>V1.0 never translates a method body (CLAUDE.md) — every generated stub carries the
    /// original C# next to it as a "// "-prefixed comment block instead.</summary>
    internal static string? CommentOriginalBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }
        return string.Join("\n", body.Replace("\r\n", "\n").Split('\n').Select(line => "// " + line));
    }
}

/// <summary>Everything a single generation run accumulates while walking the control tree, so the
/// later stages (state mapping, workflow wiring, model inference, README) can see what the control
/// pass discovered without re-walking the tree.</summary>
internal class GenerationContext
{
    public GenerationContext(string pageName)
    {
        PageName = pageName;
    }

    public string PageName { get; }
    public string Template { get; set; } = "default";
    public List<string> StateDeclarations { get; } = new();
    public HashSet<string> DeclaredStateVars { get; } = new(StringComparer.Ordinal);
    /// <summary>Names (camelCase) of every Members[Property/Field] this page/master will eventually
    /// declare as state — populated as a name-only pre-pass before the JSX render pass runs, so a
    /// bare inline-expression identifier referencing one isn't wrongly treated as undeclared just
    /// because <see cref="MemberStateMapper.Apply"/> itself hasn't run yet. See
    /// <see cref="InlineExpressions.TranslateExpression"/>.</summary>
    public HashSet<string> KnownMemberStateNames { get; } = new(StringComparer.Ordinal);
    /// <summary>Each declared state var's own real TS type (e.g. a checkbox's `boolean`), keyed by
    /// camelName — needed by <see cref="EntityFieldPlan.Resolve"/> so a resolved binding gets the
    /// state var's actual type when no modeled field matches it, instead of defaulting to `string`
    /// and producing a real TS type mismatch at the generated call site.</summary>
    public Dictionary<string, string> DeclaredStateVarTypes { get; } = new(StringComparer.Ordinal);
    public SortedSet<string> UnmappedTags { get; } = new(StringComparer.Ordinal);
    public HashSet<string> ReferencedHandlerNames { get; } = new(StringComparer.Ordinal);

    /// <summary>Handlers called from a grid cell with the row's CommandArgument.</summary>
    public HashSet<string> ClickArgHandlers { get; } = new(StringComparer.Ordinal);
    public List<string> HandlerFunctions { get; } = new();
    public HashSet<string> GeneratedHandlerNames { get; } = new(StringComparer.Ordinal);
    public HashSet<string> DeclaredControllerVars { get; } = new(StringComparer.Ordinal);

    public string GetUniqueControllerVar(string baseName)
    {
        var name = baseName;
        var suffix = 1;
        while (!DeclaredControllerVars.Add(name))
        {
            suffix++;
            name = $"{baseName}_{suffix}";
        }
        return name;
    }

    // Populated by the first GridView, or the first Eval()-bound Repeater/DataList/ListView
    // (GridViewRenderer.DiscoverModel), whichever is encountered first — V1.0 supports one primary
    // entity/list per page.
    public string? GridViewId { get; set; }
    public List<ModelField> ModelFields { get; } = new();
    public HashSet<string> DistinctServiceMethodNames { get; } = new(StringComparer.Ordinal);

    public string? EntityName { get; set; }

    /// <summary>Every Members[Kind=Method]'s original C# body, keyed by name, so any generated
    /// stub can carry it as a comment per the V1.0 rule (CLAUDE.md): method bodies are never
    /// translated in V1.0, only preserved as comments next to a generated stub.</summary>
    public Dictionary<string, string?> OriginalMethodBodies { get; } = new(StringComparer.Ordinal);

    /// <summary>Every Members[Kind=Method]'s parameter list, keyed by name — needed by
    /// <see cref="MethodBodyTranslator.TranslateAsync"/> (its DB-access tier infers a mock-service
    /// call's argument list from these) when <see cref="EnableLogicTranslation"/> is on.</summary>
    public Dictionary<string, List<ParameterIr>> MethodParameters { get; } = new(StringComparer.Ordinal);

    /// <summary>Every Members[Kind=Method]'s C# return type, keyed by name — used to decide a
    /// component-scoped method's call-site shape (TASK_component-scoped-translation.md): a
    /// successfully-translated `bool`-returning method gates the rest of its caller
    /// (`if (!x()) return;`), everything else is just called for effect.</summary>
    public Dictionary<string, string> MethodReturnTypes { get; } = new(StringComparer.Ordinal);

    /// <summary>Methods that get a generated controller action (<see cref="MethodClassifier"/> says service-boundary). Only these have a live API endpoint to call; component-scoped methods do not.</summary>
    public HashSet<string> ApiActionMethodNames { get; } = new(StringComparer.Ordinal);

    /// <summary>The page's own members, so translated bodies can resolve state references and typed fields.</summary>
    internal IReadOnlyList<MemberIr>? MemberIrs { get; set; }

    /// <summary>Methods that can be declared as functions inside the component (has a body, not a workflow handler, no database access).</summary>
    internal HashSet<string> CallableMethodNames { get; } = new(StringComparer.Ordinal);

    /// <summary>Methods that are a control's workflow handler: declared by the handler wiring, never as a component-scoped method.</summary>
    internal HashSet<string> WorkflowHandlerNames { get; } = new(StringComparer.Ordinal);

    /// <summary>Component-scoped methods emitted with a typed parameter list (camel-case names).</summary>
    internal HashSet<string> TypedScopedMethods { get; } = new(StringComparer.Ordinal);

    /// <summary>Component-scoped methods emitted as <c>async</c> because their translated body awaits (camel-case names).</summary>
    internal HashSet<string> AsyncScopedMethods { get; } = new(StringComparer.Ordinal);

    /// <summary>Dedup set for component-scoped translated methods (TASK_component-scoped-translation.md)
    /// — a step method referenced from more than one Workflow must only get one local function
    /// declaration in the generated component, not one per reference.</summary>
    public HashSet<string> GeneratedComponentScopedMethods { get; } = new(StringComparer.Ordinal);

    /// <summary>Extracted code-behind enums (MemberKind.Enum).</summary>
    public List<MemberIr> Enums { get; } = new();

    /// <summary>Opt-in Stage 5/5a switch for this run (TASK_v2-translation-wiring.md). Default
    /// <see langword="false"/> everywhere V1.0 output must stay byte-for-byte unchanged.</summary>
    public bool EnableLogicTranslation { get; set; }

    /// <summary>Set only when <see cref="EnableLogicTranslation"/> is true — the already-tested
    /// Stage 5 translator (mechanical rules -> DB-access rule -> LLM -> fallback), never
    /// reimplemented here.</summary>
    public MethodBodyTranslator? LogicTranslator { get; set; }

    /// <summary>Per-method outcome of this specific run, keyed by method name, so the README can
    /// report what actually happened this run rather than an unconditional "resolved in V2.0"
    /// claim (TASK_v2-translation-wiring.md, requirement 3).</summary>
    public Dictionary<string, MethodTranslationOutcome> MethodTranslationOutcomes { get; } = new(StringComparer.Ordinal);

    /// <summary>This page's <see cref="NavigationIr"/> entries, keyed by <c>SourceControlId</c>, so
    /// the control-render pass can look up a control's navigation without re-scanning the list.</summary>
    public Dictionary<string, List<NavigationIr>> Navigations { get; } = new(StringComparer.Ordinal);

    /// <summary>Target-key -> route-path map shared across the whole generation batch (see
    /// <see cref="RoutePathResolver"/>) — a single page's own <see cref="Generate"/> call is treated
    /// as a batch of one.</summary>
    public IReadOnlyDictionary<string, string> KnownPageRoutes { get; set; } = new Dictionary<string, string>();

    public bool UsesRouterLink { get; set; }
    public bool UsesRouterNavigate { get; set; }

    /// <summary>True once an `asp:ContentPlaceHolder` has been rendered as `&lt;Outlet /&gt;`
    /// (TASK_master-page-layout.md Part 2b) — only ever true for a master-page layout's own
    /// GenerationContext, since only a `MasterPageIr` tree contains that tag; wired the same way
    /// `UsesRouterLink`/`UsesRouterNavigate` control their own react-router-dom import.</summary>
    public bool UsesOutlet { get; set; }

    /// <summary>True only on a master-page layout's own <see cref="GenerationContext"/> (see
    /// <see cref="ReactProjectGenerator.GenerateMasterLayoutArtifacts"/>), once <see cref="ReactProjectGenerator.DeterminePrimaryPlaceholder"/>
    /// has run for this batch. Left <see langword="false"/> for a context built directly (e.g. a unit
    /// test exercising <see cref="MasterLayoutFileBuilder"/> in isolation) so every ContentPlaceHolder
    /// still becomes a real Outlet there, unchanged from before this field existed.</summary>
    public bool HasPlaceholderFillInfo { get; set; }

    /// <summary>The one ContentPlaceHolder ID (if any) that should become this layout's real
    /// `&lt;Outlet /&gt;` — see <see cref="ReactProjectGenerator.DeterminePrimaryPlaceholder"/> for why
    /// only one ever can. Every other `asp:ContentPlaceHolder` in the master's tree renders as a
    /// no-op, or every page's body would render once per placeholder instead of once.</summary>
    public string? PrimaryContentPlaceHolderId { get; set; }

    /// <summary>True when at least one other page in this generation batch has a
    /// <c>CrossPagePostBack</c> <see cref="NavigationIr"/> whose <c>Target</c> resolves to this page —
    /// i.e. this page needs to consume <c>useLocation().state</c> on render (TASK_crosspagepostback-receiver.md).</summary>
    public bool IsCrossPagePostBackTarget { get; set; }

    /// <summary>Human-readable notes about navigation that couldn't be wired (unresolved target,
    /// unresolvable multi-step redirect ordering) — surfaced in the generated README per CLAUDE.md's
    /// "everything must render, nothing is hidden while it waits its turn" rule. "Fixme" notes mean
    /// the control is currently non-functional (e.g. a button that silently does nothing when
    /// clicked); "Todo" notes mean logic is deferred/pending but nothing is actively broken.</summary>
    public List<NavigationNote> NavigationNotes { get; } = new();

    /// <summary>Session/ViewState/Application/Cache usages found in code-behind (disclosed, not mapped until V3.0).</summary>
    internal List<ServerStateUsage> ServerStateUsages { get; set; } = new();

    /// <summary>ViewState mapped to component-local state (backed properties + the per-component <c>viewState</c> object).</summary>
    internal ViewStateMapping ViewState { get; set; } = new();

    /// <summary>Name of the per-component ViewState object (React state variable / Angular signal), or null when no key needs one.</summary>
    public string? ViewStateVarName { get; set; }

    /// <summary>React state-variable name for the per-component ViewState object (avoids a clash with a code-behind member).</summary>
    internal string ViewStateObjectName => KnownMemberStateNames.Contains("viewState") ? "viewStateBag" : "viewState";

    /// <summary>Resolves an inline <c>ViewState["Key"]</c> read to declared component state: the owning ViewState-backed
    /// property when there is one, otherwise a key of the per-component object (registered here, declared later by
    /// <c>MemberStateMapper.Apply</c>, which runs after the JSX render pass).</summary>
    internal string ResolveViewStateRead(string key)
    {
        if (ViewStateMapper.OwnerOf(ViewState, key) is { } owner) return ReactProjectGenerator.ToCamel(owner);
        if (!ViewState.DirectKeys.Contains(key)) ViewState.DirectKeys.Add(key);
        return $"{ViewStateObjectName}['{key.Replace("\\", "\\\\").Replace("'", "\\'")}']";
    }

    /// <summary>Session/Application/Cache mapping (V3.0): role flags, resolved reads, and what stays disclosed.</summary>
    internal ServerStateMapping ServerState { get; set; } = new();

    /// <summary>Set when a read resolved to <c>sessionValues</c> / <c>appValues</c> / a role hook, so the component declares the hook.</summary>
    public bool UsesSessionValues { get; set; }
    public bool UsesAppValues { get; set; }
    public bool UsesRoleHooks { get; set; }

    /// <summary>Resolves an inline Session/Application/Cache <c>Store["Key"]</c> read to the statekit-backed value bag,
    /// falling back to the <c>??</c> literal or a type default so the UI renders before anything is stored.</summary>
    internal string ResolveServerStateRead(string store, string key, string defaultTs)
    {
        var k = key.Replace("\\", "\\\\").Replace("'", "\\'");
        if (store == "Session")
        {
            UsesSessionValues = true;
            return $"(sessionValues['{k}'] ?? {defaultTs})";
        }
        UsesAppValues = true;
        return $"(appValues['{k}'] ?? {defaultTs})";
    }

    /// <summary>Inline (parsed-expression) read of Session/Application/Cache: the bare value-bag entry, so an explicit
    /// <c>?? literal</c> in the source expression supplies the fallback.</summary>
    internal string ResolveServerStateBag(string store, string key)
    {
        var k = key.Replace("\\", "\\\\").Replace("'", "\\'");
        if (store == "Session")
        {
            UsesSessionValues = true;
            return $"sessionValues['{k}']";
        }
        UsesAppValues = true;
        return $"appValues['{k}']";
    }

    internal void ApplyServerStateAnalysis(PageIr ir)
    {
        ViewState = ViewStateMapper.Analyze(ir);
        ServerState = ServerStateMapper.Analyze(ir);
        ServerStateUsages = ServerState.Unmapped;
    }

    /// <summary>Local-name -> IR document for every .ascx user control available in this generation
    /// batch, for resolving custom-control tag references (CLAUDE.md composition decision).</summary>
    public IReadOnlyDictionary<string, PageIr> AvailableUserControls { get; set; } = new Dictionary<string, PageIr>();
    /// <summary>Same bare-name-collision map <see cref="ReactProjectGenerator.GenerateBatch"/> used
    /// to decide this page's own qualified name — also needed at render time
    /// (<see cref="ControlRenderer.RenderUnmappedOrCustomControl"/>) so a custom-control reference's
    /// generated `import` statement names the file the recursive generator actually wrote, not the
    /// bare name it wrote over (TASK_folder-aware-routing.md: found live — a colliding control's
    /// import broke the whole page's build when these two were computed independently).</summary>
    public IReadOnlyDictionary<string, int>? BareNameCounts { get; set; }
    public IReadOnlyDictionary<string, string>? ComponentNameMap { get; set; }

    /// <summary>Custom controls this page actually referenced, keyed by the sanitized component name
    /// that will be generated for them — used both to emit the right import in
    /// <see cref="ComponentFileBuilder"/> and to trigger that component's own generation.</summary>
    public Dictionary<string, PageIr> UsedUserControls { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every control on the page, keyed by its own <c>Id</c> — populated once by walking
    /// the whole <c>RootControl</c> tree (not just the chosen main-content subtree; see
    /// <see cref="ReactProjectGenerator.CollectControlsById"/>), so an inline expression referencing
    /// another control by name (e.g. <c>&lt;%= btnRefresh.Text %&gt;</c>) can be told apart from a
    /// page-level <c>Members</c> property and, where possible, resolved to that control's own
    /// IR-declared value instead of emitting a bare, undeclared JS identifier
    /// (<see cref="InlineExpressions"/>).</summary>
    public Dictionary<string, ControlNodeIr> ControlsById { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool UsesWebFormsGridView { get; set; }
    public bool UsesWebFormsRepeater { get; set; }
    public bool UsesRepeaterRows { get; set; }

    /// <summary>True when the @wf-controls packages are vendored for this run, so components that only
    /// exist in the library (Login family, ChangePassword) may be emitted. Embedded fallback keeps markup.</summary>
    public bool UsesPackages { get; set; }

    /// <summary>True when @wf-controls/extras (+ extras-react) is vendored: DualList and SqlWhereBuilder use the library.</summary>
    public bool UsesExtras { get; set; }

    /// <summary>True when @wf-controls/lists (+ lists-react) is vendored: DropDownList and ListBox render through its controllers.</summary>
    public bool UsesLists { get; set; }

    /// <summary>Extra names to import from '../wf-controls' (controllers/components added by renderers).</summary>
    public HashSet<string> WfExtraImports { get; } = new(StringComparer.Ordinal);
    public bool UsesWebFormsTabs { get; set; }
    public bool UsesWebFormsModal { get; set; }
    public bool UsesNavigationMenu { get; set; }
    public bool UsesBreadcrumb { get; set; }
    public bool UsesTreeView { get; set; }
    public bool UsesWebFormsControls => UsesWebFormsGridView || UsesWebFormsRepeater || UsesRepeaterRows || WfExtraImports.Count > 0 || UsesWebFormsTabs || UsesWebFormsModal || UsesNavigationMenu || UsesBreadcrumb || UsesTreeView;
    public bool UsesWebFormsValidators { get; set; }
    public HashSet<string> UsedValidatorTypes { get; } = new(StringComparer.Ordinal);
    public List<string> HookDeclarations { get; } = new();
    public bool UsesPageLoadEffect { get; set; }
    public Dictionary<string, ControlStateModelInfo> ControlStateModels { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How each server control's properties live in the component (see <see cref="ControlBindingResolver"/>). Computed on use so it
    /// always reflects the control tree and state models discovered so far.</summary>
    internal IReadOnlyDictionary<string, WebFormsMigrator.Translation.Strategies.ControlBinding> ControlBindings => ControlBindingResolver.Build(this);

    /// <summary>The bindings the method-body emitter sees: every control on the page is present, those whose properties are not held in
    /// component state with an empty binding, so a property access on them bails instead of being mistaken for a type name.</summary>
    internal IReadOnlyDictionary<string, WebFormsMigrator.Translation.Strategies.ControlBinding> EmitterControlBindings
    {
        get
        {
            var map = new Dictionary<string, WebFormsMigrator.Translation.Strategies.ControlBinding>(ControlBindings, StringComparer.Ordinal);
            var empty = new WebFormsMigrator.Translation.Strategies.ControlBinding(new Dictionary<string, string>(), new Dictionary<string, string>());
            foreach (var id in ControlsById.Keys) if (!string.IsNullOrEmpty(id) && !map.ContainsKey(id)) map[id] = empty;
            return map;
        }
    }

    public void DeclareState(string camelName, string tsType, string initializer)
    {
        DeclaredStateVarTypes[camelName] = tsType;
        if (!DeclaredStateVars.Add(camelName))
        {
            return;
        }
        var setter = "set" + ReactProjectGenerator.ToPascal(camelName);
        StateDeclarations.Add($"const [{camelName}, {setter}] = useState<{tsType}>({initializer});");
    }
}

public class ControlStateModelInfo
{
    public string Id { get; set; } = string.Empty;
    public string CamelId { get; set; } = string.Empty;
    public string TagName { get; set; } = string.Empty;
    public string InitialText { get; set; } = string.Empty;
    public bool InitialVisible { get; set; } = true;
    public bool InitialEnabled { get; set; } = true;
    public string InitialCssClass { get; set; } = string.Empty;
    public bool HasTextMutation { get; set; }
    public bool HasVisibleMutation { get; set; }
    public bool HasEnabledMutation { get; set; }
    public bool HasCssClassMutation { get; set; }
}

internal record ModelField(string CamelName, string HeaderText, string TsType);

/// <summary>"Fixme" = the control is currently non-functional (clicking/following it does nothing).
/// "Todo" = logic is deferred/pending but the control itself still works.</summary>
internal enum NavigationNoteSeverity { Todo, Fixme }

internal record NavigationNote(NavigationNoteSeverity Severity, string Text);

/// <summary>Structural block tree produced from a sibling control list: real controls, headings,
/// interpolated text, class-marker-delimited groups, and inline-if/else conditionals — built purely
/// from <see cref="ControlNodeIr.TagName"/>/<see cref="ControlNodeIr.RawContent"/> shape, per the
/// "Section/grouping heuristic" and "Inline code interpreter" rules in TASK_v1-react-generator.md.</summary>
internal abstract class Block
{
}

internal sealed class ControlBlock : Block
{
    public ControlBlock(ControlNodeIr node) => Node = node;
    public ControlNodeIr Node { get; }
}

internal sealed class HeadingBlock : Block
{
    public HeadingBlock(int level, string text)
    {
        Level = level;
        Text = text;
    }
    public int Level { get; }
    public string Text { get; }
}

internal sealed class TextBlock : Block
{
    public TextBlock(string jsxExpression) => JsxExpression = jsxExpression;
    public string JsxExpression { get; }
}

internal sealed class GroupBlock : Block
{
    public GroupBlock(string className) => ClassName = className;
    public string ClassName { get; }
    public int? HeadingLevel { get; set; }
    public string? HeadingText { get; set; }
    public List<Block> Children { get; } = new();
}

internal sealed class ConditionalBlock : Block
{
    public ConditionalBlock(string jsCondition) => JsCondition = jsCondition;
    public string JsCondition { get; }
    public List<Block> Then { get; } = new();
    public List<Block> Else { get; } = new();
}

/// <summary>An inline &lt;script&gt; block's original body, kept verbatim (including its
/// unresolved <c>&lt;%= x.ClientID %&gt;</c> jQuery selectors) so a reviewer can see exactly what
/// client-side behavior was not carried over — rendered as a comment, never executed.</summary>
internal sealed class PreservedScriptBlock : Block
{
    public PreservedScriptBlock(string originalScriptBody) => OriginalScriptBody = originalScriptBody;
    public string OriginalScriptBody { get; }
}

internal static class ControlBlockBuilder
{
    // Ordered alternation: inline-if start, inline else, inline end-if, <%= %> interpolation,
    // class="..." marker, and <h1-4> heading text. Whichever alternative matches at a given
    // position wins — order only matters where two patterns could start identically, which none
    // of these do.
    private static readonly Regex TokenPattern = new(
        @"<%\s*if\s*\((?<ifcond>[^)]*)\)\s*\{\s*%>" +
        @"|<%\s*\}\s*else\s*\{\s*%>" +
        @"|<%\s*\}\s*%>" +
        @"|<%=\s*(?<interp>[^%]*?)\s*%>" +
        @"|<%#\s*(?<databind>[^%]*?)\s*%>" +
        @"|class=(?<q>[""'])(?<cls>[\w-]+)\k<q>" +
        @"|<h(?<level>[1-4])[^>]*>(?<heading>.*?)</h\k<level>>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    // An inline <script> block (e.g. ActorDocs.ascx-style jQuery DOM selectors reading
    // $('#<%=btnReload.ClientID%>')) is never a candidate for <%= %> interpolation extraction —
    // its content is client-side JS, not JSX text, and running it through TokenPattern would both
    // scramble the script (only the interpolated fragments survive, the surrounding JS is silently
    // dropped) and emit a bare identifier property access that crashes at render time (see
    // InlineExpressions.TranslateExpression). Pulled out and preserved verbatim as a labeled
    // comment instead — "everything must render" (CLAUDE.md) covers behavior fidelity too, not
    // just the absence of a crash.
    private static readonly Regex ScriptPattern = new(
        @"<script(?:\s+(?:""[^""]*""|'[^']*'|[^>""'])*?)?(?:/>|>(?<body>.*?)</script\s*>)",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<Block> Build(IEnumerable<ControlNodeIr> children, GenerationContext ctx)
    {
        var root = new List<Block>();
        var containers = new Stack<List<Block>>();
        containers.Push(root);
        var groups = new Stack<GroupBlock?>();
        groups.Push(null);
        var conditionals = new Stack<ConditionalBlock>();

        foreach (var child in children)
        {
            if (!string.IsNullOrEmpty(child.TagName))
            {
                var target = groups.Peek()?.Children ?? containers.Peek();
                target.Add(new ControlBlock(child));
                continue;
            }

            if (string.IsNullOrEmpty(child.RawContent))
            {
                continue;
            }

            var cleanRawContent = Regex.Replace(child.RawContent, @"<%--[\s\S]*?--%>", string.Empty);
            if (string.IsNullOrWhiteSpace(cleanRawContent))
            {
                continue;
            }

            foreach (Match script in ScriptPattern.Matches(cleanRawContent))
            {
                var body = script.Groups["body"].Value;
                if (!string.IsNullOrWhiteSpace(body))
                {
                    var target = groups.Peek()?.Children ?? containers.Peek();
                    target.Add(new PreservedScriptBlock(body));
                }
            }
            var rawContentWithoutScripts = ScriptPattern.Replace(cleanRawContent, string.Empty);

            foreach (Match m in TokenPattern.Matches(rawContentWithoutScripts))
            {
                if (m.Groups["ifcond"].Success)
                {
                    var node = new ConditionalBlock(InlineExpressions.TranslateCondition(m.Groups["ifcond"].Value, ctx));
                    (groups.Peek()?.Children ?? containers.Peek()).Add(node);
                    conditionals.Push(node);
                    containers.Push(node.Then);
                    groups.Push(null);
                }
                else if (m.Groups["interp"].Success)
                {
                    var target = groups.Peek()?.Children ?? containers.Peek();
                    target.Add(new TextBlock("{" + InlineExpressions.TranslateExpression(m.Groups["interp"].Value, ctx) + "}"));
                }
                else if (m.Groups["databind"].Success)
                {
                    // <%# ... %> (server-side data-binding, e.g. Eval("Field") in a Repeater/GridView
                    // template) is a different syntax from <%= %> and was previously unmatched by this
                    // pattern entirely — meaning it, and everything else on the same match, was simply
                    // never emitted. Only the specific "Eval(\"Field\")" shape gets a real translation
                    // (to the per-item `row.field` convention GridViewRenderer/RenderRepeaterFallback
                    // already use); anything else gets a visible marker instead of vanishing.
                    var target = groups.Peek()?.Children ?? containers.Peek();
                    target.Add(new TextBlock(TagValidator.AsTextChild(InlineExpressions.TranslateDataBindExpression(m.Groups["databind"].Value))));
                }
                else if (m.Groups["cls"].Success)
                {
                    var group = new GroupBlock(m.Groups["cls"].Value);
                    containers.Peek().Add(group);
                    groups.Pop();
                    groups.Push(group);
                }
                else if (m.Groups["heading"].Success)
                {
                    var level = int.Parse(m.Groups["level"].Value);
                    var text = InlineExpressions.InterpolateText(m.Groups["heading"].Value, ctx);
                    var currentGroup = groups.Peek();
                    if (currentGroup is not null && currentGroup.HeadingText is null)
                    {
                        currentGroup.HeadingLevel = level;
                        currentGroup.HeadingText = text;
                    }
                    else
                    {
                        (groups.Peek()?.Children ?? containers.Peek()).Add(new HeadingBlock(level, text));
                    }
                }
                else if (conditionals.Count > 0 && m.Value.Contains("else", StringComparison.OrdinalIgnoreCase))
                {
                    containers.Pop();
                    groups.Pop();
                    containers.Push(conditionals.Peek().Else);
                    groups.Push(null);
                }
                else if (conditionals.Count > 0)
                {
                    // "<% } %>" end-if.
                    containers.Pop();
                    groups.Pop();
                    conditionals.Pop();
                }
            }
        }

        return root;
    }
}

internal static class InlineExpressions
{
    private static readonly Regex Identifier = new(@"\b[A-Za-z_][A-Za-z0-9_]*\b", RegexOptions.Compiled);
    private static readonly Regex InterpToken = new(@"<%=\s*(?<expr>[^%]+?)\s*%>", RegexOptions.Compiled);
    private static readonly HashSet<string> JsKeywords = new(StringComparer.Ordinal)
    {
        "true", "false", "null"
    };

    // "<%= someControl.ClientID %>" (the classic jQuery-DOM-selector pattern) is one instance of a
    // wider problem: ANY "<%= identifier.PropertyName %>" is a member-access expression, not a
    // plain identifier. Running it through the generic per-identifier Identifier.Replace below
    // would rewrite it to a bare "someControl.propertyName" property access — "someControl" is
    // never declared as a JS value for most control types (asp:Button and friends get no state
    // variable at all, see ControlRenderer.RenderButton), so this throws a ReferenceError at
    // render time (and, worse, fails `tsc` outright with "Cannot find name") for every property,
    // not just ClientID. Matched and resolved first, via ResolveControlMemberAccess, so it can
    // never reach the generic identifier pass as a bare reference either way.
    private static readonly Regex MemberAccess = new(@"\b(?<id>[A-Za-z_][A-Za-z0-9_]*)\.(?<prop>[A-Za-z_][A-Za-z0-9_]*)\b", RegexOptions.Compiled);

    // Matches only the specific "Eval(\"FieldName\")" shape (optionally with a DataFormatString
    // second argument, which is ignored — no format-string translation in V1.0). Anything else
    // inside a <%# %> data-bind expression is out of scope (TASK_inline-expression-fixes.md
    // non-goals) and falls back to a visible TODO marker rather than an attempted translation.
    private static readonly Regex SimpleEval = new(
        @"^Eval\(\s*""(?<field>\w+)""\s*(?:,\s*""[^""]*"")?\s*\)$", RegexOptions.Compiled);
    private static readonly Regex AnyEval = new(
        @"Eval\(\s*""(?<field>\w+)""", RegexOptions.Compiled);

    /// <summary>Translates a C# boolean condition (e.g. "IsRoc || IsAdmin") into the same
    /// expression with each identifier rewritten to its camelCase state-variable form. Purely
    /// structural — never matches on a specific identifier's name.</summary>
    public static string TranslateCondition(string csharpCondition, GenerationContext ctx) => TranslateExpression(csharpCondition, ctx);

    public static string TranslateExpression(string csharpExpression, GenerationContext ctx)
    {
        // Member-access resolution runs first and stashes its (already-final) replacement text
        // behind an opaque placeholder token, so the generic per-identifier pass below — which
        // does not understand quotes or comments — can't re-mangle a quoted literal or a TODO
        // comment it produced (e.g. turning "not resolvable" into "not resolvable" is harmless,
        // but "TODO" becoming "tODO" is not what a reviewer should see).
        var placeholders = new List<string>();
        // ViewState["Key"] reads resolve to component-local state first (Roslyn-based), behind the same opaque placeholders.
        var rewritten = ViewStateMapper.RewriteReads(csharpExpression.Trim(), ctx.ResolveViewStateRead, "__WFM_MEMBER_", placeholders);
        // Session / Application / Cache literal-key reads resolve to the statekit-backed value bags (V3.0).
        rewritten = ServerStateMapper.RewriteReads(rewritten, ctx.ResolveServerStateRead, "__WFM_MEMBER_", placeholders);
        var withPlaceholders = MemberAccess.Replace(rewritten, m =>
        {
            var resolved = ResolveControlMemberAccess(m.Groups["id"].Value, m.Groups["prop"].Value, ctx);
            if (resolved is null)
            {
                // Not a known control — most commonly a page-level Members property being accessed
                // structurally (out of scope here; MemberStateMapper/the generic pass below already
                // owns plain identifier translation) — leave untouched.
                return m.Value;
            }
            var token = $"__WFM_MEMBER_{placeholders.Count}__";
            placeholders.Add(resolved);
            return token;
        });

        // A bare identifier not declared as component state is a real ReferenceError at render time,
        // not a hypothetical one — confirmed live: a master page's own inline expression referencing
        // its own code-behind property (e.g. `<%= CurrentUserName %>`) crashes every page using that
        // layout, since a master page's own Members are never mapped to state at all
        // (MasterLayoutFileBuilder has no Members facet to map). Checked for the *whole* expression,
        // not per-identifier: patching just the unresolvable piece (e.g. leaving a bare `undefined`
        // where an unknown identifier was) still crashes the moment anything chains off it — confirmed
        // live against `emailToShow.Substring(0, emailToShow.Length - 5)`, where `emailToShow` isn't a
        // known control/state var, so even a safely-stubbed `undefined` still throws on `.Substring`.
        var hasUnresolvableIdentifier = Identifier.Matches(withPlaceholders).Cast<Match>().Any(m =>
            !JsKeywords.Contains(m.Value)
            && !m.Value.StartsWith("__WFM_MEMBER_", StringComparison.Ordinal)
            && !ctx.DeclaredStateVars.Contains(ReactProjectGenerator.ToCamel(m.Value))
            && !ctx.KnownMemberStateNames.Contains(ReactProjectGenerator.ToCamel(m.Value)));
        if (hasUnresolvableIdentifier)
        {
            return $"/* TODO: expression not resolvable from IR: {EscapeForJsComment(csharpExpression.Trim())} */ (false as any)";
        }

        var translated = Identifier.Replace(withPlaceholders, m =>
            JsKeywords.Contains(m.Value) || m.Value.StartsWith("__WFM_MEMBER_", StringComparison.Ordinal)
                ? m.Value
                : ReactProjectGenerator.ToCamel(m.Value));

        for (var i = 0; i < placeholders.Count; i++)
        {
            translated = translated.Replace($"__WFM_MEMBER_{i}__", placeholders[i]);
        }
        return translated;
    }

    /// <summary>Resolves "identifier.PropertyName" where identifier is a known control
    /// (<see cref="GenerationContext.ControlsById"/>) to safe, non-crashing JS text — never a bare
    /// reference to the control's identifier. <c>ClientID</c> always resolves (it's just the
    /// control's own Id); any other property resolves to a quoted literal if that property's value
    /// is already present as an attribute on the control's own IR node (e.g. a hardcoded
    /// <c>Text="Refresh"</c>), otherwise a visible TODO marker. Returns <see langword="null"/> when
    /// <paramref name="id"/> isn't a known control at all, so the caller leaves it untouched.</summary>
    private static string? ResolveControlMemberAccess(string id, string propertyName, GenerationContext ctx)
    {
        if (!ctx.ControlsById.TryGetValue(id, out var node))
        {
            return null;
        }

        if (string.Equals(propertyName, "ClientID", StringComparison.OrdinalIgnoreCase))
        {
            return $"'{EscapeForJsString(id)}'";
        }

        if (ctx.ControlStateModels.TryGetValue(id, out var model))
        {
            var propLower = propertyName.ToLowerInvariant();
            if (propLower is "text" or "visible" or "enabled" or "cssclass")
            {
                return $"{model.CamelId}.{ReactProjectGenerator.ToCamel(propertyName)}";
            }
        }

        var camel = ReactProjectGenerator.ToCamel(id);
        if (ctx.DeclaredStateVars.Contains(camel) || ctx.KnownMemberStateNames.Contains(camel))
        {
            if (string.Equals(propertyName, "Text", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(propertyName, "Value", StringComparison.OrdinalIgnoreCase))
            {
                return camel;
            }
        }

        if (node.Attributes.TryGetValue(propertyName, out var value))
        {
            return $"'{EscapeForJsString(value)}'";
        }

        return $"/* TODO: {id}.{propertyName} not resolvable from IR */ (false as any)";
    }

    private static string EscapeForJsString(string value) =>
        value.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "").Replace("\n", "\\n");

    private static string EscapeForJsComment(string value) => value.Replace("*/", "* /");

    /// <summary>Translates a single <c>&lt;%# ... %&gt;</c> data-bind expression body (already
    /// stripped of the delimiters) using the Roslyn BindingExpressionParser and ReactEmitter.</summary>
    public static string TranslateDataBindExpression(string expr)
    {
        return TagValidator.TranslateDataBindingExpression(expr);
    }

    /// <summary>Replaces any <c>&lt;%= expr %&gt;</c> occurrences inside plain text with a JSX
    /// expression placeholder, leaving the surrounding literal text untouched.</summary>
    public static string InterpolateText(string text, GenerationContext ctx) =>
        InterpToken.Replace(text, m => "{" + TranslateExpression(m.Groups["expr"].Value, ctx) + "}").Trim();
}

/// <summary>Which of the three README-visible states a method landed in for this specific run
/// (TASK_v2-translation-wiring.md, requirement 3) — distinct from <see cref="MethodTranslationSource"/>,
/// which is the translator's own tier-reporting enum and doesn't know about DB-access-vs-mechanical
/// or about this generator's control-state safety guard.</summary>
internal enum MethodTranslationState
{
    /// <summary>Flag was off for this run, or the method had no body — the unconditional V1.0
    /// preserved-comment stub, same as always.</summary>
    NotAttempted,

    /// <summary>Real translated logic — either a mechanical rule match or an LLM translation that
    /// passed validation.</summary>
    Translated,

    /// <summary>The DB-access rule swapped the body for a mock-service call — already "resolved,"
    /// not a gap, per CLAUDE.md/versioned-scope.md.</summary>
    DbAccessSwapped,

    /// <summary>Flag was on and translation was attempted, but it fell back to the V1.0 stub —
    /// either the translator itself fell back (LLM unavailable/failed after retry), or this
    /// generator's own control-state safety guard rejected the output (see
    /// <see cref="MethodTranslationCoordinator"/>).</summary>
    Fallback
}

/// <summary>Why a method landed in <see cref="MethodTranslationState"/>, for the per-run README
/// (TASK_v2-translation-wiring.md requirement 3) — kept separate from the translator's own console
/// logging so the README reflects exactly this run, not a general capability claim.</summary>
internal record MethodTranslationOutcome(MethodTranslationState State, string? Detail, MethodTranslationLocation? Location = null);

/// <summary>Where a translated method's output lands (TASK_component-scoped-translation.md).
/// <c>Service</c> = a standalone <c>ServiceFileBuilder</c> module function, zero React scope.
/// <c>Component</c> = a local function inside the generated <c>.tsx</c>, where that page's own
/// <see cref="GenerationContext.DeclaredStateVars"/> are in scope.</summary>
internal enum MethodTranslationLocation { Service, Component }

/// <summary>Bridges <see cref="MethodBodyTranslator"/> (Stage 5/5a, already tested, never
/// reimplemented here) into the generator's synchronous rendering pipeline, and applies the one
/// piece of generator-specific policy the translator itself can't know about: whether the
/// translated code is safe to trust given what the control-mapping pass actually declared as React
/// state, at the specific location it's about to be embedded (TASK_v2-translation-wiring.md's
/// "Known risk" section, refined by TASK_component-scoped-translation.md's location split).</summary>
internal static class MethodTranslationCoordinator
{
    private static readonly Regex SetterCallPattern = new(@"\bset([A-Z][A-Za-z0-9_]*)\s*\(", RegexOptions.Compiled);

    /// <summary>Returns the TypeScript statements to place inside the generated function body for
    /// <paramref name="methodName"/>, and records the outcome for this run into
    /// <see cref="GenerationContext.MethodTranslationOutcomes"/>. Never throws — mirrors
    /// <see cref="MethodBodyTranslator.TranslateAsync"/>'s own "never blocks the rest of a
    /// generation run" guarantee.</summary>
    public static string ResolveMethodBody(GenerationContext ctx, string methodName, string? originalBody, IEnumerable<ParameterIr> parameters, MethodTranslationLocation location)
    {
        var commented = ReactProjectGenerator.CommentOriginalBody(originalBody);

        if (!ctx.EnableLogicTranslation || ctx.LogicTranslator is null || string.IsNullOrWhiteSpace(originalBody))
        {
            ctx.MethodTranslationOutcomes[methodName] = new MethodTranslationOutcome(
                MethodTranslationState.NotAttempted,
                ctx.EnableLogicTranslation ? "no method body in IR" : "logic translation not enabled for this run");
            return BuildStub(commented, methodName);
        }

        var isDbAccess = DatabaseAccessDetector.IsDatabaseAccess(originalBody);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        MethodTranslationResult result;
        try
        {
            // Blocking wait is safe here: this generator has no SynchronizationContext (it runs
            // from tests/CLI-style callers, never inside an ASP.NET request), and every call site
            // in this synchronous rendering pipeline needs the result before it can emit the next
            // line of source — see TASK_v2-translation-wiring.md's decision not to refactor the
            // whole pipeline to async just for this one opt-in path.
            // Members and callable methods are only meaningful where component state is in scope.
            var inComponent = location == MethodTranslationLocation.Component;
            result = ctx.LogicTranslator.TranslateAsync(methodName, originalBody, parameters,
                members: inComponent ? ctx.MemberIrs : null,
                callableMethods: inComponent ? ctx.CallableMethodNames : null,
                controls: inComponent ? ctx.EmitterControlBindings : null,
                resolveRoute: inComponent ? (url => RoutePathResolver.TryResolveInternalTarget(url, ctx.KnownPageRoutes)) : null).GetAwaiter().GetResult();
            // A translated redirect calls navigate(), which the component only has when it imports useNavigate.
            if (inComponent && result.Source != MethodTranslationSource.Fallback && result.Code.Contains("navigate(", StringComparison.Ordinal))
                ctx.UsesRouterNavigate = true;
        }
        catch (Exception ex)
        {
            // MethodBodyTranslator.TranslateAsync already guarantees it never throws - this is an
            // extra belt-and-braces guard so a bug in that guarantee still can't take down a whole
            // generation run (CLAUDE.md's "everything must render" rule).
            Console.WriteLine($"      ⚠️  Stage5 [{methodName}]: unexpected translator exception ({ex.GetType().Name}: {ex.Message}); using V1.0 stub.");
            ctx.MethodTranslationOutcomes[methodName] = new MethodTranslationOutcome(MethodTranslationState.Fallback, $"translator threw {ex.GetType().Name}: {ex.Message}");
            return BuildStub(commented, methodName);
        }
        stopwatch.Stop();

        var tierLabel = result.Source switch
        {
            MethodTranslationSource.RuleMatched when isDbAccess => "rule-matched, db-access",
            MethodTranslationSource.RuleMatched => "rule-matched, mechanical",
            MethodTranslationSource.LlmTranslated => "LLM",
            _ => "fallback"
        };
        Console.WriteLine($"      translating {methodName}... done ({tierLabel}, {stopwatch.Elapsed.TotalSeconds:0.0}s)");

        if (result.Source == MethodTranslationSource.Fallback)
        {
            // result.Code is already MethodBodyTranslator.BuildFallbackStub's own output (original
            // C# as a comment + "// TODO: wire to real API" + a safe `return undefined as any;`) —
            // used as-is rather than re-wrapped, so there is exactly one fallback-stub format, not two.
            ctx.MethodTranslationOutcomes[methodName] = new MethodTranslationOutcome(
                MethodTranslationState.Fallback, "LLM translation unavailable or failed validation after one retry");
            return result.Code;
        }

        // Both safety checks below are scoped to LLM output only. The mechanical/DB-access rule
        // tiers are already fully deterministic and tested (MethodBodyTranslator's own test suite;
        // this task doesn't rebuild them) and their comment blocks legitimately quote the original
        // C# verbatim, including real control-property references (e.g. a data-bound control's own
        // properties) inside a preserved comment — that would otherwise false-positive against the
        // same guard if it ran there too.
        if (result.Source == MethodTranslationSource.LlmTranslated)
        {
            if (TryFindUnsafeControlReference(result.Code, ctx, location, out var offendingControl, out var offendingStatement))
            {
                Console.WriteLine(
                    $"      ⚠️  Stage5 [{methodName}]: translated output references '{offendingControl}' with no accessible React scope " +
                    $"(statement: {offendingStatement}); falling back to the V1.0 stub for this method.");
                ctx.MethodTranslationOutcomes[methodName] = new MethodTranslationOutcome(
                    MethodTranslationState.Fallback,
                    $"translated output referenced control '{offendingControl}' with no accessible React scope (statement: {offendingStatement})");
                return BuildStub(commented, methodName);
            }

            // Live testing against a real phi4-mini surfaced a second failure mode not named in
            // TASK_v2-translation-wiring.md's "Known risk" section but covered by the same CLAUDE.md
            // "everything must render, never a silent build failure" rule: the model can double-escape
            // its own JSON response (e.g. emit the two literal characters `\` `n` where a real newline
            // was intended), which survives MethodTranslationValidator (still valid, non-empty JSON)
            // but is not valid JS/TS syntax outside a string literal. Caught the same way as the
            // control-state guard above — degrade to the ordinary stub, never ship broken source.
            if (HasStrayBackslashOutsideStringLiteral(result.Code))
            {
                Console.WriteLine(
                    $"      ⚠️  Stage5 [{methodName}]: translated output contains a stray backslash-escape outside any string " +
                    "literal (likely a double-escaped LLM response); falling back to the V1.0 stub for this method.");
                ctx.MethodTranslationOutcomes[methodName] = new MethodTranslationOutcome(
                    MethodTranslationState.Fallback,
                    "translated output contained an invalid escape sequence outside a string literal (double-escaped LLM response)");
                return BuildStub(commented, methodName);
            }
        }

        ctx.MethodTranslationOutcomes[methodName] = isDbAccess
            ? new MethodTranslationOutcome(MethodTranslationState.DbAccessSwapped, null, location)
            : new MethodTranslationOutcome(
                MethodTranslationState.Translated,
                result.Source == MethodTranslationSource.LlmTranslated ? "LLM-translated" : "rule-matched (mechanical)",
                location);

        return result.Source == MethodTranslationSource.LlmTranslated
            ? "// LLM-translated — verify\n" + result.Code
            : result.Code;
    }

    private static string BuildStub(string? commentedOriginalBody, string methodName)
    {
        if (commentedOriginalBody is null)
        {
            return $"// TODO: wire to real API — no method body in IR for {methodName}\nreturn undefined as any;";
        }
        return
            "// Original C# (V1.0 — not translated, see CLAUDE.md):\n" +
            commentedOriginalBody + "\n" +
            $"// TODO: wire to real API — call to {methodName} not resolvable from IR\n" +
            "return undefined as any;";
    }

    private static readonly Regex IdentifierPattern = new(@"\b[A-Za-z_][A-Za-z0-9_]*\b", RegexOptions.Compiled);

    /// <summary>Known-risk guard (TASK_v2-translation-wiring.md), broadened by a second failure mode
    /// this task's own live phi4-mini verification surfaced (ValidateForm): the translator works at
    /// the level of language statements and has no idea (a) which controls the control-mapping pass
    /// actually gave a React state slot to (<see cref="GenerationContext.DeclaredStateVars"/>), or
    /// (b) that this generator's only current call site for translated code (<c>ServiceFileBuilder</c>)
    /// emits into a standalone service *module*, which has zero access to any component's React
    /// state regardless of whether a slot exists - a control-property *read* like
    /// `txtFirstName.value` is exactly as broken there as an undeclared `set{ControlId}(...)`
    /// *write*. Both are real `tsc` "Cannot find name" build failures, confirmed live, not
    /// hypothetical - caught here and degraded to the ordinary stub instead of being trusted.</summary>
    private static bool TryFindUnsafeControlReference(string translatedCode, GenerationContext ctx, MethodTranslationLocation location, out string offendingControl, out string offendingStatement)
    {
        foreach (Match m in SetterCallPattern.Matches(translatedCode))
        {
            var camel = ReactProjectGenerator.ToCamel(m.Groups[1].Value);
            if (IsUnsafeControlToken(camel, ctx, location))
            {
                offendingControl = camel;
                offendingStatement = ExtractLine(translatedCode, m.Index);
                return true;
            }
        }

        // Any bare reference to a known control's own Id (a read, not just a write) is checked too,
        // not just setter calls — a control-property *read* is exactly as broken as a write when
        // there's no accessible scope for it (see IsUnsafeControlToken).
        foreach (Match m in IdentifierPattern.Matches(translatedCode))
        {
            if (IsUnsafeControlToken(m.Value, ctx, location))
            {
                offendingControl = m.Value;
                offendingStatement = ExtractLine(translatedCode, m.Index);
                return true;
            }
        }

        // TASK_component-scoped-translation.md's own live phi4-mini run surfaced a third failure
        // mode: at Component location, a control reference *is* a real, declared state variable —
        // but the model still assumes DOM-element/WebForms-control-style access
        // (`txtFirstName.value`, mirroring the original C#'s `txtFirstName.Text`) rather than the
        // raw primitive value React's `useState` actually gives it
        // (`const [txtFirstName] = useState<string>(...)`). Confirmed live as a real `tsc`
        // "Property 'value' does not exist on type 'string'" error, not hypothetical. Narrowed to
        // this specific deny-list (not "any member access") so legitimate string/number/boolean
        // methods the model correctly uses instead (`.trim()`, `.length`, `.toUpperCase()`, etc.)
        // are never rejected — only the WebForms-control-property vocabulary that can never exist
        // on a primitive, mirroring the same property set `InlineExpressions` already treats as
        // "control property" names elsewhere in this generator.
        foreach (Match m in MemberAccessOnDeclaredStateVarPattern.Matches(translatedCode))
        {
            var baseId = m.Groups[1].Value;
            var propertyName = m.Groups[2].Value;
            if (ctx.DeclaredStateVars.Contains(baseId) && WebFormsControlPropertyNames.Contains(propertyName))
            {
                if (ctx.ControlStateModels.Values.Any(cm => cm.CamelId == baseId))
                {
                    continue;
                }
                offendingControl = baseId;
                offendingStatement = ExtractLine(translatedCode, m.Index);
                return true;
            }
        }

        offendingControl = string.Empty;
        offendingStatement = string.Empty;
        return false;
    }

    private static readonly Regex MemberAccessOnDeclaredStateVarPattern = new(@"\b([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled);

    private static readonly HashSet<string> WebFormsControlPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Text", "Value", "Checked", "SelectedValue", "SelectedItem", "SelectedIndex", "Visible", "Enabled", "DataSource"
    };

    /// <summary>Whether a reference to a known control's Id is unsafe at <paramref name="location"/>
    /// (TASK_component-scoped-translation.md). At <see cref="MethodTranslationLocation.Service"/>
    /// (a standalone module, zero component scope) *any* reference to a known control is unsafe,
    /// full stop — even one with a state slot elsewhere is still an undeclared identifier there. At
    /// <see cref="MethodTranslationLocation.Component"/> (a local function inside the same .tsx,
    /// where that page's <c>useState</c> declarations are in scope) a reference is safe exactly when
    /// a real state variable of that name exists (<see cref="GenerationContext.DeclaredStateVars"/>)
    /// — e.g. a control with no state slot at all, like an <c>asp:Label</c> (<c>RenderLabel</c> never
    /// calls <c>DeclareState</c>), is still unsafe even at component scope.</summary>
    private static bool IsUnsafeControlToken(string camelControlId, GenerationContext ctx, MethodTranslationLocation location)
    {
        if (!ctx.ControlsById.ContainsKey(camelControlId))
        {
            return false;
        }
        return location == MethodTranslationLocation.Service || !ctx.DeclaredStateVars.Contains(camelControlId);
    }

    /// <summary>A backslash appearing outside any quoted string is never valid JS/TS source — the
    /// only legitimate use of <c>\</c> is inside a <c>'</c>/<c>"</c>/<c>`</c>-delimited string as an
    /// escape sequence. A naive quote-toggle (no handling of a backslash-escaped quote inside a
    /// string) is deliberately good enough here: it's checking short, LLM-generated statement
    /// blocks for one specific known failure mode, not implementing a JS lexer.</summary>
    private static bool HasStrayBackslashOutsideStringLiteral(string code)
    {
        var inSingle = false;
        var inDouble = false;
        var inBacktick = false;
        foreach (var c in code)
        {
            if (!inDouble && !inBacktick && c == '\'')
            {
                inSingle = !inSingle;
            }
            else if (!inSingle && !inBacktick && c == '"')
            {
                inDouble = !inDouble;
            }
            else if (!inSingle && !inDouble && c == '`')
            {
                inBacktick = !inBacktick;
            }
            else if (!inSingle && !inDouble && !inBacktick && c == '\\')
            {
                return true;
            }
        }
        return false;
    }

    private static string ExtractLine(string text, int index)
    {
        var start = text.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        var end = text.IndexOf('\n', index);
        if (end < 0)
        {
            end = text.Length;
        }
        return text[start..end].Trim();
    }
}

/// <summary>Emits a method as a local function inside the generated component
/// (TASK_component-scoped-translation.md), for the category of method that genuinely needs
/// component-local state (e.g. <c>ValidateForm</c> reading form field values) rather than the
/// service boundary (<c>ServiceFileBuilder</c>, unchanged, still owns DB-access steps). A translated method
/// with parameters gets a typed parameter list (every parameter defaulted, so a call that cannot resolve
/// its arguments still compiles and renders); a body that awaits makes the function <c>async</c>.</summary>
internal static class ComponentScopedMethodEmitter
{
    private static readonly Regex AwaitPattern = new(@"(^|[^\w.$])await\s", RegexOptions.Compiled);

    /// <summary>Ensures <paramref name="methodName"/> is declared once inside the component (idempotent), and returns the
    /// statement to embed at this call site. A successfully-translated <c>bool</c>-returning method gates the rest of its
    /// caller; anything else (including a fallback) is just called for effect, matching V1.0's existing "a step never
    /// blocks the rest of the handler" behavior when nothing was translated. <paramref name="resolvedArgs"/> are the
    /// handler's own arguments when they can be traced to declared state; otherwise the parameter defaults are used and
    /// the call site carries a review marker.</summary>
    public static string EmitCallSite(GenerationContext ctx, string methodName, IReadOnlyList<string>? resolvedArgs = null)
    {
        var camel = ReactProjectGenerator.ToCamel(methodName);
        // A method that is itself a control's workflow handler is declared by the handler wiring (with its own steps); a second
        // declaration here would redeclare the same name.
        if (ctx.WorkflowHandlerNames.Contains(methodName)) return $"await {methodName}();";
        EnsureDeclared(ctx, methodName);

        var parameters = ctx.MethodParameters.GetValueOrDefault(methodName) ?? new List<ParameterIr>();
        var outcome = ctx.MethodTranslationOutcomes.GetValueOrDefault(methodName);
        var translated = outcome?.State == MethodTranslationState.Translated;
        var typed = ctx.TypedScopedMethods.Contains(camel);
        var args = typed && resolvedArgs is { } resolved && resolved.Count == parameters.Count ? string.Join(", ", resolved) : string.Empty;
        var isAsync = ctx.AsyncScopedMethods.Contains(camel);
        var call = $"{(isAsync ? "await " : string.Empty)}{camel}({args})";
        var marker = typed && parameters.Count > 0 && args.Length == 0
            ? $"// TODO: wire to real API — arguments to {methodName} not resolvable from this handler; parameter defaults are used\n  "
            : string.Empty;

        var returnsBool = string.Equals(ctx.MethodReturnTypes.GetValueOrDefault(methodName), "bool", StringComparison.OrdinalIgnoreCase);
        if (translated && returnsBool)
        {
            return $"{marker}if (!{(isAsync ? $"({call})" : call)}) {{ return; }}";
        }
        return $"{marker}{call};";
    }

    /// <summary>
    /// Traces the arguments of the call to <paramref name="methodName"/> inside the handler's own body (parsed with Roslyn). A literal
    /// passes through; anything else must resolve to a declared state variable of a compatible type. Null when the call is not found,
    /// the argument count differs, or any argument cannot be passed without risking a type error, and the caller then uses the
    /// parameter defaults and marks the call site.
    /// </summary>
    public static List<string>? ResolveArguments(GenerationContext ctx, string methodName, string? handlerBody)
    {
        var parameters = ctx.MethodParameters.GetValueOrDefault(methodName) ?? new List<ParameterIr>();
        if (parameters.Count == 0) return new List<string>();
        if (string.IsNullOrWhiteSpace(handlerBody)) return null;

        var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText($"class C {{ void M() {{ {handlerBody} }} }}").GetRoot();
        var call = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>().FirstOrDefault(i => i.Expression switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax id => id.Identifier.Text == methodName,
            Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax { Expression: Microsoft.CodeAnalysis.CSharp.Syntax.ThisExpressionSyntax } m => m.Name.Identifier.Text == methodName,
            _ => false
        });
        if (call is null || call.ArgumentList.Arguments.Count != parameters.Count) return null;

        var resolved = new List<string>();
        for (var i = 0; i < parameters.Count; i++)
        {
            var arg = call.ArgumentList.Arguments[i];
            if (arg.NameColon is not null || arg.RefKindKeyword.RawKind != 0) return null;
            var expectedTs = CSharpTypeMapper.Map(parameters[i].Type).Ts;

            // `int.Parse((sender as LinkButton).CommandArgument)`: the clicked button's argument, which the handler receives as `commandArgument`.
            if (CommandArgumentUse(arg.Expression.ToString()) is { } cmdKind)
            {
                if (cmdKind == "number" && expectedTs is "number" or "any") { resolved.Add("Number(commandArgument)"); continue; }
                if (cmdKind == "string" && expectedTs is "string" or "any") { resolved.Add("commandArgument"); continue; }
                return null;
            }

            if (LiteralArgument(arg.Expression) is { } literal)
            {
                if (!LiteralFits(literal, expectedTs)) return null;
                resolved.Add(literal);
                continue;
            }
            var stateVar = StateVarExpressionResolver.Resolve(handlerBody, arg.Expression.ToString(), ctx.DeclaredStateVars);
            if (stateVar is null) return null;
            // A state variable of another type would be a compile error at the call site, so it is not passed.
            if (expectedTs != "any" && ctx.DeclaredStateVarTypes.GetValueOrDefault(stateVar) != expectedTs) return null;
            resolved.Add(stateVar);
        }
        return resolved;
    }

    private static string? CommandArgumentUse(string expr)
    {
        var text = Regex.Replace(expr, @"\s+", " ").Trim();
        const string source = @"(?:\(\s*sender\s+as\s+\w+\s*\)|\(\s*\w+\s*\)\s*sender|\(\s*\(\s*\w+\s*\)\s*sender\s*\)|sender|e)\s*\.CommandArgument";
        if (Regex.IsMatch(text, @"^(?:int\.Parse|long\.Parse|Int32\.Parse|Int64\.Parse|Convert\.ToInt32|Convert\.ToInt64)\(\s*" + source + @"\s*\)$")) return "number";
        if (Regex.IsMatch(text, "^" + source + "$")) return "string";
        return null;
    }

    private static string? LiteralArgument(Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax e)
    {
        var kind = Microsoft.CodeAnalysis.CSharp.SyntaxKind.None;
        switch (e)
        {
            case Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax l:
                kind = l.Kind();
                return kind switch
                {
                    Microsoft.CodeAnalysis.CSharp.SyntaxKind.StringLiteralExpression => JsonSerializer.Serialize(l.Token.ValueText),
                    Microsoft.CodeAnalysis.CSharp.SyntaxKind.NumericLiteralExpression => Convert.ToString(l.Token.Value, System.Globalization.CultureInfo.InvariantCulture),
                    Microsoft.CodeAnalysis.CSharp.SyntaxKind.TrueLiteralExpression => "true",
                    Microsoft.CodeAnalysis.CSharp.SyntaxKind.FalseLiteralExpression => "false",
                    Microsoft.CodeAnalysis.CSharp.SyntaxKind.NullLiteralExpression => "null",
                    _ => null
                };
            case Microsoft.CodeAnalysis.CSharp.Syntax.PrefixUnaryExpressionSyntax { RawKind: (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.UnaryMinusExpression, Operand: Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax n }
                when n.Kind() == Microsoft.CodeAnalysis.CSharp.SyntaxKind.NumericLiteralExpression:
                return "-" + Convert.ToString(n.Token.Value, System.Globalization.CultureInfo.InvariantCulture);
            default:
                return null;
        }
    }

    private static bool LiteralFits(string literal, string expectedTs) => expectedTs switch
    {
        "any" => true,
        "number" => double.TryParse(literal, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _),
        "string" => literal.StartsWith('"'),
        "boolean" => literal is "true" or "false",
        _ => expectedTs.Contains("| null") && literal == "null"
    };

    /// <summary>Declares <paramref name="methodName"/> inside the component if it has not been yet. Safe to call repeatedly.</summary>
    public static void EnsureDeclared(GenerationContext ctx, string methodName)
    {
        var camel = ReactProjectGenerator.ToCamel(methodName);
        if (ctx.WorkflowHandlerNames.Contains(methodName) || !ctx.GeneratedComponentScopedMethods.Add(camel))
        {
            return;
        }

        var parameters = ctx.MethodParameters.GetValueOrDefault(methodName) ?? new List<ParameterIr>();
        var body = MethodTranslationCoordinator.ResolveMethodBody(
            ctx, methodName, ctx.OriginalMethodBodies.GetValueOrDefault(methodName), parameters, MethodTranslationLocation.Component);

        // A swapped database call leaves `mockService.X(sender, e)` naming parameters this component function does not have.
        body = Regex.Replace(body, @"^(\s*)mockService\.(\w+)\([^)]*\);[ \t]*$", "$1boundaryCall('$2');", RegexOptions.Multiline);

        var outcome = ctx.MethodTranslationOutcomes.GetValueOrDefault(methodName);
        var translated = outcome?.State == MethodTranslationState.Translated;
        var mechanical = translated && outcome?.Detail == "rule-matched (mechanical)";
        var usesAwait = translated && AwaitPattern.IsMatch(body);
        var typed = translated && parameters.Count > 0 && !CSharpTypeMapper.AnyReserved(parameters);

        string header;
        if (typed || usesAwait)
        {
            var parameterList = typed ? CSharpTypeMapper.BuildParameterList(parameters) : "()";
            // The return type is asserted only for mechanical output, which is deterministic; LLM output is left to inference.
            var returnType = mechanical ? CSharpTypeMapper.BuildReturnAnnotation(ctx.MethodReturnTypes.GetValueOrDefault(methodName), usesAwait) : string.Empty;
            // A recursive function needs a stated return type (TypeScript cannot infer one through its own call); a body that returns
            // null cannot be typed as a plain string/number.
            if (translated && Regex.IsMatch(body, @"(?<![\w.$])" + Regex.Escape(camel) + @"\s*\("))
                returnType = usesAwait ? ": Promise<any>" : ": any";
            else if (returnType.Length > 0 && !usesAwait && !returnType.Contains("null") && Regex.IsMatch(body, @"\breturn\s+null\s*;"))
                returnType += " | null";
            header = $"const {camel} = {(usesAwait ? "async " : string.Empty)}{parameterList}{returnType} => {{";
            if (typed) ctx.TypedScopedMethods.Add(camel);
            if (usesAwait) ctx.AsyncScopedMethods.Add(camel);
        }
        else
        {
            // A fallback stub has no return statement, so TypeScript would infer `void` and callers reading the result would not compile.
            // A method that returned a value in C# keeps an `any` return so those callers still type-check against mock data.
            var stubReturn = ctx.MethodReturnTypes.GetValueOrDefault(methodName);
            var returnsValue = !translated && !string.IsNullOrWhiteSpace(stubReturn)
                && !string.Equals(stubReturn.Trim(), "void", StringComparison.OrdinalIgnoreCase);
            header = $"const {camel} = (...args: unknown[]){(returnsValue ? ": any" : string.Empty)} => {{";
        }

        var sb = new StringBuilder();
        sb.Append(header).Append('\n');
        foreach (var line in body.Split('\n'))
        {
            sb.Append("  ").Append(line).Append('\n');
        }
        sb.Append("};");
        ctx.HandlerFunctions.Add(sb.ToString());

        DeclareCalledMethods(ctx, body, methodName);
    }

    /// <summary>Declares every component-scoped method that <paramref name="code"/> calls, so a translated body never calls an undeclared function.</summary>
    public static void DeclareCalledMethods(GenerationContext ctx, string code, string callerMethodName)
    {
        foreach (var name in ctx.CallableMethodNames.ToList())
        {
            if (string.Equals(name, callerMethodName, StringComparison.Ordinal)) continue;
            var camel = ReactProjectGenerator.ToCamel(name);
            if (Regex.IsMatch(code, $@"(?<![\w.$]){Regex.Escape(camel)}\s*\("))
            {
                EnsureDeclared(ctx, name);
            }
        }
    }
}
