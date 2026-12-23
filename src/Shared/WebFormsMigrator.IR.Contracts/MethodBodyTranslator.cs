using System.Text.Json;
using System.Text.RegularExpressions;
using WebFormsMigrator.IR.Models;
using WebFormsMigrator.Translation;
using WebFormsMigrator.Translation.Strategies;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// Stage 5 (V2.0, see versioned-scope.md): translates a single C# method body's statements into
/// equivalent TypeScript statements using a modular Strategy Pattern pipeline (<see cref="TranslationPipeline"/>):
/// - Strategy 1 (Mechanical AST / Rule matching): Deterministic transpilation of statements via Roslyn AST and rules.
/// - Strategy 2 (Database-Access): Swaps raw ADO.NET/SQL for typed mock service calls.
/// - Strategy 3 (LLM Assist): Calls Ollama phi4-mini with strict output validation and exactly two retries.
/// - Strategy 4 (Fallback): Guaranteed fallback to commented C# with review markers, logged to <see cref="TodoLogger"/>.
/// </summary>
public class MethodBodyTranslator
{
    public const string DefaultModelName = "phi4-mini-method-translate";
    public const string DefaultPromptKey = "method-translate";

    private readonly LlmRegistry _registry;
    private readonly string _modelName;
    private readonly string _promptKey;
    private readonly TimeSpan _callTimeout;
    private readonly TranslationPipeline _pipeline;
    private readonly ITodoLogger _todoLogger;

    public MethodBodyTranslator(
        LlmRegistry registry,
        string? modelName = null,
        string? promptKey = null,
        TimeSpan? callTimeout = null,
        ITodoLogger? todoLogger = null)
    {
        _registry = registry;
        _modelName = modelName ?? DefaultModelName;
        _promptKey = promptKey ?? DefaultPromptKey;
        _callTimeout = callTimeout ?? TimeSpan.FromSeconds(60);
        _todoLogger = todoLogger ?? TodoLogger.Instance;
        _pipeline = new TranslationPipeline();
    }

    public async Task<MethodTranslationResult> TranslateAsync(
        string methodName,
        string methodBody,
        IEnumerable<ParameterIr>? parameters = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<MemberIr>? members = null,
        IReadOnlySet<string>? callableMethods = null,
        IReadOnlyDictionary<string, WebFormsMigrator.Translation.Strategies.ControlBinding>? controls = null,
        Func<string, string?>? resolveRoute = null)
    {
        var context = new TranslationContext
        {
            MethodName = methodName,
            MethodBody = methodBody,
            Parameters = parameters ?? Enumerable.Empty<ParameterIr>(),
            Members = members,
            CallableMethods = callableMethods,
            Controls = controls,
            ResolveRoute = resolveRoute,
            LlmInvoker = (model, prompt, vars, ct) => _registry.RunAsync(model, prompt, vars, ct),
            ModelName = _modelName,
            PromptKey = _promptKey,
            CallTimeout = _callTimeout,
            TodoLogger = _todoLogger
        };

        return await _pipeline.TranslateAsync(context, cancellationToken);
    }

    internal static string BuildFallbackStub(string methodName, string methodBody) =>
        FallbackTranslationStrategy.BuildFallbackStub(methodName, methodBody);
}

