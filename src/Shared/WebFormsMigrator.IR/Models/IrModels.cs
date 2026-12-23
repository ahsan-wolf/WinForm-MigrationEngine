namespace WebFormsMigrator.IR.Models;

// Phase 0 scaffold — draft shape only, see docs/ir-platform/PLAN.md.
// Framework-neutral: no Blazor- or Web-Forms-specific types belong here.

public static class IrSchema
{
    public const string Version = "0.1.0";
}

public enum MemberKind
{
    Property,
    Field,
    Method,
    Event,
    Enum,
    Constructor
}

public enum Visibility
{
    Public,
    Protected,
    Private,
    Internal
}

public class EnumMemberIr
{
    public string Name { get; set; } = string.Empty;
    public string? Value { get; set; }
}

public class MemberIr
{
    public MemberKind Kind { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public Visibility Visibility { get; set; }
    public bool IsStatic { get; set; }
    public List<ParameterIr> Parameters { get; set; } = new();
    public string? Body { get; set; }
    public string? Initializer { get; set; }
    public List<EnumMemberIr> EnumMembers { get; set; } = new();

    /// <summary>Attribute names (e.g. "WebMethod") found on this member's declaration, name only —
    /// not a full attribute-argument model. Currently populated for methods only, so patterns like
    /// ASP.NET PageMethods (<c>[WebMethod]</c> static methods called from client-side JS) can be
    /// detected and disclosed, even though the pattern itself isn't otherwise represented in the IR.</summary>
    public List<string> Attributes { get; set; } = new();
}

public class ParameterIr
{
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string? DefaultValue { get; set; }
}

public class ControlNodeIr
{
    public string Id { get; set; } = string.Empty;
    public string TagName { get; set; } = string.Empty;
    public Dictionary<string, string> Attributes { get; set; } = new();
    public List<ControlNodeIr> Children { get; set; } = new();
    public string? RawContent { get; set; }
    /// <summary>Inferred plain-language purpose of this control, e.g. "Persists form data".</summary>
    public string? Semantic { get; set; }
}

/// <summary>A single navigation action originating from a control: a link, cross-page
/// postback, or a Response.Redirect/Server.Transfer inside an event handler body.</summary>
public class NavigationIr
{
    public string SourceControlId { get; set; } = string.Empty;
    public string TriggerEvent { get; set; } = string.Empty; // e.g. NavigateUrl, PostBackUrl, OnClick
    public string Target { get; set; } = string.Empty; // URL or page name
    public string TargetType { get; set; } = string.Empty; // Url, CrossPagePostBack, Redirect, ServerTransfer
    public string? Semantic { get; set; }
}

/// <summary>One step in a workflow: a method invoked as part of handling a trigger event.</summary>
public class WorkflowStepIr
{
    public string MethodName { get; set; } = string.Empty;
    public string? Semantic { get; set; }
}

/// <summary>The chain of logic that runs when a control's event fires — control -> handler -> the
/// methods that handler calls — with an inferred semantic summary of the overall action.</summary>
public class WorkflowIr
{
    public string Name { get; set; } = string.Empty;
    public string TriggerControlId { get; set; } = string.Empty;
    public string TriggerEvent { get; set; } = string.Empty;
    public string HandlerMethod { get; set; } = string.Empty;
    public List<WorkflowStepIr> Steps { get; set; } = new();
    public string? Semantic { get; set; }
}

public class CssAssetIr
{
    public string? Source { get; set; } // linked href, or null for inline
    public string? InlineContent { get; set; }
    public List<string> ReferencedByControlIds { get; set; } = new();
}

public class JsAssetIr
{
    public string? Source { get; set; } // linked src, or null for inline
    public string? InlineContent { get; set; }
    public List<string> ReferencedByControlIds { get; set; } = new();
}

/// <summary>IR for a `.master` file (TASK_master-page-layout.md, Part 2 step 1). Deliberately the
/// same shape as any page's own <see cref="PageIr.RootControl"/> — a master page's markup is still
/// ASP.NET markup with controls in it, not a fundamentally different format, so it reuses the same
/// control-tree extraction rather than a parallel one. <see cref="ContentPlaceHolderIds"/> is the
/// list a content page's own <c>asp:Content</c> <c>ContentPlaceHolderID</c> attribute correlates
/// against by ID — nothing more than that correlation key is captured here yet.</summary>
public class MasterPageIr
{
    public string SchemaVersion { get; set; } = IrSchema.Version;
    public string Name { get; set; } = string.Empty;
    public ControlNodeIr? RootControl { get; set; }
    public List<string> ContentPlaceHolderIds { get; set; } = new();

    /// <summary>Same shape and same extraction logic as <see cref="PageIr.Navigations"/> (TASK_master-page-layout.md
    /// Part 2b) — a master page's own nav links (e.g. `NavigateUrl`) must route through the identical
    /// NavigationIr/React-Router mechanism every other page's links use, not a separate rendering path.</summary>
    public List<NavigationIr> Navigations { get; set; } = new();
}

public class PageIr
{
    public string SchemaVersion { get; set; } = IrSchema.Version;
    public string Name { get; set; } = string.Empty;
    /// <summary>The source file's path relative to the analyzed project root (e.g. "Order/Dashboard.aspx"),
    /// when known — additive, optional (TASK_folder-aware-routing.md): older/hand-built IR JSON without
    /// this field deserializes fine and just can't be folder-disambiguated. Used only when two pages'
    /// <see cref="Name"/> collide in the same batch; every other pipeline stays name-only, unchanged.</summary>
    public string? RelativePath { get; set; }
    public string? MasterPageName { get; set; }
    public ControlNodeIr? RootControl { get; set; }
    public List<MemberIr> Members { get; set; } = new();
    public List<CssAssetIr> CssAssets { get; set; } = new();
    public List<JsAssetIr> JsAssets { get; set; } = new();
    public List<NavigationIr> Navigations { get; set; } = new();
    public List<WorkflowIr> Workflows { get; set; } = new();
}
