using System.Text;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts.WebApi;

/// <summary>
/// Extracts code-behind methods and constructs idiomatic ASP.NET Core REST API controllers.
/// </summary>
public static class ApiControllerBuilder
{
    public static List<ApiControllerDefinition> ExtractControllers(IEnumerable<PageIr> pageIrs)
    {
        var controllers = new List<ApiControllerDefinition>();
        var list = pageIrs.ToList();
        var nameMap = ReactProjectGenerator.BuildComponentNameMap(list);

        foreach (var page in list)
        {
            var controller = ExtractController(page, nameMap);
            if (controller != null && controller.Actions.Count > 0)
            {
                controllers.Add(controller);
            }
        }

        return controllers;
    }

    public static ApiControllerDefinition? ExtractController(PageIr page, IReadOnlyDictionary<string, string>? nameMap = null)
    {
        var candidateMethods = page.Members
            .Where(m => m.Kind == MemberKind.Method && IsApiCandidateMethod(m, page))
            .ToList();

        if (candidateMethods.Count == 0)
        {
            return null;
        }

        var baseName = QualifiedBaseName(page, nameMap);

        var controllerName = $"{baseName}Controller";
        var entityName = baseName.EndsWith("Management", StringComparison.OrdinalIgnoreCase)
            ? baseName[..^10]
            : baseName;

        var routeKebab = NameCasing.ToKebabCase(baseName);
        var controllerDef = new ApiControllerDefinition
        {
            ControllerName = controllerName,
            RoutePrefix = $"api/{routeKebab}",
            EntityName = entityName,
            SourcePageName = page.Name
        };

        // C# overloads (or a method repeated in the IR) would map to the same action name, which breaks the service
        // interface and the routes. An exact duplicate (same name and parameter types) adds nothing and is skipped;
        // a real overload keeps its logic under a numeric suffix so no action is lost.
        var seenSignatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Names already taken by real methods are reserved up front, so a generated suffix (GetItems2) never collides
        // with a source method that is genuinely called GetItems2.
        var usedNames = new HashSet<string>(candidateMethods.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);
        var firstSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var method in candidateMethods)
        {
            var signature = method.Name + "(" + string.Join(",", method.Parameters.Select(p => p.Type)) + ")";
            if (!seenSignatures.Add(signature)) continue;

            var action = MapMethodToAction(method, page.Name, entityName);
            action.Classification = MethodClassifier.Classify(method, page);
            AddEntityBodyParameter(action, entityName);
            if (!firstSeen.Add(action.ActionName))
            {
                var n = 2;
                while (usedNames.Contains($"{action.ActionName}{n}")) n++;
                action.ActionName = $"{action.ActionName}{n}";
                usedNames.Add(action.ActionName);
                action.RouteTemplate = InferRouteTemplate(action.ActionName, action.Verb);
            }
            controllerDef.Actions.Add(action);
        }

