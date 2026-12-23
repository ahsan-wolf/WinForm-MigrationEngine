using System.Text.RegularExpressions;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>Which SQL statement shape a DB-access method's body contains — drives whether
/// <see cref="ServiceFileBuilder"/>/<see cref="WorkflowHandlerWiring"/> can wire it to real,
/// generic in-memory-repository behavior (TASK_inmemory-repository.md) or must fall back to the
/// existing inert stub. Classification is driven by the method body's own SQL text, never a
/// method name or naming convention (CLAUDE.md's genericity rule).</summary>
internal enum SqlVerb { None, Select, Insert, Update, Delete }

internal static class SqlVerbClassifier
{
    public static SqlVerb Classify(string? methodBody)
    {
        if (!DatabaseAccessDetector.IsDatabaseAccess(methodBody))
        {
            return SqlVerb.None;
        }
        var body = methodBody!;
        if (Regex.IsMatch(body, @"\bDELETE\s+FROM\b", RegexOptions.IgnoreCase))
        {
            return SqlVerb.Delete;
        }
        if (Regex.IsMatch(body, @"\bINSERT\s+INTO\b", RegexOptions.IgnoreCase))
        {
            return SqlVerb.Insert;
        }
        if (Regex.IsMatch(body, @"\bUPDATE\s+\w+\s+SET\b", RegexOptions.IgnoreCase))
        {
            return SqlVerb.Update;
        }
        if (Regex.IsMatch(body, @"\bSELECT\b", RegexOptions.IgnoreCase))
        {
            return SqlVerb.Select;
        }
        return SqlVerb.None;
    }
}

/// <summary>Best-effort structural extraction of a SQL WHERE clause's filtered columns, and of an
/// ADO.NET `AddWithValue` parameter list — the same "V1.0 mechanical rule, fall back if
/// unparseable" spirit as <see cref="MechanicalMethodTranslator"/>, applied to the one other
/// idiom this generator needs to understand: raw SQL text inside a method body.</summary>
internal static class SqlFieldBindings
{
    private static readonly Regex LikeColumnPattern = new(@"(\w+)\s+LIKE\s+@\w+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AddWithValueParamPattern = new(@"^""@(\w+)""$", RegexOptions.Compiled);

    /// <summary>Columns compared with SQL LIKE against a bind parameter, e.g.
    /// <c>WHERE FirstName LIKE @Search OR LastName LIKE @Search</c> → ["FirstName", "LastName"].</summary>
    public static List<string> ExtractLikeColumns(string body) =>
        LikeColumnPattern.Matches(body).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Each `cmd.Parameters.AddWithValue("@Column", valueExpr)` call in the body, in source
    /// order — the closest thing V1.0 mechanical analysis can do to recovering an INSERT/UPDATE/DELETE
    /// statement's real column ↔ value binding without a real SQL parser. Uses balanced-paren
    /// scanning, not a single regex, because a value expression routinely nests its own parens (e.g.
    /// `Convert.ToDateTime(txtDOB.Text)`) — a naive `[^)]+` capture stops at the wrong `)` and silently
    /// mangles the expression (found live: this exact case broke insert-field resolution).</summary>
    public static List<(string Column, string ValueExpr)> ExtractAddWithValue(string body)
    {
        var result = new List<(string, string)>();
        const string marker = "AddWithValue(";
        var searchStart = 0;
        while (true)
        {
            var markerIdx = body.IndexOf(marker, searchStart, StringComparison.Ordinal);
            if (markerIdx < 0)
            {
                break;
            }
            var openParenIdx = markerIdx + marker.Length - 1;
            var closeParenIdx = FindMatchingParen(body, openParenIdx);
            if (closeParenIdx < 0)
            {
                break;
            }
            var argsText = body[(openParenIdx + 1)..closeParenIdx];
            var commaIdx = FindTopLevelComma(argsText);
            if (commaIdx > 0)
            {
                var paramLiteral = argsText[..commaIdx].Trim();
                var valueExpr = argsText[(commaIdx + 1)..].Trim();
                var paramMatch = AddWithValueParamPattern.Match(paramLiteral);
                if (paramMatch.Success)
                {
                    result.Add((paramMatch.Groups[1].Value, valueExpr));
                }
            }
            searchStart = closeParenIdx + 1;
        }
        return result;
    }

    private static readonly Regex InsertPattern = new(
        @"INSERT\s+INTO\s+[\w\.\[\]]+\s*\(([^)]*)\)\s*VALUES\s*\(([^)]*)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AssignmentPattern = new(
        @"\[?(\w+)\]?\s*=\s*@(\w+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Which table column each bind parameter is written to, read from the statement itself:
    /// <c>INSERT INTO T (A, B) VALUES (@x, @y)</c> pairs by position (x→A, y→B), <c>SET A = @x</c> by assignment.
    /// A parameter's name is a developer's choice (<c>@DOB</c> for column <c>DateOfBirth</c>); the column is what the
    /// entity's property is called, so the parameter name alone must never decide the payload key.</summary>
    public static Dictionary<string, string> ExtractParameterColumns(string body)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match insert in InsertPattern.Matches(body))
        {
            var columns = insert.Groups[1].Value.Split(',').Select(c => c.Trim().Trim('[', ']')).ToList();
            var values = insert.Groups[2].Value.Split(',').Select(v => v.Trim()).ToList();
            if (columns.Count != values.Count) continue;
            for (var i = 0; i < columns.Count; i++)
            {
                if (values[i].StartsWith('@') && values[i].Length > 1) map.TryAdd(values[i][1..], columns[i]);
            }
        }

        foreach (Match assignment in AssignmentPattern.Matches(body))
        {
            map.TryAdd(assignment.Groups[2].Value, assignment.Groups[1].Value);
        }

        return map;
    }

