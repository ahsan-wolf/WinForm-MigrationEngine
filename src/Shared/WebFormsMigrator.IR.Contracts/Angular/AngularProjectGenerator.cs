using System.Text;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// Generates a runnable Angular 21 standalone app from a <see cref="PageIr"/>. UI controls come from
/// the <c>@wf-controls</c> packages (data/core/styles/angular), which are vendored into the output as
/// tarballs and installed with a plain <c>npm install</c> — nothing is copied as source. Models, mock
/// fixtures and services reuse the same builders as the React generator (they are plain TypeScript).
/// Phase 1: single page; master pages, user controls and the Web API wiring come later.
/// </summary>
public sealed class AngularProjectGenerator
{
    private readonly WfControlsPackageInstaller _installer;
    private readonly ThemeProfile _theme;

    /// <param name="wfControlsDeploymentDir">The webforms-ts-controls <c>deployment</c> folder; falls back to
    /// the <see cref="WfControlsPackageInstaller.DeploymentPathEnvVar"/> environment variable.</param>
    public AngularProjectGenerator(string? wfControlsDeploymentDir = null, string template = "default")
    {
        _theme = ThemeProfile.ForTemplate(template);
        _installer = new WfControlsPackageInstaller(wfControlsDeploymentDir);
    }

    public static PageIr LoadIr(string irFilePath) => ReactProjectGenerator.LoadIr(irFilePath);

    /// <summary>Writes the project to <paramref name="outputRootDir"/>/&lt;PageName&gt;/ and returns that path.</summary>
    public string Generate(PageIr ir, string outputRootDir) =>
        GenerateInto(ir, Path.Combine(outputRootDir, NameCasing.SanitizePageName(ir.Name)));

    /// <summary>Writes the project directly into <paramref name="projectDir"/> (no extra
    /// &lt;PageName&gt; level) — used with the <see cref="OutputLayout"/> folders, where the project and
    /// output-type folders already exist.</summary>
    public string GenerateInto(PageIr ir, string projectDir)
    {
        var pageName = NameCasing.SanitizePageName(ir.Name);
        var kebab = NameCasing.ToKebabCase(pageName);
        foreach (var dir in new[] { "src/app", "src/components", "src/models", "src/services" })
        {
            Directory.CreateDirectory(Path.Combine(projectDir, dir));
        }

        var vendored = _installer.Install(projectDir);

        // Same model discovery the React generator uses: entity/fields come from BoundField/Eval shape.
        var ctx = new GenerationContext(pageName) { UsesExtras = _installer.ProvidesExtras("angular"), UsesLists = _installer.ProvidesLists("angular") };
        if (ir.RootControl is not null)
        {
            GridViewRenderer.DiscoverModel(ir.RootControl.Children, ctx);
        }
        ModelInference.Apply(ctx);

        var className = $"{pageName}Component";
        var page = new AngularPageBuilder(ir, ctx, new AngularBuildOptions { Theme = _theme }).Build(className, $"app-{kebab}");

        Write(projectDir, $"src/components/{kebab}.component.ts", page.ComponentTs);
        Write(projectDir, $"src/components/{kebab}.component.html", page.TemplateHtml);

        if (ctx.EntityName is not null)
        {
            var camel = ReactProjectGenerator.ToCamel(ctx.EntityName);
            Write(projectDir, $"src/models/{ctx.EntityName}.ts", ModelFileBuilder.Build(ctx));
            Write(projectDir, $"src/services/{camel}MockData.ts", MockDataFileBuilder.Build(ctx));
            Write(projectDir, $"src/services/{camel}Service.ts", ServiceFileBuilder.Build(ctx));
        }
        Write(projectDir, "src/services/repository.ts", StaticFiles.RepositoryForAngular);
        Write(projectDir, "src/services/format.ts", FormatHelpers.TypeScript); // .NET format-string helpers (shared with React)
        Write(projectDir, "src/services/control-state.ts", AngularStaticFiles.ControlStateTs);
        Write(projectDir, "src/state/server-state.ts", AngularStaticFiles.ServerStateTs);
        StaticFiles.WriteStateKit(projectDir, "angular");

        Write(projectDir, "package.json", AngularStaticFiles.PackageJson(kebab, vendored, _theme));
        Write(projectDir, "angular.json", AngularStaticFiles.AngularJson(kebab, _theme));
        Write(projectDir, "tsconfig.json", AngularStaticFiles.TsConfig);
        Write(projectDir, "tsconfig.app.json", AngularStaticFiles.TsConfigApp);
        Write(projectDir, "src/index.html", AngularStaticFiles.IndexHtml(pageName));
        Write(projectDir, "src/main.ts", AngularStaticFiles.MainTs);
        Write(projectDir, "src/styles.css", AngularStaticFiles.StylesCssFor(_theme));
        Write(projectDir, "theme.profile.json", _theme.ToJson());
        Write(projectDir, "src/env.js", AngularStaticFiles.EnvJs);
        Write(projectDir, "src/app/app.config.ts", AngularStaticFiles.AppConfigTs);
        Write(projectDir, "src/app/app.component.ts", AngularStaticFiles.AppComponentTs);
        Write(projectDir, "src/app/app.routes.ts",
            "import { Routes } from '@angular/router';\n" +
            $"import {{ {className} }} from '../components/{kebab}.component';\n\n" +
            $"export const routes: Routes = [\n  {{ path: '', component: {className} }},\n  {{ path: '**', redirectTo: '' }},\n];\n");
        Write(projectDir, ".gitignore", AngularStaticFiles.GitIgnore);
        Write(projectDir, "README.md", BuildReadme(ir, ctx, page, vendored));

        return projectDir;
    }

