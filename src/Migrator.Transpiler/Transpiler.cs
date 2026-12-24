using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Migrator.Transpiler;

/// <summary>One C# source: a display path relative to the source root (becomes the output path) and its text.</summary>
public sealed record SourceFile(string Path, string Text);

public sealed class TranspileOptions
{
    /// <summary>A project copy of `transpile-bcl.json` merged over the built-in mapping.</summary>
    public string? RulesPath { get; set; }

    /// <summary>A project copy of `server-bound.json` (markers of data-access / file / configuration code).</summary>
    public string? ServerBoundRulesPath { get; set; }

    /// <summary>Methods that talk to a database (server-bound markers) are split into server C# + an async client call. Default on.</summary>
    public bool ServerSplit { get; set; } = true;

    /// <summary>Run `tsc` over the output and demote members that do not compile to commented stubs.</summary>
    public bool CompileGate { get; set; }

    /// <summary>Path of `tsc` (node_modules/typescript/bin/tsc); found automatically when null.</summary>
    public string? TscPath { get; set; }
}

public enum MemberStatus { Complete, Partial, NotTranslated }

public sealed class MemberReport
{
    public string File { get; set; } = "";
    public string Type { get; set; } = "";
    public string Member { get; set; } = "";
    public MemberStatus Status { get; set; } = MemberStatus.Complete;
    public List<string> Issues { get; } = new();
}

/// <summary>A method that runs on the server (the original C#) and is called from the TypeScript output.</summary>
public sealed class ServerOperation
{
    public string Class { get; set; } = "";
    public string Method { get; set; } = "";
    public string Route { get; set; } = "";
    public List<string> Parameters { get; set; } = new();
    public List<string> ResultFields { get; set; } = new();
    public string ServerFile { get; set; } = "";
}

public sealed class TranspileResult
{
    public List<string> Files { get; } = new();
    public List<MemberReport> Members { get; } = new();
    public List<string> Diagnostics { get; } = new();
    public List<ServerOperation> Operations { get; } = new();
    public List<string> RemainingErrors { get; } = new();
    public string? GateNote { get; set; }
    public string ReportPath { get; set; } = "";
    public int Count(MemberStatus s) => Members.Count(m => m.Status == s);
}

