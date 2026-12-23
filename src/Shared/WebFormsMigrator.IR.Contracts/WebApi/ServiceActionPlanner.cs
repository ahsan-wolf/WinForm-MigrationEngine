namespace WebFormsMigrator.IR.Contracts.WebApi;

/// <summary>Repository operations a generated service can call, beyond the always-present <c>GetAllAsync</c>.</summary>
internal enum RepositoryOp { Find, Add, Update, Remove }

/// <summary>The service-method body for a data-access action, expressed against the repository, and the operations it needs.</summary>
internal sealed record ActionPlan(IReadOnlyList<string> Lines, IReadOnlySet<RepositoryOp> Ops);

/// <summary>
/// Turns a data-access action into calls on the entity repository, driven by the SQL statement the original body runs
/// (SELECT / INSERT / UPDATE / DELETE) and by the shape of the action's parameters and return type — never by names.
/// Returns null when the shape is not one it can express; the service then keeps the marked stub.
/// </summary>
internal static class ServiceActionPlanner
{
    public static ActionPlan? Plan(ApiActionDefinition action, DtoDefinition? dto, string dtoName)
    {
        if (string.IsNullOrWhiteSpace(action.OriginalBody) || dto is null) return null;

        var verb = SqlVerbClassifier.Classify(action.OriginalBody);
        if (verb == SqlVerb.None) return null;

        var keyProp = dto.Properties.FirstOrDefault(p => p.IsKey);
        if (keyProp is null || !IsNumeric(keyProp.Type)) return null;

        var rt = action.ResponseDtoType?.Trim();
        var dtoParam = action.Parameters.FirstOrDefault(p => Clean(p.Type) == dtoName);
        var namedKeyParam = action.Parameters.FirstOrDefault(p => p.Name.Equals(keyProp.Name, StringComparison.OrdinalIgnoreCase));
        // A write that targets one row has exactly one numeric parameter. A read with one numeric parameter could just as
        // well be a page size, so a SELECT only counts a parameter that is named like the DTO key.
        var keyParam = verb == SqlVerb.Select ? namedKeyParam : namedKeyParam ?? SingleParamOfType(action, keyProp.Type);

        var lines = new List<string>();
        var ops = new HashSet<RepositoryOp>();

        switch (verb)
        {
            case SqlVerb.Insert:
            {
                var entity = dtoParam?.Name ?? BuildEntityFromParameters(action, dto, dtoName);
                if (entity is null) return null;
                ops.Add(RepositoryOp.Add);
                lines.Add($"var created = await _repository.AddAsync({entity});");
                if (rt is null) break;
                if (rt == dtoName) lines.Add("return created;");
                else if (rt is "int" or "long" && rt == Clean(keyProp.Type)) lines.Add($"return created.{keyProp.Name};");
                else if (rt == "bool") lines.Add("return true;");
                else return null;
                break;
            }
            case SqlVerb.Update:
            {
                if (dtoParam is not null)
                {
                    ops.Add(RepositoryOp.Update);
                    lines.Add($"var updated = await _repository.UpdateAsync({dtoParam.Name});");
                    if (rt is null) break;
                    if (rt == "bool") lines.Add("return updated;");
                    else if (rt == dtoName) lines.Add($"return {dtoParam.Name};");
                    else return null;
                    break;
                }

                var assignments = MatchingAssignments(action, dto, exclude: keyParam);
                if (keyParam is null || assignments.Count == 0) return null;
                ops.Add(RepositoryOp.Find);
                ops.Add(RepositoryOp.Update);
                lines.Add($"var existing = await _repository.FindAsync({keyParam.Name});");
                lines.Add("var updated = existing is not null;");
                lines.Add("if (existing is not null)");
                lines.Add("{");
                foreach (var (prop, param) in assignments) lines.Add($"    existing.{prop} = {param};");
                lines.Add("    await _repository.UpdateAsync(existing);");
                lines.Add("}");
                if (rt is null) break;
                if (rt == "bool") lines.Add("return updated;");
                else if (rt == dtoName) lines.Add($"return existing ?? new {dtoName}();");
                else return null;
                break;
            }
            case SqlVerb.Delete:
            {
                if (keyParam is null) return null;
                ops.Add(RepositoryOp.Remove);
                lines.Add($"var removed = await _repository.RemoveAsync({keyParam.Name});");
                if (rt is null) break;
                if (rt == "bool") lines.Add("return removed;");
                else return null;
                break;
            }
            case SqlVerb.Select:
            {
                if (rt is null) return null;
                if (keyParam is not null && rt == dtoName)
                {
                    ops.Add(RepositoryOp.Find);
                    lines.Add($"return await _repository.FindAsync({keyParam.Name}) ?? new {dtoName}();");
                    break;
                }
                if (keyParam is not null && rt == $"IEnumerable<{dtoName}>")
                {
                    ops.Add(RepositoryOp.Find);
                    lines.Add($"var one = await _repository.FindAsync({keyParam.Name});");
                    lines.Add($"return one is null ? Array.Empty<{dtoName}>() : new[] {{ one }};");
                    break;
                }

                // A search: the SQL filters string columns with LIKE against a string parameter.
                var textParam = action.Parameters.FirstOrDefault(p => Clean(p.Type) == "string");
                var likeProps = SqlFieldBindings.ExtractLikeColumns(action.OriginalBody)
                    .Select(c => dto.Properties.FirstOrDefault(p => Clean(p.Type) == "string" && p.Name.Equals(c, StringComparison.OrdinalIgnoreCase)))
                    .Where(p => p is not null)
                    .Select(p => p!.Name)
                    .Distinct()
                    .ToList();
                if (textParam is not null && likeProps.Count > 0 && rt == $"IEnumerable<{dtoName}>")
                {
                    lines.Add("var all = await _repository.GetAllAsync();");
                    lines.Add($"if (string.IsNullOrWhiteSpace({textParam.Name})) return all;");
                    var predicate = string.Join(" || ", likeProps.Select(p => $"(x.{p} ?? \"\").Contains({textParam.Name}, StringComparison.OrdinalIgnoreCase)"));
                    lines.Add($"return all.Where(x => {predicate}).ToList();");
                    break;
                }
                return null;
            }
            default:
                return null;
        }

        return new ActionPlan(lines, ops);
    }

