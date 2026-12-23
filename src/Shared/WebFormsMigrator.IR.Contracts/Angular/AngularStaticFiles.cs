using System.Text;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>Project scaffold for a generated Angular app. Nothing here knows about IR shape — it is
/// the Angular analogue of <c>StaticFiles</c> for the React generator.</summary>
internal static class AngularStaticFiles
{
    /// <summary>The @wf-controls Angular adapter requires Angular &gt;= 21.2 (its peerDependencies), not 17+.</summary>
    private const string AngularVersion = "^21.2.0";

    public static string PackageJson(string appName, IReadOnlyDictionary<string, string> vendored, ThemeProfile? theme = null)
    {
        var sb = new StringBuilder();
        sb.Append("{\n");
        sb.Append($"  \"name\": \"{appName}\",\n");
        sb.Append("  \"private\": true,\n  \"version\": \"0.1.0\",\n");
        sb.Append("  \"scripts\": {\n    \"start\": \"ng serve\",\n    \"build\": \"ng build\"\n  },\n");
        sb.Append("  \"dependencies\": {\n");
        foreach (var pkg in new[] { "common", "compiler", "core", "forms", "platform-browser", "router" })
        {
            sb.Append($"    \"@angular/{pkg}\": \"{AngularVersion}\",\n");
        }
        // All four tarballs are direct file: dependencies so npm resolves @wf-controls/data (not on a registry) locally.
        foreach (var (name, file) in vendored)
        {
            sb.Append($"    \"@wf-controls/{name}\": \"file:vendor/{file}\",\n");
        }
        // Same Bootstrap the React target ships for the "bootstrap" template.
        if (theme?.IsBootstrap == true) sb.Append("    \"bootstrap\": \"^5.3.3\",\n");
        sb.Append("    \"rxjs\": \"~7.8.0\",\n    \"tslib\": \"^2.8.1\",\n    \"zone.js\": \"~0.15.0\"\n  },\n");
        // extras-<adapter> depends on @wf-controls/extras, which (like data) is not on a registry.
        var extrasOverride = string.Concat(new[] { "extras", "lists" }.Where(vendored.ContainsKey)
            .Select(k => ",\n    \"@wf-controls/" + k + "\": \"$@wf-controls/" + k + "\""));
        sb.Append("  \"overrides\": {\n    \"@wf-controls/data\": \"$@wf-controls/data\",\n    \"@wf-controls/core\": \"$@wf-controls/core\"" + extrasOverride + "\n  },\n");
        sb.Append($"  \"devDependencies\": {{\n    \"@angular/build\": \"{AngularVersion}\",\n    \"@angular/cli\": \"{AngularVersion}\",\n    \"@angular/compiler-cli\": \"{AngularVersion}\",\n    \"typescript\": \"~5.9.2\"\n  }}\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    public static string AngularJson(string appName, ThemeProfile? theme = null) =>
        "{\n" +
        "  \"$schema\": \"./node_modules/@angular/cli/lib/config/schema.json\",\n" +
        "  \"version\": 1,\n" +
        "  \"projects\": {\n" +
        $"    \"{appName}\": {{\n" +
        "      \"projectType\": \"application\",\n" +
        "      \"root\": \"\",\n" +
        "      \"sourceRoot\": \"src\",\n" +
        "      \"architect\": {\n" +
        "        \"build\": {\n" +
        "          \"builder\": \"@angular/build:application\",\n" +
        "          \"options\": {\n" +
        "            \"outputPath\": \"dist\",\n" +
        "            \"index\": \"src/index.html\",\n" +
        "            \"browser\": \"src/main.ts\",\n" +
        "            \"polyfills\": [\"zone.js\"],\n" +
        "            \"tsConfig\": \"tsconfig.app.json\",\n" +
        "            \"styles\": [\n" +
        (theme?.IsBootstrap == true ? "              \"node_modules/bootstrap/dist/css/bootstrap.min.css\",\n" : "") +
        "              \"node_modules/@wf-controls/styles/css/bundles/modern-full.css\",\n" +
        "              \"node_modules/@wf-controls/styles/css/adapters.css\",\n" +
        "              \"src/styles.css\"\n" +
        "            ],\n" +
        "            \"scripts\": [\"src/env.js\"]\n" +
        "          },\n" +
        "          \"configurations\": {\n" +
        "            \"development\": { \"optimization\": false, \"extractLicenses\": false, \"sourceMap\": true }\n" +
        "          },\n" +
        "          \"defaultConfiguration\": \"development\"\n" +
        "        },\n" +
        "        \"serve\": {\n" +
        "          \"builder\": \"@angular/build:dev-server\",\n" +
        $"          \"options\": {{ \"buildTarget\": \"{appName}:build:development\" }}\n" +
        "        }\n" +
        "      }\n" +
        "    }\n" +
        "  }\n" +
        "}\n";

    public const string TsConfig =
        "{\n" +
        "  \"compileOnSave\": false,\n" +
        "  \"compilerOptions\": {\n" +
        "    \"strict\": true,\n" +
        "    \"noImplicitOverride\": true,\n" +
        "    \"skipLibCheck\": true,\n" +
        "    \"isolatedModules\": true,\n" +
        "    \"experimentalDecorators\": true,\n" +
        "    \"importHelpers\": true,\n" +
        "    \"target\": \"ES2022\",\n" +
        "    \"module\": \"preserve\",\n" +
        "    \"moduleResolution\": \"bundler\"\n" +
        "  },\n" +
        "  \"angularCompilerOptions\": {\n" +
        "    \"strictInjectionParameters\": true,\n" +
        "    \"strictInputAccessModifiers\": true,\n" +
        "    \"strictTemplates\": false\n" +
        "  }\n" +
        "}\n";

    public const string TsConfigApp =
        "{\n" +
        "  \"extends\": \"./tsconfig.json\",\n" +
        "  \"compilerOptions\": { \"outDir\": \"./out-tsc/app\", \"types\": [] },\n" +
        "  \"include\": [\"src/**/*.ts\"],\n" +
        "  \"exclude\": [\"src/**/*.spec.ts\"]\n" +
        "}\n";

    public static string IndexHtml(string title) =>
        "<!doctype html>\n<html lang=\"en\">\n  <head>\n    <meta charset=\"utf-8\" />\n" +
        $"    <title>{title}</title>\n    <base href=\"/\" />\n    <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />\n" +
        "  </head>\n  <body>\n    <app-root></app-root>\n  </body>\n</html>\n";

    public const string MainTs =
        "import { bootstrapApplication } from '@angular/platform-browser';\n" +
        "import { appConfig } from './app/app.config';\n" +
        "import { AppComponent } from './app/app.component';\n\n" +
        "bootstrapApplication(AppComponent, appConfig).catch((err) => console.error(err));\n";

    public const string AppConfigTs =
        "import { ApplicationConfig, provideZoneChangeDetection } from '@angular/core';\n" +
        "import { provideRouter } from '@angular/router';\n" +
        "import { routes } from './app.routes';\n\n" +
        "export const appConfig: ApplicationConfig = {\n" +
        "  providers: [provideZoneChangeDetection({ eventCoalescing: true }), provideRouter(routes)],\n" +
        "};\n";

    public const string AppComponentTs =
        "import { Component } from '@angular/core';\n" +
        "import { RouterOutlet } from '@angular/router';\n\n" +
        "@Component({\n  selector: 'app-root',\n  standalone: true,\n  imports: [RouterOutlet],\n  template: '<router-outlet />',\n})\n" +
        "export class AppComponent {}\n";

    /// <summary>App shell for a multi-page project: a slim bar linking to the all-pages index, then the routed page.</summary>
    public const string ShellAppComponentTs =
        "import { Component } from '@angular/core';\n" +
        "import { RouterLink, RouterOutlet } from '@angular/router';\n\n" +
        "@Component({\n  selector: 'app-root',\n  standalone: true,\n  imports: [RouterLink, RouterOutlet],\n  template: `\n" +
        "    <nav class=\"wfm-shell-bar\"><a routerLink=\"/pages\">&#9776; All pages</a></nav>\n" +
        "    <router-outlet />\n  `,\n})\nexport class AppComponent {}\n";

    /// <summary>V3.0 server-state module (Angular). Mock identity: the user holds every role ('*') so gated UI renders.</summary>
    public const string ServerStateTs =
        "// V3.0: statekit-backed stand-ins for ASP.NET Session / Application / Cache.\n" +
        "// The identity below is a MOCK that holds every role so gated UI renders — not production auth.\n" +
        "import { SessionManager, createStore, webStorage } from '../statekit/core';\n\n" +
        "export const session = new SessionManager({ name: 'wfm' });\n" +
        "session.signIn({ id: 'mock-user', name: 'Mock User', roles: ['*'] });\n\n" +
        "/** Session[\"Key\"] values: per browser tab (sessionStorage mirror). */\n" +
        "export const sessionStore = createStore<Record<string, any>>({}, { key: 'wfm.session.values', storage: webStorage('session') });\n" +
        "/** Application[\"Key\"] / Cache[\"Key\"] values: shared in memory for the running app. */\n" +
        "export const appStore = createStore<Record<string, any>>({});\n\n" +
        "/** True when the session holds any of the roles (the mock user holds '*', i.e. all). */\n" +
        "export function hasAnyRole(roles: string[]): boolean {\n" +
        "  const user = session.store.getState().user;\n" +
        "  return !!user && (user.roles.includes('*') || roles.some((r) => user.roles.includes(r)));\n" +
        "}\n";

    /// <summary>Shape of the per-control signal for controls whose properties code-behind changes (lblTitle.Text, pnlX.Visible ...).</summary>
    public const string ControlStateTs =
        "/** Mutable properties of a server control that code-behind changes, held in one signal per control. */\n" +
        "export interface ControlState {\n  text: string;\n  visible: boolean;\n  enabled: boolean;\n  cssClass: string;\n}\n";

    public const string StylesCss =
        "/* Theme CSS comes from @wf-controls/styles (see angular.json). Page-level overrides go here. */\n" +
        "body { font-family: system-ui, sans-serif; margin: 1rem; }\n" +
        ".wfm-state-hidden { display: none; }\n" +
        "/* Original row styles aren't available: make Select / Edit visible on any grid row. */\n" +
        "tr[aria-selected=\"true\"] > td, tr.edit > td { background: rgba(13, 110, 253, .14); }\n" +
        ".wfm-shell-bar { padding: .5rem 1rem; background: #0f172a; margin: -1rem -1rem 1rem; }\n" +
        ".wfm-shell-bar a { color: #fff; text-decoration: none; font-weight: 600; }\n" +
        ".wfm-index { columns: 3 260px; list-style: none; padding: 0; }\n" +
        ".wfm-index li { padding: .15rem 0; } .wfm-index small { color: #64748b; margin-left: .35rem; }\n";

    /// <summary>Base styles plus the shared theme tokens as CSS variables. The template layer mirrors what React
    /// applies per element: <c>default</c> styles bare buttons/inputs from the tokens, <c>bootstrap</c> overrides
    /// <c>.btn-primary</c> with the primary token (as React's ThemeStyles.Button does).</summary>
    public static string StylesCssFor(ThemeProfile? theme)
    {
        theme ??= ThemeProfile.Default;
        var sb = new StringBuilder();
        sb.Append("/* Shared theme profile (theme.profile.json) — the same tokens React reads in theme.config.ts. */\n");
        sb.Append(theme.ToCssVariables());
        sb.Append(StylesCss);
        if (theme.IsBootstrap)
        {
            sb.Append(".btn-primary { background-color: var(--wfm-primary); border-color: var(--wfm-primary); }\n");
            sb.Append(".me-3 { margin-right: 1rem; }\n");
            // Match React's Bootstrap reboot (no page margin) and let the layout's own navbar replace the shell's fallback bar.
            sb.Append("body { margin: 0; }\n");
            sb.Append("body:has(.navbar) .wfm-shell-bar { display: none; }\n");
        }
        else
        {
            sb.Append("button.btn-primary, button:not([class]) { background-color: var(--wfm-primary); color: var(--wfm-background); padding: var(--wfm-space-sm); border: none; }\n");
            sb.Append("input:not([type=checkbox]):not([type=radio]):not([type=hidden]), select, textarea { padding: var(--wfm-space-sm); border: 1px solid var(--wfm-secondary); }\n");
        }
        return sb.ToString();
    }

    /// <summary>Runtime switch read by services/repository.ts (an Angular build has no Vite env).</summary>
    public const string EnvJs =
        "// Runtime config for the generated services. Mock data by default; set WFM_USE_MOCK_DATA to 'false'\n" +
        "// (and WFM_API_BASE_URL) to call the generated .NET Web API in ../backend instead.\n" +
        "window.__WFM_ENV__ = { WFM_USE_MOCK_DATA: 'true', WFM_API_BASE_URL: 'http://localhost:5000' };\n";

    public const string GitIgnore = "node_modules/\ndist/\n.angular/\nout-tsc/\n";
}