public static class Transpiler
{
    /// <summary>Reads a `.cs` file, a folder of them (recursively, bin/obj skipped) or, with <paramref name="isCode"/>, the text itself.</summary>
    public static List<SourceFile> LoadSources(string pathOrCode, bool isCode = false)
    {
        if (isCode) return new List<SourceFile> { new("snippet.cs", pathOrCode) };
        if (File.Exists(pathOrCode)) return new List<SourceFile> { new(System.IO.Path.GetFileName(pathOrCode), File.ReadAllText(pathOrCode)) };
        if (!Directory.Exists(pathOrCode)) throw new FileNotFoundException("source not found: " + pathOrCode);
        var root = System.IO.Path.GetFullPath(pathOrCode);
        return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{System.IO.Path.DirectorySeparatorChar}obj{System.IO.Path.DirectorySeparatorChar}") && !f.Contains($"{System.IO.Path.DirectorySeparatorChar}bin{System.IO.Path.DirectorySeparatorChar}")
                        && !f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f => new SourceFile(System.IO.Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllText(f)))
            .ToList();
    }

    public static TranspileResult Run(IReadOnlyList<SourceFile> sources, string outDir, TranspileOptions? options = null)
    {
        options ??= new TranspileOptions();
        var result = new TranspileResult();
        var rules = BclRules.Load(options.RulesPath);
        var server = options.ServerSplit ? ServerRules.Load(options.ServerBoundRulesPath) : null;
        var runtime = RuntimeInfo.Load();

        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var trees = sources.Select(s => CSharpSyntaxTree.ParseText(s.Text, parseOptions, s.Path)).ToList();
        foreach (var t in trees)
            foreach (var d in t.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Take(20))
                result.Diagnostics.Add($"{t.FilePath}: {d.GetMessage()} {d.Location.GetLineSpan().StartLinePosition}");

        // the implicit usings of an SDK-style project (ImplicitUsings) are not in the files: add them as a hidden tree (not translated, not written)
        var implicitUsings = CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Net.Http; global using System.Threading; global using System.Threading.Tasks;", parseOptions, "$implicit.cs");
        var compilation = CSharpCompilation.Create("Transpile", trees.Append(implicitUsings), References(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var treePaths = trees.ToDictionary(t => t, t => OutPath(t.FilePath));

        var outputs = new List<FileOutput>();
        var operations = new List<ServerMethod>();
        foreach (var tree in trees)
        {
            var tr = new Translator(compilation, tree, rules, server, treePaths);
            tr.TranslateFile();
            outputs.Add(new FileOutput(treePaths[tree], tree.FilePath, tr.Chunks, tr.ForeignImports));
            result.Members.AddRange(tr.Reports);
            operations.AddRange(tr.ServerMethods);
        }

        Directory.CreateDirectory(outDir);
        WriteAll(outDir, outputs, runtime, result);
        WriteServer(outDir, operations, result);
        File.WriteAllText(System.IO.Path.Combine(outDir, "tsconfig.json"), TsConfig);

        if (options.CompileGate) RunGate(outDir, outputs, runtime, options, result);

        result.ReportPath = System.IO.Path.Combine(outDir, "TRANSPILE_REPORT.md");
        File.WriteAllText(result.ReportPath, Report(result, sources.Count));
        return result;
    }

    internal static string OutPath(string sourcePath) => System.IO.Path.ChangeExtension(sourcePath.Replace('\\', '/'), ".ts");

    private static readonly Lazy<List<MetadataReference>> CachedReferences = new(References);
    internal static List<MetadataReference> SharedReferences => CachedReferences.Value;

    private static List<MetadataReference> References()
    {
        var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "";
        return tpa.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => { var n = System.IO.Path.GetFileName(p); return n.StartsWith("System.", StringComparison.Ordinal) || n is "mscorlib.dll" or "netstandard.dll"; })
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
    }

    private const string TsConfig = """
        {
          "compilerOptions": {
            "target": "ES2022",
            "lib": ["ES2022", "DOM"],
            "module": "ESNext",
            "moduleResolution": "bundler",
            "strict": true,
            "strictNullChecks": false,
            "strictPropertyInitialization": false,
            "skipLibCheck": true,
            "noEmit": true
          },
          "include": ["**/*.ts"],
          "exclude": ["node_modules", "server"]
        }
        """;

    private static void WriteAll(string outDir, List<FileOutput> outputs, RuntimeInfo runtime, TranspileResult result)
    {
        var libPath = System.IO.Path.Combine(outDir, "lib", "cs-runtime.ts");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(libPath)!);
        File.WriteAllText(libPath, runtime.Source);
        result.Files.Add("lib/cs-runtime.ts");
        foreach (var o in outputs)
        {
            var path = System.IO.Path.Combine(outDir, o.RelPath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, o.Render(runtime).Text);
            if (!result.Files.Contains(o.RelPath)) result.Files.Add(o.RelPath);
        }
    }

    private static void WriteServer(string outDir, List<ServerMethod> methods, TranspileResult result)
    {
        if (methods.Count == 0) return;
        var dir = System.IO.Path.Combine(outDir, "server");
        Directory.CreateDirectory(dir);
        foreach (var grp in methods.GroupBy(m => m.Class))
        {
            var file = $"{grp.Key}.Server.cs";
            File.WriteAllText(System.IO.Path.Combine(dir, file), ServerSplitter.ClassFile(grp.Key, grp.ToList()));
            result.Files.Add("server/" + file);
            foreach (var m in grp)
                result.Operations.Add(new ServerOperation { Class = m.Class, Method = m.Name, Route = $"/api/{m.Class}/{m.Name}", Parameters = m.Parameters.Select(p => p.Name).ToList(), ResultFields = m.ResultFields.Select(f => f.Field).ToList(), ServerFile = "server/" + file });
        }
        File.WriteAllText(System.IO.Path.Combine(dir, "ServerSupport.cs"), ServerSplitter.SupportFile());
        result.Files.Add("server/ServerSupport.cs");
        File.WriteAllText(System.IO.Path.Combine(dir, "operations.json"), JsonSerializer.Serialize(result.Operations, new JsonSerializerOptions { WriteIndented = true }));
        result.Files.Add("server/operations.json");
    }

    // ---------- compile gate ----------
    private static readonly Regex TscLine = new(@"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\): error (?<code>TS\d+): (?<msg>.*)$", RegexOptions.Multiline | RegexOptions.Compiled);

    private static void RunGate(string outDir, List<FileOutput> outputs, RuntimeInfo runtime, TranspileOptions options, TranspileResult result)
    {
        var tsc = FindTsc(options.TscPath, outDir);
        if (tsc is null) { result.GateNote = "compile gate skipped: tsc not found (pass --tsc <path to node_modules/typescript/bin/tsc>)"; return; }
        for (var round = 1; round <= 6; round++)
        {
            var errors = RunTsc(tsc, outDir);
            if (errors is null) { result.GateNote = "compile gate skipped: node could not run tsc"; return; }
            var demoted = 0;
            var remaining = new List<string>();
            // resolve every error to its chunk first: demoting changes line counts, the line numbers of this tsc run are only valid before that
            var hits = new List<(Chunk? Chunk, TscError Error, string File)>();
            foreach (var e in errors)
            {
                var file = e.File.Replace('\\', '/');
                var o = outputs.FirstOrDefault(x => x.RelPath == file);
                hits.Add((o?.ChunkAt(runtime, e.Line), e, file));
            }
            foreach (var (chunk, e, file) in hits)
            {
                if (chunk?.Member is { } m && chunk.Stub is not null)
                {
                    if (!ReferenceEquals(chunk.Lines, chunk.Stub))
                    {
                        chunk.Lines = chunk.Stub;
                        m.Status = MemberStatus.NotTranslated;
                        demoted++;
                    }
                    m.Issues.Add($"compile-error: {e.Code} {e.Message} (line {e.Line})");
                }
                else remaining.Add($"{file}({e.Line}): {e.Code} {e.Message}");
            }
            result.RemainingErrors.Clear();
            result.RemainingErrors.AddRange(remaining.Distinct());
            result.GateNote = errors.Count == 0 ? "compile gate: tsc reports no errors" : $"compile gate: {errors.Count} error(s) in round {round}, {demoted} member(s) demoted";
            if (demoted == 0) break;
            foreach (var o in outputs) File.WriteAllText(System.IO.Path.Combine(outDir, o.RelPath.Replace('/', System.IO.Path.DirectorySeparatorChar)), o.Render(runtime).Text);
        }
        if (result.RemainingErrors.Count == 0 && result.GateNote!.Contains("error(s)", StringComparison.Ordinal))
        {
            // last round demoted everything it could: check once more so the note states the final state
            var final = RunTsc(tsc, outDir);
            if (final is not null) result.GateNote = final.Count == 0 ? "compile gate: tsc reports no errors after demotion" : result.GateNote;
            if (final is not null) foreach (var e in final) result.RemainingErrors.Add($"{e.File}({e.Line}): {e.Code} {e.Message}");
        }
    }

    private sealed record TscError(string File, int Line, string Code, string Message);

    private static List<TscError>? RunTsc(string tsc, string outDir)
    {
        try
        {
            var psi = new ProcessStartInfo("node", $"\"{tsc}\" -p \"{System.IO.Path.Combine(outDir, "tsconfig.json")}\" --pretty false")
            {
                WorkingDirectory = outDir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(180_000)) { p.Kill(true); return null; }
            var text = stdout.Result + "\n" + stderr.Result;
            return TscLine.Matches(text).Select(m => new TscError(m.Groups["file"].Value, int.Parse(m.Groups["line"].Value), m.Groups["code"].Value, m.Groups["msg"].Value)).ToList();
        }
        catch (Exception) { return null; }
    }

    private static string? FindTsc(string? given, string outDir)
    {
        if (!string.IsNullOrEmpty(given) && File.Exists(given)) return System.IO.Path.GetFullPath(given);
        var env = Environment.GetEnvironmentVariable("WFM_TSC");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        foreach (var start in new[] { System.IO.Path.GetFullPath(outDir), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                var direct = System.IO.Path.Combine(dir.FullName, "node_modules", "typescript", "bin", "tsc");
                if (File.Exists(direct)) return direct;
                var lib = System.IO.Path.Combine(dir.FullName, "ui-library");
                if (Directory.Exists(lib))
                    foreach (var sub in Directory.EnumerateDirectories(lib))
                    {
                        var c = System.IO.Path.Combine(sub, "node_modules", "typescript", "bin", "tsc");
                        if (File.Exists(c)) return c;
                    }
            }
        return null;
    }

    // ---------- report ----------
    private static string Report(TranspileResult r, int sourceCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Transpile report");
        sb.AppendLine();
        sb.AppendLine($"Sources: {sourceCount} · members: {r.Members.Count} — **{r.Count(MemberStatus.Complete)} complete, {r.Count(MemberStatus.Partial)} partial, {r.Count(MemberStatus.NotTranslated)} not translated**.");
        if (r.GateNote is not null) sb.AppendLine().AppendLine("Gate: " + r.GateNote);
        sb.AppendLine().AppendLine("Everything not translated stays as a commented original with a `// TODO` marker; library calls without a mapping carry `// TODO: wire to real API`. Rule files: `rules/transpile-bcl.json`.");
        if (r.Diagnostics.Count > 0)
        {
            sb.AppendLine().AppendLine("## C# parse errors");
            foreach (var d in r.Diagnostics) sb.AppendLine("- " + d);
        }
        if (r.Operations.Count > 0)
        {
            sb.AppendLine().AppendLine("## Server operations (SERVER-BOUND — runs in dotnet-api)");
            sb.AppendLine("| Route | Server file | Parameters | Result fields |").AppendLine("|---|---|---|---|");
            foreach (var o in r.Operations) sb.AppendLine($"| `POST {o.Route}` | `{o.ServerFile}` | {string.Join(", ", o.Parameters)} | {string.Join(", ", o.ResultFields)} |");
            sb.AppendLine().AppendLine("The server files keep the original C# (SQL, parameters, connection). `ConfigurationManager`-style calls need the shims of the generated dotnet-api; no connection string is ever copied into the TypeScript.");
        }
        sb.AppendLine().AppendLine("## Members");
        foreach (var f in r.Members.GroupBy(m => m.File))
        {
            sb.AppendLine().AppendLine($"### {f.Key}");
            sb.AppendLine("| Type | Member | Status |").AppendLine("|---|---|---|");
            foreach (var m in f) sb.AppendLine($"| {m.Type} | {m.Member} | {m.Status} |");
            foreach (var m in f.Where(x => x.Issues.Count > 0))
                foreach (var i in m.Issues.Distinct()) sb.AppendLine($"- `{m.Type}.{m.Member}`: {i}");
        }
        if (r.RemainingErrors.Count > 0)
        {
            sb.AppendLine().AppendLine("## Remaining TypeScript errors (not attributable to one member)");
            foreach (var e in r.RemainingErrors.Take(60)) sb.AppendLine("- " + e);
        }
        return sb.ToString();
    }
}

