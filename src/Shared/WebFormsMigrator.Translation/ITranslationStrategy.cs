using System.Threading;
using System.Threading.Tasks;

namespace WebFormsMigrator.Translation;

/// <summary>
/// Strategy pattern contract for translating C# method bodies to modern TypeScript.
/// Strategies are ordered by <see cref="Priority"/> (lower values execute earlier).
/// </summary>
public interface ITranslationStrategy
{
    /// <summary>Execution order precedence. Lower numbers execute earlier.</summary>
    int Priority { get; }

    /// <summary>Determines whether this strategy can handle the provided translation context.</summary>
    bool CanHandle(TranslationContext context);

    /// <summary>Executes the translation logic and produces a <see cref="MethodTranslationResult"/>.</summary>
    Task<MethodTranslationResult> TranslateAsync(TranslationContext context, CancellationToken cancellationToken = default);
}
