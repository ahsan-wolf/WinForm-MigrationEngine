using System.Text;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts.WebApi;

/// <summary>
/// Master generator for scaffolding a modern .NET 8 ASP.NET Core REST Web API project
/// from legacy WebForms PageIr documents and C# code-behind members.
/// </summary>
public class WebApiProjectGenerator
{
    private readonly string _rootNamespace;

    public WebApiProjectGenerator(string rootNamespace = "WebFormsMigrator.Api")
    {
        _rootNamespace = rootNamespace;
    }

    /// <summary>
    /// Generates the complete .NET 8 Web API project inside the specified target directory.
    /// </summary>
    public string Generate(IEnumerable<PageIr> pageIrs, string targetDirectory)
    {
        var pageList = pageIrs.ToList();
        Directory.CreateDirectory(targetDirectory);

        var controllersDir = Path.Combine(targetDirectory, "Controllers");
        var modelsDir = Path.Combine(targetDirectory, "Models");
        var servicesDir = Path.Combine(targetDirectory, "Services");
        var repositoriesDir = Path.Combine(targetDirectory, "Repositories");

        Directory.CreateDirectory(controllersDir);
        Directory.CreateDirectory(modelsDir);
        Directory.CreateDirectory(servicesDir);
        Directory.CreateDirectory(repositoriesDir);

        HelperTypeEmitter.BeginRun();
        var writtenTypes = new HashSet<string>(StringComparer.Ordinal);

        // 1. Extract controllers from code-behind methods
        var controllers = ApiControllerBuilder.ExtractControllers(pageList);
        var nameMap = ReactProjectGenerator.BuildComponentNameMap(pageList);

        // If no explicit controllers were extracted from custom methods, create default entity controllers
        // A page with a data grid/repeater whose code-behind produced no action still gets list + save endpoints: its frontend
        // service calls api/<page> when running against the API, so the page must not 404 there.
        if (pageList.Count > 0)
        {
            foreach (var page in pageList)
            {
                var baseName = ApiControllerBuilder.QualifiedBaseName(page, nameMap);
                if (controllers.Count > 0 &&
                    (controllers.Any(c => string.Equals(c.ControllerName, $"{baseName}Controller", StringComparison.OrdinalIgnoreCase))
                     || !HasDataBoundList(page.RootControl)))
                    continue;
                var entityName = baseName.EndsWith("Management", StringComparison.OrdinalIgnoreCase) ? baseName[..^10] : baseName;

                var fallbackController = new ApiControllerDefinition
                {
                    ControllerName = $"{baseName}Controller",
                    RoutePrefix = $"api/{NameCasing.ToKebabCase(baseName)}",
                    EntityName = entityName,
                    SourcePageName = page.Name
                };

                fallbackController.Actions.Add(new ApiActionDefinition
                {
                    ActionName = $"Get{entityName}List",
                    Verb = HttpMethodVerb.Get,
                    RouteTemplate = "",
                    ResponseDtoType = $"IEnumerable<{entityName}Dto>",
                    ReturnType = $"ActionResult<IEnumerable<{entityName}Dto>>",
                    OriginalMethodName = "LoadData",
                    OriginalSourceFile = page.Name
                });

                fallbackController.Actions.Add(new ApiActionDefinition
                {
                    ActionName = $"Save{entityName}",
                    Verb = HttpMethodVerb.Post,
                    RouteTemplate = "",
                    ResponseDtoType = $"{entityName}Dto",
                    ReturnType = $"ActionResult<{entityName}Dto>",
                    OriginalMethodName = "SaveData",
                    OriginalSourceFile = page.Name,
                    Parameters = new List<ApiParameterDefinition>
                    {
                        new() { Name = "dto", Type = $"{entityName}Dto", BindingSource = ParameterBindingSource.FromBody }
                    }
                });

                controllers.Add(fallbackController);
            }
        }

        // 2. Discover DTO definitions from bound fields and controllers
        var dtos = InferDtoDefinitions(pageList, controllers, nameMap);

        // 3. Emit C# DTOs
        foreach (var dto in dtos)
        {
            var dtoSource = DtoBuilder.BuildDto(dto, _rootNamespace);
            File.WriteAllText(Path.Combine(modelsDir, $"{dto.Name}.cs"), dtoSource);
        }

        // 4. Emit C# Enums extracted from code-behind
        var emittedEnumNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in pageList)
        {
            foreach (var member in page.Members.Where(m => m.Kind == MemberKind.Enum && m.EnumMembers.Count > 0))
            {
                if (emittedEnumNames.Add(member.Name))
                {
                    var enumSource = DtoBuilder.BuildEnum(member, _rootNamespace);
                    File.WriteAllText(Path.Combine(modelsDir, $"{member.Name}.cs"), enumSource);
                }
            }
        }