/// <summary>Strict validation of the LLM's JSON response before it is trusted as translated code.</summary>
internal static class MethodTranslationValidator
{
    private static readonly Regex LeadingFence = new(@"\A```(?:json)?\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TrailingFence = new(@"```\s*\z", RegexOptions.Compiled);

    // Phrases that only appear in our own system prompt - if the model echoes them back instead
    // of translating, treat the response as invalid rather than emitting the instructions as code.
    private static readonly string[] EchoedInstructionMarkers =
    {
        "you translate the statements",
        "<<<system>>>",
        "<<<user>>>",
        "output only a single json object"
    };

    internal static string? ValidateAndExtract(string response)
    {
        var json = ExtractJsonObject(response);
        if (json is null)
        {
            return null;
        }

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }

        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("translated_code", out var codeProp) ||
            codeProp.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var code = codeProp.GetString();
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        if (LooksLikeEchoedInstructions(code) || !HasBalancedDelimiters(code))
        {
            return null;
        }

        return code;
    }

    private static string? ExtractJsonObject(string response)
    {
        var trimmed = response.Trim();
        trimmed = LeadingFence.Replace(trimmed, "");
        trimmed = TrailingFence.Replace(trimmed, "");
        trimmed = trimmed.Trim();

        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        return start < 0 || end < 0 || end < start ? null : trimmed[start..(end + 1)];
    }

    private static bool LooksLikeEchoedInstructions(string code)
    {
        var lower = code.ToLowerInvariant();
        return EchoedInstructionMarkers.Any(lower.Contains);
    }

    private static bool HasBalancedDelimiters(string code) =>
        IsBalanced(code, '{', '}') && IsBalanced(code, '(', ')');

    private static bool IsBalanced(string code, char open, char close)
    {
        var depth = 0;
        foreach (var c in code)
        {
            if (c == open)
            {
                depth++;
            }
            else if (c == close)
            {
                depth--;
                if (depth < 0)
                {
                    return false;
                }
            }
        }
        return depth == 0;
    }
}

/// <summary>
/// Deterministic pattern-matcher for the "Mechanical" business-logic row (versioned-scope.md):
/// null/empty guard checks, simple if/else returns, basic comparisons/concatenation, and simple
/// property getter/setter bodies. Intentionally conservative — anything it doesn't recognize
/// falls through to the LLM rather than risk a wrong mechanical translation.
/// </summary>
internal static class MechanicalMethodTranslator
{
    private static readonly Regex NullOrEmptyGuardThenReturn = new(
        @"^if\s*\(\s*(?<neg>!\s*)?string\.(?:IsNullOrEmpty|IsNullOrWhiteSpace)\s*\(\s*(?<arg>[A-Za-z_][A-Za-z0-9_.]*)\s*\)\s*\)\s*\{\s*return\s+(?<ret1>[^;]+);\s*\}\s*return\s+(?<ret2>[^;]+);\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex IfElseReturn = new(
        @"^if\s*\(\s*(?<cond>[^{}]+?)\s*\)\s*\{\s*return\s+(?<t>[^;]+);\s*\}\s*else\s*\{\s*return\s+(?<f>[^;]+);\s*\}\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex SimpleReturn = new(
        @"^return\s+(?<expr>[^;]+);\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex GetterOnly = new(
        @"^get\s*\{\s*return\s+(?<field>[A-Za-z_][A-Za-z0-9_]*)\s*;\s*\}\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex SetterOnly = new(
        @"^set\s*\{\s*(?<field>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*value\s*;\s*\}\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex GetterAndSetter = new(
        @"^get\s*\{\s*return\s+(?<gfield>[A-Za-z_][A-Za-z0-9_]*)\s*;\s*\}\s*set\s*\{\s*(?<sfield>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*value\s*;\s*\}\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    // Only identifiers, literals, whitelisted string-null checks, and these operators are
    // considered "simple" enough to translate mechanically - anything else (arbitrary method
    // calls, indexers, etc.) is left to the LLM.
    private static readonly Regex DisallowedCallSites = new(
        @"(?<!string\.IsNullOrEmpty)(?<!string\.IsNullOrWhiteSpace)\b[A-Za-z_][A-Za-z0-9_.]*\s*\(",
        RegexOptions.Compiled);

    public static bool TryTranslate(string? methodBody, out string translated)
    {
        translated = string.Empty;
        if (string.IsNullOrWhiteSpace(methodBody))
        {
            return false;
        }

        if (MechanicalAstTranslationStrategy.TryTranspileWithAst(methodBody, out translated))
        {
            return true;
        }

        var normalized = Regex.Replace(methodBody.Trim(), @"\s+", " ");

        var guardMatch = NullOrEmptyGuardThenReturn.Match(normalized);
        if (guardMatch.Success)
        {
            var arg = guardMatch.Groups["arg"].Value;
            var negated = guardMatch.Groups["neg"].Success;
            var check = negated ? arg : $"!{arg}";
            translated =
                $"if ({check}) {{\n" +
                $"  return {TranslateExpression(guardMatch.Groups["ret1"].Value)};\n" +
                "}\n" +
                $"return {TranslateExpression(guardMatch.Groups["ret2"].Value)};";
            return true;
        }

        var getSetMatch = GetterAndSetter.Match(normalized);
        if (getSetMatch.Success)
        {
            translated =
                $"get {{\n  return this.{ToCamelField(getSetMatch.Groups["gfield"].Value)};\n}}\n" +
                $"set(value) {{\n  this.{ToCamelField(getSetMatch.Groups["sfield"].Value)} = value;\n}}";
            return true;
        }

        var getterMatch = GetterOnly.Match(normalized);
        if (getterMatch.Success)
        {
            translated = $"return this.{ToCamelField(getterMatch.Groups["field"].Value)};";
            return true;
        }

        var setterMatch = SetterOnly.Match(normalized);
        if (setterMatch.Success)
        {
            translated = $"this.{ToCamelField(setterMatch.Groups["field"].Value)} = value;";
            return true;
        }

        var ifElseMatch = IfElseReturn.Match(normalized);
        if (ifElseMatch.Success && IsSimpleExpression(ifElseMatch.Groups["cond"].Value))
        {
            translated =
                $"if ({TranslateExpression(ifElseMatch.Groups["cond"].Value)}) {{\n" +
                $"  return {TranslateExpression(ifElseMatch.Groups["t"].Value)};\n" +
                "} else {\n" +
                $"  return {TranslateExpression(ifElseMatch.Groups["f"].Value)};\n" +
                "}";
            return true;
        }

        var simpleReturnMatch = SimpleReturn.Match(normalized);
        if (simpleReturnMatch.Success && IsSimpleExpression(simpleReturnMatch.Groups["expr"].Value))
        {
            translated = $"return {TranslateExpression(simpleReturnMatch.Groups["expr"].Value)};";
            return true;
        }

        return false;
    }

    private static bool IsSimpleExpression(string expr) => !DisallowedCallSites.IsMatch(expr);

    private static string TranslateExpression(string expr)
    {
        var result = expr.Trim();
        result = Regex.Replace(result, @"string\.IsNullOrEmpty\s*\(\s*([A-Za-z_][A-Za-z0-9_.]*)\s*\)", "!$1");
        result = Regex.Replace(result, @"string\.IsNullOrWhiteSpace\s*\(\s*([A-Za-z_][A-Za-z0-9_.]*)\s*\)", "!$1?.trim()");
        result = Regex.Replace(result, @"(?<![=!<>])==(?!=)", "===");
        result = Regex.Replace(result, @"(?<!=)!=(?!=)", "!==");
        return result;
    }

    private static string ToCamelField(string field)
    {
        var trimmed = field.TrimStart('_');
        return trimmed.Length == 0 ? trimmed : char.ToLowerInvariant(trimmed[0]) + trimmed[1..];
    }
}

/// <summary>
/// Second pre-LLM filter tier (versioned-scope.md, Stage 5a "Data access" row): detects raw
/// ADO.NET data-access code so it never reaches the LLM. Data-access methods are mechanical in a
/// different sense than <see cref="MechanicalMethodTranslator"/> - not because the logic is
/// simple, but because the correct translation is always the same shape: swap the whole body for
/// a call to a generated mock service, never attempt to translate SQL/ADO.NET statements
/// themselves.
/// </summary>
internal static class DatabaseAccessDetector
{
    private static readonly string[] DatabaseAccessMarkers =
    {
        "SqlConnection",
        "SqlCommand",
        "SqlDataAdapter",
        "SqlDataReader",
        "DbConnection",
        "DbCommand",
        "ExecuteReader",
        "ExecuteNonQuery",
        "ExecuteScalar",
        ".Fill("
    };

    public static bool IsDatabaseAccess(string? methodBody) =>
        !string.IsNullOrWhiteSpace(methodBody) && DatabaseAccessMarkers.Any(methodBody.Contains);

    public static string BuildMockServiceCall(string methodName, string methodBody, IEnumerable<ParameterIr> parameters)
    {
        var mockMethodName = ToCamelMethodName(methodName);
        // Event arguments (`sender`, `e`) do not exist in the generated handler, so they are not passed on.
        var paramNames = string.Join(", ", parameters
            .Where(p => !p.Type.EndsWith("EventArgs", StringComparison.Ordinal) && !(p.Name == "sender" && p.Type == "object"))
            .Select(p => p.Name));
        var commentedBody = string.Join(
            "\n",
            methodBody.Replace("\r\n", "\n").Split('\n').Select(line => "// " + line));

        return
            "// Data-access method - replaced with a call to a generated mock service; original C# preserved below for manual review\n" +
            commentedBody + "\n" +
            $"// TODO: wire to real API — call to Database.{methodName} not resolvable from IR\n" +
            $"mockService.{mockMethodName}({paramNames});";
    }

    private static string ToCamelMethodName(string methodName) =>
        methodName.Length == 0 ? methodName : char.ToLowerInvariant(methodName[0]) + methodName[1..];
}
