namespace WebFormsMigrator.IR.Contracts.WebApi;

public enum HttpMethodVerb
{
    Get,
    Post,
    Put,
    Delete
}

public enum ParameterBindingSource
{
    FromQuery,
    FromBody,
    FromRoute,
    /// <summary>Delegate-typed parameter (Func/Action/...): cannot cross HTTP and would make the schema generator recurse forever, so it is resolved from DI.</summary>
    FromServices
}

public class ApiParameterDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = "string";
    public ParameterBindingSource BindingSource { get; set; } = ParameterBindingSource.FromQuery;
    public string? DefaultValue { get; set; }
    /// <summary>True when this parameter wanted the request body but another one already has it (ASP.NET allows one body per action), so it is bound from the query.</summary>
    public bool BodyMovedToQuery { get; set; }
}

public class ApiActionDefinition
{
    public string ActionName { get; set; } = string.Empty;
    public HttpMethodVerb Verb { get; set; } = HttpMethodVerb.Get;
    public string RouteTemplate { get; set; } = string.Empty;
    public string ReturnType { get; set; } = "IActionResult";
    public string? ResponseDtoType { get; set; }
    public List<ApiParameterDefinition> Parameters { get; set; } = new();
    public string OriginalMethodName { get; set; } = string.Empty;
    public string OriginalSourceFile { get; set; } = string.Empty;
    public string? OriginalBody { get; set; }
    public bool IsWebMethod { get; set; }

    /// <summary>Why this method became an action (data access, self-contained, [WebMethod]); null for synthesized actions.</summary>
    public MethodClassification? Classification { get; set; }
}

public class ApiControllerDefinition
{
    public string ControllerName { get; set; } = string.Empty;
    public string RoutePrefix { get; set; } = string.Empty;
    public string EntityName { get; set; } = string.Empty;
    public string SourcePageName { get; set; } = string.Empty;
    public List<ApiActionDefinition> Actions { get; set; } = new();
}

public class DtoPropertyDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = "string";
    public bool IsNullable { get; set; }
    public bool IsKey { get; set; }
}

public class DtoDefinition
{
    public string Name { get; set; } = string.Empty;
    public List<DtoPropertyDefinition> Properties { get; set; } = new();
}