    private static int FindMatchingParen(string text, int openParenIdx)
    {
        var depth = 0;
        for (var i = openParenIdx; i < text.Length; i++)
        {
            if (text[i] == '(')
            {
                depth++;
            }
            else if (text[i] == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }
        return -1;
    }

    private static int FindTopLevelComma(string text)
    {
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '(')
            {
                depth++;
            }
            else if (text[i] == ')')
            {
                depth--;
            }
            else if (text[i] == ',' && depth == 0)
            {
                return i;
            }
        }
        return -1;
    }
}

/// <summary>Resolves a C# expression from an original method body down to a declared React state
/// variable name — the same class of "control member-access" pattern already trusted elsewhere in
/// this generator (`.Text`/`.Value`/`.Checked`/`.SelectedValue`), plus one extra hop: a local
/// variable assigned from such an expression earlier in the same body (e.g. `string searchTerm =
/// txtSearch.Text.Trim(); LoadActors(searchTerm);` — confirmed live against a real fixture, not
/// hypothetical). Returns <see langword="null"/> when the expression can't be traced to a declared
/// state var — callers fall back to their existing argument-less behavior, never a guess.</summary>
internal static class StateVarExpressionResolver
{
    private static readonly Regex MemberAccessPattern = new(
        @"^(\w+)\.(Text|Value|Checked|SelectedValue)(\.Trim\(\))?$", RegexOptions.Compiled);
    private static readonly Regex BareIdentifierPattern = new(@"^\w+$", RegexOptions.Compiled);

    public static string? Resolve(string bodyText, string expr, HashSet<string> declaredStateVars, int depth = 0)
    {
        if (depth > 5)
        {
            return null;
        }
        var trimmed = StripConversionCalls(expr.Trim());

        var memberMatch = MemberAccessPattern.Match(trimmed);
        if (memberMatch.Success && declaredStateVars.Contains(memberMatch.Groups[1].Value))
        {
            return memberMatch.Groups[1].Value;
        }

        if (BareIdentifierPattern.IsMatch(trimmed))
        {
            if (declaredStateVars.Contains(trimmed))
            {
                return trimmed;
            }
            // A local variable assigned earlier in the same body, e.g. "searchTerm = txtSearch.Text.Trim();"
            var assign = Regex.Match(bodyText, $@"\b{Regex.Escape(trimmed)}\s*=\s*([^;]+);");
            if (assign.Success)
            {
                return Resolve(bodyText, assign.Groups[1].Value, declaredStateVars, depth + 1);
            }
        }
        return null;
    }

