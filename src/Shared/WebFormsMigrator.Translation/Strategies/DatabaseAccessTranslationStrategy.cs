using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.Translation.Strategies;

public class DatabaseAccessTranslationStrategy : ITranslationStrategy
{
    public int Priority => 20;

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

    public bool CanHandle(TranslationContext context)
    {
        return !string.IsNullOrWhiteSpace(context.MethodBody) &&
               DatabaseAccessMarkers.Any(context.MethodBody.Contains);
    }

    public Task<MethodTranslationResult> TranslateAsync(TranslationContext context, CancellationToken cancellationToken = default)
    {
        var mockMethodName = ToCamelMethodName(context.MethodName);
        var paramNames = string.Join(", ", (context.Parameters ?? Enumerable.Empty<ParameterIr>())
            .Where(p => !p.Type.EndsWith("EventArgs", StringComparison.Ordinal) && !(p.Name == "sender" && p.Type == "object"))
            .Select(p => p.Name));
        var commentedBody = string.Join(
            "\n",
            context.MethodBody.Replace("\r\n", "\n").Split('\n').Select(line => "// " + line));

        var code =
            "// Data-access method - replaced with a call to a generated mock service; original C# preserved below for manual review\n" +
            commentedBody + "\n" +
            $"// TODO: wire to real API — call to Database.{context.MethodName} not resolvable from IR\n" +
            $"mockService.{mockMethodName}({paramNames});";

        context.TodoLogger.LogTodo(
            "DatabaseAccess",
            context.MethodName,
            $"Database access pattern detected ({string.Join(", ", DatabaseAccessMarkers.Where(context.MethodBody.Contains))}) — replaced with mockService.{mockMethodName}",
            context.MethodBody);

        return Task.FromResult(new MethodTranslationResult
        {
            Code = code,
            Source = MethodTranslationSource.RuleMatched
        });
    }

    private static string ToCamelMethodName(string methodName) =>
        methodName.Length == 0 ? methodName : char.ToLowerInvariant(methodName[0]) + methodName[1..];
}
