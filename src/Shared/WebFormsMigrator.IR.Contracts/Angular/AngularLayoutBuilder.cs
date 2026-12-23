using System.Text;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// Shared layout for a master page: the Angular analogue of React's <c>MasterLayoutFileBuilder</c>. Same
/// structure (Bootstrap navbar with brand, top-level links, All Pages / Controls / Master Layouts dropdowns,
/// main slot, footer) driven by the same <see cref="RoutePathResolver"/> nav items, so both targets frame a page identically.
/// </summary>
internal static class AngularLayoutBuilder
{
    public static string Build(string layoutName, string masterName, IReadOnlyDictionary<string, string> knownRoutes)
    {
        var navItems = RoutePathResolver.GetTopLevelNavItems(knownRoutes);
        var groups = new (string Key, string Label, string Css, List<TopLevelNavItem> Items)[]
        {
            ("pages", "All Pages", "text-info", RoutePathResolver.GetAllPageNavItems(knownRoutes)),
            ("controls", "Controls", "text-warning", RoutePathResolver.GetAllControlNavItems(knownRoutes)),
            ("layouts", "Master Layouts", "text-light", RoutePathResolver.GetAllLayoutNavItems(knownRoutes)),
        };
        var brand = !string.IsNullOrWhiteSpace(masterName)
            ? NameCasing.ToTitleCase(RoutePathResolver.StripAspxExtension(masterName).Replace("-", " ").Replace("_", " "))
            : "WebForms Application";
        var help = knownRoutes.Values.FirstOrDefault(r => r.Equals("/help", StringComparison.OrdinalIgnoreCase) || r.EndsWith("/help", StringComparison.OrdinalIgnoreCase));
        var login = knownRoutes.Values.FirstOrDefault(r => r.Equals("/login", StringComparison.OrdinalIgnoreCase) || r.EndsWith("/login", StringComparison.OrdinalIgnoreCase) || r.EndsWith("/logout", StringComparison.OrdinalIgnoreCase));

        var t = new StringBuilder();
        t.Append("    <div class=\"d-flex flex-column min-vh-100\">\n");
        t.Append("      <nav class=\"navbar navbar-expand-lg navbar-dark bg-dark shadow-sm\">\n");
        t.Append("        <div class=\"container-fluid\">\n");
        t.Append($"          <a class=\"navbar-brand fw-bold\" routerLink=\"/\">{AngularHtml.EscapeText(brand)}</a>\n");
        t.Append("          <div class=\"collapse navbar-collapse show\">\n");
        t.Append("            <ul class=\"navbar-nav me-auto mb-2 mb-lg-0\">\n");
        foreach (var item in navItems)
            t.Append($"              <li class=\"nav-item\"><a class=\"nav-link\" routerLink=\"{AngularHtml.EscapeAttr(item.Route)}\">{AngularHtml.EscapeText(item.Label)}</a></li>\n");
        foreach (var g in groups.Where(g => g.Items.Count > 0))
        {
            t.Append("              <li class=\"nav-item dropdown position-relative\">\n");
            t.Append($"                <a class=\"nav-link dropdown-toggle {g.Css}\" href=\"#\" role=\"button\" (click)=\"toggle('{g.Key}'); $event.preventDefault()\">{g.Label} ({g.Items.Count})</a>\n");
            t.Append($"                @if (open === '{g.Key}') {{\n");
            t.Append("                  <ul class=\"dropdown-menu dropdown-menu-dark show position-absolute\" style=\"max-height: 420px; overflow-y: auto; z-index: 1050\">\n");
            foreach (var item in g.Items)
                t.Append($"                    <li><a class=\"dropdown-item\" routerLink=\"{AngularHtml.EscapeAttr(item.Route)}\" (click)=\"open = null\">{AngularHtml.EscapeText(item.Label)}</a></li>\n");
            t.Append("                  </ul>\n                }\n");
            t.Append("              </li>\n");
        }
        t.Append("            </ul>\n");
        t.Append("            <div class=\"d-flex align-items-center text-white\">\n");
        t.Append("              <span class=\"me-3 small text-light\">Hello, <strong class=\"text-white\">Admin</strong></span>\n");
        if (help is not null) t.Append($"              <a class=\"btn btn-sm btn-outline-light me-2\" routerLink=\"{AngularHtml.EscapeAttr(help)}\">Help</a>\n");
        if (login is not null) t.Append($"              <a class=\"btn btn-sm btn-outline-danger\" routerLink=\"{AngularHtml.EscapeAttr(login)}\">Sign Out</a>\n");
        t.Append("            </div>\n          </div>\n        </div>\n      </nav>\n");
        t.Append("      <main class=\"flex-grow-1 container-fluid py-4 px-4 bg-light bg-opacity-10\">\n        <router-outlet />\n      </main>\n");
        t.Append("      <footer class=\"border-top py-3 text-center text-muted small bg-light mt-auto\">\n");
        t.Append("        <div class=\"container-fluid\"><span>Modernized Web Application &bull; Demo Environment</span></div>\n      </footer>\n    </div>\n");

        var kebab = NameCasing.ToKebabCase(layoutName);
        return "import { Component } from '@angular/core';\n" +
               "import { RouterLink, RouterOutlet } from '@angular/router';\n\n" +
               "@Component({\n" +
               $"  selector: 'app-{kebab}',\n  standalone: true,\n  imports: [RouterLink, RouterOutlet],\n" +
               "  template: `\n" + t.ToString().Replace("`", "\\`").Replace("${", "\\${") + "  `,\n})\n" +
               $"export class {layoutName}Component {{\n  open: string | null = null;\n  toggle(key: string) {{ this.open = this.open === key ? null : key; }}\n}}\n";
    }
}