/// <summary>Names exported by the runtime file: which a generated file imports (values) and which only as types (interfaces).</summary>
internal sealed class RuntimeInfo
{
    public string Source { get; }
    public HashSet<string> Values { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Types { get; } = new(StringComparer.Ordinal);

    private RuntimeInfo(string source)
    {
        Source = source;
        foreach (Match m in Regex.Matches(source, @"^export\s+(?:async\s+)?(?<kind>class|function|enum|const|interface|type)\s+(?<name>\w+)", RegexOptions.Multiline))
            (m.Groups["kind"].Value is "interface" or "type" ? Types : Values).Add(m.Groups["name"].Value);
    }

    public static RuntimeInfo Load() => new(Resources.ReadText("cs-runtime.ts"));
}

internal sealed class Chunk
{
    public List<string> Lines { get; set; } = new();
    public MemberReport? Member { get; init; }

    /// <summary>What replaces the chunk when the compile gate demotes it (signature + a throw + the commented original).</summary>
    public List<string>? Stub { get; init; }
}

/// <summary>The output of one source file: chunks (a class header, each member, a footer) rendered under an import block.</summary>
internal sealed class FileOutput
{
    public string RelPath { get; }
    public string SourcePath { get; }
    private readonly List<Chunk> _chunks;
    private readonly Dictionary<string, HashSet<string>> _foreign;

