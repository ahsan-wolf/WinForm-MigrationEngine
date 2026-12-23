using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts.WebApi;

public enum MethodScope
{
    /// <summary>Stays in the frontend: touches control state, ViewState/Session/Request, page fields, or is an event/lifecycle handler.</summary>
    ComponentScoped,

    /// <summary>Moves to the backend service: data access, or data in/out with no UI dependency.</summary>
    ServiceBoundary
}

/// <summary>Why a method was classified the way it was, and which signals were seen. Kept for review/README output.</summary>
public sealed class MethodClassification
{
    public MethodScope Scope { get; init; }
    public bool IsHandlerOrLifecycle { get; init; }
    public bool IsWebMethod { get; init; }
    public bool UsesDataAccess { get; init; }
    public bool UsesControls { get; init; }
    public bool UsesPageState { get; init; }
    public bool UsesInstanceState { get; init; }
    public bool BodyAvailable { get; init; }

    /// <summary>Service-boundary method that also reads UI state or page fields: its data part goes to the service,
    /// and those references must become parameters (marked TODO in the generated service).</summary>
    public bool IsMixed => Scope == MethodScope.ServiceBoundary && (UsesControls || UsesPageState || UsesInstanceState);

    public string Reason { get; init; } = string.Empty;
}

/// <summary>
/// Classifies a code-behind method as component-scoped or service-boundary from IR structure only:
/// workflow wiring, member kinds, parameter shapes, attributes and a syntax-only read of the method body.
/// It never looks at a method's, control's or page's name for meaning (only the fixed ASP.NET framework
/// contract: lifecycle event names, the Session/ViewState/Request/... intrinsics, and ADO.NET type names).
/// </summary>
public static class MethodClassifier
{
    // ASP.NET framework contract (identical in every WebForms project) — not project-specific naming.
    private static readonly HashSet<string> LifecycleNames = new(StringComparer.Ordinal)
    {
        "Page_Load", "Page_Init", "Page_PreInit", "Page_InitComplete", "Page_PreLoad", "Page_LoadComplete",
        "Page_PreRender", "Page_PreRenderComplete", "Page_Unload", "Page_Error", "OnInit", "OnLoad", "OnPreRender",
        "OnUnload", "Application_Start", "Session_Start"
    };

    private static readonly HashSet<string> PageStateIntrinsics = new(StringComparer.Ordinal)
    {
        "ViewState", "Session", "Application", "Cache", "Request", "Response", "Server", "Page", "IsPostBack",
        "HttpContext", "Context", "User", "FindControl", "Master", "Form", "ClientScript", "ScriptManager"
    };

    private static readonly HashSet<string> DataAccessTypes = new(StringComparer.Ordinal)
    {
        "SqlConnection", "SqlCommand", "SqlDataAdapter", "SqlDataReader", "DbConnection", "DbCommand", "DbDataAdapter",
        "OleDbConnection", "OleDbCommand", "OdbcConnection", "OdbcCommand", "OracleConnection", "OracleCommand"
    };

    private static readonly HashSet<string> DataAccessCalls = new(StringComparer.Ordinal)
    {
        "ExecuteReader", "ExecuteNonQuery", "ExecuteScalar", "Fill", "ExecuteReaderAsync", "ExecuteNonQueryAsync", "ExecuteScalarAsync"
    };

    public static MethodClassification Classify(MemberIr method, PageIr page)
    {
        var isWebMethod = method.Attributes.Any(a => a.Contains("WebMethod", StringComparison.OrdinalIgnoreCase));

        // A [WebMethod] is already an HTTP endpoint in the source: always service-boundary.
        if (isWebMethod)
        {
            var bodyInfo = Analyze(method, page);
            return Build(MethodScope.ServiceBoundary, method, isHandlerOrLifecycle: false, isWebMethod: true, bodyInfo, "[WebMethod] page method");
        }

        var isHandler = IsHandlerOrLifecycle(method, page);
        var info = Analyze(method, page);
        if (isHandler)
            return Build(MethodScope.ComponentScoped, method, true, false, info, "event handler / lifecycle method");

        // Without a body (hand-built IR, abstract) nothing UI-specific can be seen: treat as a data operation.
        if (!info.BodyAvailable)
            return Build(MethodScope.ServiceBoundary, method, false, false, info, "no body in IR; not a handler");

        if (info.UsesDataAccess)
            return Build(MethodScope.ServiceBoundary, method, false, false, info,
                info.UsesControls || info.UsesPageState || info.UsesInstanceState ? "data access mixed with UI/page state" : "data access");

        // No data access: it is only movable when it does not depend on UI/page state, and it moves data in or out.
        if (info.UsesControls || info.UsesPageState || info.UsesInstanceState)
            return Build(MethodScope.ComponentScoped, method, false, false, info, "depends on control, page or instance state");

        var movesData = method.Parameters.Count > 0 || IsValueReturn(method.Type);
        return movesData
            ? Build(MethodScope.ServiceBoundary, method, false, false, info, "self-contained: data in/out, no UI dependency")
            : Build(MethodScope.ComponentScoped, method, false, false, info, "no parameters, no return value, no data access");
    }

