using System.Text;
using System.Text.RegularExpressions;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>A user control a page composes, by component name (PascalCase, no "Component" suffix).</summary>
internal sealed record UsedUserControl(string Name);

internal sealed record AngularPageResult(string ComponentTs, string TemplateHtml, IReadOnlyList<string> Unmapped,
    IReadOnlyList<string> Notes, IReadOnlyList<UsedUserControl> UsedControls);

/// <summary>Batch-level knowledge for composing pages into one app shell. Left null for a single-page run.</summary>
internal sealed class AngularBuildOptions
{
    /// <summary>Target-key → route path (<see cref="RoutePathResolver"/>), used to turn .aspx links into routes.</summary>
    public IReadOnlyDictionary<string, string> KnownRoutes { get; init; } = new Dictionary<string, string>();
    /// <summary>Local tag name → user-control IR (<c>ReactProjectGenerator.BuildUserControlIndex</c>).</summary>
    public IReadOnlyDictionary<string, PageIr> UserControls { get; init; } = new Dictionary<string, PageIr>();
    /// <summary>Component name (PascalCase) for an IR document; must match the file the shell writes it under.</summary>
    public Func<PageIr, string> ComponentNameOf { get; init; } = ir => NameCasing.SanitizePageName(ir.Name);
    /// <summary>True when rendering a master page as a shared layout component.</summary>
    public bool IsLayout { get; init; }
    /// <summary>The one ContentPlaceHolder that becomes the layout's <c>&lt;router-outlet&gt;</c>.</summary>
    public string? PrimaryPlaceholderId { get; init; }
    /// <summary>Shared presentation profile (same one the React generator uses for the project).</summary>
    public ThemeProfile? Theme { get; init; }
}

/// <summary>
/// Renders one page's control tree into an Angular standalone component (TS class + HTML template),
/// mapping controls by <see cref="ControlArchetype"/> to the @wf-controls Angular adapter
/// (<c>wf-grid-view</c>, <c>wf-menu</c>, <c>wf-login</c>, ...) and core controllers
/// (<c>GridViewController</c>, <c>ValidatorManager</c>, ...). Business methods are never turned into
/// client TypeScript (CLAUDE.md rule 2): handlers are stubs carrying the original C# as a comment.
/// </summary>
internal sealed class AngularPageBuilder
{
    // Per-archetype @wf-controls themes come from the shared ThemeProfile (the same one React reads).
    private ThemeProfile Profile => _opt?.Theme ?? ThemeProfile.Default;
    private string GridTheme => Profile.GridTheme;
    private string MenuTheme => Profile.MenuTheme;
    private string TreeTheme => Profile.TreeTheme;
    private string NavTheme => Profile.NavTheme;
    private string LoginTheme => Profile.LoginTheme;
    private string ValidationTheme => Profile.ValidationTheme;

    private readonly PageIr _ir;
    private readonly GenerationContext _ctx;
    private readonly bool _pageHasValidators;
    private readonly Dictionary<string, string> _state = new(StringComparer.Ordinal);
    private readonly List<string> _members = new();
    private readonly List<string> _ctor = new();
    private readonly List<string> _handlers = new();
    private readonly HashSet<string> _handlerNames = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _coreImports = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _wfComponents = new(StringComparer.Ordinal);
    /// <summary>Controllers / components from @wf-controls/extras and extras-angular (DualList, SqlWhereBuilder).</summary>
    private readonly SortedSet<string> _extrasCore = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _extrasComponents = new(StringComparer.Ordinal);
    /// <summary>Controllers / components from @wf-controls/lists and lists-angular (DropDownList, ListBox).</summary>
    private readonly SortedSet<string> _listsCore = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _listsComponents = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _unmapped = new(StringComparer.Ordinal);
    private readonly List<string> _notes = new();
    private bool _usesAuthProvider;
    private int _anon;
    private readonly AngularBuildOptions? _opt;
    private readonly Dictionary<string, UsedUserControl> _usedControls = new(StringComparer.Ordinal);
    private bool _usesRouterLink, _usesOutlet, _usesRouter;
    // Service wiring (see AngularServiceWiring): handlers call services/<entity>Service.ts; the primary list is bound via a token.
    private bool _usesService;
    private string? _primaryGridCtrl, _primaryRowsVar;

    public AngularPageBuilder(PageIr ir, GenerationContext ctx, AngularBuildOptions? options = null)
    {
        _opt = options;
        _ir = ir;
        _ctx = ctx;
        if (ir.RootControl is not null) _root = CloneAndNeutralize(ir.RootControl);
        _pageHasValidators = Any(ir.RootControl, n => ControlArchetypeClassifier.Classify(n) == ControlArchetype.Validator);

        // Same discovery as the React generator: scan code-behind for control.Text/Visible/Enabled/CssClass changes.
        if (ir.RootControl is not null) ReactProjectGenerator.CollectControlsById(ir.RootControl, ctx.ControlsById);
        foreach (var method in ir.Members.Where(m => m.Kind == MemberKind.Method))
        {
            ctx.OriginalMethodBodies[method.Name] = method.Body;
            ctx.MethodParameters[method.Name] = method.Parameters;
            ctx.MethodReturnTypes[method.Name] = method.Type;
            if (WebApi.ApiControllerBuilder.IsApiCandidateMethod(method, ir)) ctx.ApiActionMethodNames.Add(method.Name);
        }
        // Form values live in `state[<control id>]`, which is what the C# bodies' `txtName.Text` resolves to.
        foreach (var id in AngularServiceWiring.FormValueIds(ctx.ControlsById.Values)) ctx.DeclaredStateVars.Add(id);
        ctx.ApplyServerStateAnalysis(ir);
        if (ctx.ViewState.DirectKeys.Count > 0) ctx.ViewStateVarName = "viewState";
        _emitter.ViewStateResolver = ResolveViewStateRead;
        _emitter.ServerStateResolver = ResolveServerStateRead;
        ReactProjectGenerator.DiscoverControlStateModels(ir, ctx);
    }

    /// <summary>Code-behind properties/fields declared as component fields with the React defaults
    /// (bool → true, *Mode → 'Add'), so <c>&lt;%= Member %&gt;</c> and permission guards render instead of
    /// degrading to review comments. Keyed by the camel-case name the Angular emitter produces.</summary>
    private Dictionary<string, (string TsType, string Init)>? _memberFieldsCache;
    private readonly SortedSet<string> _usedMemberFields = new(StringComparer.Ordinal);

    private Dictionary<string, (string TsType, string Init)> MemberFields
    {
        get
        {
            if (_memberFieldsCache is not null) return _memberFieldsCache;
            var reserved = new HashSet<string>(StringComparer.Ordinal) { "state", "row", "router", "disposers", "authProvider", "constructor", "i", "props" };
            foreach (var m in _ctx.ControlStateModels.Values) reserved.Add(m.CamelId);
            foreach (var m in _ir.Members.Where(m => m.Kind == MemberKind.Method)) reserved.Add(ReactProjectGenerator.ToCamel(m.Name));
            var map = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
            foreach (var m in _ir.Members.Where(m => m.Kind is MemberKind.Property or MemberKind.Field))
            {
                if (IsBackingField(m, _ir.Members)) continue;
                var camel = ReactProjectGenerator.ToCamel(Ident(m.Name));
                if (reserved.Contains(camel) || map.ContainsKey(camel)) continue;
                var def = MemberDefault(m.Type, m.Name);
                // ViewState-backed property: seed from the getter's fallback, same rule as the React generator.
                if (_ctx.ViewState.BackedProperties.TryGetValue(m.Name, out var backed))
                {
                    def = (def.TsType, ViewStateMapper.SeedInitializer(def.TsType, def.Init, backed.DefaultTs));
                }
                map[camel] = def;
            }
            return _memberFieldsCache = map;
        }
    }

    private bool _usesSessionValues, _usesAppValues;

    /// <summary>Inline Session/Application/Cache <c>Store["Key"]</c> read: the statekit-backed value signal's entry.</summary>
    private string ResolveServerStateRead(string store, string key)
    {
        var k = key.Replace("\\", "\\\\").Replace("'", "\\'");
        if (store == "Session")
        {
            _usesSessionValues = true;
            return $"sessionValues()['{k}']";
        }
        _usesAppValues = true;
        return $"appValues()['{k}']";
    }

    /// <summary>Inline <c>ViewState["Key"]</c> read: the owning ViewState-backed property's field, else a key of the
    /// per-component <c>viewState</c> signal (registered here; declared by <see cref="BuildTs"/> after rendering).</summary>
    private string ResolveViewStateRead(string key)
    {
        if (ViewStateMapper.OwnerOf(_ctx.ViewState, key) is { } owner)
        {
            var field = ReactProjectGenerator.ToCamel(Ident(owner));
            if (MemberFields.ContainsKey(field))
            {
                _usedMemberFields.Add(field);
                return field;
            }
        }
        if (!_ctx.ViewState.DirectKeys.Contains(key)) _ctx.ViewState.DirectKeys.Add(key);
        _ctx.ViewStateVarName = "viewState";
        return $"viewState()['{key.Replace("\\", "\\\\").Replace("'", "\\'")}']";
    }

    private static (string TsType, string Init) MemberDefault(string csType, string name)
    {
        var t = (csType ?? string.Empty).Trim().TrimEnd('?');
        switch (t)
        {
            case "bool" or "Boolean": return ("boolean", "true");
            case "int" or "long" or "double" or "float" or "decimal" or "short" or "byte": return ("number", "0");
            case "string" or "String" or "char" or "DateTime" or "DateTimeOffset" or "Guid" or "":
                return name.EndsWith("Mode", StringComparison.OrdinalIgnoreCase) ? ("string", "'Add'") : ("string", "''");
        }
        // Collections and interface/custom types are not strings: keep a typed stub so code never assumes text.
        if (t.EndsWith("[]") || t.Contains('<')) return ("any[]", "[]");
        return ("any", "null");
    }