    /// <summary>Repository operations needed by every action that will be generated from a plan (not carried over as C#).</summary>
    public static IReadOnlySet<RepositoryOp> OpsFor(ApiControllerDefinition controller, DtoDefinition? dto)
    {
        var ops = new HashSet<RepositoryOp>();
        foreach (var action in controller.Actions)
        {
            if (ServiceBodyEmitter.TryBuildCore(action, action.Classification) != null) continue;
            var plan = Plan(action, dto, $"{controller.EntityName}Dto");
            if (plan is not null) ops.UnionWith(plan.Ops);
        }
        return ops;
    }

    private static string? BuildEntityFromParameters(ApiActionDefinition action, DtoDefinition dto, string dtoName)
    {
        var assignments = MatchingAssignments(action, dto, exclude: null);
        if (assignments.Count == 0) return null;
        return $"new {dtoName} {{ {string.Join(", ", assignments.Select(a => $"{a.Prop} = {a.Param}"))} }}";
    }

    /// <summary>Parameters whose name equals a DTO property (ignoring case) and whose type matches it.</summary>
    private static List<(string Prop, string Param)> MatchingAssignments(ApiActionDefinition action, DtoDefinition dto, ApiParameterDefinition? exclude)
    {
        var result = new List<(string, string)>();
        foreach (var p in action.Parameters)
        {
            if (ReferenceEquals(p, exclude)) continue;
            var prop = dto.Properties.FirstOrDefault(x => x.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase) && Clean(x.Type) == Clean(p.Type));
            if (prop is not null) result.Add((prop.Name, p.Name));
        }
        return result;
    }

    private static ApiParameterDefinition? SingleParamOfType(ApiActionDefinition action, string type)
    {
        var matches = action.Parameters.Where(p => Clean(p.Type) == Clean(type)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static bool IsNumeric(string type) => Clean(type) is "int" or "long";

    private static string Clean(string type) => type.Trim().TrimEnd('?');
}