    private static MethodClassification Build(MethodScope scope, MemberIr method, bool isHandlerOrLifecycle, bool isWebMethod, BodyInfo info, string reason) =>
        new()
        {
            Scope = scope,
            IsHandlerOrLifecycle = isHandlerOrLifecycle,
            IsWebMethod = isWebMethod,
            UsesDataAccess = info.UsesDataAccess,
            UsesControls = info.UsesControls,
            UsesPageState = info.UsesPageState,
            UsesInstanceState = info.UsesInstanceState,
            BodyAvailable = info.BodyAvailable,
            Reason = reason
        };

    private static bool IsValueReturn(string type) =>
        !string.IsNullOrWhiteSpace(type) && !type.Trim().Equals("void", StringComparison.OrdinalIgnoreCase);

    private static bool IsHandlerOrLifecycle(MemberIr method, PageIr page)
    {
        if (LifecycleNames.Contains(method.Name)) return true;

        // Wired as the handler of a control event in the workflow facet.
        if (page.Workflows.Any(w => string.Equals(w.HandlerMethod, method.Name, StringComparison.Ordinal))) return true;

        // Classic event-handler shape: (object sender, <...>EventArgs e).
        if (method.Parameters.Count == 2 &&
            method.Parameters[0].Type.Trim().Equals("object", StringComparison.OrdinalIgnoreCase) &&
            method.Parameters[1].Type.Trim().EndsWith("EventArgs", StringComparison.Ordinal))
            return true;

        return false;
    }

    private sealed record BodyInfo(bool BodyAvailable, bool UsesDataAccess, bool UsesControls, bool UsesPageState, bool UsesInstanceState);

    private static BodyInfo Analyze(MemberIr method, PageIr page)
    {
        if (string.IsNullOrWhiteSpace(method.Body)) return new BodyInfo(false, false, false, false, false);

        var text = method.Body.Trim();
        var block = text.StartsWith("{", StringComparison.Ordinal) ? text : "{" + text + "}";
        var statement = SyntaxFactory.ParseStatement(block);

        var controlIds = new HashSet<string>(StringComparer.Ordinal);
        if (page.RootControl != null) CollectControlIds(page.RootControl, controlIds);

        var instanceMembers = new HashSet<string>(
            page.Members.Where(m => m.Kind is MemberKind.Field or MemberKind.Property).Select(m => m.Name),
            StringComparer.Ordinal);

        // Names the method declares itself (parameters, locals) shadow page members/controls.
        var locals = new HashSet<string>(method.Parameters.Select(p => p.Name), StringComparer.Ordinal);
        foreach (var v in statement.DescendantNodes().OfType<VariableDeclaratorSyntax>()) locals.Add(v.Identifier.Text);
        foreach (var p in statement.DescendantNodes().OfType<ParameterSyntax>()) locals.Add(p.Identifier.Text);
        foreach (var f in statement.DescendantNodes().OfType<ForEachStatementSyntax>()) locals.Add(f.Identifier.Text);

        bool data = false, controls = false, pageState = false, instance = false;

        foreach (var name in statement.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var id = name.Identifier.Text;

            // A member-access right-hand side (`x.Name`) is a member of something else, not a page-level name,
            // except `this.Name`.
            var isMemberName = name.Parent is MemberAccessExpressionSyntax ma && ma.Name == name && ma.Expression is not ThisExpressionSyntax;
            if (isMemberName)
            {
                if (DataAccessCalls.Contains(id)) data = true;
                continue;
            }

            if (DataAccessTypes.Contains(id)) data = true;
            if (DataAccessCalls.Contains(id) && name.Parent is InvocationExpressionSyntax) data = true;
            if (locals.Contains(id)) continue;

            if (PageStateIntrinsics.Contains(id)) pageState = true;
            else if (controlIds.Contains(id)) controls = true;
            else if (instanceMembers.Contains(id)) instance = true;
        }

        return new BodyInfo(true, data, controls, pageState, instance);
    }

    private static void CollectControlIds(ControlNodeIr node, HashSet<string> ids)
    {
        if (!string.IsNullOrWhiteSpace(node.Id)) ids.Add(node.Id);
        foreach (var c in node.Children) CollectControlIds(c, ids);
    }
}