        MakeRoutesUnique(controllerDef);
        return controllerDef;
    }

    /// <summary>
    /// Two actions with the same verb and route in one controller fail at request time (ambiguous match). Dropping a verb prefix
    /// ("Get", "Search") from the route can make two different methods land on the same one; the later action then keeps its full
    /// name as its route (numbered if still taken), and a parameter that was bound from a removed route placeholder moves to the query.
    /// </summary>
    private static void MakeRoutesUnique(ApiControllerDefinition controller)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var action in controller.Actions)
        {
            if (taken.Add($"{action.Verb} {action.RouteTemplate}")) continue;

            var full = NameCasing.ToKebabCase(action.ActionName);
            var candidate = full;
            for (var n = 2; !taken.Add($"{action.Verb} {candidate}"); n++) candidate = $"{full}-{n}";
            action.RouteTemplate = candidate;
            foreach (var p in action.Parameters.Where(p => p.BindingSource == ParameterBindingSource.FromRoute))
                p.BindingSource = ParameterBindingSource.FromQuery;
        }
    }

    /// <summary>
    /// A WebForms insert/update usually takes no parameters: it reads the form's controls. Over HTTP those values have to
    /// arrive somewhere, so such a write takes the entity as its JSON body (the shape the generated frontend already sends).
    /// A method that declares its own parameters keeps them.
    /// </summary>
    private static void AddEntityBodyParameter(ApiActionDefinition action, string entityName)
    {
        if (action.Parameters.Count != 0 || string.IsNullOrWhiteSpace(action.OriginalBody)) return;
        if (action.Classification is not { UsesDataAccess: true }) return;
        if (SqlVerbClassifier.Classify(action.OriginalBody) is not (SqlVerb.Insert or SqlVerb.Update)) return;

        action.Parameters.Add(new ApiParameterDefinition
        {
            Name = "item",
            Type = $"{entityName}Dto",
            BindingSource = ParameterBindingSource.FromBody
        });
    }

    /// <summary>Single source of truth for a page's controller base name, shared with the generated
    /// frontend services so their live-API routes always match the generated controllers.</summary>
    public static string ControllerBaseName(string pageName)
    {
        var baseName = NameCasing.SanitizePageName(pageName);
        return baseName.EndsWith("Page", StringComparison.OrdinalIgnoreCase) ? baseName[..^4] : baseName;
    }

    /// <summary>Controller base name of a page inside a batch: the bare name when unique, otherwise the folder-qualified
    /// component name the frontend uses (so two <c>ActorForm</c> pages in different folders get two controllers, services,
    /// repositories and DTOs instead of one overwriting the other).</summary>
    public static string QualifiedBaseName(PageIr page, IReadOnlyDictionary<string, string>? nameMap)
    {
        var key = page.RelativePath ?? page.Name;
        return nameMap is not null && nameMap.TryGetValue(key, out var mapped) ? ControllerBaseName(mapped) : ControllerBaseName(page.Name);
    }

    /// <summary>Route prefix (e.g. <c>api/actor-management</c>) of the controller generated for a page.</summary>
    public static string RoutePrefixFor(string pageName) => $"api/{NameCasing.ToKebabCase(ControllerBaseName(pageName))}";

    /// <summary>Full relative API path for a code-behind method on a page's controller.</summary>
    public static string ActionPath(string pageName, string methodName, MemberIr? method = null)
    {
        var route = InferRouteTemplate(methodName, method is null ? InferHttpMethod(methodName) : InferVerb(method));
        return string.IsNullOrEmpty(route) ? RoutePrefixFor(pageName) : $"{RoutePrefixFor(pageName)}/{route}";
    }

    /// <summary>
    /// A method becomes an API action when <see cref="MethodClassifier"/> says it is service-boundary
    /// (data access, or self-contained data in/out, or a [WebMethod]). Decided from IR structure, never from the method name.
    /// </summary>
    public static bool IsApiCandidateMethod(MemberIr member, PageIr page) =>
        member.Kind == MemberKind.Method && MethodClassifier.Classify(member, page).Scope == MethodScope.ServiceBoundary;

    public static ApiActionDefinition MapMethodToAction(MemberIr method, string pageName, string defaultEntityName)
    {
        var name = method.Name;
        var verb = InferVerb(method);
        var routeTemplate = InferRouteTemplate(name, verb);
        var isWebMethod = method.Attributes.Any(a => a.Contains("WebMethod", StringComparison.OrdinalIgnoreCase));

        var action = new ApiActionDefinition
        {
            ActionName = name,
            Verb = verb,
            RouteTemplate = routeTemplate,
            OriginalMethodName = name,
            OriginalSourceFile = pageName,
            OriginalBody = method.Body,
            IsWebMethod = isWebMethod
        };

        // Map parameters
        foreach (var param in method.Parameters)
        {
            var pDef = new ApiParameterDefinition
            {
                Name = param.Name,
                Type = DtoBuilder.MapToCSharpType(param.Type),
                DefaultValue = param.DefaultValue
            };

            // Bind complex objects or DTOs from body, primitives from query/route
            if (IsDelegateType(pDef.Type) || IsInterfaceType(pDef.Type))
            {
                pDef.BindingSource = ParameterBindingSource.FromServices;
            }
            else if (verb is HttpMethodVerb.Post or HttpMethodVerb.Put &&
                !IsPrimitiveType(pDef.Type))
            {
                pDef.BindingSource = ParameterBindingSource.FromBody;
            }
            else if (routeTemplate.Contains($"{{{param.Name}}}", StringComparison.OrdinalIgnoreCase))
            {
                pDef.BindingSource = ParameterBindingSource.FromRoute;
            }
            else
            {
                pDef.BindingSource = ParameterBindingSource.FromQuery;
            }

            action.Parameters.Add(pDef);
        }

        // ASP.NET Core allows only one [FromBody] parameter per action (more fails at startup in MapControllers).
        foreach (var extra in action.Parameters.Where(p => p.BindingSource == ParameterBindingSource.FromBody).Skip(1))
        {
            extra.BindingSource = ParameterBindingSource.FromQuery;
            extra.BodyMovedToQuery = true;
        }

        // Map return type
        if (!string.IsNullOrWhiteSpace(method.Type) && method.Type != "void")
        {
            var csharpType = DtoBuilder.MapToCSharpType(method.Type);
            action.ResponseDtoType = csharpType;
            action.ReturnType = $"ActionResult<{csharpType}>";
        }
        else
        {
            // If method is a Get/Load, default response to an entity DTO or collection
            if (verb == HttpMethodVerb.Get)
            {
                var dtoType = $"{defaultEntityName}Dto";
                action.ResponseDtoType = $"IEnumerable<{dtoType}>";
                action.ReturnType = $"ActionResult<IEnumerable<{dtoType}>>";
            }
            else
            {
                action.ReturnType = "IActionResult";
            }
        }

        return action;
    }

    /// <summary>
    /// HTTP verb of a migrated method, decided from what its body does: the SQL statement it runs (SELECT → GET,
    /// INSERT → POST, UPDATE → PUT, DELETE → DELETE), else whether it executes a non-query, else — for a body with
    /// no data access — GET when it only reads (primitive parameters, returns a value) and POST otherwise.
    /// With no body in the IR there is nothing to inspect, so the name convention is the only signal left.
    /// </summary>
    public static HttpMethodVerb InferVerb(MemberIr method)
    {
        var verb = InferVerbFromBody(method);
        // A [WebMethod] was invoked by POST (the PageMethods protocol has no GET unless opted in). It stays a GET only when its
        // SQL is provably a SELECT; a call that may write must not become a cacheable, replayable GET.
        var isWebMethod = method.Attributes.Any(a => a.Contains("WebMethod", StringComparison.OrdinalIgnoreCase));
        if (verb == HttpMethodVerb.Get && isWebMethod && SqlVerbClassifier.Classify(method.Body) != SqlVerb.Select) return HttpMethodVerb.Post;
        return verb;
    }

    /// <summary>Func&lt;..&gt;, Action&lt;..&gt;, Predicate&lt;..&gt;, EventHandler... : a callback the original page handed to a helper.</summary>
    /// <summary>An interface-named type (<c>IFoo</c>): the model binder and JSON deserializer cannot create one from a request.</summary>
    internal static bool IsInterfaceType(string type)
    {
        var t = type.Trim().TrimEnd('?');
        var generic = t.IndexOf('<');
        var head = generic >= 0 ? t[..generic] : t;
        if (head.Contains('.')) head = head[(head.LastIndexOf('.') + 1)..];
        return head.Length > 2 && head[0] == 'I' && char.IsUpper(head[1]) && !head.StartsWith("IEnumerable") && !head.StartsWith("IList")
            && !head.StartsWith("ICollection") && !head.StartsWith("IDictionary") && !head.StartsWith("IReadOnly") && !head.StartsWith("ISet");
    }

    internal static bool IsDelegateType(string type)
    {
        var t = type.Trim().TrimEnd('?');
        var generic = t.IndexOf('<');
        var head = generic >= 0 ? t[..generic] : t;
        return head is "Func" or "Action" or "Predicate" or "Delegate" or "Comparison" or "Converter"
            or "EventHandler" or "MulticastDelegate" or "System.Func" or "System.Action";
    }

    private static HttpMethodVerb InferVerbFromBody(MemberIr method)
    {
        var body = method.Body;
        if (string.IsNullOrWhiteSpace(body)) return InferHttpMethod(method.Name);

        switch (SqlVerbClassifier.Classify(body))
        {
            case SqlVerb.Select: return HttpMethodVerb.Get;
            case SqlVerb.Insert: return HttpMethodVerb.Post;
            case SqlVerb.Update: return HttpMethodVerb.Put;
            case SqlVerb.Delete: return HttpMethodVerb.Delete;
        }

        // Data access whose SQL text isn't a plain statement (stored procedure, built string): a non-query writes.
        if (DatabaseAccessDetector.IsDatabaseAccess(body))
            return body.Contains("ExecuteNonQuery", StringComparison.Ordinal) ? HttpMethodVerb.Post : HttpMethodVerb.Get;

        var readsOnly = !string.IsNullOrWhiteSpace(method.Type)
            && !method.Type.Trim().Equals("void", StringComparison.OrdinalIgnoreCase)
            && method.Parameters.All(p => IsPrimitiveType(DtoBuilder.MapToCSharpType(p.Type)));
        return readsOnly ? HttpMethodVerb.Get : HttpMethodVerb.Post;
    }

    /// <summary>Name-convention fallback, used only when the IR carries no method body.</summary>
    public static HttpMethodVerb InferHttpMethod(string methodName)
    {
        if (methodName.StartsWith("Get", StringComparison.OrdinalIgnoreCase) ||
            methodName.StartsWith("Load", StringComparison.OrdinalIgnoreCase) ||
            methodName.StartsWith("Fetch", StringComparison.OrdinalIgnoreCase) ||
            methodName.StartsWith("Find", StringComparison.OrdinalIgnoreCase) ||
            methodName.StartsWith("Search", StringComparison.OrdinalIgnoreCase) ||
            methodName.StartsWith("Select", StringComparison.OrdinalIgnoreCase) ||
            methodName.StartsWith("Read", StringComparison.OrdinalIgnoreCase) ||
            methodName.StartsWith("List", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethodVerb.Get;
        }

        if (methodName.StartsWith("Delete", StringComparison.OrdinalIgnoreCase) ||
            methodName.StartsWith("Remove", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethodVerb.Delete;
        }

        if (methodName.StartsWith("Update", StringComparison.OrdinalIgnoreCase) ||
            methodName.StartsWith("Modify", StringComparison.OrdinalIgnoreCase) ||
            methodName.StartsWith("Edit", StringComparison.OrdinalIgnoreCase) ||
            methodName.StartsWith("Put", StringComparison.OrdinalIgnoreCase))
        {
            return HttpMethodVerb.Put;
        }

        return HttpMethodVerb.Post;
    }

    public static string InferRouteTemplate(string methodName, HttpMethodVerb verb)
    {
        // Strip common prefix
        var cleanName = methodName;
        foreach (var prefix in new[] { "Get", "Load", "Fetch", "Find", "Search", "Select", "Save", "Insert", "Create", "Add", "Update", "Modify", "Delete", "Remove" })
        {
            if (cleanName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && cleanName.Length > prefix.Length && InferHttpMethod(prefix) == verb)
            {
                cleanName = cleanName[prefix.Length..];
                break;
            }
        }

        var kebab = NameCasing.ToKebabCase(cleanName);
        if (kebab == "all" || kebab == "list" || string.IsNullOrWhiteSpace(kebab))
        {
            return "";
        }

        return kebab;
    }

    /// <summary>True when no GET action answers the controller's root route, so the frontend's list call
    /// (<c>GET {RoutePrefix}</c>) would 404. Derived from the generated actions, not from names.</summary>
    public static bool NeedsRootList(ApiControllerDefinition controller) =>
        !controller.Actions.Any(a => a.Verb == HttpMethodVerb.Get && string.IsNullOrWhiteSpace(a.RouteTemplate));

    /// <summary>Name of the generated root-list action/service method; never collides with a migrated action.</summary>
    public static string RootListName(ApiControllerDefinition controller)
    {
        var name = "ListAll";
        while (controller.Actions.Any(a => a.ActionName.Equals(name, StringComparison.OrdinalIgnoreCase))) name += "_";
        return name;
    }

    public static bool IsPrimitiveType(string type)
    {
        var clean = type.Trim().TrimEnd('?').ToLowerInvariant();
        return clean is "string" or "int" or "long" or "bool" or "decimal" or "double" or "float" or "guid" or "datetime";
    }

    public static string BuildControllerSource(ApiControllerDefinition controller, string rootNamespace = "WebFormsMigrator.Api")
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine($"// Modern .NET 8 REST Web API Controller migrated from {controller.SourcePageName}.");
        sb.AppendLine("// Code-behind business logic is preserved as backend endpoints rather than client TypeScript.");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.AspNetCore.Mvc;");
        sb.AppendLine($"using {rootNamespace}.Models;");
        sb.AppendLine($"using {rootNamespace}.Services;");
        sb.AppendLine();
        sb.AppendLine($"namespace {rootNamespace}.Controllers;");
        sb.AppendLine();
        sb.AppendLine("[ApiController]");
        sb.AppendLine($"[Route(\"{controller.RoutePrefix}\")]");
        sb.AppendLine($"public class {controller.ControllerName} : ControllerBase");
        sb.AppendLine("{");

        var serviceInterface = $"I{controller.EntityName}Service";
        var serviceField = $"_{char.ToLowerInvariant(controller.EntityName[0])}{controller.EntityName[1..]}Service";

        sb.AppendLine($"    private readonly {serviceInterface} {serviceField};");
        sb.AppendLine($"    private readonly ILogger<{controller.ControllerName}> _logger;");
        sb.AppendLine();
        sb.AppendLine($"    public {controller.ControllerName}({serviceInterface} service, ILogger<{controller.ControllerName}> logger)");
        sb.AppendLine("    {");
        sb.AppendLine($"        {serviceField} = service;");
        sb.AppendLine("        _logger = logger;");
        sb.AppendLine("    }");

        foreach (var action in controller.Actions)
        {
            sb.AppendLine();
            BuildControllerAction(sb, action, serviceField);
        }

        if (NeedsRootList(controller))
        {
            var listName = RootListName(controller);
            sb.AppendLine();
            sb.AppendLine("    /// <summary>Entity list for the frontend's list call; no migrated method maps to this route.</summary>");
            sb.AppendLine("    [HttpGet]");
            sb.AppendLine($"    public async Task<ActionResult<IEnumerable<{controller.EntityName}Dto>>> {listName}()");
            sb.AppendLine("    {");
            sb.AppendLine($"        return Ok(await {serviceField}.{listName}Async());");
            sb.AppendLine("    }");
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void BuildControllerAction(StringBuilder sb, ApiActionDefinition action, string serviceField)
    {
        var httpAttr = action.Verb switch
        {
            HttpMethodVerb.Get => string.IsNullOrWhiteSpace(action.RouteTemplate) ? "[HttpGet]" : $"[HttpGet(\"{action.RouteTemplate}\")]",
            HttpMethodVerb.Post => string.IsNullOrWhiteSpace(action.RouteTemplate) ? "[HttpPost]" : $"[HttpPost(\"{action.RouteTemplate}\")]",
            HttpMethodVerb.Put => string.IsNullOrWhiteSpace(action.RouteTemplate) ? "[HttpPut]" : $"[HttpPut(\"{action.RouteTemplate}\")]",
            HttpMethodVerb.Delete => string.IsNullOrWhiteSpace(action.RouteTemplate) ? "[HttpDelete]" : $"[HttpDelete(\"{action.RouteTemplate}\")]",
            _ => "[HttpPost]"
        };

        sb.AppendLine($"    /// <summary>");
        sb.AppendLine($"    /// Migrated from {action.OriginalSourceFile} :: {action.OriginalMethodName}");
        if (action.IsWebMethod)
        {
            sb.AppendLine($"    /// Legacy [WebMethod] PageMethod endpoint.");
        }
        sb.AppendLine($"    /// </summary>");
        foreach (var moved in action.Parameters.Where(p => p.BodyMovedToQuery))
            sb.AppendLine($"    // TODO: wire to real API — '{moved.Name}' also needs the request body but only one body parameter is allowed; bound from the query for now.");
        sb.AppendLine($"    {httpAttr}");

        // Build parameter list
        var paramList = new List<string>();
        for (var pi = 0; pi < action.Parameters.Count; pi++)
        {
            var p = action.Parameters[pi];
            var bindingAttr = p.BindingSource switch
            {
                ParameterBindingSource.FromBody => "[FromBody] ",
                ParameterBindingSource.FromRoute => "[FromRoute] ",
                ParameterBindingSource.FromServices => "[FromServices] ",
                _ => "[FromQuery] "
            };
            var defVal = p.DefaultValue != null ? $" = {p.DefaultValue}" : "";
            // A DI-resolved parameter nobody registered must not fail the request: optional when nothing required follows it.
            if (p.BindingSource == ParameterBindingSource.FromServices && p.DefaultValue == null &&
                action.Parameters.Skip(pi + 1).All(q => q.BindingSource == ParameterBindingSource.FromServices || q.DefaultValue != null))
                defVal = " = null";
            paramList.Add($"{bindingAttr}{p.Type} {p.Name}{defVal}");
        }

        var paramStr = string.Join(", ", paramList);
        sb.AppendLine($"    public async Task<{action.ReturnType}> {action.ActionName}({paramStr})");
        sb.AppendLine("    {");
        sb.AppendLine($"        _logger.LogInformation(\"Executing {action.ActionName} migrated from WebForms code-behind.\");");
        sb.AppendLine();

        if (action.Verb == HttpMethodVerb.Get)
        {
            sb.AppendLine($"        // Original logic: {action.OriginalSourceFile}.cs / {action.OriginalMethodName}");
            sb.AppendLine($"        // TODO: Wire to modern EF Core DbContext or Dapper repository via {serviceField}");
            sb.AppendLine($"        var result = await {serviceField}.{action.ActionName}Async({ServiceBodyEmitter.ArgumentList(action)});");
            sb.AppendLine("        return Ok(result);");
        }
        else if (action.Verb == HttpMethodVerb.Delete)
        {
            sb.AppendLine($"        await {serviceField}.{action.ActionName}Async({ServiceBodyEmitter.ArgumentList(action)});");
            sb.AppendLine("        return NoContent();");
        }
        else
        {
            sb.AppendLine($"        // Original logic: {action.OriginalSourceFile}.cs / {action.OriginalMethodName}");
            if (action.ResponseDtoType == null)
            {
                // The service method returns no value (void in the source): there is no result to assign.
                sb.AppendLine($"        await {serviceField}.{action.ActionName}Async({ServiceBodyEmitter.ArgumentList(action)});");
                sb.AppendLine("        return NoContent();");
            }
            else
            {
                sb.AppendLine($"        var result = await {serviceField}.{action.ActionName}Async({ServiceBodyEmitter.ArgumentList(action)});");
                sb.AppendLine("        return Ok(result);");
            }
        }

        sb.AppendLine("    }");
    }
}
