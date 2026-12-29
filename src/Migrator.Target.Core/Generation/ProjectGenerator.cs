using System.Text;
using System.Text.Json;
using Migrator.Engine.Contracts;
using Migrator.Target.Core.Contracts;
using Migrator.Target.Core.Ir;
using Migrator.Target.Core.Schema;
using Migrator.Target.Core.Spec;
using Migrator.Target.Core.Translation;
using WebFormsMigrator.IR.Models;

namespace Migrator.Target.Core.Generation;

/// <summary>
/// Whole-app generation from an IR folder: scope -> pages -> app files -> compile gate -> MIGRATION_REPORT.md. Everything that does not depend on the
/// UI framework lives here; a target engine supplies an <see cref="ITargetBackend"/> (page generator, file layout, type checker).
/// </summary>
public sealed class ProjectGenerator
{
    private readonly ITargetBackend _backend;

    public ProjectGenerator(ITargetBackend backend) => _backend = backend;

    public GenerationResult Run(string irFolder, string outputDirectory, GenerationOptions options)
    {
        var ir = IrFolder.Load(irFolder);
        var spec = SpecCatalog.Load(_backend.UiSpecPath);

        var entry = options.EntryForm ?? ir.Project.Source.StartupForm ?? ir.Project.Forms.FirstOrDefault()?.Name
                    ?? throw new InvalidOperationException("No entry form: the project has no forms and none was given.");
        if (!ir.Units.ContainsKey(entry)) throw new InvalidOperationException($"Entry form '{entry}' is not in project.ir.json.");

        var scope = Reachable(ir, entry, options.Depth);
        var opened = new HashSet<string>(scope.Keys, StringComparer.Ordinal);
        if (options.AllUnits || options.Catalog)
            foreach (var name in ir.Units.Keys.OrderBy(n => n, StringComparer.Ordinal)) scope.TryAdd(name, 99);
        var components = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new NameScope(Array.Empty<string>());
        foreach (var name in scope.Keys) components[name] = taken.Unique(Naming.Component(name, ir.Units[name].IsUserControl));

        var result = new GenerationResult { OutputDirectory = outputDirectory };
        var scopeUnits = scope.Keys.Select(n => ir.Units[n]).ToList();

        // Archetypes: what each unit is for (grid, tree, menu, toolbar, list or an ordinary form), by designer first and name second. A unit whose designer
        // under-specifies its archetype gets the missing control or its columns / nodes / items inferred from its code before any page is generated.
        var archetypeRules = ArchetypeRules.Load(options.ArchetypeRulesPath ?? _backend.ArchetypeRulesPath);
        var archetypes = ControlArchetypes.Classify(scope.Keys.ToDictionary(n => n, n => ir.Units[n], StringComparer.Ordinal), archetypeRules);
        IReadOnlyList<string>? RowProperties(string type) => ir.Support?.Classes
            .FirstOrDefault(k => k.Name == type && k.Kind != "enum")?.Members.Where(m => m.Kind == MemberKind.Property && m.Visibility == Visibility.Public && !m.IsStatic).Select(m => m.Name).ToList();
        foreach (var (name, info) in archetypes) ControlArchetypes.Synthesize(ir.Units[name], info, type => RowProperties(type));

        // Only the project classes the generated pages reach (directly or through each other) become part of the app.
        var serverRules = ServerBoundRules.Load(_backend.ServerBoundRulesPath);
        var serverBound = new List<string>();
        // `--api`: server-bound classes are not left out; their public methods become calls to the generated dotnet-api.
        IReadOnlyDictionary<string, ServerClass> apiClasses = options.Api
            ? ServerOperations.Find(ir.Support, serverRules).ToDictionary(c => c.Name, StringComparer.Ordinal)
            : new Dictionary<string, ServerClass>();
        var supportFile = ir.Support is { Classes.Count: > 0 } ? SupportPruner.Reachable(ir.Support, scopeUnits, serverRules, serverBound, apiClasses.Keys.ToHashSet(StringComparer.Ordinal)) : null;

        // External contracts first: the translator needs their vocabulary (facade methods, type names) before any page is generated.
        var contracts = new List<ContractEmitResult>();
        foreach (var file in options.ContractFiles)
        {
            try
            {
                var emitted = ServiceEmitter.Emit(file, scopeUnits, options.ContractScope.Equals("all", StringComparison.OrdinalIgnoreCase), outputDirectory, result.Files,
                    supportFile?.Classes.SelectMany(c => c.Members));
                contracts.Add(emitted);
                result.Issues.AddRange(emitted.OmittedMembers.Concat(emitted.OmittedMethods).Select(m => new GenerationIssue(emitted.Assembly, "contract-secret-omitted", m)));
                result.Issues.AddRange(emitted.CredentialParametersStripped.Distinct().Select(m => new GenerationIssue(emitted.Assembly, "contract-credentials-stripped", $"{m}: credentials parameter removed; the server supplies it")));
                result.Issues.AddRange(emitted.Notes.Select(n => new GenerationIssue(emitted.Assembly, "contract-unmapped", n)));
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
            {
                result.Issues.Add(new GenerationIssue(Path.GetFileName(file), "generation-failed", $"contract could not be used: {ex.Message}"));
            }
        }

        // "llm" runs the rules first; the model tier itself is a later phase, so today it behaves like "rules".
        var translate = options.Translate.Equals("rules", StringComparison.OrdinalIgnoreCase) || options.Translate.Equals("llm", StringComparison.OrdinalIgnoreCase)
                        || options.Translate.Equals("transpiler", StringComparison.OrdinalIgnoreCase);
        var generated = new HashSet<string>(scope.Keys);
        // The project's own non-UI classes become src/support/index.ts; their names are valid types in every translated page.
        var vocabulary = new ContractVocabulary(contracts.FirstOrDefault());
        SupportRegistry? supportRegistry = null;
        if (translate && supportFile is { Classes.Count: > 0 })
        {
            supportRegistry = SupportRegistry.Build(supportFile);
            foreach (var name in supportRegistry.Classes.Keys) vocabulary.SupportTypes.Add(name);
            supportRegistry.ColorAsync(vocabulary, apiClasses);
        }
        // `--api`: client services, DTOs and grid inference over the generated API (schema inferred from the SQL of the server-bound classes).
        ClientServices? clientServices = null;
        if (translate && apiClasses.Count > 0 && ir.Support is { Classes.Count: > 0 } supportForSchema)
        {
            var schemaRules = SchemaInferRules.Load(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_backend.ServerBoundRulesPath)) ?? ".", "schema-infer.json"));
            clientServices = new ClientServices(supportForSchema, apiClasses, SqlSchemaExtractor.Extract(supportForSchema.Classes.Where(k => !k.External), schemaRules));
        }
        var env = translate
            ? new TranslationEnv { Vocabulary = vocabulary, Components = components, Units = ir.Units, Generated = generated, Support = supportRegistry, Resources = new ResourceImages(ir.Resources, options.ImagesFolder), UiLibraryPackage = _backend.UiLibraryPackage, Bypass = BypassRules.Load(_backend.BypassRulesPath), ServerBound = serverRules, ApiClasses = apiClasses, Services = clientServices, RowProperties = RowProperties, UseTranspiler = options.Translate.Equals("transpiler", StringComparison.OrdinalIgnoreCase) }
            : null;
        SupportBuild? support = null;
        if (env is not null && supportRegistry is not null)
        {
            support = new SupportBuild(supportRegistry, env, SupportTranslator.Emit(supportRegistry, env, new HashSet<string>(StringComparer.Ordinal)));
            OutputFiles.Put(outputDirectory, SupportTranslator.ModulePath, support.Module.Source, result.Files);
        }
        var generator = _backend.CreatePageGenerator(spec, ir.Units, components, generated, env);
        if (generator is PageGenerator pageGenerator) pageGenerator.GridRowProperties = RowProperties;
        var pages = new List<(string Unit, int Depth, GeneratedPage Page)>();

        foreach (var (name, depth) in scope)
        {
            try
            {
                var page = generator.Generate(ir.Units[name]);
                _backend.WritePage(outputDirectory, page, result);
                pages.Add((name, depth, page));
                result.GeneratedUnits.Add(name);
                result.Issues.AddRange(page.Issues);
                result.Issues.AddRange(page.NonVisual.Select(n => new GenerationIssue(name, "non-visual", n)));
            }
            catch (Exception ex)
            {
                // Failure isolation: one broken form is reported and never aborts the run.
                result.SkippedUnits.Add(name);
                result.Issues.Add(new GenerationIssue(name, "generation-failed", ex.Message));
            }
        }

        var skippedOutOfScope = ir.Units.Keys.Where(n => !scope.ContainsKey(n)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        result.SkippedUnits.AddRange(skippedOutOfScope);

        if (components.TryGetValue(entry, out var entryComponent) && result.GeneratedUnits.Contains(entry))
        {
            // The entry form's icon is the app's favicon.
            string? favicon = null;
            var entryAttributes = ir.Units[entry].Page.RootControl?.Attributes;
            if (entryAttributes is not null && entryAttributes.TryGetValue("Icon.Data", out var iconData) && entryAttributes.TryGetValue("Icon.Format", out var iconFormat)
                && IconConverter.ToWeb(Convert.FromBase64String(iconData), iconFormat) is { } icon)
            {
                favicon = $"favicon.{icon.Extension}";
                OutputFiles.PutBytes(outputDirectory, "public/" + favicon, icon.Data, result.Files);
            }
            // The catalog lists what the original opens dynamically: every generated unit that no Show / ShowDialog / `new` reaches from the entry form.
            var catalog = (options.Catalog || options.AllUnits)
                ? pages.Where(p => !opened.Contains(p.Unit) && p.Unit != entry)
                    .Select(p => new CatalogEntry(p.Unit, p.Page.ComponentName, archetypes.TryGetValue(p.Unit, out var a) ? a.Archetype : ControlArchetype.Form, ir.Units[p.Unit].Title, false, ir.Units[p.Unit].IsUserControl))
                    .OrderBy(e => e.Archetype).ThenBy(e => e.Unit, StringComparer.Ordinal).ToList()
                : new List<CatalogEntry>();
            if (apiClasses.Count > 0) OutputFiles.Put(outputDirectory, "src/lib/api.ts", ApiClientRuntime.Source, result.Files);
            if (clientServices is not null)
            {
                OutputFiles.Put(outputDirectory, "src/lib/http.ts", HttpClientRuntime.Source, result.Files);
                foreach (var (servicePath, serviceSource) in clientServices.ServiceFiles().Concat(clientServices.DtoFiles())) OutputFiles.Put(outputDirectory, servicePath, serviceSource, result.Files);
                result.Stats["services"] = clientServices.Used.Count();
            }
            if (env?.UseTranspiler == true) OutputFiles.Put(outputDirectory, "src/lib/cs-runtime.ts", Migrator.Transpiler.TranspilerRuntime.Source, result.Files);
            _backend.WriteApp(outputDirectory, "migrated-" + Naming.Camel(Naming.StripPrefix(entry)).ToLowerInvariant(), entryComponent,
                _backend.BundleUiLibrary ? UiLibraryBundle.Deploy(_backend.UiLibraryPath, outputDirectory) : Path.GetFullPath(_backend.UiLibraryPath), result.Files, favicon, catalog, apiClasses.Count > 0);
        }

        var gate = translate ? RunCompileGate(outputDirectory, options, generator, ir, pages, result, support) : new GateSummary();

        if (translate)
        {
            // Translation issues are listed per method in the report; counts also go to the console summary.
            result.Stats["methods"] = pages.Sum(p => p.Page.MethodsTotal);
            result.Stats["methods.complete"] = pages.Sum(p => p.Page.MethodsComplete);
            result.Stats["methods.partial"] = pages.Sum(p => p.Page.MethodsPartial);
            result.Stats["methods.not-translated"] = pages.Sum(p => p.Page.MethodsNotTranslated);
            result.Stats["methods.demoted-by-gate"] = pages.Sum(p => p.Page.MethodsDemoted);
            result.Stats["gate.remaining-errors"] = gate.RemainingErrors;
            if (support is not null)
            {
                result.Stats["support.classes"] = support.Module.Classes;
                result.Stats["support.methods"] = support.Module.Methods.Count;
                result.Stats["support.complete"] = support.Module.Methods.Count(m => m.Status == TranslationStatus.Complete);
                result.Stats["support.partial"] = support.Module.Methods.Count(m => m.Status == TranslationStatus.Partial);
                result.Stats["support.not-translated"] = support.Module.Methods.Count(m => m.Status == TranslationStatus.NotTranslated);
            }
        }

        OutputFiles.Put(outputDirectory, "MIGRATION_REPORT.md", Report(ir, entry, options, spec, pages, result, skippedOutOfScope, contracts, translate, gate, support?.Module, serverBound, archetypes, opened, options.Catalog || options.AllUnits, apiClasses), result.Files);
        return result;
    }


    /// <summary>The support module with what is needed to regenerate it when the compile gate demotes one of its methods.</summary>
    private sealed class SupportBuild
    {
        public SupportBuild(SupportRegistry registry, TranslationEnv env, SupportModule module) { Registry = registry; Env = env; Module = module; }
        public SupportRegistry Registry { get; }
        public TranslationEnv Env { get; }
        public SupportModule Module { get; set; }
        public HashSet<string> Demoted { get; } = new(StringComparer.Ordinal);
    }

    private sealed class GateSummary
    {
        public bool Ran { get; set; }
        public string Note { get; set; } = "";
        public int Iterations { get; set; }
        public int Demoted { get; set; }
        public int RemainingErrors { get; set; }
    }

    /// <summary>
    /// Runs tsc on the generated app; every translated method that contains an error is demoted to commented C# and its page regenerated.
    /// Repeats a few times (demoting a callee can break its callers). Errors outside translated methods are reported, not fixed.
    /// </summary>
    private GateSummary RunCompileGate(string appDir, GenerationOptions options, IPageGenerator generator, IrFolder ir,
        List<(string Unit, int Depth, GeneratedPage Page)> pages, GenerationResult result, SupportBuild? support)
    {
        var gate = new GateSummary();
        if (options.NoCompileGate)
        {
            gate.Note = "skipped (--no-compile-gate)";
            return gate;
        }
        if (!_backend.CanRunTypeCheck(appDir))
        {
            if (!options.CompileGate)
            {
                gate.Note = "not run: dependencies are not installed (use --compile-gate to install them and run it)";
                return gate;
            }
            if (!_backend.TryInstall(appDir, out var installError))
            {
                gate.Note = "not run: npm install failed: " + installError;
                return gate;
            }
        }

        var demoted = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        const int maxIterations = 10;
        List<TscDiagnostic>? diagnostics = null;
        for (var iteration = 0; iteration < maxIterations; iteration++)
        {
            diagnostics = _backend.RunTypeCheck(appDir);
            if (diagnostics is null) { gate.Note = "not run: the compiler could not be started"; return gate; }
            gate.Ran = true;
            if (diagnostics.Count == 0) break;

            var touched = new HashSet<string>(StringComparer.Ordinal);
            var supportTouched = false;
            // Line addresses are mapped against the emission this round's errors refer to: demotions added during the round are not in it yet.
            var snapshot = demoted.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value, StringComparer.Ordinal), StringComparer.Ordinal);
            var supportSnapshot = support is null ? new HashSet<string>() : new HashSet<string>(support.Demoted, StringComparer.Ordinal);
            string[]? supportLines = null;
            var pageLines = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var d in diagnostics)
            {
                if (support is not null && d.File == SupportTranslator.ModulePath)
                {
                    var supportRange = support.Module.Ranges.FirstOrDefault(r => r.Start <= d.Line && d.Line <= r.End);
                    if (supportRange.Key is null) continue;
                    supportLines ??= support.Module.Source.Split('\n');
                    if (support.Demoted.Contains(supportRange.Key)) continue;
                    if (!supportRange.Key.Contains(".get") && !supportRange.Key.Contains(".set") && !supportRange.Key.EndsWith(".constructor", StringComparison.Ordinal)
                        && TryLineKey(supportLines, supportRange.Start, d.Line, supportRange.Key, supportSnapshot) is { } supportLineKey)
                    { if (support.Demoted.Add(supportLineKey)) supportTouched = true; }
                    else if (support.Demoted.Add(supportRange.Key)) supportTouched = true;
                    continue;
                }

                // Methods live in the code-behind file; errors in the markup file are not inside a translated method.
                var index = pages.FindIndex(p => d.File == _backend.CodeFilePath(p.Page));
                if (index < 0) continue;
                var range = pages[index].Page.MethodRanges.FirstOrDefault(r => r.Start <= d.Line && d.Line <= r.End);
                if (range.TsName is null) continue;
                if (!demoted.TryGetValue(pages[index].Unit, out var set)) demoted[pages[index].Unit] = set = new HashSet<string>(StringComparer.Ordinal);
                if (set.Contains(range.TsName)) continue;
                if (!pageLines.TryGetValue(pages[index].Unit, out var source)) pageLines[pages[index].Unit] = source = pages[index].Page.CodeSource.Split('\n');
                // One failing simple statement is commented out on its own; anything else demotes the whole method.
                var before = snapshot.GetValueOrDefault(pages[index].Unit) ?? new HashSet<string>();
                if (TryLineKey(source, range.Start, d.Line, range.TsName, before) is { } lineKey) { if (set.Add(lineKey)) touched.Add(pages[index].Unit); }
                else if (set.Add(range.TsName)) touched.Add(pages[index].Unit);
            }
            if (touched.Count == 0 && !supportTouched) break;

            if (supportTouched)
            {
                support!.Module = SupportTranslator.Emit(support.Registry, support.Env, support.Demoted);
                OutputFiles.Put(appDir, SupportTranslator.ModulePath, support.Module.Source, result.Files);
            }

            foreach (var unit in touched)
            {
                var index = pages.FindIndex(p => p.Unit == unit);
                var page = generator.Generate(ir.Units[unit], demoted[unit]);
                pages[index] = (unit, pages[index].Depth, page);
                _backend.WritePage(appDir, page, result);
            }
            gate.Iterations++;
        }

        gate.Demoted = demoted.Values.Sum(s => s.Count) + (support?.Demoted.Count ?? 0);
        gate.RemainingErrors = diagnostics?.Count ?? 0;
        foreach (var d in (diagnostics ?? new()).Take(40))
            result.Issues.Add(new GenerationIssue(Path.GetFileNameWithoutExtension(d.File), "compile-error", $"{d.File}({d.Line}): {d.Code} {d.Message}"));
        return gate;
    }

    /// <summary>
    /// The statement-level demotion key (`method#codeLineIndex`) for an error line inside a method, or null when the line is not a simple statement of the body
    /// (header, block line, continuation) or the method already lost too many statements: then the whole method is demoted.
    /// </summary>
    private static string? TryLineKey(string[] sourceLines, int rangeStart, int errorLine, string method, ISet<string> demoted)
    {
        // The header is the first code line at or after the range start; the body's code lines follow it.
        var header = rangeStart - 1;
        while (header < sourceLines.Length && !LineDemotion.IsCode(sourceLines[header])) header++;
        if (errorLine - 1 <= header || errorLine - 1 >= sourceLines.Length) return null;

        var already = LineDemotion.For(demoted, method);
        if (already.Count >= LineDemotion.MaxPerMethod) return null;

        var current = 0;
        string? previousCode = null;
        for (var i = header + 1; i < errorLine - 1; i++)
            if (LineDemotion.IsCode(sourceLines[i])) { current++; previousCode = sourceLines[i]; }
        var line = sourceLines[errorLine - 1];
        if (!LineDemotion.IsCode(line) || !LineDemotion.IsSimple(line, previousCode)) return null;
        return $"{method}#{LineDemotion.ToOriginal(current, already)}";
    }

    /// <summary>
    /// Breadth-first over Show/ShowDialog navigation, bounded by depth (null = all reachable). A user control a page creates in code
    /// (`panel.Controls.Add(new X(...))`) is part of that page, so it joins the scope at the page's own depth.
    /// </summary>
    private static Dictionary<string, int> Reachable(IrFolder ir, string entry, int? maxDepth)
    {
        var scope = new Dictionary<string, int>(StringComparer.Ordinal) { [entry] = 0 };
        var queue = new Queue<string>();
        queue.Enqueue(entry);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var created in CreatedUserControls(ir, ir.Units[current]))
                if (scope.TryAdd(created, scope[current])) queue.Enqueue(created);
            if (maxDepth is { } limit && scope[current] >= limit) continue;
            foreach (var nav in ir.Units[current].Page.Navigations.Where(n => n.TargetType is "Show" or "ShowDialog"))
                if (ir.Units.ContainsKey(nav.Target) && scope.TryAdd(nav.Target, scope[current] + 1))
                    queue.Enqueue(nav.Target);
        }
        return scope;
    }

    private static IEnumerable<string> CreatedUserControls(IrFolder ir, UnitIr unit) =>
        System.Text.RegularExpressions.Regex.Matches(Migrator.Target.Core.Translation.ContainerUsage.CodeOf(unit), @"\bnew\s+(\w+)\s*\(")
            .Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal)
            .Where(n => ir.Units.TryGetValue(n, out var u) && u.IsUserControl);

    /// <summary>`--api`: the classes whose methods are calls to the generated API.</summary>
    private static void ApiSection(StringBuilder sb, IReadOnlyDictionary<string, ServerClass> apiClasses)
    {
        if (apiClasses.Count == 0) return;
        sb.AppendLine();
        sb.AppendLine("## API calls");
        sb.AppendLine();
        sb.AppendLine($"**{apiClasses.Count}** server-bound class(es) run behind the generated `dotnet-api`; their public methods are async calls (`src/lib/api.ts`, base URL `window.__API_BASE__` or `http://localhost:5000`). Messages the data classes showed (`MessageBox`) arrive with the reply and open as popups. Run the API with `migrate --target dotnet-api` (same source).");
        sb.AppendLine();
        sb.AppendLine("| Class | Operations |");
        sb.AppendLine("|---|---|");
        foreach (var c in apiClasses.Values.OrderBy(c => c.Name, StringComparer.Ordinal))
            sb.AppendLine($"| {c.Name} | {string.Join(", ", c.Methods.Where(m => !m.HasByRefParameters).Select(m => "`" + m.Route + "`"))} |");
    }

    /// <summary>Archetypes of the generated units, what was inferred for the ones the designer under-specifies, and the `/modules` catalog.</summary>
    private static void ArchetypeSection(StringBuilder sb, IEnumerable<string> generated, Dictionary<string, ArchetypeInfo> archetypes, HashSet<string> opened, string entry, bool catalog)
    {
        var infos = generated.Where(archetypes.ContainsKey).Select(u => archetypes[u]).ToList();
        var special = infos.Where(i => i.Archetype != ControlArchetype.Form).ToList();
        if (special.Count == 0 && !catalog) return;
        sb.AppendLine();
        sb.AppendLine("## Archetypes");
        sb.AppendLine();
        sb.AppendLine("What each unit is for, by its designer first and its name second (`rules/control-archetypes.json`): "
            + string.Join(", ", infos.GroupBy(i => i.Archetype).OrderBy(g => g.Key).Select(g => $"**{g.Count()}** {g.Key.ToString().ToLowerInvariant()}")) + ".");
        if (special.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("| Unit | Archetype | Decided by | Primary control | Opened by code |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var i in special) sb.AppendLine($"| {i.Unit} | {i.Archetype} | {i.Source} | {(i.Primary is null ? "added" : $"`{i.Primary}`")} | {(opened.Contains(i.Unit) ? "yes" : "no")} |");
        }
        var inferred = infos.SelectMany(i => i.Inferred.Select(t => (i.Unit, t))).ToList();
        if (inferred.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Inferred where the designer is silent (the generated controls are marked; check them against the original):");
            sb.AppendLine();
            foreach (var (unit, text) in inferred) sb.AppendLine($"- **{unit}**: {text}");
        }
        if (catalog)
        {
            var catalogued = infos.Where(i => !opened.Contains(i.Unit) && i.Unit != entry).ToList();
            sb.AppendLine();
            sb.AppendLine(catalogued.Count == 0
                ? "Every generated unit is opened by code; the `/modules` catalog is not written."
                : $"**{catalogued.Count}** unit(s) are never opened by code in the original (loaded dynamically or by permission logic): they are listed in the app at `/modules` by archetype and open in a content area. The permission or loading logic itself is not translated.");
        }
    }

    private string Report(IrFolder ir, string entry, GenerationOptions options, SpecCatalog spec,
        List<(string Unit, int Depth, GeneratedPage Page)> pages, GenerationResult result, List<string> outOfScope, List<ContractEmitResult> contracts, bool translate, GateSummary gate, SupportModule? supportModule, List<string> serverBound,
        Dictionary<string, ArchetypeInfo> archetypes, HashSet<string> opened, bool catalog, IReadOnlyDictionary<string, ServerClass> apiClasses)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Migration report — {_backend.Key}");
        sb.AppendLine();
        sb.AppendLine($"- Source: {ir.Project.Source.Technology} ({ir.Project.Source.FrameworkVersion ?? "framework unknown"}), IR schema {ir.Project.SchemaVersion}");
        sb.AppendLine($"- Entry form: **{entry}**; depth: {(options.Depth?.ToString() ?? "all reachable")} navigation hop(s); ui-spec {spec.SpecVersion}");
        sb.AppendLine($"- Generated **{pages.Count}** of {ir.Units.Count} units; not generated: {outOfScope.Count + result.SkippedUnits.Count(s => !outOfScope.Contains(s))}");
        sb.AppendLine();
        sb.AppendLine("This is a **minimum working app, not a finished migration**. Layout comes from Dock/Location facts (no pixels).");
        if (translate)
            sb.AppendLine("Browser-compatible handler logic is translated where supported; unsupported statements remain comments with TODOs. The original C# is preserved in `src/legacy/`.");
        else
            sb.AppendLine("Handler logic is not translated: handlers keep their original C# as comments plus a TODO, and the full code-behind of each page is in `src/legacy/`.");
        sb.AppendLine("Navigation that the IR proves (ShowDialog / Close) is wired to the dialog service. Mock data is marked `// MOCK`.");
        sb.AppendLine();
        sb.AppendLine("## Generated pages");
        sb.AppendLine();
        sb.AppendLine("| Form | Component | Hop | Controls | Handlers | Navigation wired | Issues |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|");
        foreach (var (unit, depth, page) in pages)
            sb.AppendLine($"| {unit} | `{page.ComponentName}` | {depth} | {page.Controls} | {page.Handlers} | {page.NavigationHandlers} | {page.Issues.Count + page.NonVisual.Count} |");

        ArchetypeSection(sb, pages.Select(p => p.Unit), archetypes, opened, entry, catalog);
        ApiSection(sb, apiClasses);

        var extracted = pages.Sum(p => p.Page.IconsExtracted);
        var converted = pages.Sum(p => p.Page.IconsConverted);
        var placeholders = pages.Sum(p => p.Page.IconsPlaceholder);
        if (extracted + converted + placeholders > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Icons");
            sb.AppendLine();
            sb.AppendLine($"{extracted + converted} icon file(s) written to `public/icons/` ({converted} converted to PNG from ICO or BMP), {placeholders} placeholder(s) where the original image could not be read (ImageList streams are decoded for 1, 4, 8, 24 and 32 bits per pixel; other depths and Windows-only formats are not).");
        }

        if (translate)
        {
            var total = pages.Sum(p => p.Page.MethodsTotal);
            var complete = pages.Sum(p => p.Page.MethodsComplete);
            sb.AppendLine();
            sb.AppendLine("## Translation (rules)");
            sb.AppendLine();
            sb.AppendLine($"{total} methods: **{complete} complete** ({(total == 0 ? 0 : 100 * complete / total)}%), {pages.Sum(p => p.Page.MethodsPartial)} partial (TODOs inside), " +
                          $"{pages.Sum(p => p.Page.MethodsNotTranslated)} not translated (kept as commented C#; {pages.Sum(p => p.Page.MethodsDemoted)} of them demoted by the compile gate).");
            sb.AppendLine(gate.Ran
                ? $"Compile gate: ran ({gate.Iterations} regeneration round(s)); {gate.RemainingErrors} TypeScript error(s) remain."
                : $"Compile gate: {(gate.Note.Length > 0 ? gate.Note : "not run")}.");
            sb.AppendLine("Rule-translated code is deterministic but unreviewed: check business logic, async behaviour and everything marked TODO. Original C# is always kept (comments and `src/legacy/`).");
            sb.AppendLine();
            sb.AppendLine("| Form | Methods | Complete | Partial | Not translated |");
            sb.AppendLine("|---|---:|---:|---:|---:|");
            foreach (var (unit, _, page) in pages)
                sb.AppendLine($"| {unit} | {page.MethodsTotal} | {page.MethodsComplete} | {page.MethodsPartial} | {page.MethodsNotTranslated} |");

            var reasons = pages.SelectMany(p => p.Page.TodoReasons).Select(r => r[(r.IndexOf(": ", StringComparison.Ordinal) + 2)..])
                .Select(r => System.Text.RegularExpressions.Regex.Replace(r, @"'[^']*'", "'…'")).GroupBy(r => r).OrderByDescending(g => g.Count()).Take(20).ToList();
            if (reasons.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Most common reasons a statement stayed commented:");
                foreach (var g in reasons) sb.AppendLine($"- {g.Count()}× {g.Key}");
            }

            var bypassed = pages.SelectMany(p => p.Page.Bypassed).Concat(supportModule?.Methods.SelectMany(m => m.Bypasses) ?? Enumerable.Empty<string>()).ToList();
            if (bypassed.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### Windows-specific code bypassed");
                sb.AppendLine();
                sb.AppendLine($"{bypassed.Count} statement(s) use Windows-only APIs that a browser cannot call. Each was replaced by a `// BYPASSED` comment (the original is kept) and the rest of its method was translated. Review what each one did in the original:");
                foreach (var g in bypassed.GroupBy(b => b).OrderByDescending(g => g.Count()).Take(20)) sb.AppendLine($"- {g.Count()}× {g.Key}");
            }

            var serverStubs = supportModule?.Methods.Count(m => m.Reasons.Any(r => r.StartsWith("server-side code", StringComparison.Ordinal))) ?? 0;
            if (serverBound.Count > 0 || serverStubs > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### Server-side code left out (backend work)");
                sb.AppendLine();
                sb.AppendLine($"{serverBound.Count} class(es) that mostly use data access, the file system or configuration are not generated, and {serverStubs} method(s) in generated classes are typed stubs for the same reason. Statements that call them stay TODO until the backend exists (a REST layer over this code):");
                foreach (var name in serverBound.Take(40)) sb.AppendLine($"- {name}");
                if (serverBound.Count > 40) sb.AppendLine($"- ... and {serverBound.Count - 40} more");
            }

            if (supportModule is not null)
            {
                var sm = supportModule.Methods;
                sb.AppendLine();
                sb.AppendLine("### Project classes (`src/support/index.ts`)");
                sb.AppendLine();
                sb.AppendLine($"{supportModule.Classes} classes/enums from the project's own non-form code (static helper classes, data classes, enums); {sm.Count} methods/accessors/constructors: "
                              + $"**{sm.Count(m => m.Status == TranslationStatus.Complete)} complete**, {sm.Count(m => m.Status == TranslationStatus.Partial)} partial, "
                              + $"{sm.Count(m => m.Status == TranslationStatus.NotTranslated)} not translated (typed stubs; original C# kept as comments).");
                var supportReasons = sm.SelectMany(m => m.Reasons).Select(r => System.Text.RegularExpressions.Regex.Replace(r, @"'[^']*'", "'…'"))
                    .GroupBy(r => r).OrderByDescending(g => g.Count()).Take(10).ToList();
                if (supportReasons.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("Most common reasons in project classes:");
                    foreach (var g in supportReasons) sb.AppendLine($"- {g.Count()}× {g.Key}");
                }
                foreach (var note in supportModule.Notes) sb.AppendLine($"- {note}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Manual work by category");
        var order = new[]
        {
            ("generation-failed", "Generation failed (page skipped)"),
            ("fallback-control", "Controls rendered by the closest available library component (marked `/* FALLBACK */`; review behaviour)"),
            ("unsupported-control", "Controls without a library component (`WfUnsupported` placeholder + TODO)"),
            ("nav-multi-target", "Handlers that can open several forms (only the first is wired)"),
            ("nav-out-of-scope", "Navigation to forms that were not generated"),
            ("grid-no-columns", "Grids whose columns are created in code"),
            ("event-not-mapped", "WinForms events with no ui-spec event"),
            ("user-control-inlined", "User controls rendered as panels"),
            ("image-resource", "Designer images not extracted"),
            ("non-visual", "Non-visual components (not rendered)"),
            ("compile-error", "TypeScript errors that remain after the compile gate (not inside translated methods)"),
            ("contract-secret-omitted", "Secret-looking members omitted from generated services (SERVER-ONLY)"),
            ("contract-credentials-stripped", "Service methods kept with their credentials parameter removed (server-side concern)"),
            ("contract-unmapped", "Contract types without a TypeScript mapping (`unknown`)")
        };
        foreach (var (category, title) in order)
        {
            var items = result.Issues.Where(i => i.Category == category).ToList();
            if (items.Count == 0) continue;
            sb.AppendLine();
            sb.AppendLine($"### {title} — {items.Count}");
            foreach (var group in items.GroupBy(i => i.Unit).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                sb.AppendLine($"- **{group.Key}**");
                foreach (var item in group.Take(25)) sb.AppendLine($"  - {item.Message}");
                if (group.Count() > 25) sb.AppendLine($"  - … and {group.Count() - 25} more");
            }
        }

        foreach (var c in contracts)
        {
            sb.AppendLine();
            sb.AppendLine($"## External contract: {c.Assembly}");
            sb.AppendLine();
            sb.AppendLine($"Typed **mock** service generated into `src/services/{c.Assembly.ToLowerInvariant()}/` from the assembly's public API (scope `{c.Scope}`): " +
                          $"{c.DataTypes} data type(s), {c.Enums} enum(s), {c.Methods} service method(s) ({c.CallSites} call site(s) in the generated forms).");
            sb.AppendLine("Calls are async even where the C# API was synchronous. Fixtures are fake and prove shapes only. Pages do not call the service yet (handler translation is a later phase).");
            if (c.OmittedMethods.Count + c.OmittedMembers.Count > 0)
                sb.AppendLine($"Omitted as secret-looking (never shipped to the browser; belong on a server): {c.OmittedMethods.Count} method(s), {c.OmittedMembers.Count} member(s) — listed above.");
        }

        if (outOfScope.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"## Not generated ({outOfScope.Count})");
            sb.AppendLine();
            sb.AppendLine("Outside the requested navigation depth (or not reachable from the entry form): " + string.Join(", ", outOfScope) + ".");
        }

        sb.AppendLine();
        sb.AppendLine("## Known limitations of this generator");
        sb.AppendLine("- Handler bodies are not translated (planned LLM phase). Helper methods exist only in `src/legacy/*.cs.txt`.");
        sb.AppendLine("- `Show()` (modeless) is opened as a dialog; there is no router yet.");
        sb.AppendLine("- Visibility toggled by code, data loading, validation and backend (contract) calls are not wired.");
        sb.AppendLine("- ListView, TreeView, tabs, radio groups, date pickers and group boxes have no library component yet.");
        return sb.ToString();
    }
}
