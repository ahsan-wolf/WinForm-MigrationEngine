namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// The stand-in for project code the IR cannot resolve (a repository, helper or BLL class a code-behind method calls or constructs).
/// A translated body calls <c>boundaryCall('Type.Method', ...)</c> / <c>boundaryNew('Type', ...)</c> instead of being abandoned, and
/// carries the <c>// TODO: wire to real API — call to Type.Method not resolvable from IR</c> marker (CLAUDE.md rule 1: a labeled stub backed
/// by mock data, never a dropped feature). The mock answers every property, call and construction with itself, so logic around it keeps
/// running in the demo; real data comes from the generated Web API once the call is wired.
/// </summary>
internal static class ServiceBoundary
{
    public const string TypeScript = """
        // Service-boundary stand-in (V2.0): project code the migration could not resolve from the IR.
        // Every call site is marked "TODO: wire to real API". The mock is permissive on purpose — any property,
        // call or construction yields the mock again — so translated logic keeps running with demo data.
        const mock: any = new Proxy(function () {}, {
          get: (_target, prop) => {
            if (prop === Symbol.toPrimitive) return () => '';
            if (prop === 'then' || prop === 'toJSON') return undefined;
            if (prop === 'length') return 0;
            return mock;
          },
          apply: () => mock,
          construct: () => mock,
        });

        export function boundaryCall(_name: string, ..._args: unknown[]): any {
          return mock;
        }

        export function boundaryNew(_name: string, ..._args: unknown[]): any {
          return mock;
        }
        """;

    /// <summary>Adds the import for whichever boundary helpers the generated file actually uses.</summary>
    public static string EnsureImport(string source, string modulePath)
    {
        var names = new List<string>();
        if (source.Contains("boundaryCall(", StringComparison.Ordinal)) names.Add("boundaryCall");
        if (source.Contains("boundaryNew(", StringComparison.Ordinal)) names.Add("boundaryNew");
        if (names.Count == 0 || source.Contains(" from '" + modulePath + "'", StringComparison.Ordinal)) return source;
        return $"import {{ {string.Join(", ", names)} }} from '{modulePath}';\n" + source;
    }
}
