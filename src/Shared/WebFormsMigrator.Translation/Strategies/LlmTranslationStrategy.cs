using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WebFormsMigrator.Translation.Strategies;

public class LlmTranslationStrategy : ITranslationStrategy
{
    public int Priority => 30;

    public const string DefaultModelName = "phi4-mini-method-translate";
    public const string DefaultPromptKey = "method-translate";

    private const string RetryHint =
        "Your previous response did not match the required format. Return only the JSON object with the translated_code field, nothing else.";

    public bool CanHandle(TranslationContext context)
    {
        return context.LlmInvoker != null && !string.IsNullOrWhiteSpace(context.MethodBody);
    }

    public async Task<MethodTranslationResult> TranslateAsync(TranslationContext context, CancellationToken cancellationToken = default)
    {
        var modelName = context.ModelName ?? DefaultModelName;
        var promptKey = context.PromptKey ?? DefaultPromptKey;

        // Use BoundedRetryPolicy enforcing exactly 2 retries (total 3 attempts max)
        var translatedCode = await BoundedRetryPolicy.ExecuteAsync<string>(
            async (attempt) =>
            {
                var hint = attempt == 0 ? string.Empty : RetryHint;

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(context.CallTimeout);

                var response = await context.LlmInvoker!(modelName, promptKey, new Dictionary<string, string>
                {
                    ["methodName"] = context.MethodName,
                    ["methodBody"] = context.MethodBody,
                    ["retryHint"] = hint
                }, timeoutCts.Token);

                return ValidateAndExtract(response);
            },
            category: "LlmTranslation",
            targetName: context.MethodName,
            snippet: context.MethodBody,
            todoLogger: context.TodoLogger,
            onAttemptError: (attempt, ex) =>
            {
                Console.WriteLine($"      ⚠️ Stage5 [{context.MethodName}]: LLM call attempt {attempt + 1} failed ({ex.GetType().Name}: {ex.Message}).");
            });

        if (!string.IsNullOrWhiteSpace(translatedCode))
        {
            return new MethodTranslationResult
            {
                Code = translatedCode,
                Source = MethodTranslationSource.LlmTranslated
            };
        }

        // Translation failed after 2 retries — return fallback result (handled by FallbackTranslationStrategy or inline fallback)
        return new MethodTranslationResult
        {
            Code = FallbackTranslationStrategy.BuildFallbackStub(context.MethodName, context.MethodBody),
            Source = MethodTranslationSource.Fallback
        };
    }

    public static string? ValidateAndExtract(string rawResponse)
    {
        if (string.IsNullOrWhiteSpace(rawResponse))
        {
            return null;
        }

        var cleaned = rawResponse.Trim();

        // Strip markdown code fences if LLM wrapped JSON in ```json ... ```
        if (cleaned.StartsWith("```json", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[7..];
        }
        else if (cleaned.StartsWith("```", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[3..];
        }

        if (cleaned.EndsWith("```", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[..^3];
        }

        cleaned = cleaned.Trim();

        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            if (doc.RootElement.TryGetProperty("translated_code", out var prop))
            {
                var code = prop.GetString();
                if (!string.IsNullOrWhiteSpace(code))
                {
                    return code;
                }
            }
        }
        catch (JsonException)
        {
            // If raw response was raw code rather than JSON, check if it's usable
            var jsonMatch = Regex.Match(cleaned, @"\{[\s\S]*""translated_code""\s*:\s*""(?<code>[\s\S]*?)""[\s\S]*\}");
            if (jsonMatch.Success)
            {
                return jsonMatch.Groups["code"].Value.Replace("\\n", "\n").Replace("\\\"", "\"");
            }
        }

        return null;
    }
}
