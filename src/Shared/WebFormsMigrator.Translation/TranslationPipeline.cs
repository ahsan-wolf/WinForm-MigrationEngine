using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WebFormsMigrator.Translation.Strategies;

namespace WebFormsMigrator.Translation;

/// <summary>
/// Pipeline orchestrator utilizing the Strategy Pattern to translate code-behind methods.
/// Iterates through registered strategies in priority order until a strategy handles the context.
/// Guaranteed never to throw an unhandled exception or block migration.
/// </summary>
public class TranslationPipeline
{
    private readonly List<ITranslationStrategy> _strategies = new();

    /// <param name="useLlm">False (or env <c>WFM_RULES_ONLY=1</c>) leaves the LLM strategy out: only rule-based tiers translate,
    /// anything they cannot handle becomes the labeled fallback. Deterministic, and shows exactly what the rules still miss.</param>
    public TranslationPipeline(bool useLlm = true)
    {
        useLlm &= Environment.GetEnvironmentVariable("WFM_RULES_ONLY") != "1";
        // Register default strategies in priority order
        RegisterStrategy(new MechanicalAstTranslationStrategy());
        RegisterStrategy(new DatabaseAccessTranslationStrategy());
        if (useLlm) RegisterStrategy(new LlmTranslationStrategy());
        RegisterStrategy(new FallbackTranslationStrategy());
    }

    public TranslationPipeline RegisterStrategy(ITranslationStrategy strategy)
    {
        _strategies.Add(strategy);
        _strategies.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        return this;
    }

    public async Task<MethodTranslationResult> TranslateAsync(
        TranslationContext context,
        CancellationToken cancellationToken = default)
    {
        foreach (var strategy in _strategies)
        {
            if (strategy.CanHandle(context))
            {
                try
                {
                    var result = await strategy.TranslateAsync(context, cancellationToken);
                    if (result != null && !string.IsNullOrWhiteSpace(result.Code))
                    {
                        return result;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"      ⚠️ Strategy {strategy.GetType().Name} failed on [{context.MethodName}]: {ex.Message}");
                    context.TodoLogger.LogTodo(
                        "StrategyError",
                        context.MethodName,
                        $"Strategy {strategy.GetType().Name} threw {ex.GetType().Name}: {ex.Message}",
                        context.MethodBody);
                }
            }
        }

        // Guaranteed terminal fallback
        var fallbackStub = FallbackTranslationStrategy.BuildFallbackStub(context.MethodName, context.MethodBody);
        return new MethodTranslationResult
        {
            Code = fallbackStub,
            Source = MethodTranslationSource.Fallback
        };
    }
}
