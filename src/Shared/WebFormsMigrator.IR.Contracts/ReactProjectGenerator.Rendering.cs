using System.Text;
using System.Text.RegularExpressions;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>Renders a <see cref="Block"/> tree to JSX. Control dispatch is keyed entirely on
/// <see cref="ControlNodeIr.TagName"/> (control-mapping.md) — an unrecognized tag always falls
/// through to the generic <c>data-unmapped</c> wrapper rather than being dropped or throwing.</summary>
internal static class JsxRenderer
{
    public static string RenderBlocks(List<Block> blocks, GenerationContext ctx, int indent)
    {
        var sb = new StringBuilder();
        var pad = new string(' ', indent * 2);
        foreach (var block in blocks)
        {
            var rendered = RenderBlock(block, ctx, indent);
            if (string.IsNullOrEmpty(rendered))
            {
                continue;
            }
            sb.Append(pad).Append(rendered).Append('\n');
        }
        return sb.ToString();
    }

    private static string RenderBlock(Block block, GenerationContext ctx, int indent) => block switch
    {
        HeadingBlock h => $"<h{h.Level}>{h.Text}</h{h.Level}>",
        TextBlock t => t.JsxExpression,
        GroupBlock g => RenderGroup(g, ctx, indent),
        ConditionalBlock c => RenderConditional(c, ctx, indent),
        ControlBlock cb => ControlRenderer.Render(cb.Node, ctx, indent),
        PreservedScriptBlock s => RenderPreservedScript(s),
        _ => string.Empty
    };

    /// <summary>Original inline &lt;script&gt; body, unexecuted, as a JSX comment — CLAUDE.md's
    /// "everything must render" rule extends to behavior fidelity: a reviewer must be able to see
    /// what client-side logic (e.g. an ActorDocs.ascx-style jQuery selector reading
    /// `$('#&lt;%=btnReload.ClientID%&gt;')`) existed here, even though V1.0 doesn't re-implement
    /// it. "*/" is escaped so the original body can never prematurely close the JSX comment.</summary>
    private static string RenderPreservedScript(PreservedScriptBlock s)
    {
        var body = s.OriginalScriptBody.Trim().Replace("*/", "* /");
        return "{/* Original inline <script> — preserved for review, not executed (jQuery/DOM-selector\n" +
               "   behavior, including any `.ClientID` usage, is not translated in V1.0; see CLAUDE.md\n" +
               "   and versioned-scope.md):\n" +
               "<script>\n" +
               body + "\n" +
               "</script>\n" +
               "*/}";
    }

    private static string RenderGroup(GroupBlock g, GenerationContext ctx, int indent)
    {
        var closePad = new string(' ', indent * 2);
        // The original CSS class is a structural section marker here, not a style to carry over
        // (CLAUDE.md: "structure vs. presentation" — CssClass is ignored in V1.0). It's exposed as
        // a data-attribute, identical in spirit to the data-unmapped fallback, so the theme layer
        // can still target sections without the generator itself depending on original styling.
        if (ctx.Template == "bootstrap")
        {
            // A section becomes a Bootstrap card — one extra nesting level (card-body) vs. the
            // default template's flat div, so the whole subtree renders one indent deeper here.
            var pad = new string(' ', (indent + 1) * 2);
            var bodyPad = new string(' ', (indent + 2) * 2);
            var bodyInner = RenderBlocks(g.Children, ctx, indent + 2);
            var cardHeading = g.HeadingText is not null
                ? $"{bodyPad}<h{g.HeadingLevel} className=\"card-title\">{g.HeadingText}</h{g.HeadingLevel}>\n"
                : string.Empty;
            return $"<div data-section=\"{g.ClassName}\" className=\"card mb-3\">\n{pad}<div className=\"card-body\">\n{cardHeading}{bodyInner}{pad}</div>\n{closePad}</div>";
        }

        var inner = RenderBlocks(g.Children, ctx, indent + 1);
        var defaultPad = new string(' ', (indent + 1) * 2);
        var heading = g.HeadingText is not null ? $"{defaultPad}<h{g.HeadingLevel}>{g.HeadingText}</h{g.HeadingLevel}>\n" : string.Empty;
        // The actual visual spacing comes from the imported theme (ThemeStyles.Section), not from
        // this CssClass, so swapping theme.config.ts changes every section's padding generically.
        return $"<div data-section=\"{g.ClassName}\" {ThemeStyles.Section(ctx)}>\n{heading}{inner}{closePad}</div>";
    }

    private static string RenderConditional(ConditionalBlock c, GenerationContext ctx, int indent)
    {
        var thenJsx = RenderBlocks(c.Then, ctx, indent + 1).TrimEnd('\n');
        var pad = new string(' ', indent * 2);
        var innerPad = new string(' ', (indent + 1) * 2);
        // Parenthesize the condition defensively: a bare "a || b && c" would parse as
        // "a || (b && c)" in JS, silently changing which branch renders when the source C#
        // condition combined || and && (operator precedence differs from a naive concatenation).
        if (c.Else.Count == 0)
        {
            return $"{{({c.JsCondition}) && (\n{innerPad}<>\n{thenJsx}\n{innerPad}</>\n{pad})}}";
        }
        var elseJsx = RenderBlocks(c.Else, ctx, indent + 1).TrimEnd('\n');
        return $"{{({c.JsCondition}) ? (\n{innerPad}<>\n{thenJsx}\n{innerPad}</>\n{pad}) : (\n{innerPad}<>\n{elseJsx}\n{innerPad}</>\n{pad})}}";
    }
}

/// <summary>Generic, control-type-keyed inline-style attribute text referencing the imported
/// `theme` object (StaticFiles.ThemeConfig) — never a literal color/spacing value baked into the
/// generator itself, so a different presentation template only ever requires editing
/// theme.config.ts, per CLAUDE.md's "structure vs. presentation" rule. Applied by tag category
/// (every button, every text input/select, every section), not per control Id.</summary>
internal static class ThemeStyles
{
    private const string DefaultButton = "style={{ backgroundColor: theme.colors.primary, color: theme.colors.background, padding: theme.spacing.sm, border: 'none' }}";
    private const string DefaultInput = "style={{ padding: theme.spacing.sm, border: '1px solid ' + theme.colors.secondary }}";
    private const string DefaultSection = "style={{ padding: theme.spacing.md }}";

    public static bool IsBootstrap(GenerationContext ctx) => ctx.Template == "bootstrap";

    /// <summary>Bootstrap's own `btn-primary` is overridden with theme.colors.primary — layering
    /// the existing theme mechanism on top of the template rather than abandoning it
    /// (TASK_bootstrap-template.md). A destructive action stays on Bootstrap's own danger red,
    /// unthemed, since the theme has no "danger" token to override it with.</summary>
    public static string Button(GenerationContext ctx, bool isDestructive)
    {
        if (!IsBootstrap(ctx))
        {
            return DefaultButton;
        }
        return isDestructive
            ? "className=\"btn btn-outline-danger\""
            : "className=\"btn btn-primary\" style={{ backgroundColor: theme.colors.primary, borderColor: theme.colors.primary }}";
    }

    public static string Input(GenerationContext ctx) => IsBootstrap(ctx) ? "className=\"form-control\"" : DefaultInput;

    public static string Select(GenerationContext ctx) => IsBootstrap(ctx) ? "className=\"form-select\"" : DefaultInput;

    public static string Label(GenerationContext ctx) => IsBootstrap(ctx) ? " className=\"form-label\"" : string.Empty;

    /// <summary>Bootstrap's `mb-3` spacing convention wraps each form control in its own div —
    /// the default template has no such wrapper, so both open/close are empty there and the
    /// element renders exactly as it did before this template existed.</summary>
    public static (string Open, string Close) InputWrap(GenerationContext ctx) =>
        IsBootstrap(ctx) ? ("<div className=\"mb-3\">", "</div>") : (string.Empty, string.Empty);

    public static string Table(GenerationContext ctx) => IsBootstrap(ctx) ? " className=\"table table-striped table-bordered\"" : string.Empty;

    public static string Section(GenerationContext ctx) => IsBootstrap(ctx) ? string.Empty : DefaultSection;

    /// <summary>Sibling nav links (rendered by <see cref="NavigationRenderer"/>) with no spacing
    /// between them run together as "HomeAboutContact" — confirmed live on the master-page nav
    /// fixture (TASK_master-page-layout.md). Applied generically to every link that mechanism
    /// renders, not a master-page-specific fix, via the same theme.spacing token every other
    /// control already uses (Bootstrap gets its own `me-3` margin utility instead).</summary>
    public static string NavLink(GenerationContext ctx) =>
        IsBootstrap(ctx) ? "className=\"me-3\"" : "style={{ marginRight: theme.spacing.sm }}";
}

internal static class ControlRenderer
{
    internal static readonly Regex ValidIdentifierRegex = new(@"^[A-Za-z_$][A-Za-z0-9_$]*$", RegexOptions.Compiled);

    public static string Render(ControlNodeIr node, GenerationContext ctx, int indent, string? fallbackHandler = null, string? rowKeyField = null)
    {
        // Navigation takes precedence over the normal tag mapping: a Url/CrossPagePostBack entry
        // changes how this specific control renders regardless of its TagName (e.g. an asp:HyperLink,
        // which isn't in control-mapping.md at all, becomes a real <Link> here rather than falling
        // through to the generic-wrapper fallback). Redirect/ServerTransfer are not handled here —
        // they live inside a handler body, so WorkflowHandlerWiring wires those instead.
        var configuredTag = TagAliasResolver.FromConfig(node);
        if (configuredTag is not null && !string.Equals(configuredTag, node.TagName, StringComparison.OrdinalIgnoreCase))
            node = TagAliasResolver.WithTag(node, configuredTag);
        if (!string.IsNullOrEmpty(node.Id) && ctx.Navigations.TryGetValue(node.Id, out var navs))
        {
            var urlNav = navs.FirstOrDefault(n => n.TargetType == "Url");
            if (urlNav is not null)
            {
                return NavigationRenderer.RenderLink(node, urlNav, ctx);
            }
            var postBackNav = navs.FirstOrDefault(n => n.TargetType == "CrossPagePostBack");
            if (postBackNav is not null)
            {
                return NavigationRenderer.RenderCrossPagePostBack(node, postBackNav, ctx);
            }
        }
        return RenderByTag(node, ctx, indent, fallbackHandler, rowKeyField);
    }

