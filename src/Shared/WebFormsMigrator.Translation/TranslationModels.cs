using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.Translation;

/// <summary>Which path produced a translated method body — logged so reliability is measurable.</summary>
public enum MethodTranslationSource
{
    RuleMatched,
    LlmTranslated,
    Fallback
}

public class MethodTranslationResult
{
    public string Code { get; init; } = string.Empty;
    public MethodTranslationSource Source { get; init; }
}

public class TranslationContext
{
    public string MethodName { get; set; } = string.Empty;
    public string MethodBody { get; set; } = string.Empty;
    public IEnumerable<ParameterIr> Parameters { get; set; } = Array.Empty<ParameterIr>();

    /// <summary>The page's own members, so the mechanical tier can resolve state references. Null when not supplied.</summary>
    public IReadOnlyList<MemberIr>? Members { get; set; }

    /// <summary>Methods that exist as functions inside the component. Null means unrestricted.</summary>
    public IReadOnlySet<string>? CallableMethods { get; set; }

    /// <summary>The page's server controls and how their properties live in the component. Null when not supplied.</summary>
    public IReadOnlyDictionary<string, Strategies.ControlBinding>? Controls { get; set; }

    /// <summary>Maps a redirect target to a component route; null disables translation of Response.Redirect / Server.Transfer.</summary>
    public Func<string, string?>? ResolveRoute { get; set; }
    public ITodoLogger TodoLogger { get; set; } = Translation.TodoLogger.Instance;
    public Func<string, string, Dictionary<string, string>, CancellationToken, Task<string>>? LlmInvoker { get; set; }
    public string? ModelName { get; set; }
    public string? PromptKey { get; set; }
    public TimeSpan CallTimeout { get; set; } = TimeSpan.FromSeconds(60);
}
