using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WebFormsMigrator.Translation.Strategies;

public class FallbackTranslationStrategy : ITranslationStrategy
{
    public int Priority => 100;

    public bool CanHandle(TranslationContext context) => true;

    public Task<MethodTranslationResult> TranslateAsync(TranslationContext context, CancellationToken cancellationToken = default)
    {
        var stub = BuildFallbackStub(context.MethodName, context.MethodBody);

        context.TodoLogger.LogTodo(
            "MethodFallback",
            context.MethodName,
            "Unresolvable method logic fell back to original C# comments with review marker",
            context.MethodBody);

        return Task.FromResult(new MethodTranslationResult
        {
            Code = stub,
            Source = MethodTranslationSource.Fallback
        });
    }

    public static string BuildFallbackStub(string methodName, string methodBody)
    {
        var commentedBody = string.Join(
            "\n",
            (methodBody ?? string.Empty).Replace("\r\n", "\n").Split('\n').Select(line => "// " + line));

        return
            "// TODO: wire to real API — logic translation not resolvable from IR or rules\n" +
            "// Original C# (V2.0 fallback):\n" +
            commentedBody;
    }
}