    // WebForms markup doesn't guarantee canonical tag casing (real-world corpora contain
    // "asp:textbox", "asp:Checkbox", etc. alongside the canonical "asp:TextBox"/"asp:CheckBox") — a
    // control-mapping.md rule must match regardless of casing, or a control with an already-correct
    // rule silently falls through to the generic wrapper. Every set/switch below is case-insensitive.
    private static readonly HashSet<string> InfrastructureNoOpTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "asp:ScriptManager", "asp:ScriptManagerProxy", "asp:UpdatePanel", "asp:AsyncPostBackTrigger",
        "asp:PostBackTrigger", "ajax:TextBoxWatermarkExtender", "ajax:CalendarExtender",
        "ajaxToolkit:TextBoxWatermarkExtender", "ajaxToolkit:CalendarExtender"
    };

    private static readonly HashSet<string> DataSourceNoOpTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "asp:SqlDataSource", "asp:ObjectDataSource", "asp:AccessDataSource", "asp:XmlDataSource",
        "asp:SiteMapDataSource", "asp:EntityDataSource", "asp:LinqDataSource", "asp:QueryExtender",
        "asp:ControlParameter", "asp:Parameter", "asp:QueryStringParameter", "asp:SessionParameter",
        "asp:CookieParameter", "asp:FormParameter", "asp:ProfileParameter"
    };

    private static readonly HashSet<string> ValidatorTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "asp:RequiredFieldValidator", "asp:CompareValidator", "asp:ValidationSummary",
        "asp:RegularExpressionValidator", "asp:RangeValidator", "asp:CustomValidator"
    };

    private static string RenderByTag(ControlNodeIr node, GenerationContext ctx, int indent, string? fallbackHandler, string? rowKeyField = null) => node.TagName.ToLowerInvariant() switch
    {
        "asp:textbox" => RenderTextBox(node, ctx),
        "asp:button" or "asp:linkbutton" =>RenderButton(node, ctx, fallbackHandler, rowKeyField),
        "asp:imagebutton" => RenderImageButton(node, ctx, fallbackHandler, rowKeyField),
        "asp:label" => RenderLabel(node, ctx),
        "asp:literal" or "asp:localize" => RenderLiteral(node, ctx),
        "asp:hyperlink" => RenderHyperLink(node, ctx),
        "asp:loginview" => RenderLoginView(node, ctx, indent),
        "asp:loginstatus" => RenderLoginStatus(node, ctx),
        "asp:loginname" => RenderLoginName(node, ctx),
        "asp:login" => RenderLoginForm(node, ctx),
        "asp:changepassword" => RenderChangePassword(node, ctx),
        "asp:radiobutton" => RenderRadioButton(node, ctx),
        "asp:radiobuttonlist" => RenderRadioButtonList(node, ctx),
        "asp:hiddenfield" => RenderHiddenField(node, ctx),
        "asp:checkbox" => RenderCheckBox(node, ctx),
        "asp:checkboxlist" => RenderCheckBoxList(node, ctx),
        "asp:dropdownlist" =>RenderDropDownList(node, ctx),
        "asp:listbox" => RenderListBox(node, ctx),
        "asp:bulletedlist" => RenderBulletedList(node, ctx),
        "asp:calendar" => RenderCalendar(node, ctx),
        "asp:fileupload" => RenderFileUpload(node, ctx),
        "asp:image" => RenderImage(node, ctx),
        "asp:imagemap" => RenderImageMap(node, ctx),
        "asp:multiview" => RenderMultiView(node, ctx, indent),
        "asp:view" => RenderView(node, ctx, indent),
        "asp:wizard" => RenderWizard(node, ctx, indent),
        "asp:xml" => RenderXml(node, ctx),
        "asp:adrotator" => RenderAdRotator(node, ctx),
        "asp:substitution" => RenderSubstitution(node, ctx),
        "asp:menu" => RenderMenu(node, ctx),
        "asp:sitemappath" => RenderSiteMapPath(node, ctx),
        "asp:treeview" => RenderTreeView(node, ctx),
        "ajaxtoolkit:tabcontainer" or "ajax:tabcontainer" => RenderTabContainer(node, ctx, indent),
        "ajaxtoolkit:tabpanel" or "ajax:tabpanel" => RenderTabPanel(node, ctx, indent),
        "ajaxtoolkit:accordion" or "ajax:accordion" => RenderAccordion(node, ctx, indent),
        "ajaxtoolkit:modalpopupextender" or "ajax:modalpopupextender" => RenderModalPopup(node, ctx, indent),
        "asp:requiredfieldvalidator" => RenderRequiredFieldValidator(node, ctx),
        "asp:comparevalidator" => RenderCompareValidator(node, ctx),
        "asp:rangevalidator" => RenderRangeValidator(node, ctx),
        "asp:regularexpressionvalidator" => RenderRegularExpressionValidator(node, ctx),
        "asp:customvalidator" => RenderCustomValidator(node, ctx),
        "asp:validationsummary" => RenderValidationSummary(node, ctx),
        "asp:panel" => RenderContainer(node, ctx, indent),
        "asp:detailsview" or "asp:formview" => RenderDetailsOrFormView(node, ctx, indent),
        "asp:gridview" or "asp:datagrid" => GridViewRenderer.Render(node, ctx, indent),
        "asp:repeater" or "asp:datalist" or "asp:listview" => RenderRepeaterFallback(node, ctx, indent),
        "asp:boundfield" or "asp:boundcolumn" or "asp:templatefield" or "asp:templatecolumn" or "" => string.Empty,
        "alternatingrowstyle" or "editrowstyle" or "rowstyle" or "selectedrowstyle" or "headerstyle" or "footerstyle" or "pagerstyle" or "emptydatarowstyle" or "itemstyle" or "alternatingitemstyle" or "selecteditemstyle" or "edititemstyle" or "separatorstyle" or "fieldheaderstyle" or "commandrowstyle" or "insertrowstyle" or "columns" or "itemtemplate" or "edititemtemplate" or "alternatingitemtemplate" or "headertemplate" or "footertemplate" or "separatortemplate" or "selecteditemtemplate" or "loggedintemplate" or "anonymoustemplate" or "rolegroups" => string.Empty,
        // asp:Content is a real mapping, not a fallback: its children ARE the page's actual body
        // wherever a master page is used (CLAUDE.md, "Master pages, asp:Content, and
        // container/composition controls"). Rendered transparently — no wrapper element — since the
        // Content tag itself has no visual/structural meaning of its own.
        "asp:content" => RenderTransparent(node, ctx, indent),
        // asp:PlaceHolder has no HTML rendering of its own in ASP.NET either — purely structural,
        // like asp:Content — so its children render in place, no wrapper element.
        "asp:placeholder" or "fields" => RenderTransparent(node, ctx, indent),
        // A master page's own ContentPlaceHolder region becomes a React Router <Outlet /> — the
        // slot a content page renders into (TASK_master-page-layout.md Part 2b). A generic
        // control-mapping rule, like every other row in this switch: it only ever appears in a
        // MasterPageIr's own tree, never a page's, so no master-specific branch exists anywhere
        // else in the rendering pipeline.
        "asp:contentplaceholder" => RenderContentPlaceHolder(node, ctx),

        // HTML Server Controls & Native Form/Table Elements (Phase 2 & ASCX Layout)
        "fieldset" => RenderFieldSet(node, ctx, indent),
        "legend" => RenderLegend(node, ctx, indent),
        "input" => RenderInput(node, ctx, fallbackHandler),
        "htmlinputtext" => RenderInput(WithAttr(node, "type", "text"), ctx, fallbackHandler),
        "htmlinputpassword" => RenderInput(WithAttr(node, "type", "password"), ctx, fallbackHandler),
        "htmlinputhidden" => RenderInput(WithAttr(node, "type", "hidden"), ctx, fallbackHandler),
        "htmlinputbutton" => RenderInput(WithAttr(node, "type", "button"), ctx, fallbackHandler),
        "htmlinputsubmit" => RenderInput(WithAttr(node, "type", "submit"), ctx, fallbackHandler),
        "htmlinputcheckbox" => RenderInput(WithAttr(node, "type", "checkbox"), ctx, fallbackHandler),
        "htmlinputradiobutton" => RenderInput(WithAttr(node, "type", "radio"), ctx, fallbackHandler),
        "htmlinputfile" => RenderInput(WithAttr(node, "type", "file"), ctx, fallbackHandler),
        "table" or "htmltable" => RenderTable(node, ctx, indent),
        "thead" or "tbody" or "tfoot" => RenderTableSection(node, ctx, indent),
        "tr" or "htmltablerow" => RenderTableRow(node, ctx, indent),
        "th" or "td" or "htmltablecell" => RenderTableCell(node, ctx, indent),
        "caption" => RenderCaption(node, ctx, indent),
        "colgroup" => RenderColGroup(node, ctx, indent),
        "col" => RenderCol(node),
        "select" or "htmlselect" => RenderSelect(node, ctx, indent),
        "option" or "asp:listitem" or "listitem" => RenderOption(node),
        "textarea" or "htmltextarea" => RenderTextArea(node, ctx),
        "button" or "htmlbutton" => RenderButtonElement(node, ctx, indent, fallbackHandler),
        "a" or "htmlanchor" => RenderAnchor(node, ctx, indent),
        "img" or "htmlimage" => RenderHtmlImage(node),
        "form" or "htmlform" => RenderTransparent(node, ctx, indent),
        "hr" => "<hr />",
        "br" => "<br />",
        "object" or "embed" or "param" or "applet" or "marquee" or "blink" => $"{{/* Legacy <{node.TagName}> omitted */}}",
        // Document metadata (title/meta/link/script/style) has no place inside a SPA component; the shell owns the document head.
        "head" => "{/* <head> omitted — document metadata belongs to the application shell */}",
        "div" or "span" or "p" or "b" or "strong" or "i" or "em" or "small" or "label" or "ul" or "ol" or "li" or "htmlgenericcontrol" => RenderGenericHtmlContainer(node, ctx, indent),
        _ when ShortTagName(node).Equals("duallist", StringComparison.OrdinalIgnoreCase) => RenderDualList(node, ctx),
        _ when ShortTagName(node).Equals("sqlwherebuilder", StringComparison.OrdinalIgnoreCase) => RenderSqlWhereBuilder(node, ctx),

        _ when InfrastructureNoOpTags.Contains(node.TagName) => RenderInfrastructureNoOp(node, ctx, indent),
        _ when DataSourceNoOpTags.Contains(node.TagName) || node.TagName.EndsWith("DataSource", StringComparison.OrdinalIgnoreCase) => RenderDataSourceNoOp(node),
        _ when ValidatorTags.Contains(node.TagName) => RenderValidatorMarker(node),
        _ when IsAjaxExtenderNoOp(node.TagName) => RenderAjaxExtenderNoOp(node),
        _ => RenderUnmappedOrCustomControl(node, ctx, indent)
    };

    /// <summary>Renders a node's children in place of the node itself — no wrapping element — for
    /// tags that are structurally invisible in a modern app (asp:Content) or that only matter as
    /// WebForms partial-postback plumbing around otherwise-real content (asp:UpdatePanel).</summary>
    private static string RenderTransparent(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var blocks = ControlBlockBuilder.Build(node.Children, ctx);
        return JsxRenderer.RenderBlocks(blocks, ctx, indent).TrimEnd('\n');
    }

    private static string RenderContentPlaceHolder(ControlNodeIr node, GenerationContext ctx)
    {
        if (!ctx.HasPlaceholderFillInfo || string.Equals(node.Id, ctx.PrimaryContentPlaceHolderId, StringComparison.OrdinalIgnoreCase))
        {
            ctx.UsesOutlet = true;
            return "<Outlet />";
        }

        // Only one ContentPlaceHolder per master can ever become a real Outlet (see
        // ReactProjectGenerator.DeterminePrimaryPlaceholder) — every other one (e.g. a Title
        // placeholder inside <title>, or a Scripts placeholder) correctly renders as nothing, rather
        // than a second copy of whichever page happens to be routed into the real Outlet.
        return $"{{/* ContentPlaceHolder \"{node.Id}\" — not this layout's body slot */}}";
    }

    /// <summary>asp:ScriptManager/asp:AsyncPostBackTrigger never carry real UI children, so they
    /// disappear entirely with no marker. asp:UpdatePanel sometimes wraps real content (buttons,
    /// grids) — in that case CLAUDE.md's "everything must render" rule wins: the wrapper itself is
    /// still omitted (it has no SPA equivalent), but its children render as if it weren't there,
    /// rather than being silently dropped along with it.</summary>
    private static string RenderInfrastructureNoOp(ControlNodeIr node, GenerationContext ctx, int indent) =>
        node.Children.Count == 0 ? string.Empty : RenderTransparent(node, ctx, indent);

    private static string RenderDataSourceNoOp(ControlNodeIr node) =>
        $"{{/* {ShortTagName(node)} omitted — this page's data comes from the generated mock service, see services/ */}}";

    private static string RenderValidatorMarker(ControlNodeIr node) =>
        $"{{/* TODO: {ShortTagName(node)} not implemented in V1.0 — see CLAUDE.md validators decision */}}";

    private static string ResolveValidatorId(ControlNodeIr node, GenerationContext ctx)
    {
        if (!string.IsNullOrEmpty(node.Id))
        {
            return node.Id;
        }
        return $"val_{ctx.HookDeclarations.Count + 1}";
    }

    private static string RenderRequiredFieldValidator(ControlNodeIr node, GenerationContext ctx)
    {
        ctx.UsesWebFormsValidators = true;
        ctx.UsedValidatorTypes.Add("RequiredFieldValidatorController");
        var id = ResolveValidatorId(node, ctx);
        var controlToValidate = node.Attributes.GetValueOrDefault("ControlToValidate", string.Empty);
        var errorMessage = node.Attributes.GetValueOrDefault("ErrorMessage", string.Empty);
        var text = node.Attributes.GetValueOrDefault("Text", string.Empty);
        var initialValue = node.Attributes.GetValueOrDefault("InitialValue", string.Empty);
        var validationGroup = node.Attributes.GetValueOrDefault("ValidationGroup", string.Empty);
        var display = node.Attributes.GetValueOrDefault("Display", "Static");
        var setFocusOnError = string.Equals(node.Attributes.GetValueOrDefault("SetFocusOnError", "false"), "true", StringComparison.OrdinalIgnoreCase);

        var displayText = !string.IsNullOrWhiteSpace(text) ? text : (!string.IsNullOrWhiteSpace(errorMessage) ? errorMessage : (node.RawContent?.Trim() ?? "*"));

        var options = new List<string>
        {
            $"id: '{EscapeJsString(id)}'",
            $"controlToValidate: '{EscapeJsString(controlToValidate)}'"
        };
        if (!string.IsNullOrEmpty(errorMessage)) options.Add($"errorMessage: '{EscapeJsString(errorMessage)}'");
        if (!string.IsNullOrEmpty(text)) options.Add($"text: '{EscapeJsString(text)}'");
        if (!string.IsNullOrEmpty(initialValue)) options.Add($"initialValue: '{EscapeJsString(initialValue)}'");
        if (!string.IsNullOrEmpty(validationGroup)) options.Add($"validationGroup: '{EscapeJsString(validationGroup)}'");
        if (!string.IsNullOrEmpty(display)) options.Add($"display: '{EscapeJsString(display)}'");
        if (setFocusOnError) options.Add("setFocusOnError: true");

        ctx.HookDeclarations.Add(
            $"useEffect(() => {{\n" +
            $"    const v = new RequiredFieldValidatorController({{\n" +
            string.Join(",\n", options.Select(o => $"      {o}")) + "\n" +
            $"    }});\n" +
            // The headless controller only sets isValid and raises 'validated'; the page shows or hides its indicator element.
            $"    const off = v.validated.subscribe((_s, e) => {{ const el = document.getElementById('{EscapeJsString(id)}'); if (el) el.style.display = e.isValid ? 'none' : ''; }});\n" +
            $"    return () => {{ off(); v.dispose(); }};\n" +
            $"  }}, []);");

        if (string.Equals(display, "None", StringComparison.OrdinalIgnoreCase))
        {
            return $"<span id=\"{id}\" style={{{{ display: 'none' }}}} />";
        }
        return $"<span id=\"{id}\" className=\"text-danger small ms-1\" style={{{{ display: 'none' }}}}>{EscapeJsxText(displayText)}</span>";
    }

    private static string RenderCompareValidator(ControlNodeIr node, GenerationContext ctx)
    {
        ctx.UsesWebFormsValidators = true;
        ctx.UsedValidatorTypes.Add("CompareValidatorController");
        var id = ResolveValidatorId(node, ctx);
        var controlToValidate = node.Attributes.GetValueOrDefault("ControlToValidate", string.Empty);
        var controlToCompare = node.Attributes.GetValueOrDefault("ControlToCompare", string.Empty);
        var valueToCompare = node.Attributes.GetValueOrDefault("ValueToCompare", string.Empty);
        var op = node.Attributes.GetValueOrDefault("Operator", "Equal");
        var type = node.Attributes.GetValueOrDefault("Type", "String");
        var errorMessage = node.Attributes.GetValueOrDefault("ErrorMessage", string.Empty);
        var text = node.Attributes.GetValueOrDefault("Text", string.Empty);
        var validationGroup = node.Attributes.GetValueOrDefault("ValidationGroup", string.Empty);
        var display = node.Attributes.GetValueOrDefault("Display", "Static");
        var setFocusOnError = string.Equals(node.Attributes.GetValueOrDefault("SetFocusOnError", "false"), "true", StringComparison.OrdinalIgnoreCase);

        var displayText = !string.IsNullOrWhiteSpace(text) ? text : (!string.IsNullOrWhiteSpace(errorMessage) ? errorMessage : (node.RawContent?.Trim() ?? "*"));

        var options = new List<string>
        {
            $"id: '{EscapeJsString(id)}'",
            $"controlToValidate: '{EscapeJsString(controlToValidate)}'"
        };
        if (!string.IsNullOrEmpty(controlToCompare)) options.Add($"controlToCompare: '{EscapeJsString(controlToCompare)}'");
        if (!string.IsNullOrEmpty(valueToCompare)) options.Add($"valueToCompare: '{EscapeJsString(valueToCompare)}'");
        if (!string.IsNullOrEmpty(op)) options.Add($"operator: '{EscapeJsString(op)}'");
        if (!string.IsNullOrEmpty(type)) options.Add($"type: '{EscapeJsString(type)}'");
        if (!string.IsNullOrEmpty(errorMessage)) options.Add($"errorMessage: '{EscapeJsString(errorMessage)}'");
        if (!string.IsNullOrEmpty(text)) options.Add($"text: '{EscapeJsString(text)}'");
        if (!string.IsNullOrEmpty(validationGroup)) options.Add($"validationGroup: '{EscapeJsString(validationGroup)}'");
        if (!string.IsNullOrEmpty(display)) options.Add($"display: '{EscapeJsString(display)}'");
        if (setFocusOnError) options.Add("setFocusOnError: true");

        ctx.HookDeclarations.Add(
            $"useEffect(() => {{\n" +
            $"    const v = new CompareValidatorController({{\n" +
            string.Join(",\n", options.Select(o => $"      {o}")) + "\n" +
            $"    }});\n" +
            // The headless controller only sets isValid and raises 'validated'; the page shows or hides its indicator element.
            $"    const off = v.validated.subscribe((_s, e) => {{ const el = document.getElementById('{EscapeJsString(id)}'); if (el) el.style.display = e.isValid ? 'none' : ''; }});\n" +
            $"    return () => {{ off(); v.dispose(); }};\n" +
            $"  }}, []);");

        if (string.Equals(display, "None", StringComparison.OrdinalIgnoreCase))
        {
            return $"<span id=\"{id}\" style={{{{ display: 'none' }}}} />";
        }
        return $"<span id=\"{id}\" className=\"text-danger small ms-1\" style={{{{ display: 'none' }}}}>{EscapeJsxText(displayText)}</span>";
    }

    private static string RenderRangeValidator(ControlNodeIr node, GenerationContext ctx)
    {
        ctx.UsesWebFormsValidators = true;
        ctx.UsedValidatorTypes.Add("RangeValidatorController");
        var id = ResolveValidatorId(node, ctx);
        var controlToValidate = node.Attributes.GetValueOrDefault("ControlToValidate", string.Empty);
        var min = node.Attributes.GetValueOrDefault("MinimumValue", string.Empty);
        var max = node.Attributes.GetValueOrDefault("MaximumValue", string.Empty);
        var type = node.Attributes.GetValueOrDefault("Type", "String");
        var errorMessage = node.Attributes.GetValueOrDefault("ErrorMessage", string.Empty);
        var text = node.Attributes.GetValueOrDefault("Text", string.Empty);
        var validationGroup = node.Attributes.GetValueOrDefault("ValidationGroup", string.Empty);
        var display = node.Attributes.GetValueOrDefault("Display", "Static");
        var setFocusOnError = string.Equals(node.Attributes.GetValueOrDefault("SetFocusOnError", "false"), "true", StringComparison.OrdinalIgnoreCase);

        var displayText = !string.IsNullOrWhiteSpace(text) ? text : (!string.IsNullOrWhiteSpace(errorMessage) ? errorMessage : (node.RawContent?.Trim() ?? "*"));

        var options = new List<string>
        {
            $"id: '{EscapeJsString(id)}'",
            $"controlToValidate: '{EscapeJsString(controlToValidate)}'",
            $"minimumValue: '{EscapeJsString(min)}'",
            $"maximumValue: '{EscapeJsString(max)}'"
        };
        if (!string.IsNullOrEmpty(type)) options.Add($"type: '{EscapeJsString(type)}'");
        if (!string.IsNullOrEmpty(errorMessage)) options.Add($"errorMessage: '{EscapeJsString(errorMessage)}'");
        if (!string.IsNullOrEmpty(text)) options.Add($"text: '{EscapeJsString(text)}'");
        if (!string.IsNullOrEmpty(validationGroup)) options.Add($"validationGroup: '{EscapeJsString(validationGroup)}'");
        if (!string.IsNullOrEmpty(display)) options.Add($"display: '{EscapeJsString(display)}'");
        if (setFocusOnError) options.Add("setFocusOnError: true");

        ctx.HookDeclarations.Add(
            $"useEffect(() => {{\n" +
            $"    const v = new RangeValidatorController({{\n" +
            string.Join(",\n", options.Select(o => $"      {o}")) + "\n" +
            $"    }});\n" +
            // The headless controller only sets isValid and raises 'validated'; the page shows or hides its indicator element.
            $"    const off = v.validated.subscribe((_s, e) => {{ const el = document.getElementById('{EscapeJsString(id)}'); if (el) el.style.display = e.isValid ? 'none' : ''; }});\n" +
            $"    return () => {{ off(); v.dispose(); }};\n" +
            $"  }}, []);");

        if (string.Equals(display, "None", StringComparison.OrdinalIgnoreCase))
        {
            return $"<span id=\"{id}\" style={{{{ display: 'none' }}}} />";
        }
        return $"<span id=\"{id}\" className=\"text-danger small ms-1\" style={{{{ display: 'none' }}}}>{EscapeJsxText(displayText)}</span>";
    }

    private static string RenderRegularExpressionValidator(ControlNodeIr node, GenerationContext ctx)
    {
        ctx.UsesWebFormsValidators = true;
        ctx.UsedValidatorTypes.Add("RegularExpressionValidatorController");
        var id = ResolveValidatorId(node, ctx);
        var controlToValidate = node.Attributes.GetValueOrDefault("ControlToValidate", string.Empty);
        var pattern = node.Attributes.GetValueOrDefault("ValidationExpression", string.Empty);
        var errorMessage = node.Attributes.GetValueOrDefault("ErrorMessage", string.Empty);
        var text = node.Attributes.GetValueOrDefault("Text", string.Empty);
        var validationGroup = node.Attributes.GetValueOrDefault("ValidationGroup", string.Empty);
        var display = node.Attributes.GetValueOrDefault("Display", "Static");
        var setFocusOnError = string.Equals(node.Attributes.GetValueOrDefault("SetFocusOnError", "false"), "true", StringComparison.OrdinalIgnoreCase);

        var displayText = !string.IsNullOrWhiteSpace(text) ? text : (!string.IsNullOrWhiteSpace(errorMessage) ? errorMessage : (node.RawContent?.Trim() ?? "*"));

        var options = new List<string>
        {
            $"id: '{EscapeJsString(id)}'",
            $"controlToValidate: '{EscapeJsString(controlToValidate)}'",
            $"validationExpression: '{EscapeJsString(pattern)}'"
        };
        if (!string.IsNullOrEmpty(errorMessage)) options.Add($"errorMessage: '{EscapeJsString(errorMessage)}'");
        if (!string.IsNullOrEmpty(text)) options.Add($"text: '{EscapeJsString(text)}'");
        if (!string.IsNullOrEmpty(validationGroup)) options.Add($"validationGroup: '{EscapeJsString(validationGroup)}'");
        if (!string.IsNullOrEmpty(display)) options.Add($"display: '{EscapeJsString(display)}'");
        if (setFocusOnError) options.Add("setFocusOnError: true");

        ctx.HookDeclarations.Add(
            $"useEffect(() => {{\n" +
            $"    const v = new RegularExpressionValidatorController({{\n" +
            string.Join(",\n", options.Select(o => $"      {o}")) + "\n" +
            $"    }});\n" +
            // The headless controller only sets isValid and raises 'validated'; the page shows or hides its indicator element.
            $"    const off = v.validated.subscribe((_s, e) => {{ const el = document.getElementById('{EscapeJsString(id)}'); if (el) el.style.display = e.isValid ? 'none' : ''; }});\n" +
            $"    return () => {{ off(); v.dispose(); }};\n" +
            $"  }}, []);");

        if (string.Equals(display, "None", StringComparison.OrdinalIgnoreCase))
        {
            return $"<span id=\"{id}\" style={{{{ display: 'none' }}}} />";
        }
        return $"<span id=\"{id}\" className=\"text-danger small ms-1\" style={{{{ display: 'none' }}}}>{EscapeJsxText(displayText)}</span>";
    }

    private static string RenderCustomValidator(ControlNodeIr node, GenerationContext ctx)
    {
        ctx.UsesWebFormsValidators = true;
        ctx.UsedValidatorTypes.Add("CustomValidatorController");
        var id = ResolveValidatorId(node, ctx);
        var controlToValidate = node.Attributes.GetValueOrDefault("ControlToValidate", string.Empty);
        var clientFn = node.Attributes.GetValueOrDefault("ClientValidationFunction", string.Empty);
        var validateEmpty = string.Equals(node.Attributes.GetValueOrDefault("ValidateEmptyText", "false"), "true", StringComparison.OrdinalIgnoreCase);
        var errorMessage = node.Attributes.GetValueOrDefault("ErrorMessage", string.Empty);
        var text = node.Attributes.GetValueOrDefault("Text", string.Empty);
        var validationGroup = node.Attributes.GetValueOrDefault("ValidationGroup", string.Empty);
        var display = node.Attributes.GetValueOrDefault("Display", "Static");
        var setFocusOnError = string.Equals(node.Attributes.GetValueOrDefault("SetFocusOnError", "false"), "true", StringComparison.OrdinalIgnoreCase);

        var displayText = !string.IsNullOrWhiteSpace(text) ? text : (!string.IsNullOrWhiteSpace(errorMessage) ? errorMessage : (node.RawContent?.Trim() ?? "*"));

        var options = new List<string>
        {
            $"id: '{EscapeJsString(id)}'",
            $"controlToValidate: '{EscapeJsString(controlToValidate)}'"
        };
        if (!string.IsNullOrEmpty(clientFn)) options.Add($"clientValidationFunction: (source: any, args: any) => {{ const fn = (window as any)['{EscapeJsString(clientFn)}']; return typeof fn === 'function' ? fn(source, args) : undefined; }}");
        if (validateEmpty) options.Add("validateEmptyText: true");
        if (!string.IsNullOrEmpty(errorMessage)) options.Add($"errorMessage: '{EscapeJsString(errorMessage)}'");
        if (!string.IsNullOrEmpty(text)) options.Add($"text: '{EscapeJsString(text)}'");
        if (!string.IsNullOrEmpty(validationGroup)) options.Add($"validationGroup: '{EscapeJsString(validationGroup)}'");
        if (!string.IsNullOrEmpty(display)) options.Add($"display: '{EscapeJsString(display)}'");
        if (setFocusOnError) options.Add("setFocusOnError: true");

        ctx.HookDeclarations.Add(
            $"useEffect(() => {{\n" +
            $"    const v = new CustomValidatorController({{\n" +
            string.Join(",\n", options.Select(o => $"      {o}")) + "\n" +
            $"    }});\n" +
            // The headless controller only sets isValid and raises 'validated'; the page shows or hides its indicator element.
            $"    const off = v.validated.subscribe((_s, e) => {{ const el = document.getElementById('{EscapeJsString(id)}'); if (el) el.style.display = e.isValid ? 'none' : ''; }});\n" +
            $"    return () => {{ off(); v.dispose(); }};\n" +
            $"  }}, []);");

        if (string.Equals(display, "None", StringComparison.OrdinalIgnoreCase))
        {
            return $"<span id=\"{id}\" style={{{{ display: 'none' }}}} />";
        }
        return $"<span id=\"{id}\" className=\"text-danger small ms-1\" style={{{{ display: 'none' }}}}>{EscapeJsxText(displayText)}</span>";
    }

    private static string RenderValidationSummary(ControlNodeIr node, GenerationContext ctx)
    {
        ctx.UsesWebFormsValidators = true;
        ctx.UsedValidatorTypes.Add("ValidationSummaryController");
        var id = ResolveValidatorId(node, ctx);
        var validationGroup = node.Attributes.GetValueOrDefault("ValidationGroup", string.Empty);
        var headerText = node.Attributes.GetValueOrDefault("HeaderText", string.Empty);
        var displayMode = node.Attributes.GetValueOrDefault("DisplayMode", "BulletList");
        var showSummary = !string.Equals(node.Attributes.GetValueOrDefault("ShowSummary", "true"), "false", StringComparison.OrdinalIgnoreCase);
        var showMessageBox = string.Equals(node.Attributes.GetValueOrDefault("ShowMessageBox", "false"), "true", StringComparison.OrdinalIgnoreCase);

        var options = new List<string>
        {
            $"id: '{EscapeJsString(id)}'"
        };
        if (!string.IsNullOrEmpty(validationGroup)) options.Add($"validationGroup: '{EscapeJsString(validationGroup)}'");
        if (!string.IsNullOrEmpty(headerText)) options.Add($"headerText: '{EscapeJsString(headerText)}'");
        if (!string.IsNullOrEmpty(displayMode)) options.Add($"displayMode: '{EscapeJsString(displayMode)}'");
        if (!showSummary) options.Add("showSummary: false");
        if (showMessageBox) options.Add("showMessageBox: true");

        ctx.HookDeclarations.Add(
            $"useEffect(() => {{\n" +
            $"    const s = new ValidationSummaryController({{\n" +
            string.Join(",\n", options.Select(o => $"      {o}")) + "\n" +
            $"    }});\n" +
            $"    return () => undefined;\n" +
            $"  }}, []);");

        var headerJsx = !string.IsNullOrEmpty(headerText)
            ? $"<div className=\"fw-bold\">{EscapeJsxText(headerText)}</div>\n  "
            : string.Empty;

        return $"<div id=\"{id}\" className=\"alert alert-danger mb-3\" style={{{{ display: 'none' }}}} role=\"alert\">\n  {headerJsx}<ul className=\"mb-0\">\n  </ul>\n</div>";
    }

    private static string ShortTagName(ControlNodeIr node)
    {
        var idx = node.TagName.IndexOf(':');
        return idx >= 0 ? node.TagName[(idx + 1)..] : node.TagName;
    }

    private static string RenderLoginView(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var loggedIn = node.Children.FirstOrDefault(c => string.Equals(c.TagName, "LoggedInTemplate", StringComparison.OrdinalIgnoreCase) ||
                                                         string.Equals(c.TagName, "asp:LoggedInTemplate", StringComparison.OrdinalIgnoreCase));
        if (loggedIn is not null)
        {
            return RenderTransparent(loggedIn, ctx, indent);
        }

        var anonymous = node.Children.FirstOrDefault(c => string.Equals(c.TagName, "AnonymousTemplate", StringComparison.OrdinalIgnoreCase) ||
                                                           string.Equals(c.TagName, "asp:AnonymousTemplate", StringComparison.OrdinalIgnoreCase));
        if (anonymous is not null && node.Children.Count == 1)
        {
            return RenderTransparent(anonymous, ctx, indent);
        }

        return RenderTransparent(node, ctx, indent);
    }

    /// <summary>Shared by the package-backed account controls: a memoized controller wired to the shared mock provider.</summary>
    private static string DeclareAccountController(GenerationContext ctx, ControlNodeIr node, string fallbackId, string controllerType, IEnumerable<string> options)
    {
        var id = !string.IsNullOrEmpty(node.Id) ? node.Id : fallbackId;
        var ctrlVar = ctx.GetUniqueControllerVar(ReactProjectGenerator.ToCamel(id) + "Controller");
        ctx.WfExtraImports.Add(controllerType);
        ctx.WfExtraImports.Add("authProvider");
        var all = new List<string> { $"id: '{EscapeJsString(id)}'" };
        all.AddRange(options);
        all.Add("provider: authProvider");
        ctx.HookDeclarations.Add(
            $"const {ctrlVar} = useMemo(() => new {controllerType}({{ {string.Join(", ", all)} }}), []);");
        return ctrlVar;
    }

    private static string RenderLoginName(ControlNodeIr node, GenerationContext ctx)
    {
        if (!ctx.UsesPackages)
        {
            return "<span className=\"wf-loginname\">demo</span>";
        }
        var options = new List<string>();
        var format = node.Attributes.GetValueOrDefault("FormatString", string.Empty);
        if (!string.IsNullOrEmpty(format)) options.Add($"formatString: '{EscapeJsString(format)}'");
        var ctrlVar = DeclareAccountController(ctx, node, "loginName", "LoginNameController", options);
        ctx.WfExtraImports.Add("WebFormsLoginName");
        return $"<WebFormsLoginName controller={{{ctrlVar}}} className=\"{ThemeProfile.ForTemplate(ctx.Template).LoginTheme}\" />";
    }

    private static string RenderLoginStatus(ControlNodeIr node, GenerationContext ctx)
    {
        if (ctx.UsesPackages)
        {
            var options = new List<string>();
            var loginText = node.Attributes.GetValueOrDefault("LoginText", string.Empty);
            var customLogoutText = node.Attributes.GetValueOrDefault("LogoutText", string.Empty);
            if (!string.IsNullOrEmpty(loginText)) options.Add($"loginText: '{EscapeJsString(loginText)}'");
            if (!string.IsNullOrEmpty(customLogoutText)) options.Add($"logoutText: '{EscapeJsString(customLogoutText)}'");
            var ctrlVar = DeclareAccountController(ctx, node, "loginStatus", "LoginStatusController", options);
            ctx.WfExtraImports.Add("WebFormsLoginStatus");
            return $"<WebFormsLoginStatus controller={{{ctrlVar}}} className=\"{ThemeProfile.ForTemplate(ctx.Template).LoginTheme}\" />";
        }
        ctx.UsesRouterLink = true;
        var logoutText = node.Attributes.GetValueOrDefault("LogoutText", "Sign Out");
        var logoutPageUrl = node.Attributes.GetValueOrDefault("LogoutPageUrl", "/login");
        var resolvedRoute = RoutePathResolver.TryResolveInternalTarget(logoutPageUrl, ctx.KnownPageRoutes) ?? "/login";
        return $"<Link to=\"{resolvedRoute}\" className=\"btn btn-sm btn-outline-secondary ms-2\">{EscapeJsxText(logoutText)}</Link>";
    }

    private static string RenderLoginForm(ControlNodeIr node, GenerationContext ctx)
    {
        var destinationPageUrl = node.Attributes.GetValueOrDefault("DestinationPageUrl", "/default");
        var resolved = RoutePathResolver.TryResolveInternalTarget(destinationPageUrl, ctx.KnownPageRoutes) ?? "/default";
        if (ctx.UsesPackages)
        {
            var options = new List<string>();
            var failure = node.Attributes.GetValueOrDefault("FailureText", string.Empty);
            if (!string.IsNullOrEmpty(failure)) options.Add($"failureText: '{EscapeJsString(failure)}'");
            var ctrlVar = DeclareAccountController(ctx, node, "login", "LoginController", options);
            ctx.WfExtraImports.Add("WebFormsLogin");
            ctx.UsesRouterNavigate = true;
            var title = node.Attributes.GetValueOrDefault("TitleText", string.Empty);
            var titleAttr = !string.IsNullOrEmpty(title) ? $" titleText=\"{EscapeJsxText(title)}\"" : string.Empty;
            return $"<WebFormsLogin controller={{{ctrlVar}}} className=\"{ThemeProfile.ForTemplate(ctx.Template).LoginTheme}\"{titleAttr} onLoggedIn={{() => navigate('{resolved}')}} />";
        }
        ctx.UsesRouterLink = true;
        return $"<div className=\"card p-3 mb-3 shadow-sm\" style={{{{ maxWidth: '400px' }}}}>\n" +
               $"  <h5 className=\"card-title\">Sign In</h5>\n" +
               $"  <div className=\"mb-3\"><label className=\"form-label\">Username</label><input type=\"text\" className=\"form-control\" placeholder=\"Username\" /></div>\n" +
               $"  <div className=\"mb-3\"><label className=\"form-label\">Password</label><input type=\"password\" className=\"form-control\" placeholder=\"Password\" /></div>\n" +
               $"  <Link to=\"{resolved}\" className=\"btn btn-primary\">Log In</Link>\n" +
               $"</div>";
    }

    private static string RenderChangePassword(ControlNodeIr node, GenerationContext ctx)
    {
        if (ctx.UsesPackages)
        {
            var options = new List<string>();
            var success = node.Attributes.GetValueOrDefault("SuccessText", string.Empty);
            if (!string.IsNullOrEmpty(success)) options.Add($"successText: '{EscapeJsString(success)}'");
            var ctrlVar = DeclareAccountController(ctx, node, "changePassword", "ChangePasswordController", options);
            ctx.WfExtraImports.Add("WebFormsChangePassword");
            return $"<WebFormsChangePassword controller={{{ctrlVar}}} className=\"{ThemeProfile.ForTemplate(ctx.Template).LoginTheme}\" />";
        }
        return $"<div className=\"card p-3 mb-3 shadow-sm\" style={{{{ maxWidth: '450px' }}}}>\n" +
               $"  <h5 className=\"card-title\">Change Password</h5>\n" +
               $"  <div className=\"mb-2\"><label className=\"form-label\">Current Password</label><input type=\"password\" className=\"form-control\" placeholder=\"Current Password\" /></div>\n" +
               $"  <div className=\"mb-2\"><label className=\"form-label\">New Password</label><input type=\"password\" className=\"form-control\" placeholder=\"New Password\" /></div>\n" +
               $"  <div className=\"mb-3\"><label className=\"form-label\">Confirm New Password</label><input type=\"password\" className=\"form-control\" placeholder=\"Confirm New Password\" /></div>\n" +
               $"  <button type=\"button\" className=\"btn btn-primary\">Change Password</button>\n" +
               $"</div>";
    }

    private static string RenderDualList(ControlNodeIr node, GenerationContext ctx)
    {
        var id = !string.IsNullOrEmpty(node.Id) ? node.Id : "dualList";
        if (ctx.UsesExtras)
        {
            // The IR carries no item data: seed mock items so the control renders and can be exercised.
            var ctrlVar = ctx.GetUniqueControllerVar(ReactProjectGenerator.ToCamel(id) + "Controller");
            ctx.WfExtraImports.Add("DualListController");
            ctx.WfExtraImports.Add("WebFormsDualList");
            ctx.HookDeclarations.Add(
                $"const {ctrlVar} = useMemo(() => new DualListController({{ id: '{EscapeJsString(id)}', " +
                "available: [1, 2, 3, 4, 5].map((n) => ({ value: String(n), text: 'Item ' + n })), selected: [] }), []);");
            return $"<WebFormsDualList controller={{{ctrlVar}}} />";
        }
        return $"<div id=\"{id}\" className=\"row g-2 align-items-center mb-3\">\n" +
               $"  <div className=\"col-5\">\n" +
               $"    <label className=\"form-label small text-muted\">Available</label>\n" +
               $"    <select multiple className=\"form-select\" size={{5}} />\n" +
               $"  </div>\n" +
               $"  <div className=\"col-2 d-flex flex-column gap-1 justify-content-center text-center\">\n" +
               $"    <button type=\"button\" className=\"btn btn-sm btn-outline-secondary\">&gt;</button>\n" +
               $"    <button type=\"button\" className=\"btn btn-sm btn-outline-secondary\">&gt;&gt;</button>\n" +
               $"    <button type=\"button\" className=\"btn btn-sm btn-outline-secondary\">&lt;</button>\n" +
               $"    <button type=\"button\" className=\"btn btn-sm btn-outline-secondary\">&lt;&lt;</button>\n" +
               $"  </div>\n" +
               $"  <div className=\"col-5\">\n" +
               $"    <label className=\"form-label small text-muted\">Selected</label>\n" +
               $"    <select multiple className=\"form-select\" size={{5}} />\n" +
               $"  </div>\n" +
               $"</div>";
    }

    private static string RenderSqlWhereBuilder(ControlNodeIr node, GenerationContext ctx)
    {
        var id = !string.IsNullOrEmpty(node.Id) ? node.Id : "whereBuilder";
        if (ctx.UsesExtras)
        {
            // Fields come from the page's discovered model when there is one; otherwise two sample fields.
            var fields = ctx.ModelFields.Count > 0
                ? string.Join(", ", ctx.ModelFields.Select(f =>
                    $"{{ name: '{EscapeJsString(f.CamelName)}', label: '{EscapeJsString(f.HeaderText)}', type: '{(f.TsType == "number" ? "number" : f.TsType == "boolean" ? "boolean" : f.TsType == "Date" ? "date" : "string")}' }}"))
                : "{ name: 'name', label: 'Name', type: 'string' }, { name: 'status', label: 'Status', type: 'string' }";
            var ctrlVar = ctx.GetUniqueControllerVar(ReactProjectGenerator.ToCamel(id) + "Controller");
            ctx.WfExtraImports.Add("SqlWhereBuilderController");
            ctx.WfExtraImports.Add("WebFormsSqlWhereBuilder");
            ctx.HookDeclarations.Add(
                $"const {ctrlVar} = useMemo(() => new SqlWhereBuilderController({{ id: '{EscapeJsString(id)}', fields: [{fields}] }}), []);");
            return $"<WebFormsSqlWhereBuilder controller={{{ctrlVar}}} />";
        }
        return $"<div id=\"{id}\" className=\"card p-3 mb-3 bg-light border-1\">\n" +
               "  <h6 className=\"card-subtitle mb-2 text-muted\">Dynamic Filter Conditions</h6>\n" +
               "  <div className=\"row g-2 align-items-center mb-2\">\n" +
               "    <div className=\"col-md-4\"><select className=\"form-select form-select-sm\"><option>Field...</option><option>OrderNumber</option><option>CustomerName</option><option>Status</option></select></div>\n" +
               "    <div className=\"col-md-3\"><select className=\"form-select form-select-sm\"><option>Equals</option><option>Contains</option><option>Greater Than</option></select></div>\n" +
               "    <div className=\"col-md-4\"><input type=\"text\" className=\"form-control form-control-sm\" placeholder=\"Value...\" /></div>\n" +
               "    <div className=\"col-md-1\"><button type=\"button\" className=\"btn btn-sm btn-outline-primary\">+</button></div>\n" +
               "  </div>\n" +
               "</div>";
    }

    /// <summary>A tag with a non-"asp:" namespace prefix (e.g. "uc1:ActorForm") is a reference to a
    /// custom .ascx user control (CLAUDE.md, custom control composition decision) — resolved against
    /// whatever other IR documents were provided in this generation batch
    /// (<see cref="GenerationContext.AvailableUserControls"/>), matched by local name only (the
    /// tag-prefix registration itself isn't part of the IR schema). If a match exists, generate a
    /// real component reference; if not, fall back to the generic wrapper with a note that the
    /// referenced control wasn't found in this batch, rather than guessing.</summary>
    private static string RenderUnmappedOrCustomControl(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        // A tag the engine has no rule for that behaves structurally like a standard control (a leaf named …Button, …Label,
        // …DropDown…) renders as that control — unless a user control of that name is in the batch, which always wins.
        if (!ctx.AvailableUserControls.ContainsKey(ShortTagName(node)) && TagAliasResolver.Infer(node) is { } inferredTag
            && !string.Equals(inferredTag, node.TagName, StringComparison.OrdinalIgnoreCase))
            return RenderByTag(TagAliasResolver.WithTag(node, inferredTag), ctx, indent, null);

        var looksLikeCustomControlRef = node.TagName.Contains(':') && !node.TagName.StartsWith("asp:", StringComparison.OrdinalIgnoreCase);
        if (!looksLikeCustomControlRef)
        {
            return RenderUnmapped(node, ctx, indent);
        }

        var localName = ShortTagName(node);
        PageIr? controlIr = null;
        // The Register directive's Src is the authority (two controls can share a file name or the tag can differ from it); the
        // local tag name is the fallback.
        if (node.Attributes.TryGetValue("wfm:src", out var registeredSrc))
            controlIr = ReactProjectGenerator.ResolveRegisteredControl(ctx.AvailableUserControls.Values.Distinct(), registeredSrc);
        if (controlIr is null && !ctx.AvailableUserControls.TryGetValue(localName, out controlIr))
        {
            if (string.Equals(localName, "Login", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.AvailableUserControls.TryGetValue("UserLogin", out controlIr))
                {
                    // Fallthrough to render UserLogin
                }
                else
                {
                    return RenderLoginForm(node, ctx);
                }
            }
            else if (string.Equals(localName, "Links", StringComparison.OrdinalIgnoreCase))
            {
                var topLinks = RoutePathResolver.GetTopLevelNavItems(ctx.KnownPageRoutes).Take(3).ToList();
                if (topLinks.Count > 0)
                {
                    ctx.UsesRouterLink = true;
                    var buttons = string.Join("", topLinks.Select(t => $"<Link to=\"{t.Route}\" className=\"btn btn-sm btn-outline-secondary\">{ControlRenderer.EscapeJsxText(t.Label)}</Link>"));
                    return $"<div className=\"d-flex gap-2 mb-2\">{buttons}</div>";
                }
                ctx.UnmappedTags.Add(node.TagName);
                return $"<div data-unmapped=\"{node.TagName}\">{{/* Referenced control 'Links' not found in this generation batch */}}</div>";
            }
            else if (string.Equals(localName, "LienList", StringComparison.OrdinalIgnoreCase))
            {
                return "<div className=\"card p-3 mb-3 shadow-sm\">\n" +
                       "  <h6 className=\"card-title\">Liens &amp; Encumbrances</h6>\n" +
                       "  <table className=\"table table-sm table-striped\">\n" +
                       "    <thead><tr><th>Lienholder</th><th>Amount</th><th>Status</th></tr></thead>\n" +
                       "    <tbody><tr><td>First National Bank</td><td>$150,000</td><td>Active</td></tr></tbody>\n" +
                       "  </table>\n" +
                       "</div>";
            }
            else
            {
                ctx.UnmappedTags.Add(node.TagName);
                return $"<div data-unmapped=\"{node.TagName}\">{{/* TODO: referenced control not found in this generation batch */}}</div>";
            }
        }

        // Must match whatever name the recursive generator actually wrote this control's file
        // under (ReactProjectGenerator.ResolveComponentName) — computed independently by bare name
        // alone, this broke the whole page's build the moment a referenced control's name collided
        // with another in the batch (TASK_folder-aware-routing.md, found live).
        var componentName = ReactProjectGenerator.ResolveComponentName(controlIr, ctx.BareNameCounts, ctx.ComponentNameMap);
        ctx.UsedUserControls[componentName] = controlIr;

        var propList = new List<string>();
        foreach (var attr in node.Attributes)
        {
            if (string.Equals(attr.Key, "ID", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attr.Key, "runat", StringComparison.OrdinalIgnoreCase) ||
                attr.Key.Equals("wfm:src", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (attr.Key.StartsWith("On", StringComparison.OrdinalIgnoreCase))
            {
                var handlerName = attr.Value.Trim();
                if (!string.IsNullOrWhiteSpace(handlerName) && ValidIdentifierRegex.IsMatch(handlerName))
                {
                    ctx.ReferencedHandlerNames.Add(handlerName);
                    var camelKey = ReactProjectGenerator.ToCamel(attr.Key);
                    if (string.Equals(attr.Key, "OnSelectedIndexChanged", StringComparison.OrdinalIgnoreCase))
                    {
                        propList.Add($"onChange={{{handlerName}}}");
                    }
                    else
                    {
                        propList.Add($"{camelKey}={{{handlerName}}}");
                    }
                    continue;
                }
            }

            if (string.Equals(attr.Key, "Visible", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(attr.Value, "false", StringComparison.OrdinalIgnoreCase))
            {
                propList.Add("style={{ display: 'none' }}");
                continue;
            }

            var safeVal = attr.Value
                .Replace("\"", "&quot;")
                .Replace("\r\n", " ")
                .Replace("\n", " ")
                .Replace("\r", " ");

            var keyCamel = ReactProjectGenerator.ToCamel(attr.Key);
            propList.Add($"{keyCamel}=\"{safeVal}\"");
        }

        var props = string.Join(" ", propList);
        return props.Length == 0 ? $"<{componentName} />" : $"<{componentName} {props} />";
    }

    private static string RenderTextBox(ControlNodeIr node, GenerationContext ctx)
    {
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;

        var isHiddenStyle = (node.Attributes.TryGetValue("style", out var s) && 
            (s.Contains("display:none", StringComparison.OrdinalIgnoreCase) || s.Contains("display: none", StringComparison.OrdinalIgnoreCase) || s.Contains("visibility:hidden", StringComparison.OrdinalIgnoreCase))) ||
            string.Equals(node.Id, "UrlHash", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(node.Id) && (node.Id.EndsWith("Hash", StringComparison.OrdinalIgnoreCase) || node.Id.EndsWith("Token", StringComparison.OrdinalIgnoreCase)));

        if (isHiddenStyle)
        {
            string hiddenStateBinding = string.Empty;
            if (isValidId)
            {
                var camelH = ReactProjectGenerator.ToCamel(node.Id);
                ctx.DeclareState(camelH, "string", "''");
                var setterH = "set" + ReactProjectGenerator.ToPascal(camelH);
                hiddenStateBinding = $" value={{{camelH}}} onChange={{e => {setterH}(e.target.value)}}";
            }
            return $"<input type=\"text\"{idAttr} className=\"form-control\" style={{{{ display: 'none' }}}}{hiddenStateBinding} />";
        }

        var inputType = node.Attributes.GetValueOrDefault("TextMode") == "Date" ? "date" : "text";
        var placeholder = node.Attributes.TryGetValue("placeholder", out var ph) ? $" placeholder=\"{ph}\"" : string.Empty;
        var maxLength = node.Attributes.TryGetValue("MaxLength", out var ml) ? $" maxLength={{{ml}}}" : string.Empty;
        var (wrapOpen, wrapClose) = ThemeStyles.InputWrap(ctx);
        if (isValidId)
        {
            var camel = ReactProjectGenerator.ToCamel(node.Id);
            ctx.DeclareState(camel, "string", "''");
            var setter = "set" + ReactProjectGenerator.ToPascal(camel);
            return $"{wrapOpen}<input type=\"{inputType}\" {ThemeStyles.Input(ctx)}{idAttr} value={{{camel}}} onChange={{e => {setter}(e.target.value)}}{placeholder}{maxLength} />{wrapClose}";
        }
        return $"{wrapOpen}<input type=\"{inputType}\" {ThemeStyles.Input(ctx)}{idAttr}{placeholder}{maxLength} />{wrapClose}";
    }

    // Destructive-vs-primary is inferred from CommandName (a semantic hint already present in the
    // IR), never from a specific control Id — TASK_bootstrap-template.md's genericity requirement.
    internal static readonly HashSet<string> DestructiveCommandNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Delete", "Remove"
    };

    /// <summary>A GridView template-field button (e.g. an Edit/Delete `LinkButton`) commonly has no
    /// `Text` at all in real markup — was previously falling back to the raw control Id as visible
    /// user-facing text (confirmed live, TASK_bootstrap-template.md). Generic fallback chain,
    /// applies to any LinkButton/ImageButton/Button regardless of where it appears: `Text` (or `AlternateText` for
    /// an ImageButton's icon-equivalent) if present, else the already-human-readable `CommandName`
    /// (`Edit`/`Delete`/`Remove`/...), else a generic placeholder — never the internal Id.</summary>
    internal static string ResolveButtonText(ControlNodeIr node)
    {
        if (node.Attributes.TryGetValue("Text", out var text) && !string.IsNullOrWhiteSpace(text))
        {
            if (text.Contains("<%"))
            {
                var evalMatch = Regex.Match(text, @"Eval\(\s*[""'](?<field>\w+)[""']", RegexOptions.IgnoreCase);
                if (evalMatch.Success)
                {
                    return evalMatch.Groups["field"].Value;
                }
                return node.Attributes.GetValueOrDefault("CommandName", "Button");
            }
            return text;
        }
        if (node.Attributes.TryGetValue("AlternateText", out var alt) && !string.IsNullOrWhiteSpace(alt))
        {
            return alt.Contains("<%") ? "Button" : alt;
        }
        if (node.Attributes.TryGetValue("CommandName", out var cmd) && !string.IsNullOrWhiteSpace(cmd) && !cmd.Contains("<%"))
        {
            return cmd;
        }
        if (!string.IsNullOrWhiteSpace(node.RawContent))
        {
            var raw = node.RawContent.Trim();
            if (raw.Contains("<%"))
            {
                var evalMatch = Regex.Match(raw, @"Eval\(\s*[""'](?<field>\w+)[""']", RegexOptions.IgnoreCase);
                if (evalMatch.Success)
                {
                    return evalMatch.Groups["field"].Value;
                }
                return "Button";
            }
            return raw;
        }
        return "Button";
    }

    private static string RenderButton(ControlNodeIr node, GenerationContext ctx, string? fallbackHandler, string? rowKeyField = null)
    {
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        var rawText = ResolveButtonText(node);
        var text = EscapeJsxText(rawText);
        var isDestructive = node.Attributes.TryGetValue("CommandName", out var buttonCommand) && DestructiveCommandNames.Contains(buttonCommand);
        var handlerAttr = node.Attributes.Keys.FirstOrDefault(k => k.StartsWith("On", StringComparison.Ordinal) && k != "OnClientClick");
        // A control nested inside a GridView's TemplateField (e.g. a per-row "Edit"/"Delete"
        // LinkButton identified only by CommandName) has no event attribute of its own — per
        // control-mapping.md it's wired to the same handler as the GridView's own OnRowCommand.
        var handlerName = handlerAttr is not null ? node.Attributes[handlerAttr] : fallbackHandler;
        // OnClientClick (e.g. a delete-confirmation `return confirm('Are you sure?');`) was
        // previously read by nothing at all — dropped with no marker, same class of silent-loss
        // bug as the other inline-expression gaps. V1.0 doesn't translate `confirm(...)`-style
        // calls into real behavior (that's a real fix, not just a visibility one); a labeled
        // comment next to the button at least makes the lost behavior discoverable.
        var onClientClickNote = node.Attributes.TryGetValue("OnClientClick", out var onClientClick)
            ? $"{{/* TODO: OnClientClick behavior not translated — original: {EscapeJsxComment(onClientClick)} */}}\n"
            : string.Empty;
        var buttonStyle = ThemeStyles.Button(ctx, isDestructive);
        var causesValidation = rowKeyField is null
            && ctx.UsesWebFormsValidators
            && !string.Equals(node.Attributes.GetValueOrDefault("CausesValidation", "true"), "false", StringComparison.OrdinalIgnoreCase);
        var validationGroup = causesValidation ? EscapeJsString(node.Attributes.GetValueOrDefault("ValidationGroup", string.Empty)) : string.Empty;

        var disabledAttr = string.Empty;
        if (rowKeyField is null && !string.IsNullOrEmpty(node.Id) && ctx.ControlStateModels.TryGetValue(node.Id, out var model))
        {
            text = $"{{{model.CamelId}.text}}";
            disabledAttr = $" disabled={{!{model.CamelId}.enabled}}";
            if (buttonStyle.Contains("style={{"))
            {
                buttonStyle = buttonStyle.Replace("style={{", $"style={{{{ display: {model.CamelId}.visible ? undefined : 'none', ");
            }
            else
            {
                buttonStyle += $" style={{{{ display: {model.CamelId}.visible ? undefined : 'none' }}}}";
            }
        }

        if (handlerName is not null)
        {
            ctx.ReferencedHandlerNames.Add(handlerName);
            // A GridView row button carries its row's real id and its own CommandName into the
            // shared OnRowCommand handler (TASK_inmemory-repository.md) — the handler itself decides
            // what to do with them (WorkflowHandlerWiring); a button outside a GridView row (no
            // rowKeyField) keeps calling its handler with no arguments, unchanged.
            if (rowKeyField is not null && node.Attributes.TryGetValue("CommandName", out var commandName))
            {
                var safeCmd = commandName.Contains("<%") ? "select" : commandName;
                var isRowCommandHandler = (fallbackHandler is not null && string.Equals(handlerName, fallbackHandler, StringComparison.OrdinalIgnoreCase))
                    || handlerName.Contains("RowCommand", StringComparison.OrdinalIgnoreCase)
                    || handlerName.Contains("ItemCommand", StringComparison.OrdinalIgnoreCase);

                if (isRowCommandHandler)
                {
                    return $"{onClientClickNote}<button {buttonStyle}{idAttr}{disabledAttr} onClick={{() => {handlerName}(row.{rowKeyField}, '{safeCmd}')}}>{text}</button>";
                }
            }
            if (causesValidation)
            {
                return $"{onClientClickNote}<button {buttonStyle}{idAttr}{disabledAttr} onClick={{async () => {{ if (await ValidatorManager.validate('{validationGroup}')) {{ {handlerName}(); }} }}}}>{text}</button>";
            }
            return $"{onClientClickNote}<button {buttonStyle}{idAttr}{disabledAttr} onClick={{{handlerName}}}>{text}</button>";
        }
        if (causesValidation)
        {
            return $"{onClientClickNote}<button {buttonStyle}{idAttr}{disabledAttr} onClick={{async () => {{ await ValidatorManager.validate('{validationGroup}'); }}}}>{text}</button>";
        }
        return $"{onClientClickNote}<button {buttonStyle}{idAttr}{disabledAttr}>{text}</button>";
    }

    private static string RenderImageButton(ControlNodeIr node, GenerationContext ctx, string? fallbackHandler, string? rowKeyField = null)
    {
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        var src = node.Attributes.GetValueOrDefault("ImageUrl", node.Attributes.GetValueOrDefault("src", ""));
        if (src.Contains("<%")) src = "#";
        else if (src.StartsWith("~/")) src = src[1..];
        var alt = EscapeJsxText(node.Attributes.GetValueOrDefault("AlternateText", node.Attributes.GetValueOrDefault("alt", "Button")));
        var handlerAttr = node.Attributes.Keys.FirstOrDefault(k => k.StartsWith("On", StringComparison.Ordinal) && k != "OnClientClick");
        var handlerName = handlerAttr is not null ? node.Attributes[handlerAttr] : fallbackHandler;
        var onClick = !string.IsNullOrEmpty(handlerName) ? $" onClick={{{handlerName}}}" : string.Empty;
        if (!string.IsNullOrEmpty(handlerName)) ctx.ReferencedHandlerNames.Add(handlerName);
        var disabledAttr = string.Empty;
        var styleAttr = string.Empty;
        if (rowKeyField is null && !string.IsNullOrEmpty(node.Id) && ctx.ControlStateModels.TryGetValue(node.Id, out var model))
        {
            disabledAttr = $" disabled={{!{model.CamelId}.enabled}}";
            styleAttr = $" style={{{{ display: {model.CamelId}.visible ? undefined : 'none' }}}}";
        }
        return $"<button type=\"button\"{idAttr}{disabledAttr}{styleAttr} className=\"btn p-0 border-0 bg-transparent\"{onClick}><img src=\"{src}\" alt=\"{alt}\" /></button>";
    }

    internal static string ResolveItemText(ControlNodeIr item)
    {
        var textAttr = item.Attributes.FirstOrDefault(kv => string.Equals(kv.Key, "Text", StringComparison.OrdinalIgnoreCase)).Value;
        if (!string.IsNullOrWhiteSpace(textAttr))
        {
            return textAttr.Trim();
        }

        if (!string.IsNullOrWhiteSpace(item.RawContent))
        {
            return item.RawContent.Trim();
        }

        var childText = string.Concat(item.Children
            .Where(c => (string.IsNullOrEmpty(c.TagName) || string.Equals(c.TagName, "HtmlContent", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrWhiteSpace(c.RawContent))
            .Select(c => c.RawContent!.Trim()));
        if (!string.IsNullOrWhiteSpace(childText))
        {
            return childText.Trim();
        }

        var valAttr = item.Attributes.FirstOrDefault(kv => string.Equals(kv.Key, "Value", StringComparison.OrdinalIgnoreCase)).Value;
        if (!string.IsNullOrWhiteSpace(valAttr))
        {
            return valAttr.Trim();
        }

        return string.Empty;
    }

    internal static string ResolveItemValue(ControlNodeIr item)
    {
        var valAttr = item.Attributes.FirstOrDefault(kv => string.Equals(kv.Key, "Value", StringComparison.OrdinalIgnoreCase)).Value;
        if (valAttr is not null)
        {
            return valAttr;
        }

        var textAttr = item.Attributes.FirstOrDefault(kv => string.Equals(kv.Key, "Text", StringComparison.OrdinalIgnoreCase)).Value;
        if (!string.IsNullOrWhiteSpace(textAttr))
        {
            return textAttr;
        }

        if (!string.IsNullOrWhiteSpace(item.RawContent))
        {
            return item.RawContent.Trim();
        }

        var childText = string.Concat(item.Children
            .Where(c => (string.IsNullOrEmpty(c.TagName) || string.Equals(c.TagName, "HtmlContent", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrWhiteSpace(c.RawContent))
            .Select(c => c.RawContent!.Trim()));
        if (!string.IsNullOrWhiteSpace(childText))
        {
            return childText.Trim();
        }

        return string.Empty;
    }

    internal static bool IsItemSelected(ControlNodeIr item)
    {
        var sel = item.Attributes.FirstOrDefault(kv => string.Equals(kv.Key, "Selected", StringComparison.OrdinalIgnoreCase));
        if (sel.Key is not null)
        {
            return string.IsNullOrEmpty(sel.Value) ||
                   string.Equals(sel.Value, "true", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(sel.Value, "selected", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static string RenderRadioButtonList(ControlNodeIr node, GenerationContext ctx)
    {
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        var items = node.Children.Where(c =>
            string.Equals(c.TagName, "asp:ListItem", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "ListItem", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "option", StringComparison.OrdinalIgnoreCase)).ToList();
        var selectedItem = items.FirstOrDefault(IsItemSelected);
        var initialValue = selectedItem is not null ? EscapeJsString(ResolveItemValue(selectedItem)) : string.Empty;
        string stateBinding = string.Empty;
        if (isValidId)
        {
            var camel = ReactProjectGenerator.ToCamel(node.Id);
            ctx.DeclareState(camel, "string", $"'{initialValue}'");
            var setter = "set" + ReactProjectGenerator.ToPascal(camel);
            stateBinding = camel;
        }
        var sb = new StringBuilder();
        sb.Append($"<div{idAttr} className=\"wf-radio-list\">\n");
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var val = EscapeJsString(ResolveItemValue(item));
            var text = EscapeJsxText(ResolveItemText(item));
            if (!string.IsNullOrEmpty(stateBinding))
            {
                var setter = "set" + ReactProjectGenerator.ToPascal(stateBinding);
                sb.Append($"  <label className=\"form-check-label me-3\"><input type=\"radio\" className=\"form-check-input\" name=\"{node.Id}\" value=\"{val}\" checked={{{stateBinding} === '{val}'}} onChange={{() => {setter}('{val}')}} /> {text}</label>\n");
            }
            else
            {
                var isChecked = string.Equals(val, initialValue, StringComparison.OrdinalIgnoreCase) ? " defaultChecked" : "";
                sb.Append($"  <label className=\"form-check-label me-3\"><input type=\"radio\" className=\"form-check-input\" name=\"{node.Id ?? "radioGroup"}\" value=\"{val}\"{isChecked} /> {text}</label>\n");
            }
        }
        sb.Append("</div>");
        return sb.ToString().TrimEnd();
    }

    private static string RenderCheckBoxList(ControlNodeIr node, GenerationContext ctx)
    {
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        var items = node.Children.Where(c =>
            string.Equals(c.TagName, "asp:ListItem", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "ListItem", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "option", StringComparison.OrdinalIgnoreCase)).ToList();
        var selectedValues = items
            .Where(IsItemSelected)
            .Select(i => $"'{EscapeJsString(ResolveItemValue(i))}'")
            .ToList();
        string stateBinding = string.Empty;
        if (isValidId)
        {
            var camel = ReactProjectGenerator.ToCamel(node.Id);
            var initArr = selectedValues.Count > 0 ? $"[{string.Join(", ", selectedValues)}]" : "[]";
            ctx.DeclareState(camel, "string[]", initArr);
            stateBinding = camel;
        }
        var sb = new StringBuilder();
        sb.Append($"<div{idAttr} className=\"wf-checkbox-list\">\n");
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var val = EscapeJsString(ResolveItemValue(item));
            var text = EscapeJsxText(ResolveItemText(item));
            if (!string.IsNullOrEmpty(stateBinding))
            {
                var setter = "set" + ReactProjectGenerator.ToPascal(stateBinding);
                sb.Append($"  <label className=\"form-check-label me-3\"><input type=\"checkbox\" className=\"form-check-input\" checked={{{stateBinding}.includes('{val}')}} onChange={{e => {setter}(e.target.checked ? [...{stateBinding}, '{val}'] : {stateBinding}.filter(x => x !== '{val}'))}} /> {text}</label>\n");
            }
            else
            {
                var isChecked = selectedValues.Contains($"'{val}'") ? " defaultChecked" : "";
                sb.Append($"  <label className=\"form-check-label me-3\"><input type=\"checkbox\" className=\"form-check-input\"{isChecked} /> {text}</label>\n");
            }
        }
        sb.Append("</div>");
        return sb.ToString().TrimEnd();
    }

    private static string RenderBulletedList(ControlNodeIr node, GenerationContext ctx)
    {
        var bulletStyle = node.Attributes.GetValueOrDefault("BulletStyle", "Disc");
        var isOrdered = string.Equals(bulletStyle, "Numbered", StringComparison.OrdinalIgnoreCase) || string.Equals(bulletStyle, "LowerAlpha", StringComparison.OrdinalIgnoreCase);
        var tag = isOrdered ? "ol" : "ul";
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        var items = node.Children.Where(c =>
            string.Equals(c.TagName, "asp:ListItem", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "ListItem", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "option", StringComparison.OrdinalIgnoreCase)).ToList();
        var sb = new StringBuilder();
        sb.Append($"<{tag}{idAttr}>\n");
        foreach (var item in items)
        {
            var text = EscapeJsxText(ResolveItemText(item));
            sb.Append($"  <li>{text}</li>\n");
        }
        sb.Append($"</{tag}>");
        return sb.ToString();
    }

    private static string RenderCalendar(ControlNodeIr node, GenerationContext ctx)
    {
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        var (wrapOpen, wrapClose) = ThemeStyles.InputWrap(ctx);
        if (isValidId)
        {
            var camel = ReactProjectGenerator.ToCamel(node.Id);
            ctx.DeclareState(camel, "string", "new Date().toISOString().substring(0, 10)");
            var setter = "set" + ReactProjectGenerator.ToPascal(camel);
            return $"{wrapOpen}<input type=\"date\"{idAttr} {ThemeStyles.Input(ctx)} value={{{camel}}} onChange={{e => {setter}(e.target.value)}} />{wrapClose}";
        }
        return $"{wrapOpen}<input type=\"date\"{idAttr} {ThemeStyles.Input(ctx)} defaultValue=\"\" />{wrapClose}";
    }

    private static string RenderFileUpload(ControlNodeIr node, GenerationContext ctx)
    {
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        var (wrapOpen, wrapClose) = ThemeStyles.InputWrap(ctx);
        if (isValidId)
        {
            var camel = ReactProjectGenerator.ToCamel(node.Id);
            ctx.DeclareState(camel, "File | null", "null");
            var setter = "set" + ReactProjectGenerator.ToPascal(camel);
            return $"{wrapOpen}<input type=\"file\"{idAttr} {ThemeStyles.Input(ctx)} onChange={{e => {setter}(e.target.files?.[0] ?? null)}} />{wrapClose}";
        }
        return $"{wrapOpen}<input type=\"file\"{idAttr} {ThemeStyles.Input(ctx)} />{wrapClose}";
    }

    private static string RenderImage(ControlNodeIr node, GenerationContext ctx)
    {
        var src = node.Attributes.GetValueOrDefault("ImageUrl", node.Attributes.GetValueOrDefault("src", ""));
        if (src.Contains("<%")) src = "#";
        else if (src.StartsWith("~/")) src = src[1..];
        var alt = EscapeJsxText(node.Attributes.GetValueOrDefault("AlternateText", node.Attributes.GetValueOrDefault("alt", "")));
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        var classAttr = node.Attributes.TryGetValue("CssClass", out var cls) ? $" className=\"{cls}\"" : string.Empty;
        return $"<img src=\"{src}\" alt=\"{alt}\"{idAttr}{classAttr} />";
    }

    private static string RenderImageMap(ControlNodeIr node, GenerationContext ctx)
    {
        var src = node.Attributes.GetValueOrDefault("ImageUrl", "");
        if (src.StartsWith("~/")) src = src[1..];
        var alt = EscapeJsxText(node.Attributes.GetValueOrDefault("AlternateText", "ImageMap"));
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        var mapName = !string.IsNullOrEmpty(node.Id) ? $"map_{node.Id}" : "imageMap";
        return $"<div>\n  <img src=\"{src}\" alt=\"{alt}\"{idAttr} useMap=\"#{mapName}\" />\n  <map name=\"{mapName}\">\n  </map>\n</div>";
    }

    private static string RenderMultiView(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var camel = ReactProjectGenerator.ToCamel(node.Id);
        var activeIndex = node.Attributes.GetValueOrDefault("ActiveViewIndex", "0");
        ctx.DeclareState(camel + "Index", "number", activeIndex);
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        var views = node.Children.Where(c => string.Equals(c.TagName, "asp:View", StringComparison.OrdinalIgnoreCase)).ToList();
        var sb = new StringBuilder();
        sb.Append($"<div{idAttr} className=\"wf-multiview\">\n");
        for (var i = 0; i < views.Count; i++)
        {
            var view = views[i];
            var viewContent = RenderTableChildren(view.Children, ctx, indent + 1);
            sb.Append($"  {{{camel}Index === {i} && (\n    <div className=\"wf-view\">\n{viewContent}\n    </div>\n  )}}\n");
        }
        sb.Append("</div>");
        return sb.ToString();
    }

    private static string RenderView(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        var inner = RenderTableChildren(node.Children, ctx, indent + 1);
        return $"<div{idAttr} className=\"wf-view\">\n{inner}\n</div>";
    }

    private static string RenderWizard(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var camel = ReactProjectGenerator.ToCamel(node.Id);
        ctx.DeclareState(camel + "Step", "number", "0");
        var setter = "set" + ReactProjectGenerator.ToPascal(camel + "Step");
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        var inner = RenderTableChildren(node.Children, ctx, indent + 1);
        return $"<div{idAttr} className=\"card p-3 shadow-sm wf-wizard\">\n" +
               $"  <div className=\"wizard-content mb-3\">\n{inner}\n  </div>\n" +
               $"  <div className=\"wizard-actions d-flex justify-content-between\">\n" +
               $"    <button type=\"button\" className=\"btn btn-secondary\" disabled={{{camel}Step === 0}} onClick={{() => {setter}(s => Math.max(0, s - 1))}}>Previous</button>\n" +
               $"    <button type=\"button\" className=\"btn btn-primary\" onClick={{() => {setter}(s => s + 1)}}>Next</button>\n" +
               $"  </div>\n" +
               $"</div>";
    }

    private static string RenderXml(ControlNodeIr node, GenerationContext ctx)
    {
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        return $"<div{idAttr} className=\"wf-xml-content\">{{/* XML content transformed */}}</div>";
    }

    private static string RenderAdRotator(ControlNodeIr node, GenerationContext ctx)
    {
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        return $"<div{idAttr} className=\"wf-adrotator card p-2 text-center bg-light\"><a href=\"#\" className=\"text-muted\">Advertisement</a></div>";
    }

    private static string RenderSubstitution(ControlNodeIr node, GenerationContext ctx)
    {
        var method = node.Attributes.GetValueOrDefault("MethodName", "GetDynamicContent");
        return $"<span className=\"wf-substitution\">{{/* Dynamic substitution: {method}() */}}</span>";
    }

    /// <summary>Recursive item/node array literal: nested MenuItem/TreeNode children become childItems/children
    /// (the library renders flyouts and expandable branches from them). Keyed by tag suffix, prefix-agnostic.</summary>
    private static string NestedItemsJs(IEnumerable<ControlNodeIr> items, string tagSuffix, string childrenProp, string defaultText)
    {
        var parts = items.Select(i =>
        {
            var text = i.Attributes.GetValueOrDefault("Text", i.Attributes.GetValueOrDefault("Value", defaultText));
            var url = i.Attributes.GetValueOrDefault("NavigateUrl", "#");
            var children = i.Children.Where(c => c.TagName.EndsWith(tagSuffix, StringComparison.OrdinalIgnoreCase)).ToList();
            var childJs = children.Count > 0 ? $", {childrenProp}: {NestedItemsJs(children, tagSuffix, childrenProp, defaultText)}" : string.Empty;
            return $"{{ text: '{EscapeJsString(text)}', navigateUrl: '{EscapeJsString(url)}'{childJs} }}";
        });
        return $"[{string.Join(", ", parts)}]";
    }

    private static string RenderMenu(ControlNodeIr node, GenerationContext ctx)
    {
        ctx.UsesNavigationMenu = true;
        var orientation = node.Attributes.GetValueOrDefault("Orientation", "Horizontal").ToLowerInvariant();
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        var items = node.Children.Where(c => c.TagName.EndsWith("MenuItem", StringComparison.OrdinalIgnoreCase)).ToList();
        var itemArrayJsx = items.Count > 0
            ? NestedItemsJs(items, "MenuItem", "childItems", "Menu Item")
            : "[{ text: 'Home', navigateUrl: '/' }, { text: 'Directory', navigateUrl: '#' }]";
        return $"<NavigationMenu{idAttr} orientation=\"{orientation}\" items={{{itemArrayJsx}}} />";
    }

    private static string RenderSiteMapPath(ControlNodeIr node, GenerationContext ctx)
    {
        ctx.UsesBreadcrumb = true;
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        // The site map isn't in the IR: show Home > this page so the control renders a real trail (mock path).
        return $"<Breadcrumb{idAttr} items={{[{{ text: 'Home', navigateUrl: '/' }}, {{ text: '{EscapeJsString(ctx.PageName)}' }}]}} />";
    }

    private static string RenderTreeView(ControlNodeIr node, GenerationContext ctx)
    {
        ctx.UsesTreeView = true;
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        var nodes = node.Children.Where(c => c.TagName.EndsWith("TreeNode", StringComparison.OrdinalIgnoreCase)).ToList();
        var nodeArrayJsx = nodes.Count > 0
            ? NestedItemsJs(nodes, "TreeNode", "children", "Node")
            : "[{ text: 'Root', children: [{ text: 'Item 1' }, { text: 'Item 2' }] }]";
        return $"<TreeView{idAttr} nodes={{{nodeArrayJsx}}} />";
    }

    private static string RenderTabContainer(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        ctx.UsesWebFormsTabs = true;
        var id = !string.IsNullOrEmpty(node.Id) ? node.Id : "tabs";
        var ctrlVar = ReactProjectGenerator.ToCamel(id) + "Tabs";
        var panels = node.Children.Where(c => string.Equals(c.TagName, "ajaxToolkit:TabPanel", StringComparison.OrdinalIgnoreCase) || string.Equals(c.TagName, "ajax:TabPanel", StringComparison.OrdinalIgnoreCase)).ToList();

        var tabDefs = new List<string>();
        foreach (var p in panels)
        {
            var header = p.Attributes.GetValueOrDefault("HeaderText", p.Attributes.GetValueOrDefault("Header", "Tab"));
            var tabId = p.Id ?? Guid.NewGuid().ToString("N");
            tabDefs.Add($"{{ id: '{tabId}', headerText: '{EscapeJsString(header)}' }}");
        }

        var hook = $"const {ctrlVar} = useMemo(() => new TabsController({{\n" +
                   $"  tabs: [{string.Join(", ", tabDefs)}]\n" +
                   $"}}), []);";
        ctx.HookDeclarations.Add(hook);

        var panelBlocks = new StringBuilder();
        for (var i = 0; i < panels.Count; i++)
        {
            var p = panels[i];
            var inner = RenderTableChildren(p.Children, ctx, indent + 2);
            panelBlocks.Append($"  {{{ctrlVar}.activeTabIndex === {i} && (\n    <div className=\"tab-pane active\">\n{inner}\n    </div>\n  )}}\n");
        }

        return $"<WebFormsTabs controller={{{ctrlVar}}}>\n{panelBlocks}</WebFormsTabs>";
    }

    private static string RenderTabPanel(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var inner = RenderTableChildren(node.Children, ctx, indent + 1);
        return $"<div className=\"tab-panel\">\n{inner}\n</div>";
    }

    private static string RenderAccordion(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        var inner = RenderTableChildren(node.Children, ctx, indent + 1);
        return $"<div{idAttr} className=\"accordion\">\n{inner}\n</div>";
    }

    private static string RenderModalPopup(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        ctx.UsesWebFormsModal = true;
        var id = !string.IsNullOrEmpty(node.Id) ? node.Id : "modal";
        var behaviorVar = ReactProjectGenerator.ToCamel(id) + "Modal";
        var title = EscapeJsString(node.Attributes.GetValueOrDefault("Title", "Dialog"));
        var okText = EscapeJsString(node.Attributes.GetValueOrDefault("OkControlID", "OK"));
        var cancelText = EscapeJsString(node.Attributes.GetValueOrDefault("CancelControlID", "Cancel"));

        var hook = $"const {behaviorVar} = useMemo(() => new ModalBehavior({{\n" +
                   $"  id: '{id}'\n" +
                   $"}}), []);";
        ctx.HookDeclarations.Add(hook);

        return $"<WebFormsModal behavior={{{behaviorVar}}} title=\"{title}\" okText=\"{okText}\" cancelText=\"{cancelText}\">\n" +
               $"  <div className=\"modal-inner\">{{/* ModalPopupExtender target */}}</div>\n" +
               $"</WebFormsModal>";
    }

    private static bool IsAjaxExtenderNoOp(string tagName) =>
        tagName.StartsWith("ajaxToolkit:", StringComparison.OrdinalIgnoreCase) ||
        tagName.StartsWith("ajax:", StringComparison.OrdinalIgnoreCase);

    private static string RenderAjaxExtenderNoOp(ControlNodeIr node) =>
        $"{{/* {ShortTagName(node)} mapped to headless behavior / client controller */}}";

    internal static string EscapeJsxText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Escape raw & that is not part of an existing HTML entity (e.g. &nbsp; &amp; &lt; &gt;)
        var s = Regex.Replace(text, @"&(?!#?[a-zA-Z0-9]+;)", "&amp;");
        return s
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("{", "&#123;")
            .Replace("}", "&#125;");
    }

    private static string EscapeJsxComment(string value) => value.Replace("*/", "* /");

    private static string RenderLabel(ControlNodeIr node, GenerationContext ctx)
    {
        var cls = ThemeStyles.Label(ctx);
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;

        if (!string.IsNullOrEmpty(node.Id) && ctx.ControlStateModels.TryGetValue(node.Id, out var model))
        {
            var textExpr = $"{{{model.CamelId}.text}}";
            var visStyle = $" style={{{{ display: {model.CamelId}.visible ? undefined : 'none' }}}}";
            if (node.Attributes.TryGetValue("AssociatedControlID", out var assoc))
            {
                return $"<label{idAttr}{cls}{visStyle} htmlFor=\"{assoc}\">{textExpr}</label>";
            }
            return $"<label{idAttr}{cls}{visStyle}>{textExpr}</label>";
        }

        string text;
        if (node.Attributes.TryGetValue("Text", out var rawLblText) && !string.IsNullOrWhiteSpace(rawLblText))
        {
            if (rawLblText.Contains("<%"))
            {
                var match = Regex.Match(rawLblText, @"<%[#=:]\s*(?<expr>[\s\S]*?)\s*%>");
                var expr = match.Success ? match.Groups["expr"].Value : rawLblText;
                text = TagValidator.AsTextChild(TagValidator.TranslateDataBindingExpression(expr, ctx));
            }
            else
            {
                text = EscapeJsxText(rawLblText);
            }
        }
        else
        {
            text = string.Empty;
        }

        if (node.Attributes.TryGetValue("AssociatedControlID", out var assocId))
        {
            return $"<label{idAttr}{cls} htmlFor=\"{assocId}\">{text}</label>";
        }
        return $"<label{idAttr}{cls}>{text}</label>";
    }

    private static string RenderHiddenField(ControlNodeIr node, GenerationContext ctx)
    {
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        if (isValidId)
        {
            var camel = ReactProjectGenerator.ToCamel(node.Id);
            ctx.DeclareState(camel, "string", "''");
        }
        return string.Empty;
    }

    private static string RenderCheckBox(ControlNodeIr node, GenerationContext ctx)
    {
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        string text;
        if (node.Attributes.TryGetValue("Text", out var rawChkText) && !string.IsNullOrWhiteSpace(rawChkText))
        {
            if (rawChkText.Contains("<%"))
            {
                var match = Regex.Match(rawChkText, @"<%[#=:]\s*(?<expr>[\s\S]*?)\s*%>");
                var expr = match.Success ? match.Groups["expr"].Value : rawChkText;
                text = TagValidator.AsTextChild(TagValidator.TranslateDataBindingExpression(expr, ctx));
            }
            else
            {
                text = EscapeJsxText(rawChkText);
            }
        }
        else
        {
            text = string.Empty;
        }

        if (isValidId)
        {
            var camel = ReactProjectGenerator.ToCamel(node.Id);
            ctx.DeclareState(camel, "boolean", "false");
            var setter = "set" + ReactProjectGenerator.ToPascal(camel);
            return $"<label><input type=\"checkbox\" checked={{{camel}}} onChange={{e => {setter}(e.target.checked)}}{idAttr} /> {text}</label>";
        }
        return $"<label><input type=\"checkbox\"{idAttr} /> {text}</label>";
    }

    /// <summary>
    /// A DropDownList/ListBox renders through <c>@wf-controls/lists</c> when the package is vendored and the control keeps its value in plain
    /// state (a control whose Text/Visible/Enabled code-behind mutates keeps the { text, visible, enabled } model and its native select).
    /// Decided from the control's id and the page context only, so the renderer and <see cref="ControlBindingResolver"/> always agree.
    /// </summary>
    internal static bool UsesListController(ControlNodeIr node, GenerationContext ctx) =>
        ctx.UsesLists && !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id)
        && !ctx.ControlStateModels.ContainsKey(node.Id);

    /// <summary>Name of the page-scoped list controller of a control (ids are unique per page).</summary>
    internal static string ListControllerVar(ControlNodeIr node) => ReactProjectGenerator.ToCamel(node.Id) + "Controller";

    private static string RenderListWithController(ControlNodeIr node, GenerationContext ctx, bool isListBox)
    {
        var camel = ReactProjectGenerator.ToCamel(node.Id);
        var setter = "set" + ReactProjectGenerator.ToPascal(camel);
        var ctrl = ListControllerVar(node);
        var firstRender = ctx.DeclaredControllerVars.Add(ctrl);
        var multiple = isListBox && string.Equals(node.Attributes.GetValueOrDefault("SelectionMode", string.Empty), "Multiple", StringComparison.OrdinalIgnoreCase);
        var items = node.Children.Where(c =>
            string.Equals(c.TagName, "asp:ListItem", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "ListItem", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "option", StringComparison.OrdinalIgnoreCase)).ToList();

        // The same initial selection the native-select path declares: a single-select drop-down starts on its first item.
        var selectedItems = items.Where(IsItemSelected).ToList();
        if (!multiple && selectedItems.Count == 0 && !isListBox && items.Count > 0) selectedItems = new List<ControlNodeIr> { items[0] };
        var selectedValues = selectedItems.Select(i => EscapeJsString(ResolveItemValue(i))).ToList();
        if (multiple)
            ctx.DeclareState(camel, "string[]", "[" + string.Join(", ", selectedValues.Select(v => $"'{v}'")) + "]");
        else
            ctx.DeclareState(camel, "string", $"'{selectedValues.FirstOrDefault() ?? string.Empty}'");

        var itemsJs = string.Join(", ", items.Select(i =>
            $"{{ text: '{EscapeJsString(ResolveItemText(i))}', value: '{EscapeJsString(ResolveItemValue(i))}'" +
            (selectedValues.Contains(EscapeJsString(ResolveItemValue(i))) && (multiple || ReferenceEquals(selectedItems.FirstOrDefault(), i)) ? ", selected: true" : string.Empty) + " }"));
        // A list filled only in code-behind (no static items) would render empty; seed clearly labelled sample entries so the demo shows it working.
        var seeded = items.Count == 0;
        if (seeded)
            itemsJs = string.Join(", ", Enumerable.Range(1, 3).Select(n => $"{{ text: 'Sample item {n}', value: '{n}' }}"));
        var type = isListBox ? "ListBoxController" : "DropDownListController";
        var component = isListBox ? "WebFormsListBox" : "WebFormsDropDownList";
        var options = $"id: '{EscapeJsString(node.Id)}'" +
                      (multiple ? ", selectionMode: 'Multiple'" : string.Empty) +
                      (isListBox && node.Attributes.TryGetValue("Rows", out var rows) && int.TryParse(rows, out var rowCount) ? $", rows: {rowCount}" : string.Empty) +
                      (items.Count > 0 || seeded ? $", items: [{itemsJs}]" : string.Empty);

        ctx.WfExtraImports.Add(type);
        ctx.WfExtraImports.Add(component);
        if (firstRender) ctx.HookDeclarations.Add($"const {ctrl} = useMemo(() => new {type}({{ {options} }}), []);");
        // The component state stays the single source other code reads (txt.SelectedValue → state); the controller mirrors it both ways.
        if (!firstRender) { /* the same id rendered again (view/edit templates): share the first controller */ }
        else if (multiple)
        {
            ctx.HookDeclarations.Add($"useEffect(() => {ctrl}.stateChanged.subscribe(() => {setter}(prev => prev.join('|') === {ctrl}.selectedValues.join('|') ? prev : {ctrl}.selectedValues)), []);");
            ctx.HookDeclarations.Add($"useEffect(() => {{ if ({camel}.join('|') !== {ctrl}.selectedValues.join('|')) void {ctrl}.setSelectedValues({camel}); }}, [{camel}]);");
        }
        else
        {
            ctx.HookDeclarations.Add($"useEffect(() => {ctrl}.stateChanged.subscribe(() => {setter}({ctrl}.selectedValue)), []);");
            ctx.HookDeclarations.Add($"useEffect(() => {{ if ({camel} !== {ctrl}.selectedValue) void {ctrl}.selectByValue({camel}); }}, [{camel}]);");
        }

        var changeAttr = string.Empty;
        var handlerAttr = node.Attributes.Keys.FirstOrDefault(k =>
            string.Equals(k, "OnSelectedIndexChanged", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(k, "onchange", StringComparison.OrdinalIgnoreCase));
        if (handlerAttr is not null)
        {
            var raw = node.Attributes[handlerAttr].Trim().Trim('"', '\'', ';');
            var handler = raw.EndsWith("()") ? raw[..^2].Trim() : raw.Trim();
            if (!string.IsNullOrWhiteSpace(handler) && ValidIdentifierRegex.IsMatch(handler))
            {
                ctx.ReferencedHandlerNames.Add(handler);
                changeAttr = $" onSelectedIndexChanged={{() => {handler}()}}";
            }
        }
        var (wrapOpen, wrapClose) = ThemeStyles.InputWrap(ctx);
        return $"{wrapOpen}<{component} controller={{{ctrl}}}{changeAttr} />{wrapClose}";
    }

    private static string RenderDropDownList(ControlNodeIr node, GenerationContext ctx)
    {
        if (UsesListController(node, ctx)) return RenderListWithController(node, ctx, isListBox: false);
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        var camel = isValidId ? ReactProjectGenerator.ToCamel(node.Id) : null;
        var items = node.Children.Where(c =>
            string.Equals(c.TagName, "asp:ListItem", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "ListItem", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "option", StringComparison.OrdinalIgnoreCase)).ToList();

        // A single-select list with no Selected item shows (and reports) its first item, as the browser and WebForms both do.
        var selectedItem = items.FirstOrDefault(IsItemSelected) ?? items.FirstOrDefault();

        var initialValue = selectedItem is not null
            ? EscapeJsString(ResolveItemValue(selectedItem))
            : string.Empty;

        string valueProp = string.Empty;
        string changeHandler = string.Empty;

        if (isValidId && camel is not null)
        {
            var isControlModel = ctx.ControlStateModels.ContainsKey(node.Id);
            if (!isControlModel)
            {
                ctx.DeclareState(camel, "string", $"'{initialValue}'");
            }
            var setter = "set" + ReactProjectGenerator.ToPascal(camel);

            var handlerAttr = node.Attributes.Keys.FirstOrDefault(k =>
                string.Equals(k, "OnSelectedIndexChanged", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(k, "onchange", StringComparison.OrdinalIgnoreCase));
            if (handlerAttr is not null)
            {
                var rawHandler = node.Attributes[handlerAttr].Trim().Trim('"', '\'', ';');
                var cleanHandler = rawHandler.EndsWith("()") ? rawHandler[..^2].Trim() : rawHandler.Trim();
                if (!string.IsNullOrWhiteSpace(cleanHandler) && ValidIdentifierRegex.IsMatch(cleanHandler))
                {
                    ctx.ReferencedHandlerNames.Add(cleanHandler);
                    var setCall = isControlModel ? $"{setter}(s => ({{ ...s, text: e.target.value }}))" : $"{setter}(e.target.value)";
                    changeHandler = $" onChange={{e => {{ {setCall}; {cleanHandler}(); }}}}";
                }
                else
                {
                    var setCall = isControlModel ? $"{setter}(s => ({{ ...s, text: e.target.value }}))" : $"{setter}(e.target.value)";
                    changeHandler = $" onChange={{e => {setCall}}}";
                }
            }
            else
            {
                var setCall = isControlModel ? $"{setter}(s => ({{ ...s, text: e.target.value }}))" : $"{setter}(e.target.value)";
                changeHandler = $" onChange={{e => {setCall}}}";
            }
            valueProp = isControlModel ? $" value={{{camel}.text}} disabled={{!{camel}.enabled}}" : $" value={{{camel}}}";
        }
        else
        {
            var handlerAttr = node.Attributes.Keys.FirstOrDefault(k =>
                string.Equals(k, "OnSelectedIndexChanged", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(k, "onchange", StringComparison.OrdinalIgnoreCase));
            if (handlerAttr is not null)
            {
                var rawHandler = node.Attributes[handlerAttr].Trim().Trim('"', '\'', ';');
                var handlerName = rawHandler.EndsWith("()") ? rawHandler[..^2] : rawHandler;
                if (!string.IsNullOrWhiteSpace(handlerName) && ValidIdentifierRegex.IsMatch(handlerName))
                {
                    ctx.ReferencedHandlerNames.Add(handlerName);
                    changeHandler = $" onChange={{{handlerName}}}";
                }
            }
            if (!string.IsNullOrEmpty(initialValue))
            {
                valueProp = $" defaultValue=\"{initialValue}\"";
            }
        }

        var optionsJsx = items.Count == 0
            ? "{/* TODO: options not resolvable from IR */}"
            : string.Join("\n    ", items.Select(i =>
            {
                var value = EscapeJsString(ResolveItemValue(i));
                var rawText = ResolveItemText(i);
                var text = EscapeJsxText(rawText);
                return $"<option value=\"{value}\">{text}</option>";
            }));
        var (selectWrapOpen, selectWrapClose) = ThemeStyles.InputWrap(ctx);
        return $"{selectWrapOpen}<select {ThemeStyles.Select(ctx)}{idAttr}{valueProp}{changeHandler}>\n    {optionsJsx}\n  </select>{selectWrapClose}";
    }

    private static string RenderListBox(ControlNodeIr node, GenerationContext ctx)
    {
        if (UsesListController(node, ctx)) return RenderListWithController(node, ctx, isListBox: true);
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var camel = isValidId ? ReactProjectGenerator.ToCamel(node.Id) : null;
        var isMultiple = string.Equals(node.Attributes.GetValueOrDefault("SelectionMode", string.Empty), "Multiple", StringComparison.OrdinalIgnoreCase);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        var multipleAttr = isMultiple ? " multiple" : string.Empty;
        var rowsAttr = node.Attributes.TryGetValue("Rows", out var rows) ? $" size={{{rows}}}" : string.Empty;
        var items = node.Children.Where(c =>
            string.Equals(c.TagName, "asp:ListItem", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "ListItem", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "option", StringComparison.OrdinalIgnoreCase)).ToList();

        string valueProp = string.Empty;
        string changeHandler = string.Empty;

        if (isValidId && camel is not null)
        {
            var setter = "set" + ReactProjectGenerator.ToPascal(camel);
            if (isMultiple)
            {
                var selectedValues = items
                    .Where(IsItemSelected)
                    .Select(i => $"'{EscapeJsString(ResolveItemValue(i))}'")
                    .ToList();
                var initArr = selectedValues.Count > 0 ? $"[{string.Join(", ", selectedValues)}]" : "[]";
                ctx.DeclareState(camel, "string[]", initArr);
                changeHandler = $" onChange={{e => {setter}(Array.from(e.target.selectedOptions, option => option.value))}}";
            }
            else
            {
                var selectedItem = items.FirstOrDefault(IsItemSelected);
                var initialValue = selectedItem is not null
                    ? EscapeJsString(ResolveItemValue(selectedItem))
                    : string.Empty;
                ctx.DeclareState(camel, "string", $"'{initialValue}'");
                changeHandler = $" onChange={{e => {setter}(e.target.value)}}";
            }
            valueProp = $" value={{{camel}}}";
        }

        var optionsJsx = items.Count == 0
            ? "{/* TODO: options not resolvable from IR */}"
            : string.Join("\n    ", items.Select(i =>
            {
                var value = EscapeJsString(ResolveItemValue(i));
                var rawText = ResolveItemText(i);
                var text = EscapeJsxText(rawText);
                return $"<option value=\"{value}\">{text}</option>";
            }));
        var (selectWrapOpen, selectWrapClose) = ThemeStyles.InputWrap(ctx);
        return $"{selectWrapOpen}<select {ThemeStyles.Select(ctx)}{idAttr}{multipleAttr}{rowsAttr}{valueProp}{changeHandler}>\n    {optionsJsx}\n  </select>{selectWrapClose}";
    }

    private static string RenderContainer(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        var blocks = ControlBlockBuilder.Build(node.Children, ctx);
        var inner = JsxRenderer.RenderBlocks(blocks, ctx, indent + 1).TrimEnd('\n');
        var closePad = new string(' ', indent * 2);

        if (!string.IsNullOrEmpty(node.Id) && ctx.ControlStateModels.TryGetValue(node.Id, out var model))
        {
            return $"<div{idAttr} style={{{{ display: {model.CamelId}.visible ? undefined : 'none' }}}}>\n{inner}\n{closePad}</div>";
        }

        return $"<div{idAttr}>\n{inner}\n{closePad}</div>";
    }

    private static string RenderLiteral(ControlNodeIr node, GenerationContext ctx)
    {
        var cls = node.Attributes.TryGetValue("class", out var c) ? $" {c}" : string.Empty;
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;

        if (!string.IsNullOrEmpty(node.Id) && ctx.ControlStateModels.TryGetValue(node.Id, out var model))
        {
            return $"<span{idAttr} className=\"fw-medium{cls}\" style={{{{ display: {model.CamelId}.visible ? undefined : 'none' }}}}>{{{model.CamelId}.text}}</span>";
        }

        var text = node.Attributes.GetValueOrDefault("Text", node.RawContent?.Trim() ?? string.Empty);
        if (!string.IsNullOrEmpty(node.Id))
        {
            var camel = ReactProjectGenerator.ToCamel(node.Id);
            ctx.DeclareState(camel, "string", $"'{EscapeJsString(text)}'");
            return $"<span{idAttr} className=\"fw-medium{cls}\">{{{camel}}}</span>";
        }
        return !string.IsNullOrEmpty(text) ? $"<span className=\"fw-medium{cls}\">{EscapeJsxText(text)}</span>" : string.Empty;
    }

    private static string RenderFieldSet(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var pad = new string(' ', indent * 2);
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        var legendNode = node.Children.FirstOrDefault(c => string.Equals(c.TagName, "legend", StringComparison.OrdinalIgnoreCase));
        var legendText = legendNode is not null
            ? (!string.IsNullOrWhiteSpace(legendNode.RawContent) ? legendNode.RawContent.Trim() : (legendNode.Children.Count > 0 ? RenderTableChildren(legendNode.Children, ctx, 0).Trim() : "Section"))
            : "Section";
        var otherChildren = node.Children.Where(c => !string.Equals(c.TagName, "legend", StringComparison.OrdinalIgnoreCase)).ToList();
        var inner = RenderTableChildren(otherChildren, ctx, indent + 2);

        if (ctx.Template == "bootstrap")
        {
            var headerPad = new string(' ', (indent + 1) * 2);
            var bodyPad = new string(' ', (indent + 1) * 2);
            return $"<div{idAttr} className=\"card mb-3 shadow-sm\">\n" +
                   $"{headerPad}<div className=\"card-header bg-light fw-bold\">{legendText}</div>\n" +
                   $"{bodyPad}<div className=\"card-body\">\n{inner}\n{bodyPad}</div>\n" +
                   $"{pad}</div>";
        }

        var legendPad = new string(' ', (indent + 1) * 2);
        return $"<fieldset{idAttr} className=\"border p-3 rounded mb-3\">\n" +
               $"{legendPad}<legend className=\"float-none w-auto px-2 fs-6 fw-bold\">{legendText}</legend>\n" +
               $"{inner}\n" +
               $"{pad}</fieldset>";
    }

    private static string RenderLegend(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var text = !string.IsNullOrWhiteSpace(node.RawContent) ? node.RawContent.Trim() : (node.Children.Count > 0 ? RenderTableChildren(node.Children, ctx, 0).Trim() : string.Empty);
        return $"<div className=\"fw-bold mb-2\">{text}</div>";
    }

    private static string RenderHyperLink(ControlNodeIr node, GenerationContext ctx)
    {
        var href = node.Attributes.GetValueOrDefault("NavigateUrl", node.Attributes.GetValueOrDefault("href", "#"));
        if (href.Contains("<%"))
        {
            var resolveMatch = Regex.Match(href, @"ResolveUrl\(\s*[""'](?<url>[^""']+)[""']\s*\)", RegexOptions.IgnoreCase);
            if (resolveMatch.Success)
            {
                href = resolveMatch.Groups["url"].Value;
            }
            else
            {
                href = "#";
            }
        }
        var rawText = node.Attributes.GetValueOrDefault("Text", node.RawContent?.Trim() ?? string.Empty);
        var text = rawText.Contains("<%")
            ? SanitizeRawHtmlForJsx(rawText, ctx)
            : EscapeJsxText(rawText);
        var target = node.Attributes.TryGetValue("Target", out var tgt) ? $" target=\"{tgt}\"" : string.Empty;
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        var classAttr = node.Attributes.TryGetValue("class", out var cls) ? $" className=\"{cls}\"" : string.Empty;

        var resolvedRoute = RoutePathResolver.TryResolveInternalTarget(href, ctx.KnownPageRoutes);
        if (resolvedRoute is not null && string.IsNullOrEmpty(target))
        {
            ctx.UsesRouterLink = true;
            return $"<Link to=\"{resolvedRoute}\"{idAttr}{classAttr}>{text}</Link>";
        }

        if ((href == "~" || href == "~/" || href == "/") && string.IsNullOrEmpty(target))
        {
            ctx.UsesRouterLink = true;
            return $"<Link to=\"/\"{idAttr}{classAttr}>{text}</Link>";
        }

        return $"<a href=\"{href}\"{idAttr}{classAttr}{target}>{text}</a>";
    }

    private static string RenderRadioButton(ControlNodeIr node, GenerationContext ctx)
    {
        var group = node.Attributes.GetValueOrDefault("GroupName", "radioGroup");
        var isValidGroup = !string.IsNullOrEmpty(group) && !group.Contains("<%") && ValidIdentifierRegex.IsMatch(group);
        var rawText = node.Attributes.GetValueOrDefault("Text", string.Empty);
        var text = EscapeJsxText(rawText);
        var isChecked = node.Attributes.ContainsKey("Checked") && string.Equals(node.Attributes["Checked"], "true", StringComparison.OrdinalIgnoreCase);
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var val = isValidId ? node.Id : (rawText.Contains("<%") ? "option" : rawText);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        if (isValidGroup)
        {
            var camelGroup = ReactProjectGenerator.ToCamel(group);
            var initVal = isChecked ? $"'{EscapeJsString(val)}'" : "''";
            ctx.DeclareState(camelGroup, "string", initVal);
            var setter = "set" + ReactProjectGenerator.ToPascal(camelGroup);
            return $"<label className=\"form-check-label\"><input type=\"radio\"{idAttr} className=\"form-check-input\" name=\"{group}\" value=\"{val}\" checked={{{camelGroup} === '{EscapeJsString(val)}'}} onChange={{() => {setter}('{EscapeJsString(val)}')}} /> {text}</label>";
        }
        return $"<label className=\"form-check-label\"><input type=\"radio\"{idAttr} className=\"form-check-input\" name=\"{group}\" value=\"{val}\"{(isChecked ? " defaultChecked" : "")} /> {text}</label>";
    }

    /// <summary>
    /// DetailsView / FormView through <c>@wf-controls/lists</c>: one record at a time, a template per mode (ItemTemplate / EditItemTemplate /
    /// InsertItemTemplate, plus Header, Footer and EmptyData). Records come from the page's entity list (the same mock service the grids use);
    /// without one a single empty record is bound so the templates still render ("everything must render").
    /// </summary>
    internal static bool UsesFormController(ControlNodeIr node, GenerationContext ctx) =>
        ctx.UsesLists && !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);

    internal static string FormControllerVar(ControlNodeIr node) => ReactProjectGenerator.ToCamel(node.Id) + "Controller";

    private static readonly Regex RowFieldRef = new(@"\(row as any\)\?\.([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled);
    private static IEnumerable<string> FieldRefs(string jsx) => RowFieldRef.Matches(jsx).Select(m => m.Groups[1].Value);

    /// <summary>Three mock records over the fields a form's templates read, so the demo shows data when the page has no entity list.</summary>
    private static string MockRecords(List<string> fields)
    {
        if (fields.Count == 0) return "[{}]";
        string Rec(int n) => "{ " + string.Join(", ", fields.Select(f => $"{f}: '{EscapeJsString(f)} {n}'")) + " }";
        return "[" + string.Join(", ", Enumerable.Range(1, 3).Select(Rec)) + "]";
    }

    private static string RenderFormWithController(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var isDetails = node.TagName.EndsWith("detailsview", StringComparison.OrdinalIgnoreCase);
        var ctrl = FormControllerVar(node);
        var firstRender = ctx.DeclaredControllerVars.Add(ctrl);
        var type = isDetails ? "DetailsViewController" : "FormViewController";
        var component = isDetails ? "WebFormsDetailsView" : "WebFormsFormView";
        ctx.WfExtraImports.Add(type);
        ctx.WfExtraImports.Add(component);

        string Tmpl(string suffix)
        {
            var n = node.Children.FirstOrDefault(c => c.TagName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && (suffix != "ItemTemplate" || (!c.TagName.EndsWith("EditItemTemplate", StringComparison.OrdinalIgnoreCase)
                    && !c.TagName.EndsWith("InsertItemTemplate", StringComparison.OrdinalIgnoreCase)
                    && !c.TagName.EndsWith("AlternatingItemTemplate", StringComparison.OrdinalIgnoreCase))));
            return n is null ? string.Empty : JsxRenderer.RenderBlocks(ControlBlockBuilder.Build(n.Children, ctx), ctx, indent + 2).Trim();
        }

        var item = Tmpl("ItemTemplate");
        var edit = Tmpl("EditItemTemplate");
        var insert = Tmpl("InsertItemTemplate");
        var empty = Tmpl("EmptyDataTemplate");
        var header = Tmpl("HeaderTemplate");
        var footer = Tmpl("FooterTemplate");

        var attrs = node.Attributes;
        string Mode(string key) => attrs.TryGetValue(key, out var m) && m.Trim().ToLowerInvariant() switch { "edit" => "Edit", "insert" => "Insert", _ => string.Empty } is { Length: > 0 } mapped ? mapped : "ReadOnly";
        var keyNames = attrs.TryGetValue("DataKeyNames", out var dk)
            ? string.Join(", ", dk.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(k => $"'{EscapeJsString(ReactProjectGenerator.ToCamel(k))}'"))
            : string.Empty;
        var seedFields = new List<string>();
        var options = new List<string> { $"id: '{EscapeJsString(node.Id)}'" };
        if (keyNames.Length > 0) options.Add($"dataKeyNames: [{keyNames}]");
        if (string.Equals(attrs.GetValueOrDefault("AllowPaging", string.Empty), "true", StringComparison.OrdinalIgnoreCase)) options.Add("allowPaging: true");
        var defaultMode = Mode("DefaultMode");
        if (defaultMode != "ReadOnly") options.Add($"defaultMode: '{defaultMode}'");
        if (isDetails)
        {
            var fields = new List<string>();
            void Walk(ControlNodeIr n)
            {
                foreach (var child in n.Children)
                {
                    if (child.TagName.EndsWith("BoundField", StringComparison.OrdinalIgnoreCase) && child.Attributes.TryGetValue("DataField", out var df))
                    {
                        var header = child.Attributes.GetValueOrDefault("HeaderText", df);
                        var ro = string.Equals(child.Attributes.GetValueOrDefault("ReadOnly", string.Empty), "true", StringComparison.OrdinalIgnoreCase) ? ", readOnly: true" : string.Empty;
                        seedFields.Add(ReactProjectGenerator.ToCamel(df));
                        fields.Add($"{{ dataField: '{EscapeJsString(ReactProjectGenerator.ToCamel(df))}', headerText: '{EscapeJsString(header)}'{ro} }}");
                    }
                    else if (!child.TagName.EndsWith("Template", StringComparison.OrdinalIgnoreCase)) Walk(child);
                }
            }
            Walk(node);
            if (fields.Count > 0) options.Add($"fields: [{string.Join(", ", fields)}], autoGenerateRows: false");
        }

        if (firstRender)
        {
            var listVar = ctx.EntityName is not null ? ReactProjectGenerator.ToCamel(ctx.EntityName) + "List" : null;
            ctx.HookDeclarations.Add($"const {ctrl} = useMemo(() => new {type}<any>({{ {string.Join(", ", options)} }}), []);");
            ctx.HookDeclarations.Add(listVar is not null
                ? $"useEffect(() => {{ void {ctrl}.dataBind({listVar}); }}, [{ctrl}, {listVar}]);"
                : $"useEffect(() => {{ void {ctrl}.dataBind({MockRecords(seedFields.Concat(FieldRefs(item + edit + insert + header + footer)).Distinct().ToList())}); }}, [{ctrl}]);");
        }

        var pad = new string(' ', indent * 2);
        string Slot(string name, string body, string args) => body.Length == 0 ? string.Empty : $"\n{pad}  {name}={{({args}) => (<div>{body}</div>)}}";
        var slots = Slot("itemTemplate", item, "row: any") + Slot("editItemTemplate", edit, "row: any") + Slot("insertItemTemplate", insert, "row: any")
                    + Slot("emptyDataTemplate", empty, "") + Slot("headerTemplate", header, "") + Slot("footerTemplate", footer, "");
        return $"{pad}<{component} controller={{{ctrl}}}{slots} />";
    }

    private static string RenderDetailsOrFormView(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        if (UsesFormController(node, ctx)) return RenderFormWithController(node, ctx, indent);
        var pad = new string(' ', indent * 2);
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;
        var inner = RenderTableChildren(node.Children, ctx, indent + 1);
        return $"{pad}<div{idAttr} className=\"card mb-3 p-3\">\n{inner}\n{pad}</div>";
    }

    private static ControlNodeIr WithAttr(ControlNodeIr node, string key, string value)
    {
        if (node.Attributes.ContainsKey(key))
            return node;

        return new ControlNodeIr
        {
            Id = node.Id,
            TagName = node.TagName,
            Attributes = new Dictionary<string, string>(node.Attributes, StringComparer.OrdinalIgnoreCase) { [key] = value },
            Children = node.Children,
            RawContent = node.RawContent,
            Semantic = node.Semantic
        };
    }

    private static string FieldExpr(string field) => $"(typeof row !== 'undefined' ? (row as any)?.{field} : '') ?? ''";

    private static string RenderInput(ControlNodeIr node, GenerationContext ctx, string? fallbackHandler)
    {
        var type = node.Attributes.GetValueOrDefault("type", "text").ToLowerInvariant();
        var id = node.Id;
        var isValidId = !string.IsNullOrEmpty(id) && !id.Contains("<%") && ValidIdentifierRegex.IsMatch(id);
        var idAttr = isValidId ? $" id=\"{id}\"" : string.Empty;
        var disabled = node.Attributes.ContainsKey("disabled") ? " disabled" : string.Empty;

        switch (type)
        {
            case "password":
            case "text":
            case "email":
            case "tel":
            case "url":
            case "number":
            case "search":
            case "date":
            {
                var isHiddenStyle = (node.Attributes.TryGetValue("style", out var s) && 
                    (s.Contains("display:none", StringComparison.OrdinalIgnoreCase) || s.Contains("display: none", StringComparison.OrdinalIgnoreCase) || s.Contains("visibility:hidden", StringComparison.OrdinalIgnoreCase))) ||
                    string.Equals(node.Id, "UrlHash", StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(node.Id) && (node.Id.EndsWith("Hash", StringComparison.OrdinalIgnoreCase) || node.Id.EndsWith("Token", StringComparison.OrdinalIgnoreCase)));

                if (isHiddenStyle)
                {
                    string hiddenStateBinding = string.Empty;
                    if (isValidId)
                    {
                        var camelH = ReactProjectGenerator.ToCamel(id);
                        ctx.DeclareState(camelH, "string", "''");
                        hiddenStateBinding = $" value={{{camelH}}} onChange={{e => set{ReactProjectGenerator.ToPascal(camelH)}(e.target.value)}}";
                    }
                    return $"<input type=\"text\"{idAttr} className=\"form-control\" style={{{{ display: 'none' }}}}{hiddenStateBinding} />";
                }

                var placeholder = node.Attributes.TryGetValue("placeholder", out var ph) ? $" placeholder=\"{ph}\"" : string.Empty;
                var maxLength = node.Attributes.TryGetValue("maxlength", out var ml) ? $" maxLength={{{ml}}}" : string.Empty;
                string stateBinding = string.Empty;
                if (isValidId)
                {
                    var camel = ReactProjectGenerator.ToCamel(id);
                    var initVal = node.Attributes.TryGetValue("value", out var v)
                        ? (v.Contains("<%") ? "''" : $"'{EscapeJsString(v)}'")
                        : "''";
                    ctx.DeclareState(camel, "string", initVal);
                    var setter = "set" + ReactProjectGenerator.ToPascal(camel);
                    stateBinding = $" value={{{camel}}} onChange={{e => {setter}(e.target.value)}}";
                }
                else if (node.Attributes.TryGetValue("value", out var v))
                {
                    if (v.Contains("<%#") || v.Contains("<%="))
                    {
                        var evalMatch = Regex.Match(v, @"Eval\(\s*[""'](?<field>\w+)[""']", RegexOptions.IgnoreCase);
                        if (evalMatch.Success)
                        {
                            var field = ReactProjectGenerator.ToCamel(evalMatch.Groups["field"].Value);
                            stateBinding = $" defaultValue={{{FieldExpr(field)}}}";
                        }
                        else
                        {
                            stateBinding = " defaultValue=\"\"";
                        }
                    }
                    else
                    {
                        stateBinding = $" defaultValue=\"{EscapeJsString(v)}\"";
                    }
                }
                var (wrapOpen, wrapClose) = ThemeStyles.InputWrap(ctx);
                return $"{wrapOpen}<input type=\"{type}\"{idAttr} {ThemeStyles.Input(ctx)}{stateBinding}{placeholder}{maxLength}{disabled} />{wrapClose}";
            }

            case "hidden":
            {
                string stateBinding = string.Empty;
                if (isValidId)
                {
                    var camel = ReactProjectGenerator.ToCamel(id);
                    var initVal = node.Attributes.TryGetValue("value", out var v)
                        ? (v.Contains("<%") ? "''" : $"'{EscapeJsString(v)}'")
                        : "''";
                    ctx.DeclareState(camel, "string", initVal);
                    stateBinding = $" value={{{camel}}}";
                }
                else if (node.Attributes.TryGetValue("value", out var v))
                {
                    if (v.Contains("<%#") || v.Contains("<%="))
                    {
                        var evalMatch = Regex.Match(v, @"Eval\(\s*[""'](?<field>\w+)[""']", RegexOptions.IgnoreCase);
                        if (evalMatch.Success)
                        {
                            var field = ReactProjectGenerator.ToCamel(evalMatch.Groups["field"].Value);
                            stateBinding = $" value={{{FieldExpr(field)}}}";
                        }
                        else
                        {
                            stateBinding = " value=\"\"";
                        }
                    }
                    else
                    {
                        stateBinding = $" value=\"{EscapeJsString(v)}\"";
                    }
                }
                return $"<input type=\"hidden\"{idAttr}{stateBinding} />";
            }

            case "checkbox":
            {
                string stateBinding = string.Empty;
                if (isValidId)
                {
                    var camel = ReactProjectGenerator.ToCamel(id);
                    var isChecked = node.Attributes.ContainsKey("checked") ? "true" : "false";
                    ctx.DeclareState(camel, "boolean", isChecked);
                    var setter = "set" + ReactProjectGenerator.ToPascal(camel);
                    stateBinding = $" checked={{{camel}}} onChange={{e => {setter}(e.target.checked)}}";
                }
                else if (node.Attributes.ContainsKey("checked"))
                {
                    stateBinding = " defaultChecked";
                }
                return $"<input type=\"checkbox\"{idAttr}{stateBinding}{disabled} />";
            }

            case "radio":
            {
                var group = node.Attributes.GetValueOrDefault("name", "radioGroup");
                var isValidGroup = !string.IsNullOrEmpty(group) && !group.Contains("<%") && ValidIdentifierRegex.IsMatch(group);
                var val = node.Attributes.GetValueOrDefault("value", isValidId ? id : "radioVal");
                if (val.Contains("<%")) val = "radioVal";
                string stateBinding = string.Empty;
                if (isValidGroup)
                {
                    var camelGroup = ReactProjectGenerator.ToCamel(group);
                    var initVal = node.Attributes.ContainsKey("checked") ? $"'{EscapeJsString(val)}'" : "''";
                    ctx.DeclareState(camelGroup, "string", initVal);
                    var setter = "set" + ReactProjectGenerator.ToPascal(camelGroup);
                    stateBinding = $" checked={{{camelGroup} === '{EscapeJsString(val)}'}} onChange={{() => {setter}('{EscapeJsString(val)}')}}";
                }
                return $"<input type=\"radio\"{idAttr} name=\"{group}\" value=\"{val}\"{stateBinding}{disabled} />";
            }

            case "file":
            {
                string stateBinding = string.Empty;
                if (isValidId)
                {
                    var camel = ReactProjectGenerator.ToCamel(id);
                    ctx.DeclareState(camel, "File | null", "null");
                    var setter = "set" + ReactProjectGenerator.ToPascal(camel);
                    stateBinding = $" onChange={{e => {setter}(e.target.files?.[0] ?? null)}}";
                }
                return $"<input type=\"file\"{idAttr}{stateBinding}{disabled} />";
            }

            case "button":
            case "submit":
            case "reset":
            {
                var text = EscapeJsxText(node.Attributes.GetValueOrDefault("value", type == "submit" ? "Submit" : "Button"));
                var isDestructive = DestructiveCommandNames.Contains(text);
                var handler = ResolveHtmlClickHandler(node, ctx, fallbackHandler);
                var onClick = !string.IsNullOrEmpty(handler) ? $" onClick={{{handler}}}" : string.Empty;
                return $"<button type=\"{type}\"{idAttr} {ThemeStyles.Button(ctx, isDestructive)}{onClick}{disabled}>{text}</button>";
            }

            default:
            {
                var placeholder = node.Attributes.TryGetValue("placeholder", out var ph) ? $" placeholder=\"{ph}\"" : string.Empty;
                return $"<input type=\"{type}\"{idAttr} {ThemeStyles.Input(ctx)}{placeholder}{disabled} />";
            }
        }
    }

    internal static string EscapeJsString(string s) =>
        // A JS string is shown as-is, so a markup entity (`&#187;`, `&nbsp;`) in the source text is decoded here.
        System.Net.WebUtility.HtmlDecode(s).Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "").Replace("\n", "\\n");

    internal static string EscapeJsComment(string s) => s.Replace("*/", "* /");

    internal static string ResolveIdAttr(ControlNodeIr node)
    {
        if (string.IsNullOrEmpty(node.Id)) return string.Empty;
        if (node.Id.Contains("<%"))
        {
            var match = Regex.Match(node.Id, @"<%[#=:]\s*(?<expr>[\s\S]*?)\s*%>");
            var expr = match.Success ? match.Groups["expr"].Value : node.Id;
            var translated = TagValidator.TranslateDataBindingExpression(expr);
            return $" id={{{translated}}}";
        }
        return $" id=\"{EscapeJsString(node.Id)}\"";
    }

    private static string ResolveHtmlClickHandler(ControlNodeIr node, GenerationContext ctx, string? fallbackHandler)
    {
        var handlerAttr = node.Attributes.Keys.FirstOrDefault(k => k.StartsWith("on", StringComparison.OrdinalIgnoreCase) && !string.Equals(k, "onclientclick", StringComparison.OrdinalIgnoreCase));
        if (handlerAttr is not null)
        {
            var raw = node.Attributes[handlerAttr].Trim().Trim('"', '\'', ';');
            if (!raw.Contains('(') && !raw.Contains(';'))
            {
                ctx.ReferencedHandlerNames.Add(raw);
                return raw;
            }
        }
        if (fallbackHandler is not null)
        {
            return fallbackHandler;
        }
        if (!string.IsNullOrEmpty(node.Id))
        {
            var handler = $"handle{ReactProjectGenerator.ToPascal(node.Id)}Click";
            ctx.ReferencedHandlerNames.Add(handler);
            return handler;
        }
        return "() => {}";
    }

    private static bool IsDataTable(ControlNodeIr tableNode)
    {
        return HasDescendantTag(tableNode, "th") || HasDescendantTag(tableNode, "thead");
    }

    private static bool HasDescendantTag(ControlNodeIr node, string tagName)
    {
        foreach (var child in node.Children)
        {
            if (string.Equals(child.TagName, tagName, StringComparison.OrdinalIgnoreCase))
                return true;
            if (HasDescendantTag(child, tagName))
                return true;
        }
        return false;
    }

    private static string RenderTable(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var pad = new string(' ', indent * 2);
        var idAttr = !string.IsNullOrEmpty(node.Id) ? $" id=\"{node.Id}\"" : string.Empty;

        var captionNodes = node.Children.Where(c =>
            string.Equals(c.TagName, "caption", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(c.RawContent) && Regex.IsMatch(c.RawContent, @"^\s*<caption\b", RegexOptions.IgnoreCase))).ToList();

        var colgroupNodes = node.Children.Where(c =>
            string.Equals(c.TagName, "colgroup", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(c.RawContent) && Regex.IsMatch(c.RawContent, @"^\s*<colgroup\b", RegexOptions.IgnoreCase))).ToList();

        var rowNodes = node.Children.Where(c => !captionNodes.Contains(c) && !colgroupNodes.Contains(c)).ToList();

        var captionJsx = captionNodes.Count > 0 ? string.Join("\n", captionNodes.Select(c =>
        {
            if (!string.IsNullOrEmpty(c.RawContent) && Regex.IsMatch(c.RawContent, @"^\s*<caption\b", RegexOptions.IgnoreCase))
            {
                return c.RawContent.Trim();
            }
            return ControlRenderer.Render(c, ctx, indent + 1);
        })) : string.Empty;

        var colgroupJsx = colgroupNodes.Count > 0 ? string.Join("\n", colgroupNodes.Select(c =>
        {
            if (!string.IsNullOrEmpty(c.RawContent) && Regex.IsMatch(c.RawContent, @"^\s*<colgroup\b", RegexOptions.IgnoreCase))
            {
                return c.RawContent.Trim();
            }
            return ControlRenderer.Render(c, ctx, indent + 1);
        })) : string.Empty;

        var hasSections = rowNodes.Any(c =>
            string.Equals(c.TagName, "tbody", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "thead", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "tfoot", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "htmltablesection", StringComparison.OrdinalIgnoreCase));

        string inner;
        if (!hasSections)
        {
            var syntheticTbody = new ControlNodeIr { TagName = "tbody", Children = rowNodes };
            inner = RenderTableSection(syntheticTbody, ctx, indent + 1);
        }
        else
        {
            var sb = new StringBuilder();
            var looseRows = new List<ControlNodeIr>();

            void FlushLooseRows()
            {
                if (looseRows.Count > 0)
                {
                    var syntheticTbody = new ControlNodeIr { TagName = "tbody", Children = new List<ControlNodeIr>(looseRows) };
                    var sectionContent = RenderTableSection(syntheticTbody, ctx, indent + 1);
                    if (!string.IsNullOrWhiteSpace(sectionContent))
                    {
                        sb.Append(sectionContent).Append('\n');
                    }
                    looseRows.Clear();
                }
            }

            foreach (var child in rowNodes)
            {
                var isSection = string.Equals(child.TagName, "tbody", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(child.TagName, "thead", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(child.TagName, "tfoot", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(child.TagName, "htmltablesection", StringComparison.OrdinalIgnoreCase);
                if (isSection)
                {
                    FlushLooseRows();
                    var rendered = ControlRenderer.Render(child, ctx, indent + 1);
                    if (!string.IsNullOrEmpty(rendered))
                    {
                        sb.Append(new string(' ', (indent + 1) * 2)).Append(rendered).Append('\n');
                    }
                }
                else
                {
                    looseRows.Add(child);
                }
            }
            FlushLooseRows();
            inner = sb.ToString().TrimEnd('\n');
        }

        var prefixSb = new StringBuilder();
        if (!string.IsNullOrEmpty(captionJsx)) prefixSb.Append(new string(' ', (indent + 1) * 2)).Append(captionJsx.Trim()).Append('\n');
        if (!string.IsNullOrEmpty(colgroupJsx)) prefixSb.Append(new string(' ', (indent + 1) * 2)).Append(colgroupJsx.Trim()).Append('\n');

        string tableClass;
        if (node.Attributes.TryGetValue("class", out var cls) || node.Attributes.TryGetValue("className", out cls))
        {
            tableClass = $" className=\"{ControlRenderer.EscapeJsString(cls)}\"";
        }
        else
        {
            var isDataTable = IsDataTable(node);
            tableClass = isDataTable
                ? ThemeStyles.Table(ctx)
                : (ThemeStyles.IsBootstrap(ctx) ? " className=\"table table-borderless align-middle mb-3\"" : string.Empty);
        }

        return $"<table{idAttr}{tableClass}>\n{prefixSb}{inner}\n{pad}</table>";
    }

    private static string RenderCaption(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var inner = RenderTableChildren(node.Children, ctx, indent + 1);
        if (string.IsNullOrWhiteSpace(inner) && !string.IsNullOrWhiteSpace(node.RawContent))
        {
            inner = EscapeJsxText(node.RawContent.Trim());
        }
        var cls = node.Attributes.TryGetValue("class", out var c) ? $" className=\"{c}\"" : string.Empty;
        return $"<caption{cls}>{inner.Trim()}</caption>";
    }

    private static string RenderColGroup(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var inner = RenderTableChildren(node.Children, ctx, indent + 1);
        return $"<colgroup>\n{inner}\n</colgroup>";
    }

    private static string RenderCol(ControlNodeIr node)
    {
        var span = node.Attributes.TryGetValue("span", out var s) ? $" span={{{s}}}" : string.Empty;
        var width = node.Attributes.TryGetValue("width", out var w) ? $" width=\"{w}\"" : string.Empty;
        return $"<col{span}{width} />";
    }

    private static string RenderTableSection(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var tag = node.TagName.ToLowerInvariant();
        if (tag.StartsWith("htmltablesection")) tag = "tbody";
        var pad = new string(' ', indent * 2);
        var rowPad = new string(' ', (indent + 1) * 2);

        var isTbody = string.Equals(tag, "tbody", StringComparison.OrdinalIgnoreCase);
        if (!isTbody)
        {
            var inner = RenderTableChildren(node.Children, ctx, indent + 1);
            return $"<{tag}>\n{inner}\n{pad}</{tag}>";
        }

        var sb = new StringBuilder();
        foreach (var child in node.Children)
        {
            var childTag = child.TagName?.ToLowerInvariant() ?? string.Empty;
            var isTr = childTag == "tr" || childTag.StartsWith("htmltablerow");

            var isRepeaterWithTr = false;
            if (childTag is "asp:repeater" or "asp:datalist" or "asp:listview")
            {
                var itemNode = child.Children.FirstOrDefault(c => c.TagName.EndsWith("ItemTemplate", StringComparison.OrdinalIgnoreCase) && !c.TagName.EndsWith("AlternatingItemTemplate", StringComparison.OrdinalIgnoreCase) && !c.TagName.EndsWith("EditItemTemplate", StringComparison.OrdinalIgnoreCase));
                var itemBlocks = itemNode is not null ? ControlBlockBuilder.Build(itemNode.Children, ctx) : ControlBlockBuilder.Build(child.Children, ctx);
                var itemInnerJsx = JsxRenderer.RenderBlocks(itemBlocks, ctx, indent + 2).Trim();
                isRepeaterWithTr = itemInnerJsx.TrimStart().StartsWith("<tr", StringComparison.OrdinalIgnoreCase) ||
                                  (child.RawContent is not null && child.RawContent.Contains("<tr", StringComparison.OrdinalIgnoreCase));
            }

            var rendered = ControlRenderer.Render(child, ctx, indent + 1);
            if (string.IsNullOrWhiteSpace(rendered))
            {
                if (!string.IsNullOrWhiteSpace(child.RawContent))
                {
                    var raw = SanitizeRawHtmlForJsx(child.RawContent, ctx);
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        if (raw.TrimStart().StartsWith("<tr", StringComparison.OrdinalIgnoreCase))
                        {
                            sb.Append(rowPad).Append(raw.Trim()).Append('\n');
                        }
                        else
                        {
                            sb.Append(rowPad).Append("<tr>\n")
                              .Append(rowPad).Append("  <td colSpan={100}>\n")
                              .Append(rowPad).Append("    ").Append(raw.Trim()).Append('\n')
                              .Append(rowPad).Append("  </td>\n")
                              .Append(rowPad).Append("</tr>\n");
                        }
                    }
                }
                continue;
            }

            if (isTr || isRepeaterWithTr || rendered.TrimStart().StartsWith("<tr", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(rowPad).Append(rendered).Append('\n');
            }
            else
            {
                sb.Append(rowPad).Append("<tr>\n")
                  .Append(rowPad).Append("  <td colSpan={100}>\n")
                  .Append(rowPad).Append("    ").Append(rendered).Append('\n')
                  .Append(rowPad).Append("  </td>\n")
                  .Append(rowPad).Append("</tr>\n");
            }
        }

        return $"<{tag}>\n{sb.ToString().TrimEnd('\n')}\n{pad}</{tag}>";
    }

    private static string RenderTableRow(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var pad = new string(' ', indent * 2);
        var inner = RenderTableChildren(node.Children, ctx, indent + 1);
        return $"<tr>\n{inner}\n{pad}</tr>";
    }

    private static string RenderTableCell(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var tag = node.TagName.ToLowerInvariant();
        if (tag.StartsWith("htmltablecell")) tag = "td";

        if (node.Children.Count == 0)
        {
            var text = SanitizeRawHtmlForJsx(node.RawContent?.Trim() ?? string.Empty, ctx);
            return $"<{tag}>{text}</{tag}>";
        }
        var inner = RenderTableChildren(node.Children, ctx, indent + 1);
        if (!inner.Contains('\n'))
        {
            return $"<{tag}>{inner.Trim()}</{tag}>";
        }
        var pad = new string(' ', indent * 2);
        return $"<{tag}>\n{inner}\n{pad}</{tag}>";
    }

    private static string RenderSelect(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        string stateBinding = string.Empty;
        if (isValidId)
        {
            var camel = ReactProjectGenerator.ToCamel(node.Id);

            bool IsOption(ControlNodeIr c) =>
                string.Equals(c.TagName, "option", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.TagName, "asp:ListItem", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.TagName, "ListItem", StringComparison.OrdinalIgnoreCase);
            // With no selected option the browser (and WebForms) report the first one.
            var selectedOption = node.Children.FirstOrDefault(c => IsOption(c) && IsItemSelected(c))
                ?? node.Children.FirstOrDefault(IsOption);

            var initialValue = selectedOption is not null
                ? ResolveItemValue(selectedOption)
                : string.Empty;

            ctx.DeclareState(camel, "string", $"'{EscapeJsString(initialValue)}'");
            var setter = "set" + ReactProjectGenerator.ToPascal(camel);

            var handlerAttr = node.Attributes.Keys.FirstOrDefault(k =>
                string.Equals(k, "onchange", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(k, "OnSelectedIndexChanged", StringComparison.OrdinalIgnoreCase));

            if (handlerAttr is not null)
            {
                var rawHandler = node.Attributes[handlerAttr].Trim().Trim('"', '\'', ';');
                var cleanHandler = rawHandler.EndsWith("()") ? rawHandler[..^2].Trim() : rawHandler.Trim();
                if (!string.IsNullOrWhiteSpace(cleanHandler) && ValidIdentifierRegex.IsMatch(cleanHandler))
                {
                    ctx.ReferencedHandlerNames.Add(cleanHandler);
                    stateBinding = $" value={{{camel}}} onChange={{e => {{ {setter}(e.target.value); {cleanHandler}(); }}}}";
                }
                else
                {
                    stateBinding = $" value={{{camel}}} onChange={{e => {{ {setter}(e.target.value); /* {EscapeJsComment(rawHandler)} */ }}}}";
                }
            }
            else
            {
                stateBinding = $" value={{{camel}}} onChange={{e => {setter}(e.target.value)}}";
            }
        }
        var pad = new string(' ', indent * 2);
        var inner = RenderTableChildren(node.Children, ctx, indent + 1);
        var (wrapOpen, wrapClose) = ThemeStyles.InputWrap(ctx);
        return $"{wrapOpen}<select{idAttr} {ThemeStyles.Select(ctx)}{stateBinding}>\n{inner}\n{pad}</select>{wrapClose}";
    }

    private static string RenderOption(ControlNodeIr node)
    {
        var val = EscapeJsString(ResolveItemValue(node));
        var valAttr = !string.IsNullOrEmpty(val) ? $" value=\"{val}\"" : string.Empty;
        var rawText = ResolveItemText(node);
        var text = EscapeJsxText(rawText);
        return $"<option{valAttr}>{text}</option>";
    }

    private static string RenderTextArea(ControlNodeIr node, GenerationContext ctx)
    {
        var isValidId = !string.IsNullOrEmpty(node.Id) && !node.Id.Contains("<%") && ValidIdentifierRegex.IsMatch(node.Id);
        var idAttr = isValidId ? $" id=\"{node.Id}\"" : string.Empty;
        string stateBinding = string.Empty;
        if (isValidId)
        {
            var camel = ReactProjectGenerator.ToCamel(node.Id);
            ctx.DeclareState(camel, "string", "''");
            var setter = "set" + ReactProjectGenerator.ToPascal(camel);
            stateBinding = $" value={{{camel}}} onChange={{e => {setter}(e.target.value)}}";
        }
        var placeholder = node.Attributes.TryGetValue("placeholder", out var ph) ? $" placeholder=\"{ph}\"" : string.Empty;
        var rows = node.Attributes.TryGetValue("rows", out var r) ? $" rows={{{r}}}" : string.Empty;
        var cols = node.Attributes.TryGetValue("cols", out var c) ? $" cols={{{c}}}" : string.Empty;
        var (wrapOpen, wrapClose) = ThemeStyles.InputWrap(ctx);
        return $"{wrapOpen}<textarea{idAttr} {ThemeStyles.Input(ctx)}{stateBinding}{placeholder}{rows}{cols} />{wrapClose}";
    }

    private static string RenderButtonElement(ControlNodeIr node, GenerationContext ctx, int indent, string? fallbackHandler)
    {
        var idAttr = ResolveIdAttr(node);
        var type = node.Attributes.GetValueOrDefault("type", "button");
        var handler = ResolveHtmlClickHandler(node, ctx, fallbackHandler);
        var onClick = !string.IsNullOrEmpty(handler) ? $" onClick={{{handler}}}" : string.Empty;
        var disabled = node.Attributes.ContainsKey("disabled") ? " disabled" : string.Empty;
        var innerText = !string.IsNullOrWhiteSpace(node.RawContent) ? node.RawContent.Trim() : node.Attributes.GetValueOrDefault("value", "Button");
        var isDestructive = DestructiveCommandNames.Contains(innerText);

        var inner = node.Children.Count > 0
            ? RenderTableChildren(node.Children, ctx, indent + 1)
            : EscapeJsxText(innerText);

        return $"<button type=\"{type}\"{idAttr} {ThemeStyles.Button(ctx, isDestructive)}{onClick}{disabled}>{inner}</button>";
    }

    private static string RenderAnchor(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var href = node.Attributes.GetValueOrDefault("href", "#");
        if (href.Contains("<%"))
        {
            var resolveMatch = Regex.Match(href, @"ResolveUrl\(\s*[""'](?<url>[^""']+)[""']\s*\)", RegexOptions.IgnoreCase);
            if (resolveMatch.Success)
            {
                href = resolveMatch.Groups["url"].Value;
            }
            else
            {
                href = "#";
            }
        }
        var idAttr = ResolveIdAttr(node);
        var classAttr = node.Attributes.TryGetValue("class", out var cls) ? $" className=\"{cls}\"" : string.Empty;
        var inner = node.Children.Count > 0
            ? RenderTableChildren(node.Children, ctx, indent + 1)
            : (!string.IsNullOrWhiteSpace(node.RawContent) ? SanitizeRawHtmlForJsx(node.RawContent, ctx) : string.Empty);

        var resolvedRoute = RoutePathResolver.TryResolveInternalTarget(href, ctx.KnownPageRoutes);
        if (resolvedRoute is not null)
        {
            ctx.UsesRouterLink = true;
            return $"<Link to=\"{resolvedRoute}\"{idAttr}{classAttr}>{inner}</Link>";
        }

        if (href == "~" || href == "~/" || href == "/")
        {
            ctx.UsesRouterLink = true;
            return $"<Link to=\"/\"{idAttr}{classAttr}>{inner}</Link>";
        }

        return $"<a href=\"{href}\"{idAttr}{classAttr}>{inner}</a>";
    }

    private static string RenderHtmlImage(ControlNodeIr node)
    {
        var src = node.Attributes.GetValueOrDefault("src", "");
        if (src.Contains("<%"))
        {
            src = "#";
        }
        else if (src.StartsWith("~/"))
        {
            src = src[1..];
        }
        var alt = node.Attributes.GetValueOrDefault("alt", "");
        var idAttr = ResolveIdAttr(node);
        return $"<img src=\"{src}\" alt=\"{alt}\"{idAttr} />";
    }

    private static readonly HashSet<string> BlockElementTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "ul", "ol", "table", "thead", "tbody", "tfoot", "tr", "th", "td",
        "fieldset", "legend", "form", "h1", "h2", "h3", "h4", "h5", "h6", "hr",
        "blockquote", "pre", "section", "article", "aside", "header", "footer", "nav",
        "asp:validationsummary", "asp:panel", "asp:gridview", "asp:datalist", "asp:repeater",
        "asp:detailsview", "asp:formview", "asp:bulletedlist", "asp:wizard", "asp:multiview"
    };

    private static bool HasBlockDescendant(ControlNodeIr node)
    {
        foreach (var child in node.Children)
        {
            if (BlockElementTags.Contains(child.TagName) || child.TagName.StartsWith("ajax", StringComparison.OrdinalIgnoreCase))
                return true;
            if (HasBlockDescendant(child))
                return true;
        }
        if (!string.IsNullOrEmpty(node.RawContent))
        {
            if (Regex.IsMatch(node.RawContent, @"</?(?:div|ul|ol|table|fieldset|form|p|h[1-6]|hr|asp:ValidationSummary)\b", RegexOptions.IgnoreCase))
                return true;
        }
        return false;
    }

    private static string RenderGenericHtmlContainer(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        var tag = node.TagName.ToLowerInvariant();
        if (tag.StartsWith("htmlgenericcontrol"))
        {
            tag = node.Attributes.GetValueOrDefault("tagname", "div").ToLowerInvariant();
        }
        var idAttr = ResolveIdAttr(node);
        string classAttr = string.Empty;
        if (node.Attributes.TryGetValue("class", out var cls) || node.Attributes.TryGetValue("className", out cls))
        {
            if (cls.Contains("<%"))
            {
                var match = Regex.Match(cls, @"<%[#=:]\s*(?<expr>[\s\S]*?)\s*%>");
                var expr = match.Success ? match.Groups["expr"].Value : cls;
                var translated = TagValidator.TranslateDataBindingExpression(expr, ctx);
                classAttr = $" className={{{translated}}}";
            }
            else
            {
                classAttr = $" className=\"{ControlRenderer.EscapeJsString(cls)}\"";
            }
        }

        var otherAttrsSb = new StringBuilder();
        foreach (var (key, val) in node.Attributes)
        {
            if (string.Equals(key, "id", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "class", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "className", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "tagname", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "runat", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // WebForms Visible server attribute
            if (string.Equals(key, "visible", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(node.Id) && ctx.ControlStateModels.TryGetValue(node.Id, out var visModel) && ctx.DeclaredStateVars.Contains(visModel.CamelId))
                {
                    // Code-behind changes this element's visibility (`divEdit.Visible = ...`): it follows the state model, not the initial markup.
                    otherAttrsSb.Append($" style={{{{ display: {visModel.CamelId}.visible ? undefined : 'none' }}}}");
                }
                else if (val.Equals("false", StringComparison.OrdinalIgnoreCase))
                {
                    otherAttrsSb.Append(" style={{ display: 'none' }}");
                }
                else if (val.Contains("<%"))
                {
                    var match = Regex.Match(val, @"<%[#=:]\s*(?<expr>[\s\S]*?)\s*%>");
                    var expr = match.Success ? match.Groups["expr"].Value : val;
                    var translated = TagValidator.TranslateDataBindingExpression(expr, ctx);
                    otherAttrsSb.Append($" style={{{{ display: ({translated}) ? undefined : 'none' }}}}");
                }
                continue;
            }

            // Label 'for' -> 'htmlFor' and JSX attribute renames
            var attrKey = key;
            if (string.Equals(key, "for", StringComparison.OrdinalIgnoreCase))
            {
                attrKey = "htmlFor";
            }
            else if (string.Equals(key, "tabindex", StringComparison.OrdinalIgnoreCase))
            {
                attrKey = "tabIndex";
            }
            else if (string.Equals(key, "readonly", StringComparison.OrdinalIgnoreCase))
            {
                attrKey = "readOnly";
            }

            // Strip deprecated layout attributes from div/p/containers
            if (string.Equals(key, "align", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if ((string.Equals(key, "width", StringComparison.OrdinalIgnoreCase) || string.Equals(key, "height", StringComparison.OrdinalIgnoreCase)) &&
                (tag == "div" || tag == "p" || tag == "span" || tag == "section"))
            {
                continue;
            }

            // Ignore inline string styles (keep only display:none)
            if (string.Equals(key, "style", StringComparison.OrdinalIgnoreCase))
            {
                if (val.Contains("display:none", StringComparison.OrdinalIgnoreCase) || val.Contains("display: none", StringComparison.OrdinalIgnoreCase))
                {
                    otherAttrsSb.Append(" style={{ display: 'none' }}");
                }
                continue;
            }

            // Strip legacy inline string event handlers
            if (key.StartsWith("on", StringComparison.OrdinalIgnoreCase) && !val.Contains("=>"))
            {
                continue;
            }

            // Boolean attributes in JSX
            if (string.Equals(attrKey, "disabled", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attrKey, "checked", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attrKey, "required", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attrKey, "selected", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attrKey, "hidden", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attrKey, "readOnly", StringComparison.OrdinalIgnoreCase))
            {
                if (val.Equals("false", StringComparison.OrdinalIgnoreCase))
                {
                    otherAttrsSb.Append($" {attrKey}={{false}}");
                    continue;
                }
                if (val.Equals("true", StringComparison.OrdinalIgnoreCase) || string.Equals(val, key, StringComparison.OrdinalIgnoreCase))
                {
                    otherAttrsSb.Append($" {attrKey}={{true}}");
                    continue;
                }
            }

            if (val.Contains("<%"))
            {
                var match = Regex.Match(val, @"<%[#=:]\s*(?<expr>[\s\S]*?)\s*%>");
                var expr = match.Success ? match.Groups["expr"].Value : val;
                var translated = TagValidator.TranslateDataBindingExpression(expr, ctx);
                if (string.Equals(attrKey, "id", StringComparison.OrdinalIgnoreCase))
                {
                    otherAttrsSb.Append($" {attrKey}={{String({translated})}}");
                }
                else
                {
                    otherAttrsSb.Append($" {attrKey}={{{translated}}}");
                }
            }
            else if (!string.IsNullOrEmpty(val))
            {
                otherAttrsSb.Append($" {attrKey}=\"{ControlRenderer.EscapeJsString(val)}\"");
            }
        }
        var otherAttrs = otherAttrsSb.ToString();

        // In HTML5, <p> cannot enclose block elements (div, ul, table, etc.) or another <p>.
        // Promote <p> to <div className="mb-3"> (or <div>) if block elements are present.
        if (tag == "p" && HasBlockDescendant(node))
        {
            tag = "div";
            if (string.IsNullOrEmpty(classAttr))
            {
                classAttr = " className=\"mb-3\"";
            }
        }

        if (node.Children.Count == 0 && string.IsNullOrWhiteSpace(node.RawContent))
        {
            if (TagValidator.IsVoidTag(tag))
            {
                return $"<{tag}{idAttr}{classAttr}{otherAttrs} />";
            }
            return $"<{tag}{idAttr}{classAttr}{otherAttrs}></{tag}>";
        }
        var inner = node.Children.Count > 0
            ? RenderTableChildren(node.Children, ctx, indent + 1)
            : (!string.IsNullOrWhiteSpace(node.RawContent) ? SanitizeRawHtmlForJsx(node.RawContent, ctx) : string.Empty);
        if (!inner.Contains('\n'))
        {
            return $"<{tag}{idAttr}{classAttr}{otherAttrs}>{inner.Trim()}</{tag}>";
        }
        var pad = new string(' ', indent * 2);
        return $"<{tag}{idAttr}{classAttr}{otherAttrs}>\n{inner}\n{pad}</{tag}>";
    }

    private static readonly HashSet<string> TrackedContainerTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "table", "thead", "tbody", "tfoot", "tr", "td", "th", "fieldset", "div", "ul", "ol", "li", "span", "p"
    };

    private static readonly Regex HtmlTagPattern = new(@"<(?<close>/)?(?<tag>[a-zA-Z][a-zA-Z0-9]*)(?:\s+(?:""[^""]*""|'[^']*'|[^>""'])*?)?\s*(?<selfclose>/?)>", RegexOptions.Singleline | RegexOptions.Compiled);

    private static string HealOrphanClosingTags(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return html;
        }

        var openStack = new Stack<string>();

        var healed = HtmlTagPattern.Replace(html, m =>
        {
            var tag = m.Groups["tag"].Value;
            if (!TrackedContainerTags.Contains(tag))
            {
                return m.Value;
            }

            var isClose = m.Groups["close"].Success;
            var isSelfClose = m.Groups["selfclose"].Value == "/";

            if (isClose)
            {
                if (openStack.Count == 0 || !openStack.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)))
                {
                    // Orphan closing tag — drop it
                    return string.Empty;
                }
                // Pop until we find matching tag
                while (openStack.Count > 0)
                {
                    var top = openStack.Pop();
                    if (string.Equals(top, tag, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }
                return m.Value;
            }
            else if (!isSelfClose && !TagValidator.IsVoidTag(tag))
            {
                openStack.Push(tag);
                return m.Value;
            }

            return m.Value;
        });

        if (openStack.Count > 0)
        {
            var closeSb = new StringBuilder(healed);
            while (openStack.Count > 0)
            {
                closeSb.Append($"</{openStack.Pop()}>");
            }
            healed = closeSb.ToString();
        }

        return healed;
    }

    internal static string SanitizeRawHtmlForJsx(string raw, GenerationContext? ctx = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        // 0. Pre-validate and heal markup (expand illegal self-closing tags, normalize &nbsp;-&nbsp;, etc.)
        raw = TagValidator.ValidateAndHealMarkup(raw);

        // 1. Strip ASP.NET server comments <%-- ... --%>
        raw = Regex.Replace(raw, @"<%--[\s\S]*?--%>", string.Empty);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        // 2. Stash <script>, <style>, and HTML comments behind opaque placeholders
        // so that subsequent regex passes (for <%= %>, <%# %>, void elements, JSX escaping)
        // never mutate or insert nested comments into them.
        var scriptPlaceholders = new List<string>();
        raw = Regex.Replace(raw, @"<script(?:\s+(?:""[^""]*""|'[^']*'|[^>""'])*?)?(?:/>|>(?<body>.*?)</script\s*>)", m =>
        {
            var body = m.Groups["body"].Value.Trim().Replace("*/", "* /");
            var comment = string.IsNullOrWhiteSpace(body)
                ? "{/* <script> omitted */}"
                : $"{{/* <script>\n{body}\n</script> */}}";
            var token = $"__WFM_SCRIPT_BLOCK_{scriptPlaceholders.Count}__";
            scriptPlaceholders.Add(comment);
            return token;
        }, RegexOptions.IgnoreCase | RegexOptions.Singleline);

        var stylePlaceholders = new List<string>();
        raw = Regex.Replace(raw, @"<style[^>]*>(?<css>[\s\S]*?)</style>", m =>
        {
            var css = m.Groups["css"].Value.Trim().Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "").Replace("\n", "\\n");
            var styleTag = $"<style dangerouslySetInnerHTML={{{{ __html: '{css}' }}}} />";
            var token = $"__WFM_STYLE_BLOCK_{stylePlaceholders.Count}__";
            stylePlaceholders.Add(styleTag);
            return token;
        }, RegexOptions.IgnoreCase);

        var commentPlaceholders = new List<string>();
        raw = Regex.Replace(raw, @"<!--([\s\S]*?)-->", m =>
        {
            var commentBody = m.Groups[1].Value.Replace("*/", "* /");
            var token = $"__WFM_COMMENT_BLOCK_{commentPlaceholders.Count}__";
            commentPlaceholders.Add($"{{/*{commentBody}*/}}");
            return token;
        });

        // 2b. Stash legacy multimedia / plugin tags (Flash, ActiveX, applets) as preserved review comments
        raw = Regex.Replace(raw, @"<object\b[\s\S]*?</object>", m =>
        {
            var token = $"__WFM_COMMENT_BLOCK_{commentPlaceholders.Count}__";
            commentPlaceholders.Add($"{{/* Legacy <OBJECT> (Flash/ActiveX) omitted — not supported in modern React:\n{m.Value.Replace("*/", "* /")}\n*/}}");
            return token;
        }, RegexOptions.IgnoreCase);

        raw = Regex.Replace(raw, @"<embed\b[\s\S]*?(?:/>|</embed>|>)", m =>
        {
            var token = $"__WFM_COMMENT_BLOCK_{commentPlaceholders.Count}__";
            commentPlaceholders.Add($"{{/* Legacy <EMBED> omitted: {m.Value.Replace("*/", "* /")} */}}");
            return token;
        }, RegexOptions.IgnoreCase);

        raw = Regex.Replace(raw, @"<param\b[\s\S]*?(?:/>|</param>|>)", string.Empty, RegexOptions.IgnoreCase);
        raw = Regex.Replace(raw, @"<applet\b[\s\S]*?</applet>", string.Empty, RegexOptions.IgnoreCase);
        raw = Regex.Replace(raw, @"<marquee\b[\s\S]*?</marquee>", string.Empty, RegexOptions.IgnoreCase);

        // 3. Handle ASP.NET attribute data-binding: attr="<%# ... %>" or attr='<%# ... %>'
        // e.g. defaultValue="<%# Eval("Price","{0:n}") %>" or value='<%# Eval("StateCode") %>' or XPath("./@admin")
        raw = Regex.Replace(raw, @"(?<attr>\b[\w-]+)=(?<q>[""'])<%[#=:]\s*(?<expr>[\s\S]*?)\s*%>(\k<q>)?", m =>
        {
            var attr = m.Groups["attr"].Value;
            if (string.Equals(attr, "class", StringComparison.OrdinalIgnoreCase))
            {
                attr = "className";
            }
            var expr = m.Groups["expr"].Value.Trim();

            var resolveMatch = Regex.Match(expr, @"ResolveUrl\(\s*[""'](?<url>[^""']+)[""']\s*\)", RegexOptions.IgnoreCase);
            if (resolveMatch.Success)
            {
                var url = resolveMatch.Groups["url"].Value;
                var resolved = ctx is not null ? (RoutePathResolver.TryResolveInternalTarget(url, ctx.KnownPageRoutes) ?? "/default") : "/default";
                return $"{attr}=\"{resolved}\"";
            }

            var translated = TagValidator.TranslateDataBindingExpression(expr, ctx);
            if (translated != expr && !string.IsNullOrWhiteSpace(translated))
            {
                return $"{attr}={{{translated}}}";
            }
            if (translated.Contains("(row as any)") || translated.StartsWith("(typeof row"))
            {
                return $"{attr}={{{translated}}}";
            }
            if (string.Equals(attr, "href", StringComparison.OrdinalIgnoreCase))
            {
                return "href=\"#\"";
            }
            return $"{attr}=\"\"";
        });

        // 4. Handle ASP.NET content expressions: <%# ... %>, <%= ... %>, <%: ... %>
        raw = Regex.Replace(raw, @"<%[#=:]\s*(?<expr>[\s\S]*?)\s*%>", m =>
        {
            var expr = m.Groups["expr"].Value.Trim();

            var resolveMatch = Regex.Match(expr, @"ResolveUrl\(\s*[""'](?<url>[^""']+)[""']\s*\)", RegexOptions.IgnoreCase);
            if (resolveMatch.Success)
            {
                var url = resolveMatch.Groups["url"].Value;
                var resolved = ctx is not null ? (RoutePathResolver.TryResolveInternalTarget(url, ctx.KnownPageRoutes) ?? "/default") : "/default";
                return resolved;
            }

            if (expr.Contains("CurrentUser", StringComparison.OrdinalIgnoreCase) || expr.Contains("User.Identity", StringComparison.OrdinalIgnoreCase))
            {
                return "{'Admin'}";
            }

            var translated = TagValidator.TranslateDataBindingExpression(expr, ctx);
            if (translated != expr && !string.IsNullOrWhiteSpace(translated))
            {
                var token = $"__WFM_COMMENT_BLOCK_{commentPlaceholders.Count}__";
                commentPlaceholders.Add(TagValidator.AsTextChild(translated));
                return token;
            }
            if (translated.Contains("(row as any)") || translated.StartsWith("(typeof row"))
            {
                var token = $"__WFM_COMMENT_BLOCK_{commentPlaceholders.Count}__";
                commentPlaceholders.Add($"{{{translated}}}");
                return token;
            }

            if (ctx is not null)
            {
                var camel = ReactProjectGenerator.ToCamel(expr);
                if (ctx.KnownMemberStateNames.Contains(camel) || ctx.DeclaredStateVars.Contains(camel))
                {
                    var token = $"__WFM_COMMENT_BLOCK_{commentPlaceholders.Count}__";
                    commentPlaceholders.Add($"{{{camel}}}");
                    return token;
                }
            }

            var commentToken = $"__WFM_COMMENT_BLOCK_{commentPlaceholders.Count}__";
            commentPlaceholders.Add($"{{/* {EscapeJsxComment(expr)} */}}");
            return commentToken;
        });

        // 5. Handle any remaining server blocks <% ... %>
        raw = Regex.Replace(raw, @"<%[\s\S]*?%>", m =>
        {
            var token = $"__WFM_COMMENT_BLOCK_{commentPlaceholders.Count}__";
            commentPlaceholders.Add($"{{/* {EscapeJsxComment(m.Value.Trim())} */}}");
            return token;
        });

        // 5a. Remove any leftover ASP.NET server opening or closing tags that cannot exist in JSX
        raw = Regex.Replace(raw, @"</?(?:asp:[A-Za-z0-9_]+|[A-Za-z0-9_]+Template|[A-Za-z0-9_]+Style)(?:\s+[^>]*?)?>", string.Empty, RegexOptions.IgnoreCase);

        // 5b. Heal orphan closing tags and unclosed containers in this HTML snippet
        raw = HealOrphanClosingTags(raw);

        // 5b-1. Heal tables lacking <tbody> (wrap direct <tr> children in <tbody>)
        raw = TagValidator.HealTableStructure(raw);

        // 5b-2. Heal paragraph containers enclosing block elements
        raw = TagValidator.HealParagraphBlockNesting(raw);

        // 5c. Convert obsolete <font color="..."> tags to <span style={{ color: "..." }}>
        raw = Regex.Replace(raw, @"<font\s+color=(?:""([^""]*)""|'([^']*)'|([^\s>]+))([^>]*)>", m =>
        {
            var color = m.Groups[1].Success ? m.Groups[1].Value : (m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
            var rest = m.Groups[4].Value;
            return $"<span style={{{{ color: '{ControlRenderer.EscapeJsString(color)}' }}}}{rest}>";
        }, RegexOptions.IgnoreCase);
        raw = Regex.Replace(raw, @"<font([^>]*)>", "<span$1>", RegexOptions.IgnoreCase);
        raw = Regex.Replace(raw, @"</font>", "</span>", RegexOptions.IgnoreCase);

        // 5d. Remove obsolete align attribute from all tags for JSX compliance
        raw = Regex.Replace(raw, @"\s+align=(?:""[^""]*""|'[^']*'|[^\s>]+)", string.Empty, RegexOptions.IgnoreCase);

        // 5d-1. Remove width and height from div, p, span
        raw = Regex.Replace(raw, @"(<(?:div|p|span|section|header|footer|nav|main|ul|ol|li)\b[^>]*?)\s+width=(?:""[^""]*""|'[^']*'|[^\s>]+)", "$1", RegexOptions.IgnoreCase);
        raw = Regex.Replace(raw, @"(<(?:div|p|span|section|header|footer|nav|main|ul|ol|li)\b[^>]*?)\s+height=(?:""[^""]*""|'[^']*'|[^\s>]+)", "$1", RegexOptions.IgnoreCase);

        // 5d-2. Heal WebForms Visible server attribute
        // An element whose visibility code-behind changes (`divEdit.Visible = ...`) follows its state model instead of staying hidden.
        raw = Regex.Replace(raw, @"<(?<tag>[A-Za-z][\w:]*)(?<before>[^<>]*?)\s+\b[Vv]isible=(?:""false""|'false')(?<after>[^<>]*)>", m =>
        {
            var idMatch = Regex.Match(m.Value, @"\bid=(?:""(?<id>[^""]+)""|'(?<id>[^']+)')", RegexOptions.IgnoreCase);
            if (idMatch.Success && ctx.ControlStateModels.TryGetValue(idMatch.Groups["id"].Value, out var model) && ctx.DeclaredStateVars.Contains(model.CamelId))
                return $"<{m.Groups["tag"].Value}{m.Groups["before"].Value} style={{{{ display: {model.CamelId}.visible ? undefined : 'none' }}}}{m.Groups["after"].Value}>";
            return m.Value;
        }, RegexOptions.IgnoreCase);
        raw = Regex.Replace(raw, @"\s+\b[Vv]isible=(?:""false""|'false')", " style={{ display: 'none' }}", RegexOptions.IgnoreCase);
        raw = Regex.Replace(raw, @"\s+\b[Vv]isible=(?:""true""|'true')", string.Empty, RegexOptions.IgnoreCase);

        // 5d-3. Convert for= to htmlFor=, tabindex to tabIndex
        raw = Regex.Replace(raw, @"\bfor=(?<q>[""'])(?<val>[^""']*)\k<q>", "htmlFor=\"${val}\"");
        raw = Regex.Replace(raw, @"\btabindex=(?<q>[""'])(?<val>[^""']*)\k<q>", "tabIndex=\"${val}\"", RegexOptions.IgnoreCase);

        // 5d-4. Convert boolean attributes
        raw = Regex.Replace(raw, @"\s+\b(?<attr>disabled|checked|required|selected|hidden|readOnly)=(?:""false""|'false')", " ${attr}={false}", RegexOptions.IgnoreCase);
        raw = Regex.Replace(raw, @"\s+\b(?<attr>disabled|checked|required|selected|hidden|readOnly)=(?:""true""|'true')", " ${attr}={true}", RegexOptions.IgnoreCase);

        // 5d-5. Strip legacy string event handlers
        raw = Regex.Replace(raw, @"\s+\bon[a-zA-Z]+=(?:""[^""]*""|'[^']*')", string.Empty, RegexOptions.IgnoreCase);

        // 5e. Remove obsolete or invalid string style attributes from HTML tags (in JSX style must be an object)
        raw = Regex.Replace(raw, @"\s+style=(?:""[^""]*""|'[^']*')", string.Empty, RegexOptions.IgnoreCase);

        // 6. Ensure HTML void elements self-close in JSX (e.g. <hr> -> <hr />, <br> -> <br />)
        raw = Regex.Replace(raw, @"<(hr|br|img|input)([^>]*?)(?<!/)>", "<$1$2 />", RegexOptions.IgnoreCase);

        // 7. Convert class= to className= for standard HTML tags
        raw = Regex.Replace(raw, @"\bclass=""([^""]*)""", "className=\"$1\"");
        raw = Regex.Replace(raw, @"\bclass='([^']*)'", "className=\"$1\"");

        // 8. Escape bare '<' not starting an HTML tag or comment
        raw = Regex.Replace(raw, @"<(?![a-zA-Z/!])", "&lt;");

        // 9. Escape bare '>', '{', '}' in text between tags so JSX parser doesn't error
        // Use a tag regex that handles quotes inside attributes so that > inside attribute values (e.g. data-bind="len > 0") is not mistaken for a tag boundary.
        var tagRegex = new Regex(@"<(?:""[^""]*""|'[^']*'|[^'"">])+>", RegexOptions.Singleline);
        var lastIdx = 0;
        var resultSb = new StringBuilder();
        foreach (Match match in tagRegex.Matches(raw))
        {
            if (match.Index > lastIdx)
            {
                var text = raw.Substring(lastIdx, match.Index - lastIdx);
                resultSb.Append(EscapeJsxTextInHtml(text));
            }
            resultSb.Append(match.Value);
            lastIdx = match.Index + match.Length;
        }
        if (lastIdx < raw.Length)
        {
            resultSb.Append(EscapeJsxTextInHtml(raw.Substring(lastIdx)));
        }
        raw = resultSb.ToString();

        // 10. Restore stashed blocks
        for (var i = 0; i < scriptPlaceholders.Count; i++)
        {
            raw = raw.Replace($"__WFM_SCRIPT_BLOCK_{i}__", scriptPlaceholders[i]);
        }
        for (var i = 0; i < stylePlaceholders.Count; i++)
        {
            raw = raw.Replace($"__WFM_STYLE_BLOCK_{i}__", stylePlaceholders[i]);
        }
        for (var i = 0; i < commentPlaceholders.Count; i++)
        {
            raw = raw.Replace($"__WFM_COMMENT_BLOCK_{i}__", commentPlaceholders[i]);
        }

        return raw.Trim();
    }

    private static string EscapeJsxTextInHtml(string text)
    {
        if (!text.Contains('>') && !text.Contains('{') && !text.Contains('}'))
        {
            return text;
        }
        return Regex.Replace(text, @"__WFM_[A-Z_0-9]+__|(?<jsx>\{\s*/\*[\s\S]*?\*/\s*\}|\{\s*\(typeof row[\s\S]*?\)\s*\?\?\s*''\s*\}|\{[^{}]*\})|(?<gt>>)|(?<open>\{)|(?<close>\})", match =>
        {
            if (match.Groups["jsx"].Success) return match.Value;
            if (match.Groups["gt"].Success) return "&gt;";
            if (match.Groups["open"].Success) return "&#123;";
            if (match.Groups["close"].Success) return "&#125;";
            return match.Value;
        });
    }

    private static string RenderTableChildren(List<ControlNodeIr> children, GenerationContext ctx, int indent)
    {
        var sb = new StringBuilder();
        var pad = new string(' ', indent * 2);
        foreach (var child in children)
        {
            if (!string.IsNullOrEmpty(child.TagName))
            {
                var rendered = ControlRenderer.Render(child, ctx, indent);
                if (!string.IsNullOrEmpty(rendered))
                {
                    sb.Append(pad).Append(rendered).Append('\n');
                }
            }
            else if (!string.IsNullOrWhiteSpace(child.RawContent))
            {
                var sanitized = SanitizeRawHtmlForJsx(child.RawContent, ctx);
                if (!string.IsNullOrWhiteSpace(sanitized))
                {
                    sb.Append(pad).Append(sanitized).Append('\n');
                }
            }
        }
        return sb.ToString().TrimEnd('\n');
    }

    private static bool HasRepeaterTemplates(ControlNodeIr node) =>
        node.Children.Any(c => IsRepeaterTemplateTag(c.TagName));

    private static bool IsRepeaterTemplateTag(string tagName) =>
        tagName.EndsWith("Template", StringComparison.OrdinalIgnoreCase);

    private static string RenderRepeaterFallback(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        if (HasRepeaterTemplates(node))
        {
            // DataList (not table-row templates) goes through the library's DataList control when packages are vendored.
            var useDataList = ctx.UsesPackages
                              && node.TagName.EndsWith("DataList", StringComparison.OrdinalIgnoreCase)
                              && !(node.RawContent?.Contains("<tr", StringComparison.OrdinalIgnoreCase) ?? false);
            if (useDataList)
            {
                ctx.WfExtraImports.Add("DataListController");
                ctx.WfExtraImports.Add("WebFormsDataList");
            }
            else
            {
                ctx.UsesWebFormsRepeater = true;
            }
            var id = !string.IsNullOrEmpty(node.Id) ? node.Id : "repeater";
            var baseCtrlVar = ReactProjectGenerator.ToCamel(id) + "Controller";
            var ctrlVar = ctx.GetUniqueControllerVar(baseCtrlVar);
            var entity = ctx.EntityName ?? "any";
            var entityCamel = ctx.EntityName is not null ? ReactProjectGenerator.ToCamel(ctx.EntityName) : null;
            var listVar = entityCamel is not null ? entityCamel + "List" : null;
            var keyField = ctx.ModelFields.Count > 0 ? ctx.ModelFields[0].CamelName : "id";

            var hookSb = new StringBuilder();
            hookSb.AppendLine($"const {ctrlVar} = useMemo(() => {{");
            hookSb.AppendLine($"    const ctrl = new {(useDataList ? "DataListController" : "RepeaterController")}<{entity}>({{");
            hookSb.AppendLine($"      id: '{id}',");
            hookSb.AppendLine($"      dataKeyField: '{keyField}' as any,");
            if (!useDataList) hookSb.AppendLine($"      itemHeaderVisible: false,");
            hookSb.AppendLine($"    }});");
            if (listVar is not null)
            {
                hookSb.AppendLine($"    void ctrl.dataBind({listVar});");
            }
            else if (ctx.PageName.Contains("Menu", StringComparison.OrdinalIgnoreCase) || ctx.PageName.Contains("Nav", StringComparison.OrdinalIgnoreCase))
            {
                var navItems = RoutePathResolver.GetTopLevelNavItems(ctx.KnownPageRoutes);
                if (navItems.Count > 0)
                {
                    var itemsJson = string.Join(", ", navItems.Select((n, idx) => $"{{ id: '{idx + 1}', text: '{EscapeJsString(n.Label)}', url: '{n.Route}' }}"));
                    hookSb.AppendLine($"    void ctrl.dataBind([{itemsJson}] as any);");
                }
            }
            hookSb.AppendLine($"    return ctrl;");
            hookSb.Append($"  }}, [{(listVar is not null ? listVar : "")}]);");
            if (listVar is not null)
            {
                hookSb.Append($"\n  useEffect(() => {{ void {ctrlVar}.dataBind({listVar}); }}, [{ctrlVar}, {listVar}]);");
            }

            ctx.HookDeclarations.Add(hookSb.ToString());

            var headerNode = node.Children.FirstOrDefault(c => c.TagName.EndsWith("HeaderTemplate", StringComparison.OrdinalIgnoreCase));
            var itemNode = node.Children.FirstOrDefault(c => c.TagName.EndsWith("ItemTemplate", StringComparison.OrdinalIgnoreCase) && !c.TagName.EndsWith("AlternatingItemTemplate", StringComparison.OrdinalIgnoreCase) && !c.TagName.EndsWith("EditItemTemplate", StringComparison.OrdinalIgnoreCase));
            var altNode = node.Children.FirstOrDefault(c => c.TagName.EndsWith("AlternatingItemTemplate", StringComparison.OrdinalIgnoreCase));
            var editNode = node.Children.FirstOrDefault(c => c.TagName.EndsWith("EditItemTemplate", StringComparison.OrdinalIgnoreCase));
            var separatorNode = node.Children.FirstOrDefault(c => c.TagName.EndsWith("SeparatorTemplate", StringComparison.OrdinalIgnoreCase));
            var footerNode = node.Children.FirstOrDefault(c => c.TagName.EndsWith("FooterTemplate", StringComparison.OrdinalIgnoreCase));

            var pad = new string(' ', indent * 2);
            var innerPad = new string(' ', (indent + 1) * 2);

            var headerJsx = headerNode is not null
                ? $"{innerPad}headerTemplate={{() => (\n{innerPad}  <div>{JsxRenderer.RenderBlocks(ControlBlockBuilder.Build(headerNode.Children, ctx), ctx, indent + 2).Trim()}</div>\n{innerPad})}}\n"
                : "";
            var separatorJsx = separatorNode is not null
                ? $"{innerPad}separatorTemplate={{() => (\n{innerPad}  <div>{JsxRenderer.RenderBlocks(ControlBlockBuilder.Build(separatorNode.Children, ctx), ctx, indent + 2).Trim()}</div>\n{innerPad})}}\n"
                : "";
            var footerJsx = footerNode is not null
                ? $"{innerPad}footerTemplate={{() => (\n{innerPad}  <div>{JsxRenderer.RenderBlocks(ControlBlockBuilder.Build(footerNode.Children, ctx), ctx, indent + 2).Trim()}</div>\n{innerPad})}}\n"
                : "";
            var itemBlocks = itemNode is not null ? ControlBlockBuilder.Build(itemNode.Children, ctx) : ControlBlockBuilder.Build(node.Children, ctx);
            var itemInnerJsx = JsxRenderer.RenderBlocks(itemBlocks, ctx, indent + 2).Trim();
            if (ctx.PageName.Contains("Menu", StringComparison.OrdinalIgnoreCase) || ctx.PageName.Contains("Nav", StringComparison.OrdinalIgnoreCase))
            {
                itemInnerJsx = "<Link to={(row as any).url || '/default'} className=\"nav-link\">{(row as any).text || (row as any).name || 'Link'}</Link>";
                ctx.UsesRouterLink = true;
            }

            var isTableRow = itemInnerJsx.TrimStart().StartsWith("<tr", StringComparison.OrdinalIgnoreCase) ||
                             (node.RawContent is not null && node.RawContent.Contains("<tr", StringComparison.OrdinalIgnoreCase));

            // Table-row templates can't sit inside the library's div-wrapped repeater: use the engine's fragment repeater.
            var repeaterTag = useDataList ? "WebFormsDataList" : (isTableRow ? "RepeaterRows" : "WebFormsRepeater");
            var selectedNode = node.Children.FirstOrDefault(c => c.TagName.EndsWith("SelectedItemTemplate", StringComparison.OrdinalIgnoreCase));
            var selectedJsx = useDataList && selectedNode is not null
                ? $"{innerPad}selectedItemTemplate={{(row: any, index: number) => (\n{innerPad}  <div>\n{innerPad}    {JsxRenderer.RenderBlocks(ControlBlockBuilder.Build(selectedNode.Children, ctx), ctx, indent + 2).Trim()}\n{innerPad}  </div>\n{innerPad})}}\n"
                : "";
            ctx.UsesRepeaterRows |= isTableRow;
            var asAttr = string.Empty;
            var emptyJsx = isTableRow
                ? $"{innerPad}emptyTemplate={{() => (\n{innerPad}  <tr>\n{innerPad}    <td colSpan={{100}} className=\"text-center text-muted py-2\">\n{innerPad}      {{{ctrlVar}.options.emptyText ?? \"No records found.\"}}\n{innerPad}    </td>\n{innerPad}  </tr>\n{innerPad})}}\n"
                : "";

            var itemTemplateContent = isTableRow
                ? $"{innerPad}  <>\n{innerPad}    {itemInnerJsx}\n{innerPad}  </>"
                : $"{innerPad}  <div>\n{innerPad}    {itemInnerJsx}\n{innerPad}  </div>";

            var altTemplateContent = altNode is not null
                ? (isTableRow
                    ? $"{innerPad}  <>\n{innerPad}    {JsxRenderer.RenderBlocks(ControlBlockBuilder.Build(altNode.Children, ctx), ctx, indent + 2).Trim()}\n{innerPad}  </>"
                    : $"{innerPad}  <div>\n{innerPad}    {JsxRenderer.RenderBlocks(ControlBlockBuilder.Build(altNode.Children, ctx), ctx, indent + 2).Trim()}\n{innerPad}  </div>")
                : "";
            var altJsx = altNode is not null
                ? $"{innerPad}alternatingItemTemplate={{(row: any, index: number) => (\n{altTemplateContent}\n{innerPad})}}\n"
                : "";

            var editTemplateContent = editNode is not null
                ? (isTableRow
                    ? $"{innerPad}  <>\n{innerPad}    {JsxRenderer.RenderBlocks(ControlBlockBuilder.Build(editNode.Children, ctx), ctx, indent + 2).Trim()}\n{innerPad}  </>"
                    : $"{innerPad}  <div>\n{innerPad}    {JsxRenderer.RenderBlocks(ControlBlockBuilder.Build(editNode.Children, ctx), ctx, indent + 2).Trim()}\n{innerPad}  </div>")
                : "";
            var editJsx = editNode is not null
                ? $"{innerPad}editItemTemplate={{(row: any, index: number, save: any, cancel: any) => (\n{editTemplateContent}\n{innerPad})}}\n"
                : "";

            return
                $"<{repeaterTag}\n" +
                $"{innerPad}controller={{{ctrlVar}}}\n" +
                asAttr +
                emptyJsx +
                headerJsx +
                $"{innerPad}itemTemplate={{(row: any, index: number) => (\n" +
                $"{itemTemplateContent}\n" +
                $"{innerPad})}}\n" +
                altJsx +
                selectedJsx +
                editJsx +
                separatorJsx +
                footerJsx +
                $"{pad}/>";
        }

        var blocks = ControlBlockBuilder.Build(node.Children, ctx);
        var inner = JsxRenderer.RenderBlocks(blocks, ctx, indent + 1).TrimEnd('\n');
        var closePad = new string(' ', indent * 2);

        // Only when THIS Repeater/DataList/ListView is the one whose Eval("Field") calls were
        // discovered in GridViewRenderer.DiscoverModel's pre-pass does it get a real .map() over
        // mock data — using the same `row` per-item variable name GridViewRenderer's own
        // .map((row) => ...) already establishes, so <%# Eval("Field") %> (translated by
        // InlineExpressions.TranslateDataBindExpression to `row.field`) resolves to something
        // real instead of an undeclared identifier. A Repeater with no Eval()-bound fields (or
        // one that lost the single-primary-entity race to an earlier GridView on the same page —
        // V1.0 supports one primary entity per page) keeps the old static single-item placeholder.
        if (ctx.ModelFields.Count > 0 && string.Equals(ctx.GridViewId, node.Id, StringComparison.Ordinal))
        {
            var entity = ctx.EntityName ?? "Record";
            var entityCamel = ReactProjectGenerator.ToCamel(entity);
            var listVar = entityCamel + "List";
            var keyField = ctx.ModelFields[0].CamelName;
            var innerPad = new string(' ', (indent + 1) * 2);
            return
                $"<div>\n" +
                $"{innerPad}{{{listVar}.map((row) => (\n" +
                $"{innerPad}  <div key={{row.{keyField}}}>\n{inner}\n{innerPad}  </div>\n" +
                $"{innerPad}))}}\n" +
                $"{closePad}</div>";
        }

        var fallbackPad = new string(' ', (indent + 1) * 2);
        return $"<div>{{/* {node.TagName}: V1.0 shows a single mock item */}}\n{fallbackPad}{{((row: any) => (\n{fallbackPad}  <div>\n{inner}\n{fallbackPad}  </div>\n{fallbackPad}))({{}})}}\n{closePad}</div>";
    }

    private static string RenderUnmapped(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        ctx.UnmappedTags.Add(node.TagName);
        var blocks = ControlBlockBuilder.Build(node.Children, ctx);
        var inner = JsxRenderer.RenderBlocks(blocks, ctx, indent + 1).TrimEnd('\n');
        var closePad = new string(' ', indent * 2);
        var body = string.IsNullOrWhiteSpace(inner) ? string.Empty : $"\n{inner}\n{closePad}";
        return $"<div data-unmapped=\"{node.TagName}\">{body}</div>";
    }
}

/// <summary>Model inference (Stage 6): walks an <c>asp:GridView</c>'s <c>asp:BoundField</c>
/// children generically — type is guessed from name/format-string shape, never from a hardcoded
/// field name.</summary>
internal static class GridViewRenderer
{
    /// <summary>Cheap pre-pass so <see cref="ModelInference"/> can resolve the entity name before
    /// the real JSX render happens — the GridView's own render output (e.g. "actorList") needs
    /// that name to already be known, not discovered mid-render.</summary>
    public static void DiscoverModel(IEnumerable<ControlNodeIr> nodes, GenerationContext ctx)
    {
        foreach (var node in nodes)
        {
            if (string.Equals(node.TagName, "asp:GridView", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(node.TagName, "asp:DataGrid", StringComparison.OrdinalIgnoreCase))
            {
                PopulateModelFields(node, ctx);
            }
            else if (RepeaterLikeTags.Contains(node.TagName))
            {
                TryPopulateModelFieldsFromEval(node, ctx);
            }
            DiscoverModel(node.Children, ctx);
        }
    }

    private static readonly HashSet<string> RepeaterLikeTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "asp:Repeater", "asp:DataList", "asp:ListView"
    };

    private static readonly Regex EvalFieldPattern = new(@"Eval\(\s*""(?<field>\w+)""", RegexOptions.Compiled);

    /// <summary>A Repeater/DataList/ListView has no BoundField columns — its per-item shape is only
    /// visible as <c>Eval("Field")</c> calls scattered through the template's raw markup. Discovered
    /// the same way a GridView's BoundFields are (Stage 6), just from a different IR shape, so a
    /// simple-Eval-bound Repeater gets the same real .map()-over-mock-data treatment a GridView gets
    /// (RenderRepeaterFallback) instead of a static single-item placeholder. Returns false (leaving
    /// <see cref="GenerationContext.GridViewId"/> untouched) when no Eval("Field") call is found, so
    /// a Repeater with only static markup keeps falling through to the old placeholder behavior.</summary>
    private static bool TryPopulateModelFieldsFromEval(ControlNodeIr node, GenerationContext ctx)
    {
        var fields = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectEvalFields(node, fields, seen);
        if (fields.Count == 0)
        {
            return false;
        }
        ctx.GridViewId ??= node.Id;
        foreach (var field in fields)
        {
            var camel = ReactProjectGenerator.ToCamel(field);
            if (!ctx.ModelFields.Any(m => string.Equals(m.CamelName, camel, StringComparison.OrdinalIgnoreCase)))
            {
                ctx.ModelFields.Add(new ModelField(camel, field, "string"));
            }
        }
        return true;
    }

    private static void CollectEvalFields(ControlNodeIr node, List<string> fields, HashSet<string> seen)
    {
        if (!string.IsNullOrEmpty(node.RawContent))
        {
            foreach (Match m in EvalFieldPattern.Matches(node.RawContent))
            {
                var field = m.Groups["field"].Value;
                if (seen.Add(field))
                {
                    fields.Add(field);
                }
            }
        }
        foreach (var child in node.Children)
        {
            CollectEvalFields(child, fields, seen);
        }
    }

    internal static IEnumerable<ControlNodeIr> GetColumnNodes(ControlNodeIr gridNode)
    {
        var direct = gridNode.Children.Where(c => IsColumnTag(c.TagName));
        var nested = gridNode.Children
            .Where(c => string.Equals(c.TagName, "Columns", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(c.TagName, "asp:Columns", StringComparison.OrdinalIgnoreCase))
            .SelectMany(c => c.Children.Where(child => IsColumnTag(child.TagName)));
        return direct.Concat(nested);
    }

    private static bool IsColumnTag(string tagName) =>
        string.Equals(tagName, "asp:BoundField", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tagName, "asp:BoundColumn", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tagName, "asp:TemplateField", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tagName, "asp:TemplateColumn", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tagName, "asp:CommandField", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tagName, "asp:ButtonField", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tagName, "asp:EditCommandColumn", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tagName, "asp:ButtonColumn", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tagName, "asp:HyperLinkField", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tagName, "asp:HyperLinkColumn", StringComparison.OrdinalIgnoreCase);

    private static void PopulateModelFields(ControlNodeIr node, GenerationContext ctx)
    {
        ctx.GridViewId ??= node.Id;
        var columns = GetColumnNodes(node);
        foreach (var bf in columns.Where(c =>
            string.Equals(c.TagName, "asp:BoundField", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.TagName, "asp:BoundColumn", StringComparison.OrdinalIgnoreCase)))
        {
            var dataField = bf.Attributes.GetValueOrDefault("DataField", "value");
            var camel = ReactProjectGenerator.ToCamel(dataField);
            if (!ctx.ModelFields.Any(m => string.Equals(m.CamelName, camel, StringComparison.OrdinalIgnoreCase)))
            {
                var headerText = bf.Attributes.GetValueOrDefault("HeaderText", dataField);
                var formatString = bf.Attributes.GetValueOrDefault("DataFormatString");
                ctx.ModelFields.Add(new ModelField(camel, headerText, InferType(dataField, formatString)));
            }
        }
        if (ctx.ModelFields.Count == 0)
        {
            TryPopulateModelFieldsFromEval(node, ctx);
        }
    }

    public static string Render(ControlNodeIr node, GenerationContext ctx, int indent)
    {
        PopulateModelFields(node, ctx);

        ctx.UsesWebFormsGridView = true;

        var actionColTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "asp:TemplateField", "asp:TemplateColumn",
            "asp:CommandField", "asp:ButtonField",
            "asp:EditCommandColumn", "asp:ButtonColumn"
        };
        var columns = GetColumnNodes(node).ToList();
        var templateFields = columns.Where(c => actionColTags.Contains(c.TagName)).ToList();
        var rowCommandHandler = node.Attributes.GetValueOrDefault("OnRowCommand") ?? node.Attributes.GetValueOrDefault("OnItemCommand");

        var id = !string.IsNullOrEmpty(node.Id) ? node.Id : "grid";
        var baseCtrlVar = ReactProjectGenerator.ToCamel(id) + "Controller";
        var ctrlVar = ctx.GetUniqueControllerVar(baseCtrlVar);
        var keyField = ctx.ModelFields.Count > 0 ? ctx.ModelFields[0].CamelName : "id";
        var entity = ctx.EntityName ?? "any";
        var entityCamel = ctx.EntityName is not null ? ReactProjectGenerator.ToCamel(ctx.EntityName) : null;
        var listVar = entityCamel is not null ? entityCamel + "List" : null;

        var allowPaging = string.Equals(node.Attributes.GetValueOrDefault("AllowPaging"), "true", StringComparison.OrdinalIgnoreCase);
        var allowSorting = string.Equals(node.Attributes.GetValueOrDefault("AllowSorting"), "true", StringComparison.OrdinalIgnoreCase);
        var pageSize = node.Attributes.GetValueOrDefault("PageSize", "10");

        var gridCssClass = node.Attributes.TryGetValue("CssClass", out var c1) ? c1 : (node.Attributes.TryGetValue("class", out var c2) ? c2 : null);
        var rowCssClass = GetStyleCssClass(node, "RowStyle");
        var altRowCssClass = GetStyleCssClass(node, "AlternatingRowStyle");
        var editRowCssClass = GetStyleCssClass(node, "EditRowStyle");
        var selRowCssClass = GetStyleCssClass(node, "SelectedRowStyle");
        var headerCssClass = GetStyleCssClass(node, "HeaderStyle");
        var footerCssClass = GetStyleCssClass(node, "FooterStyle");
        var pagerCssClass = GetStyleCssClass(node, "PagerStyle");

        var colDefs = new List<string>();
        var usedColKeys = new HashSet<string>(StringComparer.Ordinal);
        var usedCaseKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var col in columns)
        {
            if (string.Equals(col.TagName, "asp:BoundField", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(col.TagName, "asp:BoundColumn", StringComparison.OrdinalIgnoreCase))
            {
                var dataField = col.Attributes.GetValueOrDefault("DataField", "value");
                var camelField = ReactProjectGenerator.ToCamel(dataField);
                var header = col.Attributes.GetValueOrDefault("HeaderText", dataField);
                var formatString = col.Attributes.GetValueOrDefault("DataFormatString");
                var isDate = !string.IsNullOrEmpty(formatString) && (formatString.Contains("MM") || formatString.Contains("dd") || formatString.Contains("yyyy"));
                var formatProp = isDate ? ", format: (val: unknown) => val ? new Date(val as string).toLocaleDateString() : ''" : "";
                var sortProp = allowSorting ? ", sortable: true" : "";
                colDefs.Add($"{{ type: 'bound', key: '{camelField}', dataField: '{camelField}', headerText: '{ControlRenderer.EscapeJsString(header)}'{sortProp}{formatProp} }}");
            }
            else if (actionColTags.Contains(col.TagName))
            {
                var header = col.Attributes.GetValueOrDefault("HeaderText", "Actions");
                var key = ReactProjectGenerator.ToCamel(header);
                if (string.IsNullOrEmpty(key) || key == "field") key = "actions";
                key = ReactProjectGenerator.UniqueTemplateKey(usedColKeys, key);
                colDefs.Add($"{{ type: 'template', key: '{key}', headerText: '{ControlRenderer.EscapeJsString(header)}' }}");
            }
        }

        if (colDefs.Count == 0 && ctx.ModelFields.Count > 0)
        {
            foreach (var mf in ctx.ModelFields)
            {
                var formatProp = mf.TsType == "Date" ? ", format: (val: unknown) => val ? new Date(val as string).toLocaleDateString() : ''" : "";
                var sortProp = allowSorting ? ", sortable: true" : "";
                colDefs.Add($"{{ type: 'bound', key: '{mf.CamelName}', dataField: '{mf.CamelName}', headerText: '{ControlRenderer.EscapeJsString(mf.HeaderText)}'{sortProp}{formatProp} }}");
            }
            if (templateFields.Count > 0)
            {
                colDefs.Add("{ type: 'template', key: 'actions', headerText: 'Actions' }");
            }
        }

        var hookSb = new StringBuilder();
        hookSb.AppendLine($"const {ctrlVar} = useMemo(() => {{");
        hookSb.AppendLine($"    const ctrl = new GridViewController<{entity}>({{");
        hookSb.AppendLine($"      id: '{id}',");
        hookSb.AppendLine($"      dataKeyField: '{keyField}' as any,");
        hookSb.AppendLine($"      columns: [");
        foreach (var cd in colDefs)
        {
            hookSb.AppendLine($"        {cd},");
        }
        hookSb.AppendLine($"      ],");
        if (!string.IsNullOrEmpty(gridCssClass))
        {
            hookSb.AppendLine($"      cssClass: '{ControlRenderer.EscapeJsString(gridCssClass)}',");
        }
        if (!string.IsNullOrEmpty(rowCssClass))
        {
            hookSb.AppendLine($"      rowCssClass: '{ControlRenderer.EscapeJsString(rowCssClass)}',");
        }
        if (!string.IsNullOrEmpty(altRowCssClass))
        {
            hookSb.AppendLine($"      alternatingRowCssClass: '{ControlRenderer.EscapeJsString(altRowCssClass)}',");
        }
        if (!string.IsNullOrEmpty(editRowCssClass))
        {
            hookSb.AppendLine($"      editRowCssClass: '{ControlRenderer.EscapeJsString(editRowCssClass)}',");
        }
        if (!string.IsNullOrEmpty(selRowCssClass))
        {
            hookSb.AppendLine($"      selectedRowCssClass: '{ControlRenderer.EscapeJsString(selRowCssClass)}',");
        }
        if (!string.IsNullOrEmpty(headerCssClass))
        {
            hookSb.AppendLine($"      headerCssClass: '{ControlRenderer.EscapeJsString(headerCssClass)}',");
        }
        if (!string.IsNullOrEmpty(footerCssClass))
        {
            hookSb.AppendLine($"      footerCssClass: '{ControlRenderer.EscapeJsString(footerCssClass)}',");
        }
        if (!string.IsNullOrEmpty(pagerCssClass))
        {
            hookSb.AppendLine($"      pagerCssClass: '{ControlRenderer.EscapeJsString(pagerCssClass)}',");
        }
        if (allowPaging)
        {
            hookSb.AppendLine($"      allowPaging: true,");
            hookSb.AppendLine($"      pageSize: {pageSize},");
        }
        if (allowSorting)
        {
            hookSb.AppendLine($"      allowSorting: true,");
        }
        hookSb.AppendLine($"    }});");
        if (listVar is not null)
        {
            hookSb.AppendLine($"    void ctrl.dataBind({listVar});");
        }
        hookSb.AppendLine($"    return ctrl;");
        hookSb.Append($"  }}, [{(listVar is not null ? listVar : "")}]);");
        // The library's controller emits its change event after the first paint's subscription window (adapters subscribe in
        // useEffect), so a bind made only inside useMemo can leave the first render empty. Re-binding from an effect (children's
        // effects run first, so the grid is already subscribed) makes the data show on load instead of after the next event.
        if (listVar is not null)
        {
            hookSb.Append($"\n  useEffect(() => {{ void {ctrlVar}.dataBind({listVar}); }}, [{ctrlVar}, {listVar}]);");
        }

        ctx.HookDeclarations.Add(hookSb.ToString());

        var pad = new string(' ', indent * 2);
        var innerPad = new string(' ', (indent + 1) * 2);
        var tableClassProp = ThemeStyles.Table(ctx).Trim();
        var classAttr = !string.IsNullOrEmpty(tableClassProp)
            ? $" {tableClassProp}"
            : (!string.IsNullOrEmpty(gridCssClass) ? $" className=\"{gridCssClass}\"" : "");

        if (templateFields.Count > 0)
        {
            var templateCasesSb = new StringBuilder();
            var editCellCasesSb = new StringBuilder();
            bool hasAnyEditTemplate = false;

            foreach (var tf in templateFields)
            {
                var header = tf.Attributes.GetValueOrDefault("HeaderText", "Actions");
                var key = ReactProjectGenerator.ToCamel(header);
                if (string.IsNullOrEmpty(key) || key == "field") key = "actions";
                key = ReactProjectGenerator.UniqueTemplateKey(usedCaseKeys, key);

                var (viewNodes, editNodes) = GetColumnTemplates(tf);

                var clickButton = editNodes.Count == 0 ? FindOnClickButton(viewNodes) : null;
                bool hasEditBtn = clickButton is null && (HasMatchingDescendant(viewNodes, IsEditButton) || IsEditButton(tf));
                bool hasUpdateBtn = HasMatchingDescendant(editNodes, IsUpdateButton);
                bool hasCancelBtn = HasMatchingDescendant(editNodes, IsCancelButton);

                if (editNodes.Count > 0 || hasEditBtn || hasUpdateBtn || hasCancelBtn)
                {
                    hasAnyEditTemplate = true;
                }

                var escapedKey = ControlRenderer.EscapeJsString(key);
                var normalCellJsx = clickButton is not null
                    ? RenderClickHandlerCell(clickButton, ctx, innerPad, keyField)
                    : RenderColumnNormalContent(tf, viewNodes, ctx, indent, ctrlVar, rowCommandHandler, keyField, key, hasEditBtn);
                templateCasesSb.AppendLine($"{innerPad}      if (key === '{escapedKey}') {{");
                templateCasesSb.AppendLine($"{innerPad}        return (");
                templateCasesSb.AppendLine($"{innerPad}          <>");
                templateCasesSb.AppendLine(normalCellJsx);
                templateCasesSb.AppendLine($"{innerPad}          </>");
                templateCasesSb.AppendLine($"{innerPad}        );");
                templateCasesSb.AppendLine($"{innerPad}      }}");

                var editCellJsx = RenderColumnEditContent(tf, editNodes, ctx, indent, ctrlVar, rowCommandHandler, keyField, key, hasEditBtn, hasUpdateBtn, hasCancelBtn);
                if (!string.IsNullOrEmpty(editCellJsx))
                {
                    editCellCasesSb.AppendLine($"{innerPad}      if (key === '{escapedKey}') {{");
                    editCellCasesSb.AppendLine($"{innerPad}        return (");
                    editCellCasesSb.AppendLine($"{innerPad}          <>");
                    editCellCasesSb.AppendLine(editCellJsx);
                    editCellCasesSb.AppendLine($"{innerPad}          </>");
                    editCellCasesSb.AppendLine($"{innerPad}        );");
                    editCellCasesSb.AppendLine($"{innerPad}      }}");
                }
            }
            templateCasesSb.AppendLine($"{innerPad}      return null;");

            var editTemplateProp = hasAnyEditTemplate && editCellCasesSb.Length > 0
                ? $"\n{innerPad}editCellTemplate={{(key, row: any, index: number, editValues: any, setEditValue: any) => {{\n" +
                  editCellCasesSb.ToString().TrimEnd('\r', '\n') + "\n" +
                  $"{innerPad}      return null;\n" +
                  $"{innerPad}}}}}\n"
                : "";

            return
                $"<WebFormsGridView{classAttr}\n" +
                $"{innerPad}controller={{{ctrlVar}}}\n" +
                $"{innerPad}template={{(key, row: any, index: number = 0) => {{\n" +
                templateCasesSb.ToString().TrimEnd('\r', '\n') + "\n" +
                $"{innerPad}}}}}{editTemplateProp}" +
                $"{pad}/>";
        }

        return $"<WebFormsGridView{classAttr} controller={{{ctrlVar}}} />";
    }

    private static string? GetStyleCssClass(ControlNodeIr parentNode, string styleName)
    {
        if (parentNode.Attributes.TryGetValue($"{styleName}-CssClass", out var attrVal) && !string.IsNullOrWhiteSpace(attrVal))
            return attrVal;

        var child = parentNode.Children.FirstOrDefault(c =>
        {
            var tag = c.TagName;
            if (tag.StartsWith("asp:", StringComparison.OrdinalIgnoreCase))
                tag = tag.Substring(4);
            return string.Equals(tag, styleName, StringComparison.OrdinalIgnoreCase);
        });

        if (child is not null && child.Attributes.TryGetValue("CssClass", out var css) && !string.IsNullOrWhiteSpace(css))
            return css;

        return null;
    }

    private static (List<ControlNodeIr> ViewNodes, List<ControlNodeIr> EditNodes) GetColumnTemplates(ControlNodeIr colNode)
    {
        var editTemplateNode = colNode.Children.FirstOrDefault(c => c.TagName.EndsWith("EditItemTemplate", StringComparison.OrdinalIgnoreCase));
        var itemTemplateNode = colNode.Children.FirstOrDefault(c =>
            c.TagName.EndsWith("ItemTemplate", StringComparison.OrdinalIgnoreCase) &&
            !c.TagName.EndsWith("EditItemTemplate", StringComparison.OrdinalIgnoreCase) &&
            !c.TagName.EndsWith("AlternatingItemTemplate", StringComparison.OrdinalIgnoreCase));

        if (editTemplateNode is not null)
        {
            var viewNodes = itemTemplateNode is not null ? itemTemplateNode.Children : colNode.Children.Where(c => c != editTemplateNode).ToList();
            return (viewNodes, editTemplateNode.Children);
        }

        var searchContainer = itemTemplateNode ?? colNode;
        var viewSpan = searchContainer.Children.FirstOrDefault(c =>
            c.Attributes.TryGetValue("class", out var cls) && (cls == "v" || cls.Split(' ').Contains("v")));
        var editSpan = searchContainer.Children.FirstOrDefault(c =>
            c.Attributes.TryGetValue("class", out var cls) && (cls == "e" || cls.Split(' ').Contains("e")));

        if (viewSpan is not null && editSpan is not null)
        {
            return (new List<ControlNodeIr> { viewSpan }, new List<ControlNodeIr> { editSpan });
        }

        var fallbackNodes = itemTemplateNode is not null ? itemTemplateNode.Children : colNode.Children;
        return (fallbackNodes, new List<ControlNodeIr>());
    }

    private static bool IsEditButton(ControlNodeIr node)
    {
        var cmd = node.Attributes.GetValueOrDefault("CommandName", string.Empty);
        if (string.Equals(cmd, "Edit", StringComparison.OrdinalIgnoreCase)) return true;
        var text = ControlRenderer.ResolveButtonText(node);
        if (string.Equals(text, "Edit", StringComparison.OrdinalIgnoreCase)) return true;
        var onclick = node.Attributes.GetValueOrDefault("onclick", string.Empty);
        return onclick.Contains("editItem", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUpdateButton(ControlNodeIr node)
    {
        var cmd = node.Attributes.GetValueOrDefault("CommandName", string.Empty);
        if (string.Equals(cmd, "Update", StringComparison.OrdinalIgnoreCase)) return true;
        var text = ControlRenderer.ResolveButtonText(node);
        if (string.Equals(text, "Update", StringComparison.OrdinalIgnoreCase)) return true;
        var onclick = node.Attributes.GetValueOrDefault("onclick", string.Empty);
        return onclick.Contains("updateItem", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCancelButton(ControlNodeIr node)
    {
        var cmd = node.Attributes.GetValueOrDefault("CommandName", string.Empty);
        if (string.Equals(cmd, "Cancel", StringComparison.OrdinalIgnoreCase)) return true;
        var text = ControlRenderer.ResolveButtonText(node);
        if (string.Equals(text, "Cancel", StringComparison.OrdinalIgnoreCase)) return true;
        var onclick = node.Attributes.GetValueOrDefault("onclick", string.Empty);
        return onclick.Contains("closeEdit", StringComparison.OrdinalIgnoreCase) || onclick.Contains("cancel", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasMatchingDescendant(IEnumerable<ControlNodeIr> nodes, Func<ControlNodeIr, bool> predicate)
    {
        foreach (var n in nodes)
        {
            if (predicate(n)) return true;
            if (HasMatchingDescendant(n.Children, predicate)) return true;
        }
        return false;
    }

    private static ControlNodeIr? FindFirstDescendant(IEnumerable<ControlNodeIr> nodes, Func<ControlNodeIr, bool> predicate)
    {
        foreach (var n in nodes)
        {
            if (predicate(n)) return n;
            var child = FindFirstDescendant(n.Children, predicate);
            if (child is not null) return child;
        }
        return null;
    }

    private static string RenderColumnNormalContent(
        ControlNodeIr tf,
        List<ControlNodeIr> viewNodes,
        GenerationContext ctx,
        int indent,
        string ctrlVar,
        string? rowCommandHandler,
        string keyField,
        string key,
        bool hasEditBtn)
    {
        var innerPad = new string(' ', (indent + 1) * 2);
        var realControls = viewNodes.Where(c => !string.IsNullOrEmpty(c.TagName) && !c.TagName.EndsWith("Template", StringComparison.OrdinalIgnoreCase)).ToList();

        if (realControls.Count > 0)
        {
            var buttons = new List<string>();
            foreach (var c in realControls)
            {
                var editBtn = IsEditButton(c) ? c : FindFirstDescendant(new[] { c }, IsEditButton);
                if (editBtn is not null)
                {
                    var btnText = ControlRenderer.ResolveButtonText(editBtn);
                    if (string.Equals(btnText, "Button", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(editBtn.RawContent))
                    {
                        btnText = editBtn.RawContent.Trim();
                    }
                    var handlerCall = !string.IsNullOrEmpty(rowCommandHandler)
                        ? $"{rowCommandHandler}(row.{keyField}, 'Edit'); "
                        : string.Empty;
                    buttons.Add($"{innerPad}          <button type=\"button\" {ThemeStyles.Button(ctx, false)} onClick={{() => {{ {handlerCall}{ctrlVar}.beginEdit(row); }}}}>{ControlRenderer.EscapeJsxText(btnText)}</button>");
                }
                else
                {
                    buttons.Add($"{innerPad}          {ControlRenderer.Render(c, ctx, indent + 3, rowCommandHandler, keyField)}");
                }
            }
            return
                $"{innerPad}          <div style={{{{ display: 'flex', gap: theme.spacing.xs }}}}>\n" +
                string.Join("\n", buttons) + "\n" +
                $"{innerPad}          </div>";
        }

        if (hasEditBtn)
        {
            var btnText = ControlRenderer.ResolveButtonText(tf);
            var handlerCall = !string.IsNullOrEmpty(rowCommandHandler)
                ? $"{rowCommandHandler}(row.{keyField}, 'Edit'); "
                : string.Empty;
            return
                $"{innerPad}          <div style={{{{ display: 'flex', gap: theme.spacing.xs }}}}>\n" +
                $"{innerPad}            <button type=\"button\" {ThemeStyles.Button(ctx, false)} onClick={{() => {{ {handlerCall}{ctrlVar}.beginEdit(row); }}}}>{ControlRenderer.EscapeJsxText(btnText)}</button>\n" +
                $"{innerPad}          </div>";
        }

        if (viewNodes.Count == 1 && !string.IsNullOrWhiteSpace(viewNodes[0].RawContent))
        {
            var sanitized = ControlRenderer.SanitizeRawHtmlForJsx(viewNodes[0].RawContent!, ctx);
            return $"{innerPad}          {sanitized}";
        }

        var header = tf.Attributes.GetValueOrDefault("HeaderText", key);
        var btnTextFallback = tf.Attributes.GetValueOrDefault("Text") ?? tf.Attributes.GetValueOrDefault("CommandName") ?? header;
        if (btnTextFallback.Contains("<%"))
        {
            btnTextFallback = "Select";
        }
        var cmdName = tf.Attributes.GetValueOrDefault("CommandName") ?? btnTextFallback;
        if (cmdName.Contains("<%"))
        {
            cmdName = "Select";
        }
        var isDestruct = ControlRenderer.DestructiveCommandNames.Contains(cmdName);
        var hName = !string.IsNullOrEmpty(rowCommandHandler) ? rowCommandHandler : "handleRowCommand";
        if (ControlRenderer.ValidIdentifierRegex.IsMatch(hName))
        {
            ctx.ReferencedHandlerNames.Add(hName);
        }

        return
            $"{innerPad}          <div style={{{{ display: 'flex', gap: theme.spacing.xs }}}}>\n" +
            $"{innerPad}            <button type=\"button\" {ThemeStyles.Button(ctx, isDestruct)} onClick={{() => {hName}(row.{keyField}, '{ControlRenderer.EscapeJsString(cmdName)}')}}>{ControlRenderer.EscapeJsxText(btnTextFallback)}</button>\n" +
            $"{innerPad}          </div>";
    }

    /// <summary>A Button/LinkButton/ImageButton in a grid cell that names its own click handler (not a built-in row command).</summary>
    private static ControlNodeIr? FindOnClickButton(IEnumerable<ControlNodeIr> nodes)
    {
        foreach (var n in nodes)
        {
            var tag = n.TagName ?? string.Empty;
            var shortTag = tag[(tag.IndexOf(':') + 1)..];
            if (shortTag.Equals("LinkButton", StringComparison.OrdinalIgnoreCase) || shortTag.Equals("Button", StringComparison.OrdinalIgnoreCase)
                || shortTag.Equals("ImageButton", StringComparison.OrdinalIgnoreCase))
            {
                var h = n.Attributes.GetValueOrDefault("OnClick");
                if (!string.IsNullOrWhiteSpace(h) && ControlRenderer.ValidIdentifierRegex.IsMatch(h)) return n;
            }
            if (FindOnClickButton(n.Children) is { } inner) return inner;
        }
        return null;
    }

    private static string RenderClickHandlerCell(ControlNodeIr button, GenerationContext ctx, string innerPad, string keyField)
    {
        var handler = button.Attributes["OnClick"];
        ctx.ReferencedHandlerNames.Add(handler);
        ctx.ClickArgHandlers.Add(handler);
        var arg = $"String((row as any).{keyField})";
        if (button.Attributes.TryGetValue("CommandArgument", out var raw) && raw.Contains("<%"))
        {
            var m = Regex.Match(raw, @"<%[#=:]\s*(?<expr>[\s\S]*?)\s*%>");
            arg = $"String({TagValidator.TranslateDataBindingExpression(m.Success ? m.Groups["expr"].Value : raw, ctx)})";
        }
        else if (button.Attributes.TryGetValue("CommandArgument", out var literal) && !string.IsNullOrEmpty(literal))
        {
            arg = $"'{ControlRenderer.EscapeJsString(literal)}'";
        }
        var text = ControlRenderer.ResolveButtonText(button);
        var destructive = ControlRenderer.DestructiveCommandNames.Contains(button.Attributes.GetValueOrDefault("CommandName", text));
        return
            $"{innerPad}          <div style={{{{ display: 'flex', gap: theme.spacing.xs }}}}>\n" +
            $"{innerPad}            <button type=\"button\" {ThemeStyles.Button(ctx, destructive)} onClick={{() => {handler}({arg})}}>{ControlRenderer.EscapeJsxText(text)}</button>\n" +
            $"{innerPad}          </div>";
    }

    private static string? RenderColumnEditContent(
        ControlNodeIr tf,
        List<ControlNodeIr> editNodes,
        GenerationContext ctx,
        int indent,
        string ctrlVar,
        string? rowCommandHandler,
        string keyField,
        string key,
        bool hasEditBtn,
        bool hasUpdateBtn,
        bool hasCancelBtn)
    {
        var innerPad = new string(' ', (indent + 1) * 2);

        if (hasUpdateBtn || hasCancelBtn || hasEditBtn)
        {
            return
                $"{innerPad}          <div style={{{{ display: 'flex', gap: theme.spacing.xs }}}}>\n" +
                $"{innerPad}            <button type=\"button\" {ThemeStyles.Button(ctx, false)} onClick={{() => {ctrlVar}.updateRow(index, editValues)}}>Update</button>\n" +
                $"{innerPad}            <button type=\"button\" {ThemeStyles.Button(ctx, false)} onClick={{() => {ctrlVar}.cancelEdit()}}>Cancel</button>\n" +
                $"{innerPad}          </div>";
        }

        if (editNodes.Count > 0)
        {
            var inputNode = FindFirstDescendant(editNodes, c => string.Equals(c.TagName, "input", StringComparison.OrdinalIgnoreCase) || string.Equals(c.TagName, "asp:textbox", StringComparison.OrdinalIgnoreCase));
            var selectNode = FindFirstDescendant(editNodes, c => string.Equals(c.TagName, "select", StringComparison.OrdinalIgnoreCase) || string.Equals(c.TagName, "asp:dropdownlist", StringComparison.OrdinalIgnoreCase));

            if (inputNode is not null)
            {
                var escapedKey = ControlRenderer.EscapeJsString(key);
                var rowAccessor = $"(row as any)?.['{escapedKey}']";
                var rowExpr = $"(typeof row !== 'undefined' ? {rowAccessor} : '') ?? ''";
                return $"{innerPad}          <input type=\"text\" className=\"form-control form-control-sm\" value={{editValues['{escapedKey}'] !== undefined ? editValues['{escapedKey}'] : {rowExpr}}} onChange={{e => setEditValue('{escapedKey}', e.target.value)}} />";
            }
            if (selectNode is not null)
            {
                var escapedKey = ControlRenderer.EscapeJsString(key);
                var rowAccessor = $"(row as any)?.['{escapedKey}']";
                var rowExpr = $"(typeof row !== 'undefined' ? {rowAccessor} : '') ?? ''";
                return $"{innerPad}          <select className=\"form-select form-select-sm\" value={{editValues['{escapedKey}'] !== undefined ? editValues['{escapedKey}'] : {rowExpr}}} onChange={{e => setEditValue('{escapedKey}', e.target.value)}}><option value={{{rowAccessor} ?? ''}}>{{{rowAccessor} ?? 'Select...'}}</option></select>";
            }

            var realControls = editNodes.Where(c => !string.IsNullOrEmpty(c.TagName)).ToList();
            if (realControls.Count > 0)
            {
                return string.Join("\n", realControls.Select(c => $"{innerPad}          {ControlRenderer.Render(c, ctx, indent + 3, rowCommandHandler, keyField)}"));
            }

            if (!string.IsNullOrWhiteSpace(editNodes[0].RawContent))
            {
                var sanitized = ControlRenderer.SanitizeRawHtmlForJsx(editNodes[0].RawContent!, ctx);
                return $"{innerPad}          {sanitized}";
            }
        }

        return null;
    }

    private static string InferType(string dataField, string? dataFormatString)
    {
        // A .NET format string says what the value is: dates ({0:d}, {0:MM/dd/yyyy}) vs numbers
        // ({0:C}, {0:N2}, {0:P}). Same parser the binding-expression emitters use.
        if (!string.IsNullOrEmpty(dataFormatString))
        {
            switch (NetFormat.Parse(dataFormatString).Kind)
            {
                case FormatKind.Date:
                    return "Date";
                case FormatKind.Currency:
                case FormatKind.Number:
                case FormatKind.Percent:
                    return "number";
            }
        }
        if (dataField.EndsWith("Id", StringComparison.Ordinal))
        {
            return "number";
        }
        return "string";
    }
}

/// <summary>Stage 3: every property/field Member becomes local component state — never method
/// bodies (Stage 5, V2.0-gated) or events.</summary>
internal static class MemberStateMapper
{
    /// <summary>Getter-only properties whose body translates mechanically become derived values (re-evaluated each render) instead of
    /// a state variable with a mock default. A property that depends on another derived property, calls a component method, or uses
    /// anything the emitter cannot translate stays a plain state variable.</summary>
    private static Dictionary<string, string> DeriveGetterProperties(List<MemberIr> members, GenerationContext ctx)
    {
        var derived = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!ctx.EnableLogicTranslation) return derived;

        // No callable methods: derived values are evaluated during render, before the component's functions are initialized.
        var options = new WebFormsMigrator.Translation.Strategies.EmitOptions { Members = members, CallableMethods = new HashSet<string>(), Controls = ctx.EmitterControlBindings };
        foreach (var member in members.Where(m => m.Kind == MemberKind.Property && !string.IsNullOrWhiteSpace(m.Body)))
        {
            if (WebFormsMigrator.Translation.Strategies.CSharpToTsEmitter.TryEmitGetter(member.Body!, options, out var statements))
            {
                derived[member.Name] = statements;
            }
        }

        // Evaluation order is not guaranteed between derived values, so one that reads another stays a state variable.
        var camelNames = derived.Keys.ToDictionary(k => k, ReactProjectGenerator.ToCamel, StringComparer.Ordinal);
        foreach (var name in derived.Keys.ToList())
        {
            var code = derived[name];
            if (camelNames.Any(other => other.Key != name && derived.ContainsKey(other.Key)
                && Regex.IsMatch(code, $@"(?<![\w.$]){Regex.Escape(other.Value)}(?![\w$])"))
                || Regex.IsMatch(code, $@"(?<![\w.$]){Regex.Escape(camelNames[name])}(?![\w$])"))
            {
                derived.Remove(name);
            }
        }
        return derived;
    }

    public static void Apply(List<MemberIr> members, GenerationContext ctx)
    {
        var derivedGetters = DeriveGetterProperties(members, ctx);
        // V1.5 Imperative Control State Models:
        // Each control mutated in code-behind gets a reactive state model object
        // const [lblError, setLblError] = useState({ text: '', visible: true, enabled: true });
        foreach (var model in ctx.ControlStateModels.Values.OrderBy(m => m.CamelId, StringComparer.Ordinal))
        {
            var camel = model.CamelId;
            if (ctx.DeclaredStateVars.Add(camel))
            {
                var setter = "set" + ReactProjectGenerator.ToPascal(camel);
                var props = new List<string>
                {
                    $"text: '{ControlRenderer.EscapeJsString(model.InitialText)}'",
                    $"visible: {(model.InitialVisible ? "true" : "false")}",
                    $"enabled: {(model.InitialEnabled ? "true" : "false")}"
                };
                if (model.HasCssClassMutation || !string.IsNullOrEmpty(model.InitialCssClass))
                {
                    props.Add($"cssClass: '{ControlRenderer.EscapeJsString(model.InitialCssClass)}'");
                }
                var initializer = $"{{ {string.Join(", ", props)} }}";
                ctx.StateDeclarations.Add($"const [{camel}, {setter}] = useState({initializer});");
                ctx.DeclaredStateVarTypes[camel] = "{ text: string; visible: boolean; enabled: boolean; cssClass?: string; }";
            }
        }

        foreach (var member in members)
        {
            if (member.Kind is not (MemberKind.Property or MemberKind.Field))
            {
                continue;
            }
            // A field that only backs a property (_currentUser behind CurrentUser): the property carries it.
            if (member.Kind == MemberKind.Field && members.Any(p => p.Kind == MemberKind.Property
                && string.Equals(p.Name, member.Name.TrimStart('_'), StringComparison.OrdinalIgnoreCase)
                && !string.Equals(p.Name, member.Name, StringComparison.Ordinal)))
            {
                continue;
            }
            var camel = ReactProjectGenerator.ToCamel(member.Name);
            var (tsType, init) = MapType(member.Type, member.Name);
            if (tsType.StartsWith("any", StringComparison.Ordinal) && !ctx.DeclaredStateVars.Contains(camel))
            {
                ctx.StateDeclarations.Add($"// TODO: wire to real API — {member.Type} member '{member.Name}' is not a simple type; stubbed, original C# below");
                if (!string.IsNullOrWhiteSpace(member.Body))
                    foreach (var line in member.Body!.Replace("\r", "").Split('\n')) ctx.StateDeclarations.Add($"// {line.TrimEnd()}");
            }
            // ViewState-backed property: seed from the getter's fallback (e.g. `?? 25`) instead of the bare type default.
            if (ctx.ViewState.BackedProperties.TryGetValue(member.Name, out var backed))
            {
                init = ViewStateMapper.SeedInitializer(tsType, init, backed.DefaultTs);
            }
            // Role flag (boolean member whose getter reads a Session key / IsInRole call): the value comes from the
            // statekit session roles; a local override keeps any generated `setX(...)` call compiling.
            if (tsType == "boolean" && ctx.ServerState.RoleFlagRoles.TryGetValue(member.Name, out var roles)
                && !ctx.DeclaredStateVars.Contains(camel))
            {
                var roleList = string.Join(", ", roles.Select(r => $"'{r.Replace("\\", "\\\\").Replace("'", "\\'")}'"));
                var setter = "set" + ReactProjectGenerator.ToPascal(camel);
                ctx.UsesRoleHooks = true;
                ctx.DeclaredStateVars.Add(camel);
                ctx.DeclaredStateVarTypes[camel] = "boolean";
                ctx.StateDeclarations.Add($"const {camel}FromSession = useHasAnyRole([{roleList}]);");
                ctx.StateDeclarations.Add($"const [{camel}Override, {setter}] = useState<boolean | null>(null);");
                ctx.StateDeclarations.Add($"const {camel} = {camel}Override ?? {camel}FromSession;");
                continue;
            }
            if (derivedGetters.TryGetValue(member.Name, out var getterBody) && !ctx.DeclaredStateVars.Contains(camel))
            {
                var inner = string.Join("\n", getterBody.Split('\n').Select(l => "    " + l));
                // A getter that walks a property the mock record does not have would throw on every render and blank the page.
                ctx.HookDeclarations.Add($"// Derived from the original getter of '{member.Name}' (re-evaluated each render).\n  const {camel} = (() => {{\n    try {{\n{inner}\n    }} catch {{\n      // TODO: wire to real API — getter of '{member.Name}' is not evaluable on mock data; undefined until real data exists\n      return undefined as any;\n    }}\n  }})();");
                ctx.DeclaredStateVars.Add(camel);
                ctx.DeclaredStateVarTypes[camel] = tsType;
                continue;
            }
            ctx.DeclareState(camel, tsType, init);
        }

        // ViewState keys used directly (not through a backed property) share one per-component state object.
        if (ctx.ViewState.DirectKeys.Count > 0)
        {
            var name = ctx.ViewStateObjectName;
            ctx.ViewStateVarName = name;
            ctx.DeclareState(name, "Record<string, any>", ViewStateMapper.ObjectLiteral(ctx.ViewState.DirectKeys));
        }
    }

    private static (string TsType, string Initializer) MapType(string csType, string memberName)
    {
        var t = (csType ?? string.Empty).Trim().TrimEnd('?');
        // Collections and interface/custom types are not strings: keep a typed stub, never assume text.
        if (t.Length > 0 && !MapTypeKnown.Contains(t))
        {
            // A data class or enum of the migrated project: start from its real members/defaults so `user.Name` never reads null.
            var simple = t[(t.LastIndexOf('.') + 1)..];
            if (WebFormsMigrator.Translation.EnumCatalog.IsKnownType(simple) && !t.Contains('<')) return ("number", "0");
            if (!t.Contains('<') && !t.EndsWith("[]") && WebFormsMigrator.Translation.EnumCatalog.TryGetShape(simple, out var shape))
                return ("any", $"{{ {string.Join(", ", shape.Select(p => $"{p.Key}: {p.Value}"))} }}");
        }
        if (t.Length > 0 && !MapTypeKnown.Contains(t))
            return (t.EndsWith("[]") || t.Contains('<')) ? ("any[]", "[]") : ("any", "null");
        return MapTypeKnownScalar(t, memberName);
    }

    private static readonly HashSet<string> MapTypeKnown = new(StringComparer.Ordinal)
    {
        "bool", "Boolean", "int", "long", "double", "float", "decimal", "short", "byte",
        "string", "String", "char", "DateTime", "DateTimeOffset", "Guid",
    };

    private static (string TsType, string Initializer) MapTypeKnownScalar(string csType, string memberName) => csType switch
    {
        // Everything must render (CLAUDE.md): code-behind boolean properties frequently serve as
        // permission or visibility guards (e.g. isRoc, isAdmin, canEdit, isVisible). Defaulting to
        // true ensures conditional sections render with mock data rather than hiding the entire UI.
        "bool" or "Boolean" => ("boolean", "true"),
        "int" or "long" or "double" or "float" or "decimal" or "short" or "byte" => ("number", "0"),
        "DateTime" => ("string", "''"),
        "string" => memberName.EndsWith("Mode", StringComparison.OrdinalIgnoreCase) ? ("string", "'Add'") : ("string", "''"),
        _ => ("string", "''")
    };
}

/// <summary>Stage 4: one handler function per Workflow, generically named after
/// <see cref="WorkflowIr.HandlerMethod"/>, calling one mock-service function per
/// <see cref="WorkflowStepIr.MethodName"/> found in its Steps. Any control that referenced a
/// handler name not covered by a Workflow still gets an (empty) stub, so nothing is left wired to
/// an undefined function.</summary>
internal static class WorkflowHandlerWiring
{
    // Destructive-vs-primary is inferred from CommandName the same way ControlRenderer already
    // does for button styling — reused here, not re-guessed, for which RowCommand branch a
    // real-repository Delete call belongs in.
    private static readonly HashSet<string> DestructiveCommandNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Delete", "Remove"
    };

    public static void Apply(List<WorkflowIr> workflows, List<NavigationIr> navigations, GenerationContext ctx)
    {
        var entityCamel = ctx.EntityName is null ? null : ReactProjectGenerator.ToCamel(ctx.EntityName);

        foreach (var wf in workflows)
        {
            if (!ctx.GeneratedHandlerNames.Add(wf.HandlerMethod))
            {
                continue;
            }

            var handlerBody = ctx.OriginalMethodBodies.GetValueOrDefault(wf.HandlerMethod);

            // A GridView's OnRowCommand handler is structurally different from every other handler:
            // WebForms itself gives it a per-row id (`e.CommandArgument`) and a `CommandName` to
            // branch on — real IR data (WorkflowIr.TriggerEvent), not a name guess. Real
            // search/add/delete (TASK_inmemory-repository.md) needs that per-row id threaded all the
            // way from the clicked button (ControlRenderer.RenderButton) through to here.
            if (string.Equals(wf.TriggerEvent, "OnRowCommand", StringComparison.OrdinalIgnoreCase)
                && entityCamel is not null && ctx.ModelFields.Count > 0)
            {
                ctx.HandlerFunctions.Add(BuildRowCommandHandler(wf, ctx, entityCamel, handlerBody));
                continue;
            }

            var sb = new StringBuilder();
            sb.Append($"const {wf.HandlerMethod} = async () => {{\n");
            var originalBody = ReactProjectGenerator.CommentOriginalBody(handlerBody);

            if (ctx.EnableLogicTranslation && !string.IsNullOrWhiteSpace(handlerBody) && wf.Steps.Count == 0)
            {
                string? translatedBody = null;
                if (ctx.LogicTranslator != null)
                {
                    try
                    {
                        var result = ctx.LogicTranslator.TranslateAsync(wf.HandlerMethod, handlerBody,
                            ctx.MethodParameters.GetValueOrDefault(wf.HandlerMethod),
                            members: ctx.MemberIrs, callableMethods: ctx.CallableMethodNames, controls: ctx.EmitterControlBindings).GetAwaiter().GetResult();
                        translatedBody = result?.Code;
                    }
                    catch { }
                }

                if (string.IsNullOrWhiteSpace(translatedBody) && WebFormsMigrator.Translation.Strategies.MechanicalAstTranslationStrategy.TryTranspileWithAst(
                        handlerBody,
                        new WebFormsMigrator.Translation.Strategies.EmitOptions
                        {
                            Parameters = ctx.MethodParameters.GetValueOrDefault(wf.HandlerMethod) ?? new List<ParameterIr>(),
                            Members = ctx.MemberIrs,
                            CallableMethods = ctx.CallableMethodNames,
                            Controls = ctx.EmitterControlBindings
                        },
                        out var astTranspiled))
                {
                    translatedBody = astTranspiled;
                }

                if (!string.IsNullOrWhiteSpace(translatedBody))
                {
                    // A translated handler may call other page methods; each must exist as a function inside the component.
                    ComponentScopedMethodEmitter.DeclareCalledMethods(ctx, translatedBody, wf.HandlerMethod);
                    sb.Append("  // Translated handler logic (V2.0):\n");
                    foreach (var line in translatedBody.Split('\n'))
                    {
                        sb.Append("  ").Append(line).Append('\n');
                    }
                }
                else if (originalBody is not null)
                {
                    sb.Append("  // Original C# (V2.0 fallback):\n");
                    foreach (var line in originalBody.Split('\n'))
                    {
                        sb.Append("  ").Append(line).Append('\n');
                    }
                }
            }
            else if (originalBody is not null)
            {
                sb.Append("  // Original C# (V1.0 — not translated, see CLAUDE.md):\n");
                foreach (var line in originalBody.Split('\n'))
                {
                    sb.Append("  ").Append(line).Append('\n');
                }
            }
            if (!string.IsNullOrWhiteSpace(wf.Semantic))
            {
                sb.Append($"  // {wf.Semantic}\n");
            }
            // WorkflowStepIr order is not reliably call order (a pre-existing, already-documented
            // limitation — see AppendRedirectNavigation below); confirmed live against a real fixture
            // where a list-refresh step (LoadSuppliers) was listed *before* the write it's meant to
            // reflect (SaveSupplier), which would have shown the add's new row disappearing again
            // instead of appearing. A refresh step's whole purpose is to reflect whatever else this
            // handler just did, so it's always run last here, regardless of its position in Steps —
            // the same fix already applied to a RowCommand handler's own refresh-after-delete.
            var isRefreshStep = new Func<WorkflowStepIr, bool>(step =>
                entityCamel is not null
                && SqlVerbClassifier.Classify(ctx.OriginalMethodBodies.GetValueOrDefault(step.MethodName)) == SqlVerb.Select
                && (step.MethodName.StartsWith("Load", StringComparison.OrdinalIgnoreCase) || step.MethodName.StartsWith("Get", StringComparison.OrdinalIgnoreCase)));
            var orderedSteps = wf.Steps.Where(s => !isRefreshStep(s)).Concat(wf.Steps.Where(isRefreshStep));

            foreach (var step in orderedSteps)
            {
                if (!string.IsNullOrWhiteSpace(step.Semantic))
                {
                    sb.Append($"  // {step.Semantic}\n");
                }

                // Classification (TASK_component-scoped-translation.md, requirement 1): driven by
                // the same Workflows/Steps call-graph data Stage 4 already uses, not name-guessing.
                // A step with a real body that isn't DB-access needs component-local state (e.g.
                // ValidateForm reading form field values) and belongs in the .tsx, not the service
                // file; DB-access steps are unaffected and keep going through ServiceFileBuilder.
                var stepBody = ctx.OriginalMethodBodies.GetValueOrDefault(step.MethodName);
                var isComponentScoped = ctx.EnableLogicTranslation
                    && !string.IsNullOrWhiteSpace(stepBody)
                    && !DatabaseAccessDetector.IsDatabaseAccess(stepBody);

                string call;
                if (isComponentScoped)
                {
                    call = ComponentScopedMethodEmitter.EmitCallSite(ctx, step.MethodName, ComponentScopedMethodEmitter.ResolveArguments(ctx, step.MethodName, handlerBody));
                }
                else if (entityCamel is null)
                {
                    ctx.DistinctServiceMethodNames.Add(step.MethodName);
                    call = $"// TODO: wire to real API — call to {step.MethodName} not resolvable from IR";
                }
                else
                {
                    call = BuildStepCall(ctx, entityCamel, step, handlerBody, rowIdParamName: null);
                }
                sb.Append($"  {call}\n");
            }

            AppendRedirectNavigation(sb, wf, navigations, ctx);

            sb.Append("};");
            var handlerText = sb.ToString();
            // A body that reads the clicked button's CommandArgument takes it as a parameter (the row cell passes it).
            if (Regex.IsMatch(handlerText, @"^\s*(?!//).*\bcommandArgument\b", RegexOptions.Multiline))
                handlerText = handlerText.Replace($"const {wf.HandlerMethod} = async () => {{", $"const {wf.HandlerMethod} = async (commandArgument: string = '') => {{");
            ctx.HandlerFunctions.Add(handlerText);
        }

        foreach (var handlerName in ctx.ReferencedHandlerNames)
        {
            if (!string.IsNullOrWhiteSpace(handlerName) && ControlRenderer.ValidIdentifierRegex.IsMatch(handlerName) && ctx.GeneratedHandlerNames.Add(handlerName))
            {
                var isRowCommand = handlerName.Contains("RowCommand", StringComparison.OrdinalIgnoreCase) || handlerName.Contains("ItemCommand", StringComparison.OrdinalIgnoreCase);
                var paramsSig = isRowCommand ? "(id?: any, commandName?: string)" : "()";
                ctx.HandlerFunctions.Add(
                    $"const {handlerName} = {paramsSig} => {{\n" +
                    "  // TODO: wire to real API — no matching Workflow found in IR\n" +
                    "};");
            }
        }
    }

    /// <summary>Wires a <c>Redirect</c>/<c>ServerTransfer</c> <see cref="NavigationIr"/> into the end
    /// of the handler body it was extracted from. Known, confirmed limitation (TASK_v1-navigation.md):
    /// <see cref="WorkflowStepIr"/> order isn't call order and a redirect's position inside a
    /// multi-step handler can't be recovered — so a handler with more than one other step gets a
    /// labeled TODO instead of a guessed injection point. Only single-step (or zero-other-step)
    /// handlers get a real <c>navigate()</c> call.</summary>
    private static void AppendRedirectNavigation(StringBuilder sb, WorkflowIr wf, List<NavigationIr> navigations, GenerationContext ctx)
    {
        var redirectNavs = navigations.Where(n =>
            (n.TargetType == "Redirect" || n.TargetType == "ServerTransfer") &&
            n.SourceControlId == wf.TriggerControlId &&
            n.TriggerEvent == wf.TriggerEvent);

        foreach (var nav in redirectNavs)
        {
            if (wf.Steps.Count > 1)
            {
                sb.Append("  // FIXME: navigation broken — this control will not redirect. Ordering not resolvable\n");
                sb.Append("  // from a multi-step handler; see versioned-scope.md known limitation.\n");
                ctx.NavigationNotes.Add(new NavigationNote(NavigationNoteSeverity.Fixme,
                    $"`{wf.HandlerMethod}` redirects to `{nav.Target}`, but its workflow has {wf.Steps.Count} steps and the " +
                    "redirect's position among them isn't recoverable from the IR — the control will not redirect."));
                continue;
            }

            var path = RoutePathResolver.IsExternal(nav.Target)
                ? null
                : RoutePathResolver.TryResolveInternalTarget(nav.Target, ctx.KnownPageRoutes);

            if (path is null)
            {
                sb.Append("  // TODO: target page not found in this generation batch\n");
                ctx.NavigationNotes.Add(new NavigationNote(NavigationNoteSeverity.Todo, $"`{wf.HandlerMethod}` redirects to `{nav.Target}`, which isn't in this generation batch."));
                continue;
            }

            ctx.UsesRouterNavigate = true;
            if (nav.TargetType == "ServerTransfer")
            {
                sb.Append("  // Original was a server-side Server.Transfer, invisible to the browser URL;\n");
                sb.Append("  // this client-side navigate() will visibly change the URL, unlike the original.\n");
            }
            sb.Append($"  navigate('{path}');\n");
        }
    }

    /// <summary>Builds a real, working `async (id, commandName) => { ... }` handler for a GridView's
    /// OnRowCommand workflow (TASK_inmemory-repository.md) instead of the generic argument-less
    /// handler shape. Every step still runs unconditionally, in order, as before — except a
    /// DELETE-classified step (<see cref="SqlVerbClassifier"/>), which only exists to remove one row
    /// and would otherwise fire on every row-button click regardless of which one was pressed. That
    /// step is pulled out into a `commandName` guard, using whichever destructive CommandName
    /// (`Delete`/`Remove`) the clicked button actually carried, and followed by a real re-fetch of
    /// the list so the removed row actually disappears from the screen. A non-destructive step with
    /// exactly one parameter (e.g. `LoadActorForEdit(actorId)`) gets the clicked row's real id too —
    /// same one-parameter-means-the-row-id rule, not a name guess.</summary>
    private static string BuildRowCommandHandler(WorkflowIr wf, GenerationContext ctx, string entityCamel, string? handlerBody)
    {
        var idTsType = ctx.ModelFields[0].TsType == "number" ? "number" : "string";
        var sb = new StringBuilder();
        sb.Append($"const {wf.HandlerMethod} = async (id: {idTsType}, commandName: string) => {{\n");
        var originalBody = ReactProjectGenerator.CommentOriginalBody(handlerBody);
        if (originalBody is not null)
        {
            sb.Append("  // Original C# (V1.0 — not translated, see CLAUDE.md):\n");
            foreach (var line in originalBody.Split('\n'))
            {
                sb.Append("  ").Append(line).Append('\n');
            }
        }

        WorkflowStepIr? destructiveStep = null;
        WorkflowStepIr? refreshStep = null;
        foreach (var step in wf.Steps)
        {
            var verb = SqlVerbClassifier.Classify(ctx.OriginalMethodBodies.GetValueOrDefault(step.MethodName));
            var isLoadOrGet = step.MethodName.StartsWith("Load", StringComparison.OrdinalIgnoreCase)
                || step.MethodName.StartsWith("Get", StringComparison.OrdinalIgnoreCase);
            if (verb == SqlVerb.Select && isLoadOrGet)
            {
                refreshStep ??= step;
            }
            if (verb == SqlVerb.Delete)
            {
                destructiveStep ??= step;
                continue;
            }

            if (!string.IsNullOrWhiteSpace(step.Semantic))
            {
                sb.Append($"  // {step.Semantic}\n");
            }
            sb.Append($"  {BuildStepCall(ctx, entityCamel, step, handlerBody, rowIdParamName: "id")}\n");
        }

        if (destructiveStep is not null)
        {
            var commandCheck = string.Join(" || ", DestructiveCommandNames.Select(name => $"commandName === '{name}'"));
            sb.Append($"  if ({commandCheck}) {{\n");
            if (!string.IsNullOrWhiteSpace(destructiveStep.Semantic))
            {
                sb.Append($"    // {destructiveStep.Semantic}\n");
            }
            ctx.DistinctServiceMethodNames.Add(destructiveStep.MethodName);
            sb.Append($"    await {entityCamel}Service.{ReactProjectGenerator.ToCamel(destructiveStep.MethodName)}(id);\n");
            if (refreshStep is not null)
            {
                foreach (var line in BuildStepCall(ctx, entityCamel, refreshStep, handlerBody, rowIdParamName: null).Split('\n'))
                {
                    sb.Append("    ").Append(line).Append('\n');
                }
            }
            sb.Append("  }\n");
        }

        sb.Append("};");
        return sb.ToString();
    }

    /// <summary>Builds one step's real call, classified the same way <see cref="ServiceFileBuilder"/>
    /// classifies that same method for its own service-function signature — both start from the same
    /// <see cref="GenerationContext.OriginalMethodBodies"/> text, so the two always agree on shape
    /// without duplicating the classification rule itself, only its call-site consequence.</summary>
    private static string BuildStepCall(GenerationContext ctx, string entityCamel, WorkflowStepIr step, string? handlerBody, string? rowIdParamName)
    {
        ctx.DistinctServiceMethodNames.Add(step.MethodName);
        var camel = ReactProjectGenerator.ToCamel(step.MethodName);
        var stepBody = ctx.OriginalMethodBodies.GetValueOrDefault(step.MethodName);
        var verb = SqlVerbClassifier.Classify(stepBody);
        var isLoadOrGet = step.MethodName.StartsWith("Load", StringComparison.OrdinalIgnoreCase)
            || step.MethodName.StartsWith("Get", StringComparison.OrdinalIgnoreCase);

        if (verb == SqlVerb.Select && isLoadOrGet && ctx.EntityName is not null)
        {
            // A RowCommand handler's clicked-row id is only the right argument for a single-row
            // lookup (e.g. `LoadActorForEdit(actorId)` — no LIKE columns, a real `WHERE Id = @Param`
            // shape); a search-style Select (LIKE columns present, e.g. `LoadActors(searchTerm)`) in
            // the very same handler wants a search term, not the row id — passing the id there is
            // both a real type mismatch and semantically wrong (confirmed live: both steps appear
            // together in a real GridView's OnRowCommand, so this distinction is load-bearing, not
            // theoretical).
            var isRowLookup = rowIdParamName is not null && SqlFieldBindings.ExtractLikeColumns(stepBody ?? string.Empty).Count == 0;
            var args = isRowLookup
                ? new List<string> { rowIdParamName! }
                : ResolveArgsForStep(ctx, step.MethodName, handlerBody) ?? new List<string>();
            var listVar = entityCamel + "List";
            var setter = "set" + ReactProjectGenerator.ToPascal(listVar);
            // Inlined, not a `const result = ...` temp — a handler with more than one Select-classified
            // step (a GridView's OnRowCommand routinely has both a Load-all and a Load-for-edit step)
            // would otherwise redeclare the same result variable name twice in one scope, a real
            // compile error found live against exactly that shape.
            return $"{setter}(await {entityCamel}Service.{camel}({string.Join(", ", args)}));";
        }
        if (verb == SqlVerb.Insert && stepBody is not null)
        {
            var bindings = EntityFieldPlan.Resolve(stepBody, ctx.DeclaredStateVars, ctx.ModelFields, ctx.DeclaredStateVarTypes);
            if (bindings is not null)
            {
                return $"await {entityCamel}Service.{camel}({string.Join(", ", bindings.Select(b => b.StateVar))});";
            }
        }
        if (verb == SqlVerb.Update && stepBody is not null)
        {
            var idField = ctx.ModelFields.Count > 0 ? ctx.ModelFields[0].CamelName : null;
            var bindings = EntityFieldPlan.Resolve(stepBody, ctx.DeclaredStateVars, ctx.ModelFields, ctx.DeclaredStateVarTypes);
            if (bindings is not null && idField is not null && bindings.Any(b => string.Equals(b.PropertyKey, idField, StringComparison.OrdinalIgnoreCase)))
            {
                return $"await {entityCamel}Service.{camel}({string.Join(", ", bindings.Select(b => b.StateVar))});";
            }
        }
        if (verb == SqlVerb.Delete)
        {
            if (rowIdParamName is not null)
            {
                return $"await {entityCamel}Service.{camel}({rowIdParamName});";
            }
            var resolved = ResolveArgsForStep(ctx, step.MethodName, handlerBody);
            if (resolved is { Count: 1 })
            {
                return $"await {entityCamel}Service.{camel}({resolved[0]});";
            }
            return $"// TODO: wire to real API — call to {step.MethodName} needs an id argument not resolvable from this handler";
        }

        var paramCount = (ctx.MethodParameters.GetValueOrDefault(step.MethodName) ?? new List<ParameterIr>()).Count;
        if (paramCount == 0)
        {
            return $"await {entityCamel}Service.{camel}();";
        }
        var fallbackArgs = rowIdParamName is not null ? new List<string> { rowIdParamName } : ResolveArgsForStep(ctx, step.MethodName, handlerBody);
        if (fallbackArgs is not null && fallbackArgs.Count == paramCount)
        {
            return $"await {entityCamel}Service.{camel}({string.Join(", ", fallbackArgs)});";
        }
        return $"// TODO: wire to real API — call to {step.MethodName} needs an argument not resolvable from this handler";
    }

    /// <summary>Finds the literal <c>MethodName(...)</c> call site inside the enclosing handler's own
    /// original body and resolves each argument expression back to a declared state var (see
    /// <see cref="StateVarExpressionResolver"/>) — including through one level of local-variable
    /// indirection, e.g. a search term assigned from a text field's own value earlier in the same
    /// handler and only then passed by name (confirmed live against a real fixture, not
    /// hypothetical). Returns <see langword="null"/> when the call site isn't found or any argument
    /// can't be traced to a state var — callers fall back to a labeled TODO rather than silently
    /// calling with the wrong argument count.</summary>
    /// <summary>The top-level arguments of the first call to <paramref name="methodName"/> in <paramref name="body"/>, with nested parentheses kept whole.</summary>
    private static List<string>? SplitCallArguments(string body, string methodName)
    {
        var m = Regex.Match(body, $@"(?<![\w.])(?:this\.)?{Regex.Escape(methodName)}\s*\(");
        if (!m.Success) return null;
        var args = new List<string>();
        var depth = 0;
        var start = m.Index + m.Length;
        var inStr = '\0';
        for (var i = start; i < body.Length; i++)
        {
            var c = body[i];
            if (inStr != '\0') { if (c == '\\') i++; else if (c == inStr) inStr = '\0'; continue; }
            if (c is '"' or '\'') { inStr = c; continue; }
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}')
            {
                if (depth == 0)
                {
                    var last = body[start..i].Trim();
                    if (last.Length > 0) args.Add(last);
                    return args;
                }
                depth--;
            }
            else if (c == ',' && depth == 0) { args.Add(body[start..i].Trim()); start = i + 1; }
        }
        return null;
    }

    internal static List<string>? ResolveArgsForStep(GenerationContext ctx, string methodName, string? handlerBody)
    {
        var paramCount = (ctx.MethodParameters.GetValueOrDefault(methodName) ?? new List<ParameterIr>()).Count;
        if (paramCount == 0)
        {
            return new List<string>();
        }
        if (string.IsNullOrEmpty(handlerBody))
        {
            return null;
        }
        var rawArgs = SplitCallArguments(handlerBody, methodName);
        if (rawArgs is null || rawArgs.Count != paramCount)
        {
            return null;
        }
        var resolved = new List<string>();
        foreach (var rawArg in rawArgs)
        {
            // `int.Parse((sender as LinkButton).CommandArgument)`: the clicked button's argument, passed to the handler as `commandArgument`.
            var cmd = Regex.Match(rawArg, @"^(?:(?:int|long|Int32|Int64)\.Parse|Convert\.ToInt(?:32|64)|Convert\.ToString)?\(?\s*(?:\(\s*sender\s+as\s+\w+\s*\)|\(\s*\w+\s*\)\s*sender|sender|e)\s*\.CommandArgument\s*\)?$");
            if (cmd.Success)
            {
                resolved.Add(Regex.IsMatch(rawArg, @"^(?:int|long|Int32|Int64)\.Parse|^Convert\.ToInt") ? "Number(commandArgument)" : "commandArgument");
                continue;
            }
            var r = StateVarExpressionResolver.Resolve(handlerBody, rawArg, ctx.DeclaredStateVars);
            if (r is null)
            {
                return null;
            }
            resolved.Add(r);
        }
        return resolved;
    }
}

/// <summary>Finalizes the entity name once the control pass has run — deterministic naming
/// convention (strip a leading "gv"/"grid"/"tbl"/"rpt"/"lst"/"dl" prefix, then a trailing "s"),
/// never a literal page-specific name.</summary>
internal static class ModelInference
{
    public static void Apply(GenerationContext ctx)
    {
        if (ctx.GridViewId is null || ctx.ModelFields.Count == 0)
        {
            return;
        }

        var id = ctx.GridViewId;
        foreach (var prefix in new[] { "gv", "grid", "tbl", "rpt", "lst", "dl" })
        {
            if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && id.Length > prefix.Length)
            {
                id = id[prefix.Length..];
                break;
            }
        }
        if (id.Length > 1 && id.EndsWith('s'))
        {
            id = id[..^1];
        }

        var genericNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "view", "view1", "grid", "grid1", "repeater", "repeater1", "rpt", "rpt1", "list", "list1", "item", "record", "table", "table1", "data", "data1"
        };
        if (genericNames.Contains(id) && !string.IsNullOrEmpty(ctx.PageName))
        {
            var comp = ctx.PageName;
            if (comp.EndsWith("List", StringComparison.OrdinalIgnoreCase) && comp.Length > 4)
            {
                comp = comp[..^4];
            }
            else if (comp.EndsWith('s') && comp.Length > 1)
            {
                comp = comp[..^1];
            }
            id = comp;
        }

        ctx.EntityName = ReactProjectGenerator.ToPascal(string.IsNullOrEmpty(id) ? "Record" : id);
    }
}

/// <summary>Wires WebForms Page_Load lifecycle into React mount-once useEffect hook,
/// splitting into 3 cases per architecture:
/// 1. !IsPostBack branch -> mount-once logic (useEffect(..., []))
/// 2. Postback data-rebind calls -> detected and dropped with explanatory comments
/// 3. Unconditional Page_Load logic -> marked with review markers.</summary>
internal static class PageLoadWiring
{
    private static readonly Regex ControlPropertyAssignment = new(
        @"\b(?<id>[A-Za-z_][A-Za-z0-9_]*)\.(?<prop>Text|Visible|Enabled)\s*=\s*(?<val>[^;]+);",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MethodCallPattern = new(
        @"\b(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(\s*\)\s*;",
        RegexOptions.Compiled);

    public static void Apply(List<MemberIr> members, GenerationContext ctx)
    {
        var pageLoad = members.FirstOrDefault(m =>
            m.Kind == MemberKind.Method &&
            string.Equals(m.Name, "Page_Load", StringComparison.OrdinalIgnoreCase));

        if (pageLoad is null)
        {
            return;
        }

        ctx.UsesPageLoadEffect = true;
        var rawBody = pageLoad.Body?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            ctx.HookDeclarations.Add(
                "useEffect(() => {\n" +
                "  // Page_Load lifecycle (empty in original WebForms)\n" +
                "}, []);");
            return;
        }

        var split = PageLoadPlanner.Split(rawBody);
        var mountBody = split.MountBody;
        var postBackBody = split.PostBackBody;
        var unconditionalBody = split.UnconditionalBody;

        var sb = new StringBuilder();
        sb.AppendLine("useEffect(() => {");
        sb.AppendLine("  // Page_Load lifecycle wiring (mount-once):");

        // Immediate redirection pattern (e.g. Response.Redirect("~/so/order/list.aspx"))
        var redirectMatch = Regex.Match(rawBody, @"Response\.Redirect\s*\(\s*[""'](?<url>[^""']+)[""']", RegexOptions.IgnoreCase);
        if (redirectMatch.Success)
        {
            var rawTarget = redirectMatch.Groups["url"].Value;
            var textBeforeRedirect = rawBody[..redirectMatch.Index];
            var isConditional = Regex.IsMatch(textBeforeRedirect, @"\b(if|else|switch|catch)\b", RegexOptions.IgnoreCase);
            var isDefensiveOrError = IsDefensiveOrErrorTarget(rawTarget);
            var resolvedTarget = RoutePathResolver.TryResolveInternalTarget(rawTarget, ctx.KnownPageRoutes);

            if (!isConditional && !isDefensiveOrError && resolvedTarget is not null)
            {
                ctx.UsesRouterNavigate = true;
                sb.AppendLine($"  navigate('{resolvedTarget}');");
            }
            else if (isDefensiveOrError)
            {
                sb.AppendLine($"  // Response.Redirect('{rawTarget}') omitted on mount — defensive guard/error redirect");
            }
            else if (resolvedTarget is null)
            {
                sb.AppendLine($"  // Response.Redirect('{rawTarget}') omitted on mount — target is external/unresolved in this batch");
            }
            else
            {
                sb.AppendLine($"  // Response.Redirect('{rawTarget}') omitted on mount — conditional branch in original WebForms");
            }
        }

        // Case 1: !IsPostBack mount logic
        if (!string.IsNullOrWhiteSpace(mountBody))
        {
            sb.AppendLine("  // Case 1: !IsPostBack mount logic (runs once on mount):");
            var originalMount = ReactProjectGenerator.CommentOriginalBody(mountBody);
            if (originalMount is not null)
            {
                foreach (var line in originalMount.Split('\n'))
                {
                    sb.AppendLine($"  {line}");
                }
            }

            // Emit reactive state updates for control state models assigned in mount logic
            foreach (Match m in ControlPropertyAssignment.Matches(mountBody))
            {
                var id = m.Groups["id"].Value;
                var prop = m.Groups["prop"].Value;
                var val = m.Groups["val"].Value.Trim();
                if (ctx.ControlStateModels.TryGetValue(id, out var model))
                {
                    var propCamel = ReactProjectGenerator.ToCamel(prop);
                    var setter = "set" + ReactProjectGenerator.ToPascal(model.CamelId);
                    var translatedVal = TranslateAssignmentValue(val, ctx, prop);
                    sb.AppendLine($"  {setter}(s => ({{ ...s, {propCamel}: {translatedVal} }}));");
                }
            }

            // ViewState["Key"] = literal; in the mount body -> component-local viewState object
            foreach (var (key, valueTs) in ViewStateMapper.Assignments(mountBody))
            {
                var value = valueTs ?? "undefined /* TODO: not resolvable from IR */";
                if (ViewStateMapper.OwnerOf(ctx.ViewState, key) is { } owner)
                {
                    sb.AppendLine($"  set{ReactProjectGenerator.ToPascal(ReactProjectGenerator.ToCamel(owner))}({value});");
                }
                else if (ctx.ViewStateVarName is { } vsName)
                {
                    sb.AppendLine($"  set{ReactProjectGenerator.ToPascal(vsName)}(s => ({{ ...s, '{key.Replace("'", "\\'")}': {value} }}));");
                }
            }

            // Emit method calls inside mount body
            foreach (Match m in MethodCallPattern.Matches(mountBody))
            {
                var methodName = m.Groups["name"].Value;
                if (!string.Equals(methodName, "Page_Load", StringComparison.OrdinalIgnoreCase) &&
                    !methodName.StartsWith("base.", StringComparison.OrdinalIgnoreCase))
                {
                    var camelMethod = ReactProjectGenerator.ToCamel(methodName);
                    if (ctx.GeneratedComponentScopedMethods.Contains(camelMethod))
                    {
                        sb.AppendLine($"  {camelMethod}();");
                    }
                    else if (ctx.EntityName is not null && (methodName.StartsWith("Load", StringComparison.OrdinalIgnoreCase) || methodName.StartsWith("Get", StringComparison.OrdinalIgnoreCase) || methodName.StartsWith("Bind", StringComparison.OrdinalIgnoreCase)))
                    {
                        var entityCamel = ReactProjectGenerator.ToCamel(ctx.EntityName);
                        sb.AppendLine($"  // {methodName}() -> Initial data load already handled by {entityCamel}Service.getAll() on mount");
                    }
                }
            }
        }

        // Case 2: Postback re-bind logic (dropped with explanatory comment)
        if (!string.IsNullOrWhiteSpace(postBackBody))
        {
            sb.AppendLine("  // Case 2: Postback re-bind logic (dropped — state persists across interactions in React SPA):");
            var originalPostBack = ReactProjectGenerator.CommentOriginalBody(postBackBody);
            if (originalPostBack is not null)
            {
                foreach (var line in originalPostBack.Split('\n'))
                {
                    sb.AppendLine($"  // Dropped redundant postback rebind call from Page_Load: {line.TrimStart('/', ' ')}");
                }
            }
        }

        // Case 3: Unconditional Page_Load logic (marked for review)
        if (!string.IsNullOrWhiteSpace(unconditionalBody))
        {
            sb.AppendLine("  // Case 3: Unconditional Page_Load logic (ran on every postback in original WebForms):");
            sb.AppendLine("  // TODO: ran on every postback in original — verify if repeated execution is actually needed here");
            var originalUnconditional = ReactProjectGenerator.CommentOriginalBody(unconditionalBody);
            if (originalUnconditional is not null)
            {
                foreach (var line in originalUnconditional.Split('\n'))
                {
                    sb.AppendLine($"  {line}");
                }
            }
        }

        sb.Append("}, []);");
        ctx.HookDeclarations.Add(sb.ToString());
    }

    private static string TranslateAssignmentValue(string val, GenerationContext ctx, string targetProp = "")
    {
        val = val.Trim();
        var isBoolProp = string.Equals(targetProp, "Visible", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(targetProp, "Enabled", StringComparison.OrdinalIgnoreCase);

        if (val.StartsWith("\"") && val.EndsWith("\""))
        {
            return $"'{ControlRenderer.EscapeJsString(val[1..^1])}'";
        }
        if (string.Equals(val, "true", StringComparison.OrdinalIgnoreCase)) return "true";
        if (string.Equals(val, "false", StringComparison.OrdinalIgnoreCase)) return "false";
        if (int.TryParse(val, out _)) return val;

        var memberMatch = Regex.Match(val, @"^(?<id>[A-Za-z_][A-Za-z0-9_]*)\.(?<prop>[A-Za-z_][A-Za-z0-9_]*)$");
        if (memberMatch.Success)
        {
            var srcId = memberMatch.Groups["id"].Value;
            var srcProp = memberMatch.Groups["prop"].Value;
            var srcCamel = ReactProjectGenerator.ToCamel(srcId);
            if (ctx.DeclaredStateVars.Contains(srcCamel))
            {
                return srcCamel;
            }
            if (ctx.ControlStateModels.TryGetValue(srcId, out var srcModel))
            {
                return $"{srcModel.CamelId}.{ReactProjectGenerator.ToCamel(srcProp)}";
            }
        }

        return isBoolProp
            ? $"/* TODO: not resolvable from IR: {val} */ true"
            : $"/* TODO: not resolvable from IR: {val} */ ''";
    }

    private static bool IsDefensiveOrErrorTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return true;
        var trimmed = target.Trim('~', '/', '\\', ' ');
        if (string.IsNullOrEmpty(trimmed) || trimmed == "#") return true;
        var lower = trimmed.ToLowerInvariant();
        return lower.StartsWith("error") ||
               lower.Contains("/error") ||
               lower.Contains("accessdenied") ||
               lower.Contains("404") ||
               lower.Contains("500") ||
               lower.Contains("unauthorized") ||
               lower.Contains("login");
    }
}