    private static void Write(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string BuildReadme(PageIr ir, GenerationContext ctx, AngularPageResult page, IReadOnlyDictionary<string, string> vendored)
    {
        var sb = new StringBuilder();
        sb.Append($"# {ctx.PageName} (generated, Angular)\n\n");
        sb.Append("Generated by the Angular engine (**Phase 1**, single page). UI controls are the `@wf-controls` packages ");
        sb.Append("(`data`, `core`, `styles`, `angular`), vendored in `vendor/` and installed from there.\n\n");
        sb.Append("## Run it\n\n```\nnpm install\nnpm start\n```\n\n");
        sb.Append("Requires Node 20+ and Angular 21.2+ (the `@wf-controls/angular` adapter's peer requirement — not Angular 17). ");
        sb.Append("Vendored tarballs: " + string.Join(", ", vendored.Values.Select(v => $"`{v}`")) + ".\n\n");
        sb.Append("## What's real vs. mocked vs. deferred\n\n");
        sb.Append("- Control structure and field/state wiring are deterministic translations of the IR, rendered with `@wf-controls` components.\n");
        sb.Append("- All data is in-memory mock data (`src/services/`) — no backend needed. Set `WFM_USE_MOCK_DATA` to `'false'` in `src/env.js` to call the generated .NET Web API.\n");
        sb.Append("- Code-behind business logic is **not** translated to client TypeScript: event handlers are stubs carrying the original C# as a comment; the logic belongs in the .NET Web API.\n");
        sb.Append("- Authentication, where present, is an explicit mock (`demo` / `demo`) — not production security (real auth maps in V3.0).\n");
        sb.Append("- Master pages are flattened (no shared layout component yet); `Page_Load` is a review-marked stub; cross-page navigation is a `TODO`.\n\n");

        ViewStateMapper.AppendReadmeSection(sb, ctx.ViewState, ctx.ViewStateVarName ?? "viewState");
        ServerStateMapper.AppendReadmeSection(sb, ctx.ServerState);
        ServerStateUsageDetector.AppendReadmeSection(sb, ctx.ServerStateUsages);

        sb.Append("## Controls that used the generic fallback wrapper\n\n");
        if (page.Unmapped.Count == 0) sb.Append("None — every control matched a known archetype.\n");
        foreach (var tag in page.Unmapped)
        {
            sb.Append($"- `{tag}` — rendered as `<div data-unmapped=\"{tag}\">`; add a mapping (or a `wfm-config.json` override) if this control recurs.\n");
        }
        if (page.Notes.Count > 0)
        {
            sb.Append("\n## Known gaps in this page\n\n");
            foreach (var note in page.Notes) sb.Append($"- {note}\n");
        }
        return sb.ToString();
    }
}