    public FileOutput(string relPath, string sourcePath, List<Chunk> chunks, Dictionary<string, HashSet<string>> foreign)
    {
        RelPath = relPath; SourcePath = sourcePath; _chunks = chunks; _foreign = foreign;
    }

    private (List<string> Header, int HeaderLines) Header(RuntimeInfo rt)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in _chunks) foreach (var l in c.Lines) foreach (Match m in Regex.Matches(l, @"[A-Za-z_]\w*")) words.Add(m.Value);
        var depth = RelPath.Count(ch => ch == '/');
        var libPath = (depth == 0 ? "./" : string.Concat(Enumerable.Repeat("../", depth))) + "lib/cs-runtime";
        var lines = new List<string> { $"// Transpiled from {SourcePath} by Migrator.Transpiler. Not final: see TRANSPILE_REPORT.md." };
        var values = words.Where(rt.Values.Contains).OrderBy(w => w, StringComparer.Ordinal).ToList();
        var types = words.Where(rt.Types.Contains).OrderBy(w => w, StringComparer.Ordinal).ToList();
        if (values.Count > 0) lines.Add($"import {{ {string.Join(", ", values)} }} from '{libPath}';");
        if (types.Count > 0) lines.Add($"import type {{ {string.Join(", ", types)} }} from '{libPath}';");
        foreach (var f in _foreign.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var from = System.IO.Path.GetDirectoryName(RelPath)?.Replace('\\', '/') ?? "";
            var target = f.Key[..^3];
            var rel = System.IO.Path.GetRelativePath(from.Length == 0 ? "." : from, target).Replace('\\', '/');
            if (!rel.StartsWith('.')) rel = "./" + rel;
            lines.Add($"import {{ {string.Join(", ", f.Value.OrderBy(x => x, StringComparer.Ordinal))} }} from '{rel}';");
        }
        lines.Add("");
        return (lines, lines.Count);
    }

    public (string Text, int HeaderLines) Render(RuntimeInfo rt)
    {
        var (header, n) = Header(rt);
        var all = new List<string>(header);
        foreach (var c in _chunks) all.AddRange(c.Lines);
        return (string.Join("\n", all) + "\n", n);
    }

    /// <summary>The chunk that holds a 1-based line of the rendered file.</summary>
    public Chunk? ChunkAt(RuntimeInfo rt, int line)
    {
        var n = Header(rt).HeaderLines;
        foreach (var c in _chunks)
        {
            if (line > n && line <= n + c.Lines.Count) return c;
            n += c.Lines.Count;
        }
        return null;
    }
}