        // 4b. Any other type the generated controllers reference (interfaces, custom classes, generic wrappers from the
        // original code-behind) that the IR does not define still gets a marked stub, so the API always compiles.
        var definedTypes = new HashSet<string>(dtos.Select(d => d.Name).Concat(emittedEnumNames), StringComparer.Ordinal);
        // A parameter default like `DocFormatType.PDF` shows the type is an enum: emit it as one, with the members used.
        var enumHints = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var p in controllers.SelectMany(c => c.Actions).SelectMany(a => a.Parameters))
        {
            var parts = (p.DefaultValue ?? string.Empty).Split('.');
            if (parts.Length == 2 && parts[0] == p.Type.Trim().TrimEnd('?') && parts[1].Length > 0 && parts[1].All(ch => char.IsLetterOrDigit(ch) || ch == '_'))
            {
                if (!enumHints.TryGetValue(parts[0], out var set)) enumHints[parts[0]] = set = new SortedSet<string>(StringComparer.Ordinal);
                set.Add(parts[1]);
            }
        }
        foreach (var (typeName, arity) in CollectReferencedCustomTypes(controllers))
        {
            if (definedTypes.Contains(typeName) || File.Exists(Path.Combine(modelsDir, $"{typeName}.cs"))) continue;
            // A type of the scanned solution (an entity) is restated from its real properties instead of an empty stub.
            var restated = HelperTypeEmitter.EntityClosure(typeName);
            if (restated.Count > 0)
            {
                foreach (var e in restated) WriteRestated(e, targetDirectory, writtenTypes, definedTypes);
                continue;
            }
            File.WriteAllText(Path.Combine(modelsDir, $"{typeName}.cs"),
                enumHints.TryGetValue(typeName, out var members)
                    ? BuildEnumStub(typeName, members, _rootNamespace)
                    : BuildTypeStub(typeName, arity, _rootNamespace));
            definedTypes.Add(typeName);
        }

        // 5. Emit Services & Service Interfaces
        foreach (var ctrl in controllers)
        {
            var ifaceSource = ServiceBuilder.BuildInterface(ctrl, _rootNamespace);
            File.WriteAllText(Path.Combine(servicesDir, $"I{ctrl.EntityName}Service.cs"), ifaceSource);

            var matchingDto = dtos.FirstOrDefault(d => d.Name.Equals($"{ctrl.EntityName}Dto", StringComparison.OrdinalIgnoreCase))
                ?? dtos.FirstOrDefault(d => d.Name.Equals(ctrl.EntityName, StringComparison.OrdinalIgnoreCase));

            File.WriteAllText(Path.Combine(repositoriesDir, $"I{ctrl.EntityName}Repository.cs"), ServiceBuilder.BuildRepositoryInterface(ctrl, matchingDto, _rootNamespace));
            File.WriteAllText(Path.Combine(repositoriesDir, $"{ctrl.EntityName}Repository.cs"), ServiceBuilder.BuildRepositoryImplementation(ctrl, matchingDto, _rootNamespace));

            var implSource = ServiceBuilder.BuildImplementation(ctrl, matchingDto, _rootNamespace);
            File.WriteAllText(Path.Combine(servicesDir, $"{ctrl.EntityName}Service.cs"), implSource);
        }

        // 5b. Types of the original solution that carried-over service bodies use: mock data-access classes and entities.
        foreach (var e in HelperTypeEmitter.UsedTypes()) WriteRestated(e, targetDirectory, writtenTypes, definedTypes);

        // 5c. The data classes and enums the pages' own members talk about (parameter and return types), as C# entities by category.
        if (!WebFormsMigrator.Translation.SolutionTypeCatalog.IsEmpty)
        {
            var entities = EntityModelEmitter.Closure(EntityModelEmitter.CollectNames(pageList), HelperTypeEmitter.UsedTypes());
            foreach (var e in entities) WriteRestated(e, targetDirectory, writtenTypes, definedTypes);
            LastEntities = entities;
        }

        // 5d. Typed clients for the pages' [WebMethod]s, written into the frontends by WriteWebMethodClients.
        LastWebMethodClients = controllers.Select(WebMethodClientBuilder.Build).OfType<WebMethodClientBuilder.Client>().ToList();
        // The calls the pages' own scripts make to those methods; resolved to the clients when they are written.
        LastCallSites = pageList
            .SelectMany(p => ClientScriptCallSiteScanner.Scan(p)
                .Select(site => new WebMethodClientBuilder.CallerSite(p.Name, ApiControllerBuilder.QualifiedBaseName(p, nameMap), site)))
            .ToList();

        // 6. Emit Controllers
        foreach (var ctrl in controllers)
        {
            var ctrlSource = ApiControllerBuilder.BuildControllerSource(ctrl, _rootNamespace);
            File.WriteAllText(Path.Combine(controllersDir, $"{ctrl.ControllerName}.cs"), ctrlSource);
        }

        // 6b. V3.0 server-state contract: statekit endpoints (/api/me, /api/logout, /api/cache) and ISession helpers
        File.WriteAllText(Path.Combine(controllersDir, "ServerStateControllers.cs"), ServerStateApiBuilder.BuildControllers(_rootNamespace));
        File.WriteAllText(Path.Combine(servicesDir, "ServerStateServices.cs"), ServerStateApiBuilder.BuildServices(_rootNamespace));

        // 7. Emit Project Files (Program.cs, csproj, appsettings.json, README.md)
        File.WriteAllText(Path.Combine(targetDirectory, "Program.cs"), ProgramCsBuilder.BuildProgramCs(controllers, _rootNamespace));
        File.WriteAllText(Path.Combine(targetDirectory, "WebFormsMigrator.Api.csproj"), ProgramCsBuilder.BuildCsproj(_rootNamespace));
        File.WriteAllText(Path.Combine(targetDirectory, "appsettings.json"), ProgramCsBuilder.BuildAppSettings());
        File.WriteAllText(Path.Combine(targetDirectory, "appsettings.Development.json"), ProgramCsBuilder.BuildAppSettingsDevelopment());
        File.WriteAllText(Path.Combine(targetDirectory, "README.md"), ProgramCsBuilder.BuildReadme(controllers));

        return targetDirectory;
    }

    /// <summary>The data classes and enums restated by the last <see cref="Generate"/>; the frontends write them as TypeScript models.</summary>
    internal static IReadOnlyList<HelperTypeEmitter.Emitted> LastEntities { get; private set; } = Array.Empty<HelperTypeEmitter.Emitted>();

    internal static IReadOnlyList<WebMethodClientBuilder.Client> LastWebMethodClients { get; private set; } = Array.Empty<WebMethodClientBuilder.Client>();

    internal static IReadOnlyList<WebMethodClientBuilder.CallerSite> LastCallSites { get; private set; } = Array.Empty<WebMethodClientBuilder.CallerSite>();

    /// <summary>(resolved, total) WebMethod call sites of the last <see cref="Generate"/>, for run summaries.</summary>
    public static (int Resolved, int Total) CallSiteCounts()
    {
        var r = WebMethodClientBuilder.Resolve(LastCallSites, LastWebMethodClients);
        return (r.Count(x => x.Target is not null), r.Count);
    }

    private static readonly HashSet<string> DataBoundListTags = new(StringComparer.OrdinalIgnoreCase)
        { "GridView", "Repeater", "DataList", "ListView" };

    /// <summary>True when the control tree holds a data-bound list control (by short tag name, prefix-agnostic).</summary>
    private static bool HasDataBoundList(ControlNodeIr? node)
    {
        if (node is null) return false;
        var tag = node.TagName ?? string.Empty;
        var colon = tag.IndexOf(':');
        if (DataBoundListTags.Contains(colon >= 0 ? tag[(colon + 1)..] : tag)) return true;
        return node.Children.Any(HasDataBoundList);
    }

    /// <summary>Writes the typed [WebMethod] clients of the last <see cref="Generate"/> under <c>servicesDir/webMethods</c>; returns how many pages have one.</summary>
    public static int WriteWebMethodClients(string servicesDir) => WebMethodClientBuilder.Write(LastWebMethodClients, servicesDir, LastCallSites);

    /// <summary>Writes the entities and enums restated by the last <see cref="Generate"/> as TypeScript models
    /// (<c>modelsDir/&lt;category&gt;/&lt;Name&gt;.ts</c> and an <c>entities.ts</c> barrel); returns how many were written.</summary>
    public static int WriteTypeScriptModels(string modelsDir) =>
        EntityModelEmitter.WriteTypeScript(EntityModelEmitter.BuildTypeScript(LastEntities), modelsDir);

    /// <summary>Writes a restated solution type under <c>Models/&lt;Category&gt;</c> (entity) or <c>Repositories/&lt;Category&gt;</c> (data-access mock); once per name.</summary>
    private void WriteRestated(HelperTypeEmitter.Emitted e, string targetDirectory, HashSet<string> written, HashSet<string> definedTypes)
    {
        if (written.Contains(e.Name) || definedTypes.Contains(e.Name)) return;
        written.Add(e.Name);
        definedTypes.Add(e.Name);
        var isEntity = e.Kind is HelperTypeEmitter.EmittedKind.Entity or HelperTypeEmitter.EmittedKind.Enum;
        var folder = Path.Combine(targetDirectory,
            isEntity ? "Models" : e.Kind == HelperTypeEmitter.EmittedKind.Verbatim ? "Helpers" : "Repositories", e.Category);
        Directory.CreateDirectory(folder);
        var source = $"// <auto-generated>{Environment.NewLine}// Restated from the original solution's {e.Category} code by SolutionTypeCatalog.{Environment.NewLine}// </auto-generated>{Environment.NewLine}#nullable enable{Environment.NewLine}{Environment.NewLine}{HelperTypeEmitter.Usings}{e.ExtraUsings}{Environment.NewLine}namespace {_rootNamespace}.Models;{Environment.NewLine}{Environment.NewLine}{e.Declaration}";
        File.WriteAllText(Path.Combine(folder, e.Name + ".cs"), source);
    }

    internal static readonly HashSet<string> BuiltInTypes = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong", "float", "double", "decimal", "char",
        "string", "object", "void", "dynamic", "var", "DateTime", "DateTimeOffset", "TimeSpan", "Guid", "Nullable",
        "List", "IList", "IEnumerable", "ICollection", "IDictionary", "Dictionary", "HashSet", "IReadOnlyList",
        "IReadOnlyCollection", "KeyValuePair", "Tuple", "Array", "Task", "ActionResult", "IActionResult", "Stream",
        // Framework types that resolve on their own: a stub with the same name would shadow them.
        "MemoryStream", "StringBuilder", "StringWriter", "StringReader", "StreamReader", "StreamWriter", "TextWriter",
        "TextReader", "Exception", "Uri", "Type", "Version", "Regex", "DataTable", "DataSet", "DataRow", "XmlDocument",
        "CancellationToken", "Encoding", "FileInfo", "DirectoryInfo",
    };

    // The generated project turns on ImplicitUsings, so every public type in these namespaces is in scope in each controller and a
    // same-named stub in the Models namespace becomes an ambiguous reference (CS0104) — e.g. EventArgs, Func<T>, Action, Lazy<T>.
    private static readonly string[] ImplicitNamespaces =
        { "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading", "System.Threading.Tasks" };

    private static readonly System.Reflection.Assembly[] FrameworkAssemblies =
    {
        typeof(object).Assembly, typeof(System.Linq.Enumerable).Assembly, typeof(System.Net.Http.HttpClient).Assembly,
        typeof(System.Collections.Generic.Stack<>).Assembly,
    };

    /// <summary>True when <paramref name="name"/> (with the given generic arity) is a public framework type the generated code already sees.</summary>
    internal static bool IsFrameworkType(string name, int arity)
    {
        var clr = arity > 0 ? $"{name}`{arity}" : name;
        foreach (var ns in ImplicitNamespaces)
            foreach (var asm in FrameworkAssemblies)
                if (asm.GetType($"{ns}.{clr}", throwOnError: false) is { IsPublic: true }) return true;
        return false;
    }

    /// <summary>Custom type names (with generic arity) used by action parameters and return types, nested generics included.</summary>
    private static Dictionary<string, int> CollectReferencedCustomTypes(List<ApiControllerDefinition> controllers)
    {
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var action in controllers.SelectMany(c => c.Actions))
        {
            foreach (var p in action.Parameters) CollectFromType(p.Type, found);
            if (action.ResponseDtoType is not null) CollectFromType(action.ResponseDtoType, found);
        }
        return found;
    }

    private static void CollectFromType(string type, Dictionary<string, int> found)
    {
        type = type.Trim().TrimEnd('?');
        while (type.EndsWith("[]")) type = type[..^2];
        var lt = type.IndexOf('<');
        var name = lt < 0 ? type : type[..lt];
        var args = new List<string>();
        if (lt >= 0 && type.EndsWith(">"))
        {
            int depth = 0, start = lt + 1;
            for (var i = lt + 1; i < type.Length - 1; i++)
            {
                if (type[i] == '<') depth++;
                else if (type[i] == '>') depth--;
                else if (type[i] == ',' && depth == 0) { args.Add(type[start..i]); start = i + 1; }
            }
            args.Add(type[start..^1]);
        }
        foreach (var a in args) CollectFromType(a, found);
        // Skip built-ins, qualified names (System.X) and anything that is not a plain PascalCase type identifier.
        if (name.Length == 0 || name.Contains('.') || BuiltInTypes.Contains(name) || !char.IsUpper(name[0])
            || !name.All(ch => char.IsLetterOrDigit(ch) || ch == '_') || IsFrameworkType(name, args.Count)) return;
        found[name] = Math.Max(found.GetValueOrDefault(name), args.Count);
    }

    private static string BuildEnumStub(string name, IEnumerable<string> members, string ns) =>
        "// <auto-generated stub>\n" +
        $"// TODO: wire to real API — enum '{name}' is not defined in the IR; members inferred from parameter defaults.\n" +
        "// Add the remaining members from the real contract.\n\n" +
        $"namespace {ns}.Models;\n\n" +
        $"public enum {name}\n{{\n    {string.Join(",\n    ", members)}\n}}\n";

    private static string BuildTypeStub(string name, int arity, string ns)
    {
        var generics = arity == 0 ? "" : arity == 1 ? "<T>" : "<" + string.Join(", ", Enumerable.Range(1, arity).Select(i => $"T{i}")) + ">";
        var isInterface = arity == 0 && name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]);
        return "// <auto-generated stub>\n" +
               $"// TODO: wire to real API — type '{name}' is used by generated controller actions but is not defined in the IR;\n" +
               "// stubbed so the API compiles. Replace with the real contract.\n\n" +
               $"namespace {ns}.Models;\n\n" +
               $"public {(isInterface ? "interface" : "class")} {name}{generics} {{ }}\n";
    }

    private static List<DtoDefinition> InferDtoDefinitions(List<PageIr> pageIrs, List<ApiControllerDefinition> controllers, IReadOnlyDictionary<string, string> nameMap)
    {
        var dtos = new Dictionary<string, DtoDefinition>(StringComparer.OrdinalIgnoreCase);

        // Derive DTOs from bound controls in markup
        foreach (var page in pageIrs)
        {
            if (page.RootControl == null) continue;

            var baseName = ApiControllerBuilder.QualifiedBaseName(page, nameMap);
            var entityName = baseName.EndsWith("Management", StringComparison.OrdinalIgnoreCase) ? baseName[..^10] : baseName;
            var dtoName = $"{entityName}Dto";

            var dto = new DtoDefinition { Name = dtoName };
            var seenProps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Always provide an Id key
            dto.Properties.Add(new DtoPropertyDefinition { Name = "Id", Type = "int", IsKey = true });
            seenProps.Add("Id");

            // Traverse markup for BoundField and Eval expressions
            CollectBoundFields(page.RootControl, dto, seenProps);

            if (dto.Properties.Count == 1)
            {
                // Add default standard fields if only Id was present
                dto.Properties.Add(new DtoPropertyDefinition { Name = "Name", Type = "string" });
                dto.Properties.Add(new DtoPropertyDefinition { Name = "Description", Type = "string", IsNullable = true });
                dto.Properties.Add(new DtoPropertyDefinition { Name = "CreatedDate", Type = "DateTime", IsNullable = true });
            }

            dtos[dtoName] = dto;
        }

        // Ensure every controller has a corresponding DTO
        foreach (var ctrl in controllers)
        {
            var dtoName = $"{ctrl.EntityName}Dto";
            if (!dtos.ContainsKey(dtoName))
            {
                var dto = new DtoDefinition { Name = dtoName };
                dto.Properties.Add(new DtoPropertyDefinition { Name = "Id", Type = "int", IsKey = true });
                dto.Properties.Add(new DtoPropertyDefinition { Name = "Name", Type = "string" });
                dto.Properties.Add(new DtoPropertyDefinition { Name = "Status", Type = "string", IsNullable = true });
                dto.Properties.Add(new DtoPropertyDefinition { Name = "CreatedDate", Type = "DateTime", IsNullable = true });
                dtos[dtoName] = dto;
            }
        }

        PromoteKeyFromWriteParameters(dtos, controllers);
        return dtos.Values.ToList();
    }

    /// <summary>
    /// Every DTO starts with a synthesized <c>Id</c> key. When an update/delete identifies its row by a single numeric parameter that
    /// is also a DTO property (e.g. <c>DeleteX(int xId)</c> and a bound <c>XId</c> field), that property is the entity's real key:
    /// the frontend grid keys rows on it, so a row created through the API must get its key there, not in <c>Id</c>.
    /// </summary>
    private static void PromoteKeyFromWriteParameters(Dictionary<string, DtoDefinition> dtos, List<ApiControllerDefinition> controllers)
    {
        foreach (var ctrl in controllers)
        {
            if (!dtos.TryGetValue($"{ctrl.EntityName}Dto", out var dto)) continue;

            foreach (var action in ctrl.Actions.Where(a => a.Verb is HttpMethodVerb.Delete or HttpMethodVerb.Put))
            {
                var numeric = action.Parameters.Where(p => p.Type.Trim().TrimEnd('?') is "int" or "long").ToList();
                if (numeric.Count != 1) continue;

                var match = dto.Properties.FirstOrDefault(p => !p.IsKey
                    && p.Name.Equals(numeric[0].Name, StringComparison.OrdinalIgnoreCase)
                    && p.Type.Trim().TrimEnd('?') is "int" or "long");
                if (match is null) continue;

                foreach (var previous in dto.Properties.Where(p => p.IsKey)) previous.IsKey = false;
                match.IsKey = true;
                break;
            }
        }
    }

    private static void CollectBoundFields(ControlNodeIr node, DtoDefinition dto, HashSet<string> seenProps)
    {
        // Check BoundField in GridView / DetailsView
        if (node.TagName.Equals("asp:BoundField", StringComparison.OrdinalIgnoreCase) ||
            node.TagName.Equals("BoundField", StringComparison.OrdinalIgnoreCase))
        {
            if (node.Attributes.TryGetValue("DataField", out var fieldName) && !string.IsNullOrWhiteSpace(fieldName))
            {
                var cleanName = NameCasing.SanitizePageName(fieldName);
                if (seenProps.Add(cleanName))
                {
                    var inferredType = InferTypeFromField(fieldName, node.Attributes.GetValueOrDefault("DataFormatString"));
                    dto.Properties.Add(new DtoPropertyDefinition { Name = cleanName, Type = inferredType });
                }
            }
        }

        // Check Eval expressions in attributes and raw content
        foreach (var attr in node.Attributes.Values)
        {
            ExtractEvalFields(attr, dto, seenProps);
        }

        if (!string.IsNullOrWhiteSpace(node.RawContent))
        {
            ExtractEvalFields(node.RawContent, dto, seenProps);
        }

        foreach (var child in node.Children)
        {
            CollectBoundFields(child, dto, seenProps);
        }
    }

    private static void ExtractEvalFields(string content, DtoDefinition dto, HashSet<string> seenProps)
    {
        if (!content.Contains("Eval", StringComparison.OrdinalIgnoreCase) &&
            !content.Contains("Bind", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Simple extraction of Eval("FieldName") or Bind("FieldName")
        var matches = System.Text.RegularExpressions.Regex.Matches(content, @"(?:Eval|Bind)\s*\(\s*[""']([^""']+)[""']");
        foreach (System.Text.RegularExpressions.Match match in matches)
        {
            var rawField = match.Groups[1].Value.Trim();
            var cleanField = NameCasing.SanitizePageName(rawField);
            if (seenProps.Add(cleanField))
            {
                var inferredType = InferTypeFromField(rawField, null);
                dto.Properties.Add(new DtoPropertyDefinition { Name = cleanField, Type = inferredType });
            }
        }
    }

    private static string InferTypeFromField(string fieldName, string? formatString)
    {
        var lower = fieldName.ToLowerInvariant();
        if (lower.EndsWith("id") || lower.EndsWith("count") || lower.EndsWith("number") || lower.EndsWith("index"))
        {
            return "int";
        }
        if (lower.Contains("price") || lower.Contains("amount") || lower.Contains("total") || lower.Contains("fee") || lower.Contains("cost") || lower.Contains("balance"))
        {
            return "decimal";
        }
        if (lower.Contains("date") || lower.Contains("time") || (formatString != null && (formatString.Contains("{0:d}") || formatString.Contains("{0:MM"))))
        {
            return "DateTime";
        }
        if (lower.StartsWith("is") || lower.StartsWith("has") || lower.StartsWith("can"))
        {
            return "bool";
        }
        return "string";
    }
}