    /// <summary>Strips one layer of a wrapping conversion call (`Convert.ToDateTime(x)`,
    /// `Convert.ToInt32(x)`, etc.) so the inner expression can still be resolved — the JS side
    /// already receives the field as a string from its own input, so the conversion itself is not
    /// reproduced, only unwrapped.</summary>
    private static string StripConversionCalls(string expr)
    {
        var match = Regex.Match(expr, @"^Convert\.\w+\((.+)\)$");
        return match.Success ? match.Groups[1].Value.Trim() : expr;
    }
}

/// <summary>One resolved (state var → entity field) binding for an INSERT/UPDATE method — see
/// <see cref="EntityFieldPlan.Resolve"/>.</summary>
internal record ResolvedFieldBinding(string StateVar, string TsType, string PropertyKey);

/// <summary>Turns a DB-write method's `AddWithValue("@Column", expr)` calls into a real, typed
/// parameter list a generated service function can actually use (TASK_inmemory-repository.md
/// requirement 3). A SQL parameter's column alias frequently doesn't match the GridView's own
/// BoundField `DataField` name exactly (confirmed live against a real fixture: an insert method
/// binding `@Name`/`@Active`, while the GridView's own bound columns are `CompanyName`/`JoinDate` —
/// a structurally different shape from a fixture where they align exactly) — a fuzzy
/// substring match against <see cref="ModelField.CamelName"/> is used so an aligned case (e.g.
/// "Name" vs. "CompanyName") still gets that field's real modeled type, while a genuinely
/// unmatched column (e.g. "Active", not on the GridView at all) still becomes a real property on
/// the added/updated object, just untyped against the model.</summary>
internal static class EntityFieldPlan
{
    public static List<ResolvedFieldBinding>? Resolve(string methodBody, HashSet<string> declaredStateVars, IReadOnlyList<ModelField> modelFields, IReadOnlyDictionary<string, string>? declaredStateVarTypes = null)
    {
        var bindings = SqlFieldBindings.ExtractAddWithValue(methodBody);
        if (bindings.Count == 0)
        {
            return null;
        }
        var parameterColumns = SqlFieldBindings.ExtractParameterColumns(methodBody);

        var result = new List<ResolvedFieldBinding>();
        foreach (var (parameter, valueExpr) in bindings)
        {
            var column = parameterColumns.TryGetValue(parameter, out var mapped) ? mapped : parameter;
            var stateVar = StateVarExpressionResolver.Resolve(methodBody, valueExpr, declaredStateVars);
            if (stateVar is null)
            {
                // Any single unresolved binding makes the whole function unsafe to wire for real -
                // better an honest stub than a partially-populated row (TASK's "fall back if not
                // reasonably parseable" allowance).
                return null;
            }
            var columnCamel = ReactProjectGenerator.ToCamel(column);
            var matched = modelFields.FirstOrDefault(f => IsFuzzyMatch(f.CamelName, columnCamel));
            // No modeled field matched this column (e.g. a checkbox-backed column the GridView never
            // shows at all) — fall back to the state var's own real declared type (e.g. `boolean` for
            // a checkbox), not a blind "string" default, or the generated call site type-mismatches
            // against the actual state var being passed in.
            if (matched is null && declaredStateVarTypes is not null && declaredStateVarTypes.TryGetValue(stateVar, out var ownType))
            {
                result.Add(new ResolvedFieldBinding(stateVar, ownType, columnCamel));
                continue;
            }
            result.Add(new ResolvedFieldBinding(stateVar, matched?.TsType ?? "string", matched?.CamelName ?? columnCamel));
        }
        return result;
    }

    public static bool IsFuzzyMatch(string a, string b) =>
        a.Contains(b, StringComparison.OrdinalIgnoreCase) || b.Contains(a, StringComparison.OrdinalIgnoreCase);
}
