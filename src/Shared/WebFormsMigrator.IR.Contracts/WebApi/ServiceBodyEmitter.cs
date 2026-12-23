using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace WebFormsMigrator.IR.Contracts.WebApi;

/// <summary>
/// Decides whether a service-boundary method's original C# body can be carried into the generated service unchanged.
/// The body is only emitted when Roslyn compiles it, as a standalone method, against the base class library with no errors
/// (so a body that needs sibling methods, page state or unknown types never breaks the generated API's build).
/// Everything else keeps the original as a commented block next to a marked stub.
/// </summary>
public static class ServiceBodyEmitter
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(() =>
    {
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (string.IsNullOrEmpty(tpa)) return Array.Empty<MetadataReference>();
        return tpa.Split(Path.PathSeparator)
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList();
    });

    private const string Usings =
        "using System; using System.Collections.Generic; using System.IO; using System.Linq; using System.Text; " +
        "using System.Threading; using System.Threading.Tasks; using System.Globalization; using System.Text.RegularExpressions;\n";

    /// <summary>
    /// Returns the C# statements of a private synchronous method <c>{Name}Core</c> carrying the original body, or null when the
    /// body cannot be proven to compile on its own.
    /// </summary>
    public static string? TryBuildCore(ApiActionDefinition action, MethodClassification? classification)
    {
        if (classification is null || !classification.BodyAvailable) return null;
        if (classification.UsesDataAccess || classification.IsMixed || classification.IsHandlerOrLifecycle) return null;
        if (string.IsNullOrWhiteSpace(action.OriginalBody) || action.ResponseDtoType is null) return null;

        var body = action.OriginalBody.Trim();
        if (!body.StartsWith("{", StringComparison.Ordinal)) body = "{\n" + body + "\n}";

        var signature = Signature(action, $"{action.ActionName}Core", asyncTask: false);
        var method = $"    private {signature}\n    {body}\n";
        // Types of the original solution the body uses (a repository, an entity) are restated by HelperTypeEmitter; the body is
        // carried over only when it compiles against them, and those types are then written into the API next to the service.
        var helpers = HelperTypeEmitter.SourcesFor(body);
        if (!Compiles(method, helpers)) return null;
        if (helpers.Count > 0) HelperTypeEmitter.Record(helpers);
        return method;
    }

    /// <summary>Parameter list of a service method, e.g. <c>int id, string name</c>.</summary>
    public static string ParameterList(ApiActionDefinition action) =>
        string.Join(", ", action.Parameters.Select(p => $"{p.Type} {p.Name}" + (p.DefaultValue != null ? $" = {p.DefaultValue}" : "")));

    public static string ArgumentList(ApiActionDefinition action) => string.Join(", ", action.Parameters.Select(p => p.Name));

    private static string Signature(ApiActionDefinition action, string name, bool asyncTask)
    {
        var ret = action.ResponseDtoType ?? "void";
        return $"{(asyncTask ? $"Task<{ret}>" : ret)} {name}({ParameterList(action)})";
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> CompileCache = new(StringComparer.Ordinal);

    private static bool Compiles(string methodSource, IReadOnlyList<HelperTypeEmitter.Emitted> helpers)
    {
        var key = methodSource + "\n//" + string.Join(",", helpers.Select(h => h.Name + ":" + h.Declaration.Length + ":" + h.Declaration.GetHashCode()));
        return CompileCache.GetOrAdd(key, _ => CompilesCore(methodSource, helpers));
    }

    /// <summary>Whether the restated types compile together (against the base class library only).</summary>
    internal static bool TypesCompile(IReadOnlyList<HelperTypeEmitter.Emitted> types) => Compiles("", types);

    private static bool CompilesCore(string methodSource, IReadOnlyList<HelperTypeEmitter.Emitted> helpers)
    {
        var refs = References.Value;
        if (refs.Count == 0) return false;

        var extraUsings = string.Concat(helpers.Select(h => h.ExtraUsings).Distinct());
        var source = Usings + HelperTypeEmitter.Usings + extraUsings + "namespace Check { public class Holder {\n" + methodSource + "\n}\n"
            + string.Join("\n", helpers.Select(h => h.Declaration)) + "\n}";
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "ServiceBodyCheck",
            new[] { tree },
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Disable));

        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        // WFM_TRACE_SERVICE=1 lists why a body did not carry over (one line per method), the way WFM_TRACE_BAIL does for the frontend.
        if (errors.Count > 0 && Environment.GetEnvironmentVariable("WFM_TRACE_SERVICE") == "1")
            Console.Error.WriteLine("SERVICE-BAIL " + methodSource.Split('\n')[0].Trim() + " :: " + string.Join(" | ", errors.Take(3).Select(e => e.Id + " " + e.GetMessage())));
        return errors.Count == 0;
    }
}