    /// <summary>A field that only backs a property (<c>_currentUser</c> behind <c>CurrentUser</c>): the property carries it.</summary>
    private static bool IsBackingField(MemberIr field, IEnumerable<MemberIr> all) =>
        field.Kind == MemberKind.Field
        && all.Any(p => p.Kind == MemberKind.Property
            && string.Equals(p.Name, field.Name.TrimStart('_'), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(p.Name, field.Name, StringComparison.Ordinal));

    public AngularPageResult Build(string className, string selector)
    {
        var html = RenderChildren(_root?.Children ?? new List<ControlNodeIr>(), 0);
        if (_opt is { IsLayout: true } && !_usesOutlet)
        {
            // A master with no usable ContentPlaceHolder must still show the routed page somewhere.
            html += "\n" + AngularHtml.Comment("No primary ContentPlaceHolder found — routed page renders here") + "\n<router-outlet />\n";
            _usesOutlet = true;
        }

        // Everything must render: a page whose markup is only comments/directives (its UI is built in code-behind) still shows a labeled placeholder.
        if (_opt is not { IsLayout: true } && string.IsNullOrWhiteSpace(System.Text.RegularExpressions.Regex.Replace(html, @"<!--[\s\S]*?-->", "")))
            html += "\n<div class=\"card shadow-sm p-4 my-3\" data-empty-page>\n  <h4>" + AngularHtml.EscapeText(_ir.Name) + "</h4>\n  <p class=\"text-muted mb-0\">This page did not contain static markup declarations in WebForms (handled dynamically via code-behind lifecycle).</p>\n</div>\n";

        var pageLoad = _ir.Members.FirstOrDefault(m => m.Kind == MemberKind.Method && m.Name.Equals("Page_Load", StringComparison.OrdinalIgnoreCase));
        return new AngularPageResult(BuildTs(className, selector, pageLoad), html + "\n", _unmapped.ToList(), _notes.Distinct().ToList(),
            _usedControls.Values.OrderBy(u => u.Name, StringComparer.Ordinal).ToList());
    }

    // ───────────────────────── tree walk ─────────────────────────

    private string RenderChildren(IEnumerable<ControlNodeIr> children, int depth)
    {
        var sb = new StringBuilder();
        foreach (var child in children)
        {
            sb.Append(RenderNode(child, depth));
        }
        // Raw fragments carry split open/close tags, so each sibling list is balanced as a whole.
        return AngularHtml.Balance(sb.ToString());
    }

    private static readonly HashSet<string> OmittedTemplateParts = new(StringComparer.OrdinalIgnoreCase)
    {
        "edititemtemplate", "inserttemplate", "insertitemtemplate", "emptydatatemplate", "pagertemplate", "separatortemplate", "headertemplate",
        "footertemplate", "layouttemplate", "groupseparatortemplate", "itemseparatortemplate", "emptyitemtemplate",
        "boundfield", "commandfield", "hyperlinkfield", "buttonfield", "checkboxfield", "imagefield", "columns", "fields"
    };

    private string? TemplatePart(ControlNodeIr node, string shortName, int depth)
    {
        var lower = shortName.ToLowerInvariant();
        if (lower is "itemtemplate" or "alternatingitemtemplate" or "selecteditemtemplate" or "templatefield")
            return RenderChildren(node.Children, depth + 1);
        if (lower.EndsWith("style", StringComparison.Ordinal) && lower != "style")
            return AngularHtml.Comment($"{shortName} omitted — presentation only") + "\n";
        if (OmittedTemplateParts.Contains(lower))
            return AngularHtml.Comment($"{shortName} of a data control without an Angular component yet — not rendered") + "\n";
        return null;
    }

    private string RenderNode(ControlNodeIr node, int depth)
    {
        if (string.IsNullOrEmpty(node.TagName) || node.TagName.Equals("HtmlContent", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(node.RawContent) ? "" : AngularHtml.SanitizeFragment(node.RawContent!, _notes, TranslateServerBlock);
        }

        var short_ = ControlArchetypeClassifier.ShortName(node.TagName);

        // A non-asp: prefixed tag that names a user control in this batch is a component reference. Checked
        // before archetype classification so a user control called "Menu" or "Login" isn't mistaken for the built-in.
        PageIr? userControl = null;
        if (_opt is not null && IsCustomControlTag(node) && node.Attributes.TryGetValue("wfm:src", out var registeredSrc))
            userControl = ReactProjectGenerator.ResolveRegisteredControl(_opt.UserControls.Values.Distinct(), registeredSrc);
        if (_opt is not null && IsCustomControlTag(node) && (userControl is not null || _opt.UserControls.TryGetValue(short_, out userControl)))
        {
            return RenderUserControl(node, userControl);
        }

        // Template/column/style parts of a data control this builder has no component for (FormView, DetailsView, ListView):
        // the item content renders in place, the edit/insert/pager/style/field declarations become comments instead of unmapped markers.
        if (TemplatePart(node, short_, depth) is { } templatePart) return templatePart;

        // AJAX Control Toolkit tags (extenders such as a calendar or watermark, the toolkit script manager): behavior only, no markup of their
        // own, so they become a comment (as in the React target); content nested in one still renders.
        if (node.TagName.StartsWith("ajax:", StringComparison.OrdinalIgnoreCase) || node.TagName.StartsWith("ajaxToolkit:", StringComparison.OrdinalIgnoreCase))
            return AngularHtml.Comment($"{short_} mapped to headless behavior / client controller") + "\n" + RenderChildren(node.Children, depth + 1);

        // Controls that core doesn't cover live in @wf-controls/extras; matched by short tag name (prefix-agnostic).
        if (_ctx.UsesExtras && short_ is "duallist" or "sqlwherebuilder")
        {
            return RenderExtras(node, short_);
        }

        // Vendor tags: an explicit wfm-config.json alias, else a structurally similar tag the classifier doesn't know
        // (a leaf named …Button/…Label/…DropDown) renders as the standard control, same rule as the React target.
        var aliasTag = TagAliasResolver.FromConfig(node)
            ?? (ControlArchetypeClassifier.Classify(node) == ControlArchetype.Unmapped ? TagAliasResolver.Infer(node) : null);
        if (aliasTag is not null && !string.Equals(aliasTag, node.TagName, StringComparison.OrdinalIgnoreCase))
        {
            node = TagAliasResolver.WithTag(node, aliasTag);
            short_ = ControlArchetypeClassifier.ShortName(node.TagName);
        }

        var archetype = ControlArchetypeClassifier.Classify(node);
        return archetype switch
        {
            ControlArchetype.InfrastructureNoOp => "",
            ControlArchetype.DataSourceNoOp => AngularHtml.Comment($"{node.TagName} omitted — data comes from generated mock service") + "\n",
            ControlArchetype.Container => RenderContainer(node, short_, depth),
            ControlArchetype.TextualInput => RenderTextual(node, short_),
            ControlArchetype.Display => RenderDisplay(node, short_),
            ControlArchetype.ActionTrigger => RenderAction(node, short_),
            ControlArchetype.SelectionList => RenderSelection(node, short_),
            ControlArchetype.TabularGrid => RenderGrid(node),
            ControlArchetype.TemplateRepeater => RenderRepeater(node),
            ControlArchetype.Validator => RenderValidator(node, short_),
            ControlArchetype.Navigation => RenderNavigation(node, short_),
            ControlArchetype.Auth => RenderAuth(node, short_),
            _ => RenderUnmapped(node, depth),
        };
    }

    // ───────────────────────── containers & native html ─────────────────────────

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase) { "br", "hr", "img" };
    private static readonly HashSet<string> InlineContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        "content", "placeholder", "contentplaceholder", "updatepanel", "contenttemplate", "multiview", "view"
    };
    private static readonly HashSet<string> SafeNativeAttrs = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "class", "style", "href", "src", "alt", "title", "colspan", "rowspan", "width", "height", "target", "align", "valign", "for", "role"
    };

    private static bool IsCustomControlTag(ControlNodeIr node) =>
        node.TagName.Contains(':') && !node.TagName.StartsWith("asp:", StringComparison.OrdinalIgnoreCase);

    /// <summary>A reference to another generated component (an .ascx user control in this batch).</summary>
    private string RenderUserControl(ControlNodeIr node, PageIr control)
    {
        var name = _opt!.ComponentNameOf(control);
        if (ReferenceEquals(control, _ir))
        {
            return AngularHtml.Comment($"{node.TagName} references this same component — omitted to avoid infinite recursion") + "\n";
        }
        _usedControls[name] = new UsedUserControl(name);
        // Same as React's prop pass-through: static attributes travel to the child as one `props` object.
        var props = new List<string>();
        foreach (var (key, value) in node.Attributes)
        {
            if (key.Equals("ID", StringComparison.OrdinalIgnoreCase) || key.Equals("runat", StringComparison.OrdinalIgnoreCase) || key.Equals("wfm:src", StringComparison.OrdinalIgnoreCase)) continue;
            if (value.Contains("<%") || key.StartsWith("On", StringComparison.OrdinalIgnoreCase))
            {
                _notes.Add($"{node.TagName}: attribute '{key}' is dynamic or an event and is not passed to {name}");
                continue;
            }
            props.Add($"{TsStr(ReactProjectGenerator.ToCamel(key))}: {TsStr(value)}");
        }
        if (props.Count > 0)
        {
            return $"<app-{NameCasing.ToKebabCase(name)} [props]=\"{{ {AngularHtml.EscapeAttr(string.Join(", ", props))} }}\"></app-{NameCasing.ToKebabCase(name)}>\n";
        }
        return $"<app-{NameCasing.ToKebabCase(name)}></app-{NameCasing.ToKebabCase(name)}>\n";
    }

    /// <summary>An .aspx / virtual-path link becomes a shell route when the target is a known page; otherwise
    /// it stays a normalized URL. Returns the route (leading slash) or null when it isn't an internal page.</summary>
    private string? InternalRoute(string url) =>
        _opt is null ? null : RoutePathResolver.TryResolveInternalTarget(url, _opt.KnownRoutes);

    private string ResolveUrl(string url) => InternalRoute(url) ?? NormalizeUrl(url);

    private string RenderContainer(ControlNodeIr node, string short_, int depth)
    {
        if (short_ == "contentplaceholder" && _opt is { IsLayout: true })
        {
            if (string.Equals(node.Id, _opt.PrimaryPlaceholderId, StringComparison.OrdinalIgnoreCase))
            {
                _usesOutlet = true;
                return "<router-outlet />\n";
            }
            return AngularHtml.Comment($"ContentPlaceHolder '{node.Id}' is not the layout's primary slot — page content for it renders inside the page") + "\n";
        }

        if (InlineContainers.Contains(short_))
        {
            return RenderChildren(node.Children, depth + 1);
        }

        if (short_ == "panel")
        {
            var cls = Attr(node, "CssClass");
            var grouping = Attr(node, "GroupingText");
            var inner = RenderChildren(node.Children, depth + 1);
            var open = $"<div{IdAttr(node)}{(cls is null ? "" : $" class=\"{AngularHtml.EscapeAttr(cls)}\"")}{(ModelOf(node) is { } panelModel ? StateAttrs(panelModel, false) : "")}>";
            return grouping is null
                ? $"{open}\n{inner}\n</div>\n"
                : $"{open}<fieldset><legend>{AngularHtml.EscapeText(grouping)}</legend>\n{inner}\n</fieldset></div>\n";
        }

        // Native element: <form runat> renders as a div so Angular's form handling never interferes.
        var tag = short_ == "form" ? "div" : short_;
        var attrs = new StringBuilder();
        foreach (var kv in node.Attributes)
        {
            if (!SafeNativeAttrs.Contains(kv.Key)) continue;
            var value = kv.Value;
            if (kv.Key.Equals("href", StringComparison.OrdinalIgnoreCase))
            {
                value = ResolveUrl(value);
            }
            else if (kv.Key.Equals("src", StringComparison.OrdinalIgnoreCase))
            {
                value = NormalizeUrl(value);
            }
            if (value.Contains("<%")) { _notes.Add("Inline server block in an attribute needs manual translation"); continue; }
            attrs.Append(' ').Append(kv.Key.ToLowerInvariant()).Append("=\"").Append(AngularHtml.EscapeAttr(value)).Append('"');
        }
        if (ModelOf(node) is { } nativeModel) attrs.Append(StateAttrs(nativeModel, false));
        if (VoidTags.Contains(tag))
        {
            return $"<{tag}{attrs}>";
        }
        return $"<{tag}{attrs}>{RenderChildren(node.Children, depth + 1)}</{tag}>";
    }

    private string RenderUnmapped(ControlNodeIr node, int depth)
    {
        _unmapped.Add(node.TagName);
        return $"<div data-unmapped=\"{AngularHtml.EscapeAttr(node.TagName)}\">{RenderChildren(node.Children, depth + 1)}</div>\n";
    }

    // ───────────────────────── inputs & display ─────────────────────────

    private string RenderTextual(ControlNodeIr node, string short_)
    {
        var id = IdOf(node);
        var cssAttr = ClassAttr(node, "form-control", Profile.IsBootstrap ? "form-control" : null);
        var disabled = IsFalse(Attr(node, "Enabled")) || Attr(node, "disabled") is not null ? " disabled" : "";
        var readOnly = IsTrue(Attr(node, "ReadOnly")) || Attr(node, "readonly") is not null ? " readonly" : "";
        var model = $"[(ngModel)]=\"state['{id}']\" [ngModelOptions]=\"{{standalone: true}}\"";
        _usesForms = true;

        var nativeType = short_ == "input" ? Attr(node, "type")?.ToLowerInvariant() ?? "text" : null;

        if (short_ == "checkbox" || nativeType == "checkbox")
        {
            _state[id] = IsTrue(Attr(node, "Checked")) || Attr(node, "checked") is not null ? "true" : "false";
            var label = Attr(node, "Text") ?? "";
            return $"<label class=\"form-check\"><input type=\"checkbox\" id=\"{id}\" class=\"form-check-input\" {model}{disabled} /> {AngularHtml.EscapeText(label)}</label>\n";
        }
        if (short_ == "radiobutton" || nativeType == "radio")
        {
            var group = Attr(node, "GroupName") ?? Attr(node, "name") ?? id;
            var value = Attr(node, "Value") ?? Attr(node, "value") ?? id;
            if (!_state.ContainsKey(group)) _state[group] = IsTrue(Attr(node, "Checked")) ? TsStr(value) : "''";
            var label = Attr(node, "Text") ?? "";
            return $"<label class=\"form-check\"><input type=\"radio\" id=\"{id}\" class=\"form-check-input\" name=\"{AngularHtml.EscapeAttr(group)}\" value=\"{AngularHtml.EscapeAttr(value)}\" [(ngModel)]=\"state['{group}']\" [ngModelOptions]=\"{{standalone: true}}\"{disabled} /> {AngularHtml.EscapeText(label)}</label>\n";
        }
        if (short_ == "hiddenfield" || nativeType == "hidden")
        {
            _state[id] = TsStr(Attr(node, "Value") ?? Attr(node, "value") ?? "");
            return $"<input type=\"hidden\" id=\"{id}\" {model} />\n";
        }

        var text = Attr(node, "Text") ?? Attr(node, "value") ?? "";
        var mode = Attr(node, "TextMode")?.ToLowerInvariant();
        var rawBound = Bound(node, "Text") ?? Bound(node, "value");
        if (rawBound is not null && BoundFieldName(rawBound) is { } boundField)
        {
            // Bind("X") / Eval("X"): the input is bound to the row field, not to a copy of the expression text.
            var accessor = System.Text.RegularExpressions.Regex.IsMatch(ExpressionEmitter.LowerFirst(boundField), @"^[A-Za-z_$][\w$]*$")
                ? $"row.{ExpressionEmitter.LowerFirst(boundField)}" : $"row[{TsStr(boundField)}]";
            model = $"[(ngModel)]=\"{accessor}\" [ngModelOptions]=\"{{standalone: true}}\"";
            _rowBoundInputs[id] = accessor;
            _usesRow = true;
        }
        else
        {
            if (rawBound is not null) _notes.Add($"Initial value of '{id}' comes from code-behind data ({rawBound.Trim()}) — left empty");
            _state[id] = TsStr(rawBound is not null ? "" : text);
        }
        // Hint text and tooltip survive from native inputs (placeholder/title) and asp:TextBox (ToolTip).
        var placeholderValue = Attr(node, "placeholder");
        var titleValue = Attr(node, "title") ?? Attr(node, "ToolTip");
        var hints = (placeholderValue is null ? "" : $" placeholder=\"{AngularHtml.EscapeAttr(placeholderValue)}\"")
                  + (titleValue is null ? "" : $" title=\"{AngularHtml.EscapeAttr(titleValue)}\"");
        if (short_ == "textarea" || mode == "multiline")
        {
            var rows = Attr(node, "Rows") ?? Attr(node, "rows") ?? "3";
            return $"<textarea id=\"{id}\"{cssAttr} rows=\"{AngularHtml.EscapeAttr(rows)}\"{hints} {model}{disabled}{readOnly}></textarea>\n";
        }
        var type = mode switch { "password" => "password", "email" => "email", "number" => "number", "date" => "date", _ => nativeType is "password" or "email" or "number" or "date" ? nativeType : "text" };
        var max = Attr(node, "MaxLength") ?? Attr(node, "maxlength");
        return $"<input type=\"{type}\" id=\"{id}\"{cssAttr}{(max is null ? "" : $" maxlength=\"{AngularHtml.EscapeAttr(max)}\"")}{hints} {model}{disabled}{readOnly} />\n";
    }

    private bool _usesForms;

    private string RenderDisplay(ControlNodeIr node, string short_)
    {
        var id = IdOf(node);
        var cls = ClassAttr(node, null);
        switch (short_)
        {
            case "image":
                return $"<img{IdAttr(node)}{cls} src=\"{AngularHtml.EscapeAttr(NormalizeUrl(Attr(node, "ImageUrl") ?? ""))}\" alt=\"{AngularHtml.EscapeAttr(Attr(node, "AlternateText") ?? "")}\">\n";
            case "hyperlink":
            {
                var text = Attr(node, "Text") ?? InnerText(node) ?? Attr(node, "NavigateUrl") ?? "";
                var target = Attr(node, "NavigateUrl") ?? "#";
                var textHtml = Bound(node, "Text") is { } boundText ? Interpolate(boundText) : AngularHtml.EscapeText(text);
                if (Bound(node, "NavigateUrl") is { } boundUrl)
                {
                    // href="{{ row.url }}" when the expression translates; otherwise an inert link plus a note.
                    var hrefValue = TranslateServerBlock(boundUrl.Trim());
                    if (hrefValue is null) _notes.Add($"Link target {boundUrl.Trim()} needs manual translation");
                    return $"<a{IdAttr(node)}{cls} href=\"{AngularHtml.EscapeAttr(hrefValue is null ? "#" : "")}{hrefValue}\">{textHtml}</a>\n";
                }
                if (InternalRoute(target) is { } route)
                {
                    _usesRouterLink = true;
                    return $"<a{IdAttr(node)}{cls} [routerLink]=\"'{route.Replace("'", "")}'\">{textHtml}</a>\n";
                }
                return $"<a{IdAttr(node)}{cls} href=\"{AngularHtml.EscapeAttr(NormalizeUrl(target))}\">{textHtml}</a>\n";
            }
            default: // label / literal / localize: text lives in state so code-behind-style updates stay possible
            {
                if (ModelOf(node) is { } labelModel)
                {
                    return $"<span{IdAttr(node)}{cls}{StateAttrs(labelModel, false)}>{{{{ {labelModel.CamelId}().text }}}}</span>\n";
                }
                var bound = Bound(node, "Text") ?? Attr(node, "Text") ?? InnerText(node, keepServerBlocks: true);
                if (bound is not null && bound.Contains("<%", StringComparison.Ordinal))
                {
                    return $"<span{IdAttr(node)}{cls}>{Interpolate(bound)}</span>\n";
                }
                _state[id] = TsStr(Attr(node, "Text") ?? InnerText(node) ?? "");
                return $"<span{IdAttr(node)}{cls}>{{{{ state['{id}'] }}}}</span>\n";
            }
        }
    }

    // ───────────────────────── actions ─────────────────────────

    private string RenderAction(ControlNodeIr node, string short_)
    {
        var id = IdOf(node);
        var text = Attr(node, "Text") ?? Attr(node, "value") ?? InnerText(node) ?? id;
        var handler = ResolveHandler(node, id, "click|command");
        var causesValidation = !IsFalse(Attr(node, "CausesValidation"));
        EnsureHandler(handler, causesValidation ? Attr(node, "ValidationGroup") : null, causesValidation, node);
        var disabled = IsFalse(Attr(node, "Enabled")) || Attr(node, "disabled") is not null ? " disabled" : "";
        var cls = Attr(node, "CssClass") ?? Attr(node, "class");
        var model = ModelOf(node);
        var st = model is null ? "" : StateAttrs(model, short_ != "linkbutton");
        var label = model is { HasTextMutation: true } ? $"{{{{ {model.CamelId}().text }}}}"
            : Bound(node, "Text") is { } boundLabel ? Interpolate(boundLabel) : AngularHtml.EscapeText(text);

        if (short_ == "linkbutton")
        {
            return $"<a href=\"#\" id=\"{id}\"{(cls is null ? "" : $" class=\"{AngularHtml.EscapeAttr(cls)}\"")}{st} (click)=\"{handler}(); $event.preventDefault()\">{label}</a>\n";
        }
        if (short_ == "imagebutton")
        {
            var src = NormalizeUrl(Attr(node, "ImageUrl") ?? "");
            return $"<button type=\"button\" id=\"{id}\" class=\"btn btn-link\"{disabled}{st} (click)=\"{handler}()\"><img src=\"{AngularHtml.EscapeAttr(src)}\" alt=\"{AngularHtml.EscapeAttr(Attr(node, "AlternateText") ?? text)}\"></button>\n";
        }
        return $"<button type=\"button\" id=\"{id}\" class=\"{AngularHtml.EscapeAttr(ButtonClass(cls))}\"{disabled}{st} (click)=\"{handler}()\">{label}</button>\n";
    }

    /// <summary>Same as React's ThemeStyles.Button: a plain button is a Bootstrap primary button; the original
    /// CssClass is kept after it (and a class that already styles it as a button wins).</summary>
    private string ButtonClass(string? cls) =>
        cls is null ? "btn btn-primary"
        : Profile.IsBootstrap && !cls.Split(' ').Any(c => c.StartsWith("btn", StringComparison.Ordinal)) ? "btn btn-primary " + cls
        : cls;

    private string ResolveHandler(ControlNodeIr node, string id, string eventPattern)
    {
        var wf = _ir.Workflows.FirstOrDefault(w =>
            string.Equals(w.TriggerControlId, id, StringComparison.OrdinalIgnoreCase) &&
            Regex.IsMatch(w.TriggerEvent, eventPattern, RegexOptions.IgnoreCase) && !string.IsNullOrEmpty(w.HandlerMethod));
        var name = wf?.HandlerMethod
            ?? Attr(node, "OnClick") ?? Attr(node, "OnCommand") ?? Attr(node, "OnSelectedIndexChanged") ?? Attr(node, "OnTextChanged")
            ?? Attr(node, "onclick") ?? Attr(node, "onchange");
        if (string.IsNullOrWhiteSpace(name))
        {
            return "on" + Ident(char.ToUpperInvariant(id[0]) + id[1..]);
        }
        // A native onclick="reloadActors()" is a client call expression; keep just the function name.
        name = Regex.Replace(name.Trim(), @"\(.*$", "");
        return ReactProjectGenerator.ToCamel(Ident(name));
    }

    /// <summary>Response.Redirect / Server.Transfer / cross-page postback in a handler -> Angular Router (internal page),
    /// window.location (external URL), or a review marker when the target is a runtime expression.</summary>
    private string NavigationStatement(NavigationIr nav)
    {
        var target = nav.Target.Trim();
        var clean = target.Replace("\r", " ").Replace("\n", " ").Replace("'", "");
        var isLiteral = target.Length > 0 && target.IndexOfAny(new[] { '"', '+', '(', '{', '$' }) < 0;
        if (isLiteral)
        {
            if (InternalRoute(target) is { } route)
            {
                _usesRouter = true;
                return $"    await this.router.navigateByUrl({TsStr(route)}); // was {nav.TargetType}: {clean}\n";
            }
            if (Regex.IsMatch(target, @"^(https?:)?//", RegexOptions.IgnoreCase))
            {
                return $"    window.location.href = {TsStr(target)}; // was {nav.TargetType}\n";
            }
        }
        return $"    // TODO: navigation to '{clean}' ({nav.TargetType}) — target is not a known page or is computed at runtime; wire with the Angular Router\n";
    }

    private WorkflowIr? FindWorkflowByHandler(string handler) =>
        _ir.Workflows.FirstOrDefault(w => !string.IsNullOrEmpty(w.HandlerMethod) && ReactProjectGenerator.ToCamel(Ident(w.HandlerMethod)) == handler);

    /// <summary>A GridView <c>OnRowCommand</c> handler that really calls the service: <c>(id, commandName)</c>, subscribed with the clicked row's key.
    /// Returns false when the page has no primary entity (the generic stub handler is used instead).</summary>
    private bool TryEnsureRowCommandHandler(string handler, WorkflowIr wf)
    {
        if (!AngularServiceWiring.CanWire(_ctx, wf) || _ctx.ModelFields.Count == 0) return false;
        if (!_handlerNames.Add(handler)) return true;
        var original = _ir.Members.FirstOrDefault(m => m.Kind == MemberKind.Method && m.Name == wf.HandlerMethod)?.Body;
        var idType = _ctx.ModelFields[0].TsType == "number" ? "number" : "string";
        var sb = new StringBuilder();
        sb.Append($"  async {handler}(id: {idType}, commandName: string): Promise<void> {{\n");
        if (ReactProjectGenerator.CommentOriginalBody(original) is { } commented)
        {
            sb.Append("    // Original C# (V1.0 — not translated, see CLAUDE.md):\n");
            foreach (var line in commented.Split('\n')) sb.Append("    ").Append(line.TrimEnd('\r')).Append('\n');
        }
        if (!string.IsNullOrWhiteSpace(wf.Semantic)) sb.Append($"    // {wf.Semantic.Replace("\n", " ").Replace("\r", " ")}\n");
        _usesService = true;
        sb.Append(AngularServiceWiring.BuildRowCommandSteps(_ctx, wf, original, "    "));
        sb.Append("  }\n");
        _handlers.Add(sb.ToString());
        return true;
    }

    private void EnsureHandler(string handler, string? validationGroup, bool validate, ControlNodeIr node)
    {
        if (!_handlerNames.Add(handler)) return;
        var sb = new StringBuilder();
        sb.Append($"  async {handler}(): Promise<void> {{\n");
        if (validate && _pageHasValidators)
        {
            sb.Append($"    if (!(await ValidatorManager.validate({(string.IsNullOrEmpty(validationGroup) ? "undefined" : TsStr(validationGroup))}))) {{ return; }}\n");
            _coreImports.Add("ValidatorManager");
        }
        var original = _ir.Members.FirstOrDefault(m => m.Kind == MemberKind.Method && ReactProjectGenerator.ToCamel(m.Name) == handler)?.Body;
        var commented = ReactProjectGenerator.CommentOriginalBody(original);
        sb.Append("    // Stub: code-behind business logic is not translated to client TypeScript (it belongs in the .NET Web API).\n");
        if (commented is not null)
        {
            sb.Append("    // Original C# (V1.0 — not translated, see CLAUDE.md):\n");
            foreach (var line in commented.Split('\n')) sb.Append("    ").Append(line.TrimEnd('\r')).Append('\n');
        }
        if (original is not null)
        {
            sb.Append(ControlStateUpdates(original, "    "));
            sb.Append(CalledMethodStateUpdates(original, new HashSet<string>(StringComparer.Ordinal) { handler }, 0));
        }
        if (FindWorkflowByHandler(handler) is { } wired && AngularServiceWiring.CanWire(_ctx, wired))
        {
            _usesService = true;
            sb.Append("    // Calls the generated service (mock data by default; the .NET Web API when mock mode is off).\n");
            sb.Append(AngularServiceWiring.BuildSteps(_ctx, wired, original, "    "));
        }
        foreach (var nav in _ir.Navigations.Where(n => string.Equals(n.SourceControlId, node.Id, StringComparison.OrdinalIgnoreCase) &&
                     n.TargetType is "Redirect" or "ServerTransfer" or "CrossPagePostBack"))
        {
            sb.Append(NavigationStatement(nav));
        }
        sb.Append("  }\n");
        _handlers.Add(sb.ToString());
    }

    // ───────────────────────── selection lists ─────────────────────────

    private string RenderSelection(ControlNodeIr node, string short_)
    {
        var id = IdOf(node);
        _usesForms = true;
        var items = node.Children
            .Where(c => ControlArchetypeClassifier.ShortName(c.TagName) is "listitem" or "option")
            .Select(c => (
                Value: Attr(c, "Value") ?? Attr(c, "value") ?? InnerText(c) ?? "",
                Text: Attr(c, "Text") ?? InnerText(c) ?? Attr(c, "Value") ?? Attr(c, "value") ?? "",
                Selected: IsTrue(Attr(c, "Selected")) || Attr(c, "selected") is not null))
            .ToList();
        var model = $"[(ngModel)]=\"state['{id}']\" [ngModelOptions]=\"{{standalone: true}}\"";
        var onChange = ResolveChangeHandler(node, id);
        var change = onChange is null ? "" : $" (ngModelChange)=\"{onChange}()\"";

        if (short_ is "radiobuttonlist")
        {
            _state[id] = TsStr(items.FirstOrDefault(i => i.Selected).Value ?? "");
            var sbR = new StringBuilder($"<div id=\"{id}\">\n");
            foreach (var i in items)
            {
                sbR.Append($"  <label class=\"form-check\"><input type=\"radio\" class=\"form-check-input\" name=\"{id}\" value=\"{AngularHtml.EscapeAttr(i.Value)}\" {model}{change} /> {AngularHtml.EscapeText(i.Text)}</label>\n");
            }
            return sbR.Append("</div>\n").ToString();
        }
        if (short_ is "checkboxlist")
        {
            var sbC = new StringBuilder($"<div id=\"{id}\">\n");
            foreach (var i in items)
            {
                var key = $"{id}::{i.Value}";
                _state[key] = i.Selected ? "true" : "false";
                sbC.Append($"  <label class=\"form-check\"><input type=\"checkbox\" class=\"form-check-input\" [(ngModel)]=\"state['{AngularHtml.EscapeAttr(key)}']\" [ngModelOptions]=\"{{standalone: true}}\"{change} /> {AngularHtml.EscapeText(i.Text)}</label>\n");
            }
            return sbC.Append("</div>\n").ToString();
        }

        var multiple = (short_ == "listbox" && string.Equals(Attr(node, "SelectionMode"), "Multiple", StringComparison.OrdinalIgnoreCase))
            || (short_ == "select" && Attr(node, "multiple") is not null);
        var selected = items.Where(i => i.Selected).Select(i => i.Value).ToList();
        _state[id] = multiple ? "[" + string.Join(", ", selected.Select(TsStr)) + "]" : TsStr(selected.FirstOrDefault() ?? items.FirstOrDefault().Value ?? "");

        if (_ctx.UsesLists && short_ is "dropdownlist" or "listbox")
            return RenderListWithController(node, id, short_, multiple, items.Select(i => (i.Text, i.Value, i.Selected)).ToList(), selected, onChange);

        // ListBox Rows = visible rows (React: size).
        var size = short_ == "listbox" && int.TryParse(Attr(node, "Rows"), out var listRows) && listRows > 0 ? $" size=\"{listRows}\"" : "";
        var sb = new StringBuilder($"<select id=\"{id}\"{ClassAttr(node, "form-select", Profile.IsBootstrap ? "form-select" : null)}{(multiple ? " multiple" : "")}{size} {model}{change}>\n");
        if (items.Count == 0)
        {
            sb.Append("  ").Append(AngularHtml.Comment("no static list items — options are bound at runtime (wire to the generated mock/API service)")).Append('\n');
            sb.Append("  <option value=\"\">-- select --</option>\n");
        }
        foreach (var i in items)
        {
            sb.Append($"  <option value=\"{AngularHtml.EscapeAttr(i.Value)}\">{AngularHtml.EscapeText(i.Text)}</option>\n");
        }
        return sb.Append("</select>\n").ToString();
    }

    /// <summary>
    /// DropDownList / ListBox through <c>@wf-controls/lists-angular</c>. <c>state[id]</c> stays the value the rest of the page and the
    /// validators read; the controller mirrors it (stateChanged → state), so DataSource / Items / SelectedItem / SelectedIndex live on the controller.
    /// </summary>
    private string RenderListWithController(ControlNodeIr node, string id, string short_, bool multiple,
        List<(string Text, string Value, bool Selected)> items, List<string> selected, string? onChange)
    {
        var isBox = short_ == "listbox";
        var ctrl = _ctx.GetUniqueControllerVar($"ctrl_{Ident(id)}");
        var type = isBox ? "ListBoxController" : "DropDownListController";
        _listsCore.Add(type);
        _listsComponents.Add(isBox ? "WebFormsListBoxComponent" : "WebFormsDropDownListComponent");
        // A list filled only in code-behind (no static items) would render empty; seed labelled sample entries, same as the React target.
        if (items.Count == 0)
        {
            items = Enumerable.Range(1, 3).Select(n => ($"Sample item {n}", n.ToString(), false)).ToList();
            if (!multiple) _state[id] = TsStr("1");
        }
        var itemsTs = string.Join(", ", items.Select(i =>
            $"{{ text: {TsStr(i.Text)}, value: {TsStr(i.Value)}{(i.Selected && (multiple || selected.FirstOrDefault() == i.Value) ? ", selected: true" : "")} }}"));
        var rows = isBox && int.TryParse(Attr(node, "Rows"), out var r) && r > 0 ? $", rows: {r}" : "";
        _members.Add($"  readonly {ctrl} = new {type}({{ id: {TsStr(id)}{(multiple ? ", selectionMode: 'Multiple'" : "")}{rows}{(items.Count > 0 ? $", items: [{itemsTs}]" : "")} }});");
        _ctor.Add(multiple
            ? $"this.disposers.push(this.{ctrl}.stateChanged.subscribe(() => {{ this.state[{TsStr(id)}] = this.{ctrl}.selectedValues; }}));"
            : $"this.disposers.push(this.{ctrl}.stateChanged.subscribe(() => {{ this.state[{TsStr(id)}] = this.{ctrl}.selectedValue; }}));");
        if (onChange is not null) _ctor.Add($"this.disposers.push(this.{ctrl}.selectedIndexChanged.subscribe(() => {{ void this.{onChange}(); }}));");
        return $"<{(isBox ? "wf-list-box" : "wf-drop-down-list")} [controller]=\"{ctrl}\" />\n";
    }

    private string? ResolveChangeHandler(ControlNodeIr node, string id)
    {
        var hasWorkflow = _ir.Workflows.Any(w => string.Equals(w.TriggerControlId, id, StringComparison.OrdinalIgnoreCase) &&
            Regex.IsMatch(w.TriggerEvent, "change", RegexOptions.IgnoreCase));
        var hasAttr = Attr(node, "OnSelectedIndexChanged") ?? Attr(node, "onchange") ?? Attr(node, "OnCheckedChanged");
        if (!hasWorkflow && hasAttr is null) return null;
        var handler = ResolveHandler(node, id, "change");
        EnsureHandler(handler, null, false, node);
        return handler;
    }

    // ───────────────────────── grid & repeater (@wf-controls/core GridViewController) ─────────────────────────

    private string RenderGrid(ControlNodeIr node)
    {
        var id = IdOf(node);
        var ctrl = _ctx.GetUniqueControllerVar($"ctrl_{Ident(id)}");
        var isPrimary = _ctx.EntityName is not null && string.Equals(node.Id, _ctx.GridViewId, StringComparison.OrdinalIgnoreCase);
        var entity = isPrimary ? _ctx.EntityName! : "any";

        var columns = new List<string>();
        var rowCommands = new List<ControlNodeIr>();
        var allowSorting = IsTrue(Attr(node, "AllowSorting"));
        string? firstField = null;
        foreach (var col in GridColumns(node))
        {
            var tag = ControlArchetypeClassifier.ShortName(col.TagName);
            var header = Attr(col, "HeaderText") ?? Attr(col, "DataField") ?? "";
            if (tag is "checkboxfield")
            {
                // Boolean column: shown as a check mark; the field joins the generated model so mock rows carry real booleans.
                var field = ReactProjectGenerator.ToCamel(Attr(col, "DataField") ?? "value");
                firstField ??= field;
                if (isPrimary && !_ctx.ModelFields.Any(f => string.Equals(f.CamelName, field, StringComparison.OrdinalIgnoreCase)))
                {
                    _ctx.ModelFields.Add(new ModelField(field, header.Length > 0 ? header : field, "boolean"));
                }
                columns.Add($"      {{ type: 'bound', key: {TsStr(field)}, dataField: {TsStr(field)} as any, headerText: {TsStr(header)}{(allowSorting ? ", sortable: true" : "")}, format: (v) => (v === true || String(v).toLowerCase() === 'true') ? '✔' : '' }},");
            }
            else if (tag is "boundfield" or "boundcolumn")
            {
                var field = ReactProjectGenerator.ToCamel(Attr(col, "DataField") ?? "value");
                firstField ??= field;
                var fmt = Attr(col, "DataFormatString");
                var (formatCall, unapplied) = FormatCallback(fmt);
                columns.Add($"      {{ type: 'bound', key: {TsStr(field)}, dataField: {TsStr(field)}, headerText: {TsStr(header)}{(allowSorting ? ", sortable: true" : "")}{formatCall} }},{unapplied}");
            }
            else if (DerivedColumnField(col, tag) is { } derived)
            {
                // The grid has no cell slot: a template/hyperlink column whose cell shows one bound field becomes a bound
                // column on that field, so its data renders instead of an empty cell.
                var field = ReactProjectGenerator.ToCamel(derived);
                firstField ??= field;
                columns.Add($"      {{ type: 'bound', key: {TsStr(field)}, dataField: {TsStr(field)} as any, headerText: {TsStr(header.Length > 0 ? header : derived)}{(allowSorting ? ", sortable: true" : "")} }}, // from {col.TagName}");
            }
            else
            {
                foreach (var btn in TemplateButtons(col)) rowCommands.Add(btn);
                var key = Ident(Attr(col, "ID") ?? $"{tag}{columns.Count}");
                // wf-grid-view renders Select / Edit / Delete command links in every template column (its built-in commands).
                var note = tag is "commandfield" or "buttonfield" or "editcommandcolumn" or "buttoncolumn"
                    ? $"{col.TagName}: rendered as the grid's built-in Select/Edit/Delete command links"
                    : $"TODO: {col.TagName} needs a cell template — wf-grid-view has no cell slot, so only the built-in command links show";
                columns.Add($"      {{ type: 'template', key: {TsStr(key)}, headerText: {TsStr(header)} }}, // {note}");
            }
        }
        var keyName = (Attr(node, "DataKeyNames") ?? "").Split(',')[0].Trim();
        var keyField = keyName.Length > 0 ? ReactProjectGenerator.ToCamel(keyName) : firstField ?? "id";

        _coreImports.Add("GridViewController");
        _wfComponents.Add("WebFormsGridViewComponent");
        var pageSize = Attr(node, "PageSize") ?? "10";
        var sb = new StringBuilder();
        sb.Append($"  readonly {ctrl} = new GridViewController<{entity}>({{\n");
        sb.Append($"    id: {TsStr(id)},\n    dataKeyField: {TsStr(keyField)} as keyof {entity},\n    cssClass: '{GridTheme}',\n");
        sb.Append($"    allowPaging: {(IsTrue(Attr(node, "AllowPaging")) ? "true" : "false")}, pageSize: {(int.TryParse(pageSize, out var p) ? p : 10)}, allowSorting: {(allowSorting ? "true" : "false")},\n");
        sb.Append($"    emptyDataText: {TsStr(Attr(node, "EmptyDataText") ?? "No records to display.")},\n");
        // Style elements (<RowStyle CssClass=...>) map to the controller's row class options, as in the React engine.
        foreach (var (tagName, option) in new[] { ("alternatingrowstyle", "alternatingRowCssClass"), ("editrowstyle", "editRowCssClass"), ("footerstyle", "footerCssClass"),
                     ("headerstyle", "headerCssClass"), ("pagerstyle", "pagerCssClass"), ("rowstyle", "rowCssClass"), ("selectedrowstyle", "selectedRowCssClass") })
        {
            var style = node.Children.FirstOrDefault(c => ControlArchetypeClassifier.ShortName(c.TagName) == tagName);
            if (style is not null && Attr(style, "CssClass") is { Length: > 0 } cls) sb.Append($"    {option}: {TsStr(cls)},\n");
        }
        sb.Append("    columns: [\n").Append(string.Join("\n", columns)).Append(columns.Count > 0 ? "\n" : "").Append("    ],\n  });");
        _members.Add(sb.ToString());

        // Buttons inside a template column fire the grid's row commands (the grid has no cell slot): the button's
        // CommandName (or its Text, e.g. "Edit") picks the built-in Select/Edit/Delete link that runs its handler.
        foreach (var btn in rowCommands)
        {
            var command = Attr(btn, "CommandName") ?? Attr(btn, "Text") ?? IdOf(btn);
            var handler = ResolveHandler(btn, IdOf(btn), "click|command");
            EnsureHandler(handler, null, false, btn);
            if (command.ToLowerInvariant() is "select" or "edit" or "delete")
            {
                _ctor.Add($"this.{ctrl}.rowCommand.subscribe((_, e) => {{ if (e.commandName.toLowerCase() === {TsStr(command.ToLowerInvariant())}) {{ void this.{handler}(); }} }});");
            }
            else
            {
                _notes.Add($"Grid '{id}': button '{IdOf(btn)}' ({command}) has no matching built-in command link — its handler is not reachable from the grid");
            }
        }

        // Server-side GridView events -> the controller's matching events, calling the same stub handlers as buttons do.
        foreach (var (attr, evt) in GridEventMap)
        {
            if (Attr(node, attr) is not { Length: > 0 } serverHandler) continue;
            var handlerName = ReactProjectGenerator.ToCamel(Ident(serverHandler.Trim()));
            if (evt == "rowCommand" && isPrimary && FindWorkflowByHandler(handlerName) is { } rowWf && TryEnsureRowCommandHandler(handlerName, rowWf))
            {
                _ctor.Add($"this.{ctrl}.rowCommand.subscribe((_, e) => {{ void this.{handlerName}(e.dataItem.{keyField} as any, e.commandName); }});");
                continue;
            }
            EnsureHandler(handlerName, null, false, node);
            _ctor.Add($"this.{ctrl}.{evt}.subscribe(() => {{ void this.{handlerName}(); }});");
        }
        foreach (var attr in node.Attributes.Keys.Where(k => k.StartsWith("On", StringComparison.OrdinalIgnoreCase) && !GridEventMap.Any(m => m.Attr.Equals(k, StringComparison.OrdinalIgnoreCase))))
        {
            _notes.Add($"Grid '{id}': event {attr} is not wired (after-events inspect server exceptions; RowDataBound/RowCreated have no per-row hook)");
        }

        if (isPrimary)
        {
            _primaryGridCtrl ??= ctrl;
            _ctor.Add($"void getAll().then((rows) => this.{ctrl}.dataBind(rows));");
        }
        else
        {
            _ctor.Add($"void this.{ctrl}.dataBind([]); // not the page's primary entity — no mock rows generated for this grid yet");
            _notes.Add($"Grid '{id}' is not the page's primary entity and is bound to an empty list");
        }
        return $"<wf-grid-view [controller]=\"{ctrl}\" />\n";
    }

    /// <summary>GridView server events that run before the action (user-driven), mapped to <c>GridViewController</c> event names.</summary>
    private static readonly (string Attr, string Evt)[] GridEventMap =
    {
        ("OnRowCommand", "rowCommand"), ("OnRowEditing", "rowEditing"), ("OnRowUpdating", "rowUpdating"),
        ("OnRowDeleting", "rowDeleting"), ("OnRowCancelingEdit", "rowCancelingEdit"),
        ("OnSelectedIndexChanging", "selectedIndexChanging"), ("OnSelectedIndexChanged", "selectedIndexChanged"),
        ("OnPageIndexChanging", "pageIndexChanging"), ("OnSorting", "sorting"),
    };

    /// <summary>Column elements of a grid: direct children or children of &lt;Columns&gt; whose tag ends in "Field"/"Column"
    /// (BoundField, TemplateField, CheckBoxField, HyperLinkColumn, ...), in document order — so no column kind is dropped silently.</summary>
    private static IEnumerable<ControlNodeIr> GridColumns(ControlNodeIr grid)
    {
        static bool IsColumn(ControlNodeIr c)
        {
            var t = ControlArchetypeClassifier.ShortName(c.TagName);
            return t.EndsWith("field", StringComparison.Ordinal) || t.EndsWith("column", StringComparison.Ordinal);
        }
        foreach (var child in grid.Children)
        {
            if (ControlArchetypeClassifier.ShortName(child.TagName) == "columns")
            {
                foreach (var c in child.Children.Where(IsColumn)) yield return c;
            }
            else if (IsColumn(child))
            {
                yield return child;
            }
        }
    }

    /// <summary>The single row field a non-bound grid column displays: a HyperLinkField's DataTextField, or the first plain
    /// Eval/Bind("X") found in a TemplateField's item template. Null for command/button columns and complex templates.</summary>
    private string? DerivedColumnField(ControlNodeIr col, string tag)
    {
        if (tag is "hyperlinkfield" or "hyperlinkcolumn")
        {
            return Attr(col, "DataTextField") is { Length: > 0 } f ? f : null;
        }
        if (tag is not ("templatefield" or "templatecolumn")) return null;
        var item = col.Children.FirstOrDefault(c => ControlArchetypeClassifier.ShortName(c.TagName) == "itemtemplate");
        // A cell holding buttons is a command column (its Eval is just the CommandArgument), never a display column.
        return item is null || TemplateButtons(col).Count > 0 ? null : FindBoundField(item);
    }

    /// <summary>Button-like controls (Button/LinkButton/ImageButton) inside a template column's item template.</summary>
    private static List<ControlNodeIr> TemplateButtons(ControlNodeIr col)
    {
        var found = new List<ControlNodeIr>();
        void Walk(ControlNodeIr n)
        {
            if (ControlArchetypeClassifier.Classify(n) == ControlArchetype.ActionTrigger) found.Add(n);
            foreach (var c in n.Children) Walk(c);
        }
        foreach (var t in col.Children.Where(c => ControlArchetypeClassifier.ShortName(c.TagName) == "itemtemplate")) Walk(t);
        return found;
    }

    private string? FindBoundField(ControlNodeIr node)
    {
        foreach (var key in node.Attributes.Keys)
        {
            // Server blocks were neutralized out of the attribute values; Bound() returns the original expression text.
            if (Bound(node, key) is { } raw && BoundFieldName(raw) is { } name) return name;
        }
        foreach (var child in node.Children)
        {
            if (FindBoundField(child) is { } name) return name;
        }
        return null;
    }

    /// <summary>Turns a .NET DataFormatString ({0:MM/dd/yyyy}, {0:C}, ...) into a column <c>format</c>
    /// callback using the same parsed spec and helpers as the React/jQuery emitters; an unrecognized
    /// format stays visible as a comment instead of being silently dropped.</summary>
    private (string Call, string Comment) FormatCallback(string? fmt)
    {
        if (string.IsNullOrWhiteSpace(fmt)) return ("", "");
        var spec = NetFormat.Parse(fmt);
        string? body = spec.Kind switch
        {
            FormatKind.Date => $"formatDate(v, {TsStr(spec.Pattern)})",
            FormatKind.Currency => "formatCurrency(v)",
            FormatKind.Number => $"formatNumber(v, {spec.Decimals})",
            FormatKind.Percent => $"formatPercent(v, {spec.Decimals})",
            _ => null,
        };
        if (body is null)
        {
            _notes.Add($"DataFormatString '{fmt}' is not recognized and was not applied");
            return ("", $" // DataFormatString {fmt.Replace("\n", " ")} not recognized — value shown unformatted");
        }
        _formatImports.Add(body[..body.IndexOf('(')]);
        return (", format: (v) => " + body, "");
    }

    private readonly SortedSet<string> _formatImports = new(StringComparer.Ordinal);

    /// <summary>Working copy of the control tree (the IR itself is shared and never mutated) with every attribute value
    /// that contains a server block (<c>Text='&lt;%# Bind("X") %&gt;'</c>) emptied. Raw server syntax therefore can't reach any
    /// renderer and end up as visible text; the original expression stays available through <see cref="Bound"/>.</summary>
    private readonly ControlNodeIr? _root;
    private readonly Dictionary<(ControlNodeIr Node, string Attr), string> _boundAttrs = new();
    private readonly Dictionary<string, string> _rowBoundInputs = new(StringComparer.Ordinal);

    private ControlNodeIr CloneAndNeutralize(ControlNodeIr source)
    {
        var clone = System.Text.Json.JsonSerializer.Deserialize<ControlNodeIr>(System.Text.Json.JsonSerializer.Serialize(source))!;
        void Walk(ControlNodeIr node)
        {
            foreach (var key in node.Attributes.Where(kv => kv.Value.Contains("<%", StringComparison.Ordinal)).Select(kv => kv.Key).ToList())
            {
                _boundAttrs[(node, key)] = node.Attributes[key];
                node.Attributes[key] = "";
            }
            foreach (var child in node.Children) Walk(child);
        }
        Walk(clone);
        return clone;
    }

    /// <summary>The original server expression of an attribute that was neutralized, or null.</summary>
    private string? Bound(ControlNodeIr node, string attr)
    {
        foreach (var kv in _boundAttrs)
        {
            if (ReferenceEquals(kv.Key.Node, node) && string.Equals(kv.Key.Attr, attr, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        }
        return null;
    }

    /// <summary>Field name when a bound attribute is a plain <c>Eval("X")</c>/<c>Bind("X")</c>, else null.</summary>
    private string? BoundFieldName(string raw)
    {
        var m = ServerExpression.Match(raw.Trim());
        if (!m.Success) return null;
        return _bindingParser.Parse(m.Groups[2].Value).Tree is FieldExpr f ? f.Name : null;
    }

    private static readonly System.Text.RegularExpressions.Regex ServerExpression =
        new(@"^<%([#=])\s*(.*?)\s*%>$", RegexOptions.Singleline | RegexOptions.Compiled);
    private readonly AngularEmitter _emitter = new();
    private readonly BindingExpressionParser _bindingParser = new();

    /// <summary>Translates one <c>&lt;%# Eval("X") %&gt;</c> / <c>&lt;%= expr %&gt;</c> block with the shared
    /// Roslyn-based binding parser and Angular emitter; null when it isn't an expression or can't be
    /// translated (the caller then leaves a visible review comment).</summary>
    private string? TranslateServerBlock(string block)
    {
        var m = ServerExpression.Match(block);
        if (!m.Success) return null;
        var result = _bindingParser.Parse(m.Groups[2].Value);
        if (!result.IsSupported) return null;
        var emitted = _emitter.EmitContent(result);
        // Angular pipes (| currency, | date) throw on a non-numeric/non-date value; React's format helpers degrade to the
        // plain value, so the pipes are rewritten to the same shared helpers (exposed as component members).
        var text = emitted.Text.Trim();
        var inner = text.StartsWith("{{") && text.EndsWith("}}") ? text[2..^2].Trim() : text;
        inner = RewriteFormatPipes(inner);
        text = "{{ " + inner + " }}";
        if (!OnlyReferencesRow(text)) return null;
        foreach (var w in emitted.Warnings) _notes.Add("Expression: " + w);
        if (text.Contains("row.", StringComparison.Ordinal) || text.Contains("row[", StringComparison.Ordinal))
        {
            _usesRow = true;
        }
        return text;
    }

    private static readonly System.Text.RegularExpressions.Regex FormatPipeCall = new(
        @"(?<value>\((?:[^()]|\([^()]*\))*\)|[\w$]+(?:\.[\w$]+|\[[^\]]+\])*)\s*\|\s*(?<pipe>date|currency|number|percent)(?::\s*'(?<arg>[^']*)')?",
        RegexOptions.Compiled, TimeSpan.FromMilliseconds(250));

    private string RewriteFormatPipes(string js)
    {
        string previous;
        var guard = 0;
        try
        {
        do
        {
            previous = js;
            js = FormatPipeCall.Replace(js, m =>
            {
                var value = m.Groups["value"].Value;
                var arg = m.Groups["arg"].Value;
                var decimals = System.Text.RegularExpressions.Regex.Match(arg, @"(\d+)$") is { Success: true } d ? d.Groups[1].Value : "2";
                string fn, call;
                switch (m.Groups["pipe"].Value)
                {
                    case "date": fn = "formatDate"; call = $"formatDate({value}, '{arg}')"; break;
                    case "currency": fn = "formatCurrency"; call = $"formatCurrency({value})"; break;
                    case "number": fn = "formatNumber"; call = $"formatNumber({value}, {decimals})"; break;
                    default: fn = "formatPercent"; call = $"formatPercent({value}, {decimals})"; break;
                }
                _formatImports.Add(fn);
                return call;
            });
        } while (js != previous && ++guard < 12);
        }
        catch (RegexMatchTimeoutException)
        {
            // A pathological expression must never hang generation; it stays unrewritten and falls back to a review comment.
        }
        return js;
    }

    private static readonly HashSet<string> SafeTemplateWords = new(StringComparer.Ordinal) { "row", "i", "true", "false", "null", "undefined", "formatDate", "formatCurrency", "formatNumber", "formatPercent" };

    /// <summary>True when an emitted <c>{{ ... }}</c> only touches the bound row, the loop index and literals.
    /// Code-behind members and method calls (<c>GetLink()</c>) don't exist on a generated component, so those
    /// stay as review comments instead of becoming template errors.</summary>
    private bool OnlyReferencesRow(string interpolation)
    {
        var js = interpolation.Trim();
        if (js.StartsWith("{{")) js = js[2..];
        if (js.EndsWith("}}")) js = js[..^2];
        // '<' means the expression builds HTML text (e.g. "<a href=...>") — not a plain value Angular can interpolate.
        if (js.Contains('{') || js.Contains('}') || js.Contains('<')) return false;
        var stripped = System.Text.RegularExpressions.Regex.Replace(js, @"'(?:\\.|[^'\\])*'|""(?:\\.|[^""\\])*""", "''");
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(stripped, @"(?<![\w.$])[A-Za-z_$][\w$]*"))
        {
            if (SafeTemplateWords.Contains(m.Value)) continue;
            if (_ctx.ViewStateVarName is { } viewStateSignal && m.Value == viewStateSignal) continue; // the component's own ViewState signal
            if ((_usesSessionValues && m.Value == "sessionValues") || (_usesAppValues && m.Value == "appValues")) continue; // statekit value signals
            if (!MemberFields.ContainsKey(m.Value)) return false;
            _usedMemberFields.Add(m.Value);
        }
        return true;
    }

    /// <summary>Component-scope <c>row</c> so an Eval outside any loop template evaluates to empty instead of throwing.</summary>
    private bool _usesRow;

    private static ControlNodeIr? TemplateOf(ControlNodeIr node, string name) =>
        node.Children.FirstOrDefault(c => ControlArchetypeClassifier.ShortName(c.TagName) == name);

    private string RenderRepeater(ControlNodeIr node)
    {
        var id = IdOf(node);
        var isPrimary = _ctx.EntityName is not null && string.Equals(node.Id, _ctx.GridViewId, StringComparison.OrdinalIgnoreCase) && _ctx.ModelFields.Count > 0;

        // Real item template: header once, item per row (separator between), footer once. Alternating and
        // edit/selected templates are not distinguished yet.
        if (TemplateOf(node, "itemtemplate") is { } itemTemplate)
        {
            string rowsExpr;
            if (isPrimary)
            {
                rowsExpr = _ctx.GetUniqueControllerVar($"rows_{Ident(id)}");
                _members.Add($"  {rowsExpr}: {_ctx.EntityName}[] = [];");
                _primaryRowsVar ??= rowsExpr;
                _ctor.Add($"void getAll().then((rows) => (this.{rowsExpr} = rows));");
            }
            else
            {
                rowsExpr = "[{}, {}, {}]";
                _notes.Add($"{node.TagName} '{id}' is not bound to the page's entity — rendered with 3 empty rows");
            }
            var sbT = new StringBuilder();
            if (TemplateOf(node, "headertemplate") is { } header) sbT.Append(RenderChildren(header.Children, 1));
            var separator = TemplateOf(node, "separatortemplate") is { } sep ? RenderChildren(sep.Children, 1) : "";
            sbT.Append($"@for (row of {rowsExpr}; track $index; let i = $index; let last = $last) {{\n{RenderChildren(itemTemplate.Children, 1)}\n");
            if (separator.Length > 0) sbT.Append($"@if (!last) {{\n{separator}\n}}\n");
            sbT.Append("}\n");
            if (TemplateOf(node, "footertemplate") is { } footer) sbT.Append(RenderChildren(footer.Children, 1));
            _usesRow = true;
            return sbT.ToString();
        }

        if (!isPrimary)
        {
            _notes.Add($"{node.TagName} '{id}' has no Eval-bound fields — rendered as a marked placeholder");
            return RenderUnmapped(node, 0);
        }
        var rows = $"rows_{Ident(id)}";
        _members.Add($"  {rows}: {_ctx.EntityName}[] = [];");
        _primaryRowsVar ??= rows;
        _ctor.Add($"void getAll().then((rows) => (this.{rows} = rows));");
        _notes.Add($"{node.TagName} '{id}' item template is simplified to a field list (full template mapping is not built yet)");
        var cells = string.Join(" · ", _ctx.ModelFields.Select(f => $"{{{{ row.{f.CamelName} }}}}"));
        return $"<ul id=\"{id}\" class=\"list-group\">\n  @for (row of {rows}; track $index) {{\n    <li class=\"list-group-item\">{cells}</li>\n  }}\n</ul>\n";
    }

    // ───────────────────────── validators (@wf-controls/core ValidatorManager) ─────────────────────────

    private string RenderValidator(ControlNodeIr node, string short_)
    {
        var id = IdOf(node);
        var ctrl = _ctx.GetUniqueControllerVar($"ctrl_{Ident(id)}");
        var group = Attr(node, "ValidationGroup");

        if (short_ == "validationsummary")
        {
            _coreImports.Add("ValidationSummaryController");
            var mode = Attr(node, "DisplayMode") ?? "BulletList";
            _members.Add($"  readonly {ctrl} = new ValidationSummaryController({{ id: {TsStr(id)}, {(group is null ? "" : $"validationGroup: {TsStr(group)}, ")}headerText: {TsStr(Attr(node, "HeaderText") ?? "")}, displayMode: {TsStr(mode)} as 'BulletList' | 'List' | 'SingleParagraph' }});");
            return $"<div class=\"{ValidationTheme} text-danger\" [hidden]=\"{ctrl}.getErrorMessages().length === 0\">\n  <strong>{{{{ {ctrl}.headerText }}}}</strong>\n  <ul>\n    @for (m of {ctrl}.getErrorMessages(); track $index) {{\n      <li>{{{{ m }}}}</li>\n    }}\n  </ul>\n</div>\n";
        }

        var target = Attr(node, "ControlToValidate") ?? "";
        var common = $"id: {TsStr(id)}, controlToValidate: {TsStr(target)}, errorMessage: {TsStr(Attr(node, "ErrorMessage") ?? "")}, text: {TsStr(Attr(node, "Text") ?? "")}" +
                     (group is null ? "" : $", validationGroup: {TsStr(group)}");
        string cls, extra = "";
        switch (short_)
        {
            case "requiredfieldvalidator":
                cls = "RequiredFieldValidatorController";
                if (Attr(node, "InitialValue") is { } iv) extra = $", initialValue: {TsStr(iv)}";
                break;
            case "comparevalidator":
                cls = "CompareValidatorController";
                // `as never`: the IR carries these as free strings; the controller wants string-literal unions.
                extra = $", operator: {TsStr(Attr(node, "Operator") ?? "Equal")} as never, type: {TsStr(Attr(node, "Type") ?? "String")} as never" +
                        (Attr(node, "ControlToCompare") is { } c ? $", controlToCompare: {TsStr(c)}" : "") +
                        (Attr(node, "ValueToCompare") is { } v ? $", valueToCompare: {TsStr(v)}" : "");
                break;
            case "rangevalidator":
                cls = "RangeValidatorController";
                extra = $", minimumValue: {TsStr(Attr(node, "MinimumValue") ?? "")}, maximumValue: {TsStr(Attr(node, "MaximumValue") ?? "")}, type: {TsStr(Attr(node, "Type") ?? "String")} as never";
                break;
            case "regularexpressionvalidator":
                cls = "RegularExpressionValidatorController";
                extra = $", validationExpression: {TsStr(Attr(node, "ValidationExpression") ?? ".*")}";
                break;
            default: // customvalidator and any other *validator: the C#/JS rule can't be translated mechanically
                cls = "CustomValidatorController";
                var fn = Attr(node, "ClientValidationFunction");
                extra = ", clientValidationFunction: () => true";
                _members.Add($"  // TODO: manual translation needed: {node.TagName} {(fn is null ? "server-side rule" : $"ClientValidationFunction='{fn}'")} — always valid until implemented");
                _notes.Add($"{node.TagName} '{id}' always validates until its rule is translated");
                break;
        }
        _coreImports.Add(cls);
        _members.Add($"  readonly {ctrl} = new {cls}({{ {common}{extra} }});");
        return $"<span class=\"{ValidationTheme} text-danger\" [hidden]=\"{ctrl}.isValid\">{{{{ {ctrl}.text || {ctrl}.errorMessage }}}}</span>\n";
    }

    // ───────────────────────── navigation (@wf-controls menu / tree / breadcrumb) ─────────────────────────

    private string RenderNavigation(ControlNodeIr node, string short_)
    {
        var id = IdOf(node);
        var ctrl = _ctx.GetUniqueControllerVar($"ctrl_{Ident(id)}");
        switch (short_)
        {
            case "menu":
            {
                var items = MenuItems(node.Children, "menuitem", "childItems", 3);
                var empty = items.Count == 0;
                _coreImports.Add("MenuController");
                _wfComponents.Add("WebFormsMenuComponent");
                var orientation = string.Equals(Attr(node, "Orientation"), "Vertical", StringComparison.OrdinalIgnoreCase) ? "Vertical" : "Horizontal";
                _members.Add($"  readonly {ctrl} = new MenuController({{ id: {TsStr(id)}, orientation: '{orientation}', items: {(empty ? "[{ text: 'Home', navigateUrl: '/' }]" : "[\n" + string.Join("\n", items) + "\n    ]")} }});" +
                             (empty ? " // TODO: menu items come from a data source (e.g. SiteMap) — wire to the real API" : ""));
                if (empty) _notes.Add($"Menu '{id}' has no static items — seeded with a Home entry");
                return $"<wf-menu [controller]=\"{ctrl}\" cssClass=\"{MenuTheme}\" />\n";
            }
            case "treeview":
            {
                var nodes = MenuItems(node.Children, "treenode", "childNodes", 3);
                var empty = nodes.Count == 0;
                _coreImports.Add("TreeViewController");
                _wfComponents.Add("WebFormsTreeViewComponent");
                _members.Add($"  readonly {ctrl} = new TreeViewController({{ id: {TsStr(id)}, nodes: {(empty ? "[{ text: 'Root', value: 'root' }]" : "[\n" + string.Join("\n", nodes) + "\n    ]")} }});" +
                             (empty ? " // TODO: tree nodes come from a data source — wire to the real API" : ""));
                if (empty) _notes.Add($"TreeView '{id}' has no static nodes — seeded with a Root node");
                return $"<wf-tree-view [controller]=\"{ctrl}\" cssClass=\"{TreeTheme}\" />\n";
            }
            default: // sitemappath → breadcrumb
            {
                _wfComponents.Add("WebFormsBreadcrumbComponent");
                var title = ReactProjectGenerator.ToPascal(Regex.Replace(_ir.Name, @"\.(aspx|ascx|master)$", "", RegexOptions.IgnoreCase));
                _members.Add($"  readonly {ctrl}_items = [{{ text: 'Home', url: '/' }}, {{ text: {TsStr(title)} }}]; // TODO: SiteMapPath trail comes from the site map — wire to the real API");
                _notes.Add($"SiteMapPath '{id}' is seeded with Home › {title}");
                return $"<wf-breadcrumb [items]=\"{ctrl}_items\" cssClass=\"{NavTheme}\" />\n";
            }
        }
    }

    private List<string> MenuItems(IEnumerable<ControlNodeIr> children, string itemTag, string childKey, int indent)
    {
        var pad = new string(' ', indent * 2 + 2);
        var result = new List<string>();
        foreach (var c in children.Where(c => ControlArchetypeClassifier.ShortName(c.TagName) == itemTag))
        {
            var sb = new StringBuilder($"{pad}{{ text: {TsStr(Attr(c, "Text") ?? Attr(c, "Value") ?? "")}");
            if (Attr(c, "Value") is { } v) sb.Append($", value: {TsStr(v)}");
            if (Attr(c, "NavigateUrl") is { } u) sb.Append($", navigateUrl: {TsStr(ResolveUrl(u))}");
            var kids = MenuItems(c.Children, itemTag, childKey, indent + 1);
            if (kids.Count > 0) sb.Append($", {childKey}: [\n{string.Join("\n", kids)}\n{pad}]");
            result.Add(sb.Append(" },").ToString());
        }
        return result;
    }

    // ───────────────────────── auth (@wf-controls/core security) ─────────────────────────

    private string RenderAuth(ControlNodeIr node, string short_)
    {
        var id = IdOf(node);
        var ctrl = _ctx.GetUniqueControllerVar($"ctrl_{Ident(id)}");
        switch (short_)
        {
            case "login":
                UseAuthProvider();
                _coreImports.Add("LoginController");
                _wfComponents.Add("WebFormsLoginComponent");
                var dest = Attr(node, "DestinationPageUrl");
                _members.Add($"  readonly {ctrl} = new LoginController({{ id: {TsStr(id)}, provider: this.authProvider, failureText: {TsStr(Attr(node, "FailureText") ?? "Your login attempt was not successful. Please try again.")}, displayRememberMe: {(IsFalse(Attr(node, "DisplayRememberMe")) ? "false" : "true")}{(dest is null ? "" : $", destinationPageUrl: {TsStr(ResolveUrl(dest))}")} }});");
                return $"<wf-login [controller]=\"{ctrl}\" cssClass=\"{LoginTheme}\" />\n";
            case "loginstatus":
                UseAuthProvider();
                _coreImports.Add("LoginStatusController");
                _wfComponents.Add("WebFormsLoginStatusComponent");
                _members.Add($"  readonly {ctrl} = new LoginStatusController({{ provider: this.authProvider }});");
                return $"<wf-login-status [controller]=\"{ctrl}\" cssClass=\"{LoginTheme}\" />\n";
            case "loginname":
                UseAuthProvider();
                _coreImports.Add("LoginNameController");
                _wfComponents.Add("WebFormsLoginNameComponent");
                _members.Add($"  readonly {ctrl} = new LoginNameController({{ provider: this.authProvider }});");
                return $"<wf-login-name [controller]=\"{ctrl}\" cssClass=\"{LoginTheme}\" />\n";
            case "loginview":
            {
                // Same as the React engine: the demo shows the logged-in content (everything must render); the anonymous
                // template is used only when it is the sole template.
                var loggedIn = TemplateOf(node, "loggedintemplate");
                var anonymous = TemplateOf(node, "anonymoustemplate");
                var shown = loggedIn ?? (anonymous is not null && node.Children.Count == 1 ? anonymous : null);
                return shown is not null ? RenderChildren(shown.Children, 0) : RenderChildren(node.Children, 0);
            }
            case "changepassword":
                UseAuthProvider();
                _coreImports.Add("ChangePasswordController");
                _wfComponents.Add("WebFormsChangePasswordComponent");
                var cont = Attr(node, "ContinueDestinationPageUrl");
                _members.Add($"  readonly {ctrl} = new ChangePasswordController({{ id: {TsStr(id)}, provider: this.authProvider{(cont is null ? "" : $", continueDestinationPageUrl: {TsStr(ResolveUrl(cont))}")} }});");
                return $"<wf-change-password [controller]=\"{ctrl}\" cssClass=\"{LoginTheme}\" />\n";
            default: // passwordrecovery / createuserwizard: not in the React engine either — marked stub
                _notes.Add($"{node.TagName} '{id}' has an @wf-controls component but is not wired yet");
                return RenderUnmapped(node, 0);
        }
    }

    /// <summary>DualList / SqlWhereBuilder through @wf-controls/extras-angular. The IR carries no item or field data,
    /// so items come from mock seeds (React does the same) and fields from the page's discovered model when there is one.</summary>
    private string RenderExtras(ControlNodeIr node, string short_)
    {
        var id = IdOf(node);
        var ctrl = _ctx.GetUniqueControllerVar($"ctrl_{Ident(id)}");
        if (short_ == "duallist")
        {
            _extrasCore.Add("DualListController");
            _extrasComponents.Add("WebFormsDualListComponent");
            _members.Add($"  readonly {ctrl} = new DualListController({{ id: {TsStr(id)}, available: [1, 2, 3, 4, 5].map((n) => ({{ value: String(n), text: 'Item ' + n }})), selected: [] }}); // TODO: items come from a data source — wire to the real API");
            _notes.Add($"DualList '{id}' is seeded with mock items");
            return $"<wf-dual-list [controller]=\"{ctrl}\" />\n";
        }

        _extrasCore.Add("SqlWhereBuilderController");
        _extrasComponents.Add("WebFormsSqlWhereBuilderComponent");
        var fields = _ctx.ModelFields.Count > 0
            ? string.Join(", ", _ctx.ModelFields.Select(f =>
                $"{{ name: {TsStr(f.CamelName)}, label: {TsStr(f.HeaderText)}, type: '{(f.TsType == "number" ? "number" : f.TsType == "boolean" ? "boolean" : f.TsType == "Date" ? "date" : "string")}' }}"))
            : "{ name: 'name', label: 'Name', type: 'string' }, { name: 'status', label: 'Status', type: 'string' }";
        _members.Add($"  readonly {ctrl} = new SqlWhereBuilderController({{ id: {TsStr(id)}, fields: [{fields}] }}); // TODO: filter fields come from the real entity — wire to the real API");
        _notes.Add($"SqlWhereBuilder '{id}' uses {(_ctx.ModelFields.Count > 0 ? "the page's model fields" : "sample fields")}");
        return $"<wf-sql-where-builder [controller]=\"{ctrl}\" />\n";
    }

    /// <summary>Resolves <c>@@BIND(rows)@@</c> to the page's primary list: the grid controller's dataBind, a repeater's rows array, or a marker.</summary>
    private string ResolveBindTokens(string handler)
    {
        const string prefix = AngularServiceWiring.BindTokenPrefix, suffix = AngularServiceWiring.BindTokenSuffix;
        var sb = new StringBuilder();
        var i = 0;
        while (true)
        {
            var start = handler.IndexOf(prefix, i, StringComparison.Ordinal);
            if (start < 0) { sb.Append(handler, i, handler.Length - i); break; }
            var end = handler.IndexOf(suffix, start, StringComparison.Ordinal);
            sb.Append(handler, i, start - i);
            var rows = handler.Substring(start + prefix.Length, end - start - prefix.Length);
            sb.Append(_primaryGridCtrl is not null ? $"this.{_primaryGridCtrl}.dataBind({rows})"
                : _primaryRowsVar is not null ? $"this.{_primaryRowsVar} = {rows}"
                : $"void ({rows}) /* TODO: no list control on this page to bind the result to */");
            i = end + suffix.Length;
        }
        return sb.ToString();
    }

    private void UseAuthProvider()
    {
        if (_usesAuthProvider) return;
        _usesAuthProvider = true;
        _coreImports.Add("InMemoryAuthProvider");
        _members.Insert(0, "  // Explicitly mock authentication (demo / demo) — not production security; real auth maps in V3.0.\n" +
                           "  readonly authProvider = new InMemoryAuthProvider({ users: [{ userName: 'demo', password: 'demo', email: 'demo@example.com', roles: ['User'] }] });");
    }

    // ───────────────────────── component class ─────────────────────────

    private string BuildTs(string className, string selector, MemberIr? pageLoad)
    {
        var sb = new StringBuilder();
        var needsOnInit = pageLoad is not null;
        // Page_Load mount code that assigns a ViewState-backed property needs that property's field declared.
        if (pageLoad?.Body is { Length: > 0 } plBody && PageLoadPlanner.Split(plBody.Trim()).MountBody is { } plMount)
        {
            foreach (var (key, _) in ViewStateMapper.Assignments(plMount))
            {
                if (ViewStateMapper.OwnerOf(_ctx.ViewState, key) is { } o && MemberFields.ContainsKey(ReactProjectGenerator.ToCamel(Ident(o))))
                    _usedMemberFields.Add(ReactProjectGenerator.ToCamel(Ident(o)));
            }
        }
        var hasState = _ctx.ControlStateModels.Count > 0 || _ctx.ViewStateVarName is not null;
        sb.Append("import { Component").Append(_opt is { IsLayout: false } ? ", Input" : "").Append(_usesRouter ? ", inject" : "").Append(needsOnInit ? ", OnInit" : "").Append(", OnDestroy").Append(hasState ? ", signal" : "").Append(" } from '@angular/core';\n");
        if (hasState) sb.Append("import type { ControlState } from '../services/control-state';\n");
        if (_usesForms) sb.Append("import { FormsModule } from '@angular/forms';\n");

        var core = new SortedSet<string>(_coreImports, StringComparer.Ordinal);
        if (_pageHasValidators) core.Add("ValidatorManager");
        if (core.Count > 0) sb.Append($"import {{ {string.Join(", ", core)} }} from '@wf-controls/core';\n");
        if (_wfComponents.Count > 0) sb.Append($"import {{ {string.Join(", ", _wfComponents)} }} from '@wf-controls/angular';\n");
        if (_extrasCore.Count > 0) sb.Append($"import {{ {string.Join(", ", _extrasCore)} }} from '@wf-controls/extras';\n");
        if (_extrasComponents.Count > 0) sb.Append($"import {{ {string.Join(", ", _extrasComponents)} }} from '@wf-controls/extras-angular';\n");
        if (_listsCore.Count > 0) sb.Append($"import {{ {string.Join(", ", _listsCore)} }} from '@wf-controls/lists';\n");
        if (_listsComponents.Count > 0) sb.Append($"import {{ {string.Join(", ", _listsComponents)} }} from '@wf-controls/lists-angular';\n");
        var routerImports = new List<string>();
        if (_usesRouter) routerImports.Add("Router");
        if (_usesRouterLink) routerImports.Add("RouterLink");
        if (_usesOutlet) routerImports.Add("RouterOutlet");
        if (routerImports.Count > 0) sb.Append($"import {{ {string.Join(", ", routerImports)} }} from '@angular/router';\n");
        foreach (var uc in _usedControls.Values.OrderBy(u => u.Name, StringComparer.Ordinal))
        {
            sb.Append($"import {{ {uc.Name}Component }} from './{NameCasing.ToKebabCase(uc.Name)}.component';\n");
        }
        if (_formatImports.Count > 0) sb.Append($"import {{ {string.Join(", ", _formatImports)} }} from '../services/format';\n");
        var hasRoleFlags = _ctx.ServerState.RoleFlagRoles.Count > 0;
        if (_usesSessionValues || _usesAppValues || hasRoleFlags)
        {
            var stateNames = new List<string>();
            if (_usesAppValues) stateNames.Add("appStore");
            if (hasRoleFlags) stateNames.Add("hasAnyRole");
            if (_usesSessionValues) stateNames.Add("sessionStore");
            sb.Append($"import {{ {string.Join(", ", stateNames)} }} from '../state/server-state';\n");
            if (_usesSessionValues || _usesAppValues) sb.Append("import { fromStore } from '../statekit/angular';\n");
        }
        if (_ctx.EntityName is not null)
        {
            var camel = ReactProjectGenerator.ToCamel(_ctx.EntityName);
            sb.Append($"import type {{ {_ctx.EntityName} }} from '../models/{_ctx.EntityName}';\n");
            sb.Append($"import {{ getAll }} from '../services/{camel}Service';\n");
            if (_usesService) sb.Append($"import * as {camel}Service from '../services/{camel}Service';\n");
        }

        var imports = new List<string>();
        if (_usesForms) imports.Add("FormsModule");
        imports.AddRange(routerImports.Where(r => r != "Router"));
        imports.AddRange(_wfComponents);
        imports.AddRange(_extrasComponents);
        imports.AddRange(_listsComponents);
        imports.AddRange(_usedControls.Values.OrderBy(u => u.Name, StringComparer.Ordinal).Select(u => $"{u.Name}Component"));

        sb.Append("\n");
        sb.Append(ServerStateUsageDetector.BuildReviewComment(_ctx.ServerStateUsages));
        sb.Append("@Component({\n");
        sb.Append($"  selector: '{selector}',\n  standalone: true,\n  imports: [{string.Join(", ", imports)}],\n  templateUrl: './{(selector.StartsWith("app-", StringComparison.Ordinal) ? selector[4..] : selector)}.component.html',\n}})\n");
        sb.Append($"export class {className} implements {(needsOnInit ? "OnInit, " : "")}OnDestroy {{\n");

        sb.Append("  /** Values of the form controls, keyed by control ID (two-way bound with ngModel). */\n");
        sb.Append("  state: Record<string, any> = {");
        sb.Append(_state.Count == 0 ? "" : "\n" + string.Join("\n", _state.Select(kv => $"    {TsStr(kv.Key)}: {kv.Value},")) + "\n  ");
        sb.Append("};\n");
        sb.Append("  private readonly disposers: Array<() => void> = [];\n");
        if (_usesRouter) sb.Append("  private readonly router = inject(Router);\n");
        if (_opt is { IsLayout: false }) sb.Append("  /** Attributes set on this control's tag by the host page (React: props). */\n  @Input() props: Record<string, any> = {};\n");
        // Every code-behind member is emitted (used or not): nothing is silently dropped. Unreferenced ones are stubs.
        foreach (var name in MemberFields.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var (tsType, init) = MemberFields[name];
            var src = _ir.Members.FirstOrDefault(m => m.Kind is MemberKind.Property or MemberKind.Field
                && ReactProjectGenerator.ToCamel(Ident(m.Name)) == name);
            sb.Append($"  /** Code-behind member (mock default, like the React demo): the real value comes from the Web API. */\n");
            if (tsType.StartsWith("any", StringComparison.Ordinal))
                sb.Append($"  // TODO: wire to real API — {src?.Type} member '{src?.Name}' is not a simple type; stubbed, original C# below\n");
            if (!string.IsNullOrWhiteSpace(src?.Body))
                foreach (var line in src!.Body!.Replace("\r", "").Split('\n')) sb.Append($"  // {line.TrimEnd()}\n");
            if (src is not null && tsType == "boolean" && _ctx.ServerState.RoleFlagRoles.TryGetValue(src.Name, out var flagRoles))
            {
                // Role flag: derived from the statekit session roles; the setter keeps any generated assignment compiling.
                var roleList = string.Join(", ", flagRoles.Select(r => TsStr(r)));
                sb.Append($"  private {name}Override: boolean | null = null;\n");
                sb.Append($"  get {name}(): boolean {{ return this.{name}Override ?? hasAnyRole([{roleList}]); }}\n");
                sb.Append($"  set {name}(value: boolean) {{ this.{name}Override = value; }}\n");
                continue;
            }
            sb.Append($"  {name}: {tsType} = {init};\n");
        }
        if (_usesSessionValues) sb.Append("  /** Session[\"Key\"] values (statekit store). */\n  readonly sessionValues = fromStore(sessionStore, (s) => s);\n");
        if (_usesAppValues) sb.Append("  /** Application[\"Key\"] / Cache[\"Key\"] values (statekit store). */\n  readonly appValues = fromStore(appStore, (s) => s);\n");
        if (_usesRow) sb.Append("  /** Eval()/Container.DataItem outside a loop template resolves against this empty row. */\n  row: any = {};\n");
        // Templates call the shared format helpers (formatCurrency, formatDate, ...) through component members.
        foreach (var helper in _formatImports) sb.Append($"  protected readonly {helper} = {helper};\n");
        sb.Append('\n');

        // Controls whose Text / Visible / Enabled / CssClass are changed in code-behind (lblTitle.Text = ...) get one
        // signal holding all their mutable properties — same "control model" shape as the React generator's useState object.
        foreach (var model in _ctx.ControlStateModels.Values.OrderBy(m => m.CamelId, StringComparer.Ordinal))
        {
            sb.Append($"  readonly {model.CamelId} = signal<ControlState>({{ text: {TsStr(model.InitialText)}, visible: {(model.InitialVisible ? "true" : "false")}, enabled: {(model.InitialEnabled ? "true" : "false")}, cssClass: {TsStr(model.InitialCssClass)} }});\n");
        }
        if (_ctx.ViewStateVarName is { } vsVar)
        {
            sb.Append("  /** ViewState keys used directly in code-behind: component-local, like the original per-page ViewState. */\n");
            sb.Append($"  readonly {vsVar} = signal<Record<string, any>>({ViewStateMapper.ObjectLiteral(_ctx.ViewState.DirectKeys)});\n");
        }
        if (hasState) sb.Append('\n');

        foreach (var m in _members) sb.Append(m).Append("\n\n");

        sb.Append("  constructor() {\n");
        if (_pageHasValidators)
        {
            sb.Append("    // Let validators read each control's current value (core ValidatorManager).\n");
            sb.Append("    Object.keys(this.state).forEach((key) =>\n      this.disposers.push(ValidatorManager.registerValueAccessor(key, () => this.state[key])),\n    );\n");
            foreach (var (inputId, accessor) in _rowBoundInputs)
            {
                sb.Append($"    this.disposers.push(ValidatorManager.registerValueAccessor({TsStr(inputId)}, () => this.{accessor}));\n");
            }
        }
        foreach (var c in _ctor) sb.Append("    ").Append(c).Append('\n');
        sb.Append("  }\n\n");

        if (needsOnInit)
        {
            AppendPageLoad(sb, pageLoad!);
        }

        sb.Append("  ngOnDestroy(): void {\n    this.disposers.forEach((d) => d());\n");
        if (_pageHasValidators) sb.Append("    ValidatorManager.clear();\n");
        sb.Append("  }\n");
        foreach (var h in _handlers) sb.Append('\n').Append(ResolveBindTokens(h));

        // Every remaining code-behind method (private helpers, WebMethods, anything no control calls) still gets a
        // marked stub with the original C# kept as a comment — nothing is silently dropped (CLAUDE.md rule 1).
        var taken = new HashSet<string>(StringComparer.Ordinal) { "ngOnInit", "ngOnDestroy", "constructor", "state", "row", "props", "router", "disposers" };
        foreach (var f in MemberFields.Keys) taken.Add(f);
        foreach (var s in _ctx.ControlStateModels.Values) taken.Add(s.CamelId);
        foreach (var m in _ir.Members.Where(m => m.Kind is MemberKind.Method or MemberKind.Event))
        {
            if (string.Equals(m.Name, "Page_Load", StringComparison.OrdinalIgnoreCase)) continue; // wired in ngOnInit
            var name = ReactProjectGenerator.ToCamel(Ident(m.Name));
            if (_handlerNames.Contains(name) || !taken.Add(name)) continue;
            var commented = ReactProjectGenerator.CommentOriginalBody(m.Body);
            sb.Append($"\n  // TODO: wire to real API — {m.Kind.ToString().ToLowerInvariant()} '{m.Name}' is not called from any control; stubbed, original C# below\n");
            if (commented is not null)
                foreach (var line in commented.Split('\n')) sb.Append("  ").Append(line.TrimEnd('\r')).Append('\n');
            sb.Append($"  {name}(..._args: any[]): any {{\n    return undefined;\n  }}\n");
        }
        sb.Append("}\n");
        return sb.ToString();
    }

    // ───────────────────────── Page_Load + control state updates ─────────────────────────

    private static readonly System.Text.RegularExpressions.Regex ControlAssignment = new(
        @"\b(?<id>[A-Za-z_][A-Za-z0-9_]*)\.(?<prop>Text|Visible|Enabled)\s*=\s*(?<val>[^;]+);",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Page_Load split into the same three cases as the React generator (shared <see cref="PageLoadPlanner"/>):
    /// 1) !IsPostBack → runs once in ngOnInit, 2) postback re-binding → dropped with a comment, 3) anything
    /// unconditional → kept as a comment with the review marker.</summary>
    private void AppendPageLoad(StringBuilder sb, MemberIr pageLoad)
    {
        sb.Append("  ngOnInit(): void {\n");
        var body = pageLoad.Body?.Trim() ?? "";
        if (body.Length == 0)
        {
            sb.Append("    // Page_Load lifecycle (empty in original WebForms)\n  }\n\n");
            return;
        }
        var split = PageLoadPlanner.Split(body);
        sb.Append("    // Page_Load lifecycle wiring (runs once on init):\n");

        if (!string.IsNullOrWhiteSpace(split.MountBody))
        {
            sb.Append("    // Case 1: !IsPostBack mount logic (runs once on init):\n");
            AppendOriginalComment(sb, split.MountBody!, "    ");
            sb.Append(ControlStateUpdates(split.MountBody!, "    "));
            foreach (var (key, valueTs) in ViewStateMapper.Assignments(split.MountBody!))
            {
                var value = valueTs ?? "undefined /* TODO: not resolvable from IR */";
                if (ViewStateMapper.OwnerOf(_ctx.ViewState, key) is { } owner && MemberFields.ContainsKey(ReactProjectGenerator.ToCamel(Ident(owner))))
                {
                    // The field itself is declared up front (see BuildTs), because this assignment uses it.
                    sb.Append($"    this.{ReactProjectGenerator.ToCamel(Ident(owner))} = {value};\n");
                }
                else if (_ctx.ViewStateVarName is { } vsName)
                {
                    sb.Append($"    this.{vsName}.update((s) => ({{ ...s, '{key.Replace("'", "\\'")}': {value} }}));\n");
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(split.PostBackBody))
        {
            sb.Append("    // Case 2: postback re-bind logic (dropped — state persists across interactions in an SPA):\n");
            foreach (var line in (ReactProjectGenerator.CommentOriginalBody(split.PostBackBody) ?? "").Split('\n'))
            {
                sb.Append($"    // Dropped redundant postback rebind call from Page_Load: {line.TrimStart('/', ' ').TrimEnd('\r')}\n");
            }
        }
        if (!string.IsNullOrWhiteSpace(split.UnconditionalBody))
        {
            sb.Append("    // Case 3: unconditional Page_Load logic (ran on every postback in original WebForms):\n");
            sb.Append("    // TODO: ran on every postback in original — verify if repeated execution is actually needed here\n");
            AppendOriginalComment(sb, split.UnconditionalBody!, "    ");
        }
        sb.Append("  }\n\n");
    }

    private static void AppendOriginalComment(StringBuilder sb, string body, string indent)
    {
        var commented = ReactProjectGenerator.CommentOriginalBody(body);
        if (commented is null) return;
        sb.Append(indent).Append("// Original C# (V1.0 — not translated, see CLAUDE.md):\n");
        foreach (var line in commented.Split('\n')) sb.Append(indent).Append(line.TrimEnd('\r')).Append('\n');
    }

    /// <summary>One <c>this.ctrl.update(...)</c> line per <c>control.Prop = value;</c> statement whose control has a
    /// state model; values that can't be resolved from the IR become a visible TODO, never a guess.</summary>
    private string ControlStateUpdates(string body, string indent)
    {
        var sb = new StringBuilder();
        foreach (System.Text.RegularExpressions.Match m in ControlAssignment.Matches(body))
        {
            if (!_ctx.ControlStateModels.TryGetValue(m.Groups["id"].Value, out var model)) continue;
            var prop = ReactProjectGenerator.ToCamel(m.Groups["prop"].Value);
            var value = TranslateAssignmentValue(m.Groups["val"].Value.Trim(), m.Groups["prop"].Value);
            sb.Append($"{indent}this.{model.CamelId}.update((s) => ({{ ...s, {prop}: {value} }}));\n");
        }
        return sb.ToString();
    }

    private static readonly System.Text.RegularExpressions.Regex LocalCall = new(
        @"(?<![\w.])(?<name>[A-Za-z_]\w*)\s*\(", RegexOptions.Compiled);

    /// <summary>Text between the parentheses of a call, balanced (so <c>EditItem(int.Parse((x).Y))</c> yields the full argument).</summary>
    private static string BalancedArgs(string text, int openParenIndex)
    {
        var depth = 0;
        for (var i = openParenIndex; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return text[(openParenIndex + 1)..i];
        }
        return "";
    }

    /// <summary>A handler often delegates to a page method (<c>EditItem(id)</c> -> <c>SwitchView(false)</c>) that flips control
    /// state. Those calls are followed (depth-limited) so the visibility/text changes still happen in the demo; literal arguments
    /// are substituted for parameters, and everything else in the callee stays untranslated business logic.</summary>
    private string CalledMethodStateUpdates(string body, HashSet<string> visited, int depth)
    {
        if (depth >= 3) return "";
        var sb = new StringBuilder();
        foreach (System.Text.RegularExpressions.Match call in LocalCall.Matches(body))
        {
            var name = call.Groups["name"].Value;
            var callee = _ir.Members.FirstOrDefault(m => m.Kind == MemberKind.Method && m.Name == name && !string.IsNullOrWhiteSpace(m.Body));
            if (callee is null || !visited.Add(name)) continue;
            var calleeBody = callee.Body!;
            var args = BalancedArgs(body, call.Index + call.Length - 1).Split(',').Select(a => a.Trim()).ToList();
            for (var i = 0; i < callee.Parameters.Count && i < args.Count; i++)
            {
                if (args[i] is "true" or "false" || args[i].StartsWith('"') || int.TryParse(args[i], out _))
                {
                    calleeBody = System.Text.RegularExpressions.Regex.Replace(calleeBody, $@"(?<![\w.]){System.Text.RegularExpressions.Regex.Escape(callee.Parameters[i].Name)}\b", args[i]);
                }
            }
            calleeBody = System.Text.RegularExpressions.Regex.Replace(calleeBody, @"!\s*true\b", "false");
            calleeBody = System.Text.RegularExpressions.Regex.Replace(calleeBody, @"!\s*false\b", "true");
            // Only Visible changes are followed: they switch views. Text/Enabled in a callee usually sit in error or data-dependent
            // branches (the demo has no control flow), so applying them unconditionally would show spurious messages.
            var updates = string.Concat(ControlStateUpdates(calleeBody, "    ").Split('\n').Where(l => l.Contains("visible:", StringComparison.Ordinal)).Select(l => l + "\n"));
            if (updates.Length > 0) sb.Append($"    // view switch done by {name}() in the original:\n").Append(updates);
            sb.Append(CalledMethodStateUpdates(calleeBody, visited, depth + 1));
        }
        return sb.ToString();
    }

    private string TranslateAssignmentValue(string val, string targetProp)
    {
        var isBool = targetProp.Equals("Visible", StringComparison.OrdinalIgnoreCase) || targetProp.Equals("Enabled", StringComparison.OrdinalIgnoreCase);
        if (val.Length >= 2 && val.StartsWith('"') && val.EndsWith('"')) return TsStr(val[1..^1]);
        if (val.Equals("true", StringComparison.OrdinalIgnoreCase)) return "true";
        if (val.Equals("false", StringComparison.OrdinalIgnoreCase)) return "false";
        if (int.TryParse(val, out _)) return val;
        var member = System.Text.RegularExpressions.Regex.Match(val, @"^(?<id>[A-Za-z_][A-Za-z0-9_]*)\.(?<prop>[A-Za-z_][A-Za-z0-9_]*)$");
        if (member.Success && _ctx.ControlStateModels.TryGetValue(member.Groups["id"].Value, out var src))
        {
            return $"this.{src.CamelId}().{ReactProjectGenerator.ToCamel(member.Groups["prop"].Value)}";
        }
        var flat = System.Text.RegularExpressions.Regex.Replace(val, @"\s+", " ").Replace("*/", "* /");
        return isBool ? $"/* TODO: not resolvable from IR: {flat} */ true" : $"/* TODO: not resolvable from IR: {flat} */ ''";
    }

    private ControlStateModelInfo? ModelOf(ControlNodeIr node) =>
        !string.IsNullOrEmpty(node.Id) && _ctx.ControlStateModels.TryGetValue(node.Id, out var m) ? m : null;

    /// <summary>Template bindings for the properties code-behind changes: <c>[style.display]</c>, <c>[disabled]</c>, <c>[class]</c>.</summary>
    private static string StateAttrs(ControlStateModelInfo m, bool disabledApplies)
    {
        var sb = new StringBuilder();
        if (m.HasVisibleMutation) sb.Append($" [style.display]=\"{m.CamelId}().visible ? null : 'none'\"");
        if (disabledApplies && m.HasEnabledMutation) sb.Append($" [disabled]=\"!{m.CamelId}().enabled\"");
        if (m.HasCssClassMutation) sb.Append($" [class]=\"{m.CamelId}().cssClass\"");
        return sb.ToString();
    }

    // ───────────────────────── helpers ─────────────────────────

    private static string? Attr(ControlNodeIr n, string name) => ControlArchetypeClassifier.Attr(n, name);
    private static bool IsTrue(string? v) => string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
    private static bool IsFalse(string? v) => string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);

    private string IdOf(ControlNodeIr n)
    {
        var id = !string.IsNullOrWhiteSpace(n.Id) ? n.Id : Attr(n, "ID") ?? Attr(n, "id");
        return Ident(string.IsNullOrWhiteSpace(id) ? $"{ControlArchetypeClassifier.ShortName(n.TagName)}{++_anon}" : id!);
    }

    private string IdAttr(ControlNodeIr n) => !string.IsNullOrWhiteSpace(n.Id) ? $" id=\"{Ident(n.Id)}\"" : "";

    /// <param name="always">Base class applied even when the original markup has its own CssClass (the shared theme's
    /// element class, e.g. Bootstrap's form-control — React applies it unconditionally too).</param>
    private static string ClassAttr(ControlNodeIr n, string? fallback, string? always = null)
    {
        var cls = Attr(n, "CssClass") ?? Attr(n, "class") ?? fallback;
        if (always is not null && (cls is null || !cls.Split(' ').Contains(always))) cls = cls is null ? always : always + " " + cls;
        return cls is null ? "" : $" class=\"{AngularHtml.EscapeAttr(cls)}\"";
    }

    private static string Ident(string s)
    {
        var cleaned = Regex.Replace(s, @"[^A-Za-z0-9_]", "_");
        return cleaned.Length == 0 || char.IsDigit(cleaned[0]) ? "_" + cleaned : cleaned;
    }

    private static string TsStr(string s) =>
        "'" + s.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "").Replace("\n", "\\n") + "'";

    /// <summary>~/ virtual paths become root-relative, same as the React generator.</summary>
    private static string NormalizeUrl(string url) => url.StartsWith("~/", StringComparison.Ordinal) ? url[1..] : url;

    /// <summary>Text with <c>&lt;%# ... %&gt;</c> blocks turned into Angular interpolations; an untranslatable
    /// block becomes a visible review comment (never leaks raw C#).</summary>
    private string Interpolate(string value)
    {
        var sb = new StringBuilder();
        var last = 0;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(value, @"<%.*?%>", RegexOptions.Singleline))
        {
            sb.Append(AngularHtml.EscapeText(value[last..m.Index]));
            var translated = TranslateServerBlock(m.Value);
            if (translated is null) _notes.Add("Inline server block needs manual translation");
            sb.Append(translated ?? AngularHtml.Comment("TODO: manual translation needed: " + m.Value));
            last = m.Index + m.Length;
        }
        return sb.Append(AngularHtml.EscapeText(value[last..])).ToString();
    }

    private static string? InnerText(ControlNodeIr n, bool keepServerBlocks = false)
    {
        var raw = n.RawContent ?? string.Join(" ", n.Children.Where(c => string.IsNullOrEmpty(c.TagName)).Select(c => c.RawContent));
        if (string.IsNullOrWhiteSpace(raw) || (!keepServerBlocks && raw.Contains("<%"))) return null;
        var text = Regex.Replace(raw, "<[^>]+>", "").Trim();
        return text.Length == 0 ? null : text;
    }

    private static bool Any(ControlNodeIr? n, Func<ControlNodeIr, bool> pred) =>
        n is not null && (pred(n) || n.Children.Any(c => Any(c, pred)));
}
