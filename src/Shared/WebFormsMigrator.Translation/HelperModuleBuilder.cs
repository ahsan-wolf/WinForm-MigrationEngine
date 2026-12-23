using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using WebFormsMigrator.IR.Models;
using WebFormsMigrator.Translation.Strategies;

namespace WebFormsMigrator.Translation;

/// <summary>
/// Turns calls the page could not resolve (<c>boundaryCall('ValidationHelper.Clean', x)</c>) into real code when the callee is a static method
/// the project defines: the method is found in the project scan (<see cref="EnumCatalog"/>), translated by the same rule-based emitter, and
/// written to <c>src/helpers/&lt;Type&gt;.ts</c>; the call site then calls it. A helper the emitter cannot translate completely is left as it
/// was (the marked boundary call) - never half a function.
/// </summary>
public static class HelperModuleBuilder
{
    private static readonly Regex CallSite = new(@"boundaryCall\('(?<type>[A-Za-z_]\w*)\.(?<method>[A-Za-z_]\w*)'(?<rest>\s*,|\s*\))", RegexOptions.Compiled);

    private sealed record Built(string Type, string Function, string Code, bool UsesBoundary);

    /// <summary>Rewrites the generated sources under <paramref name="projectDir"/>/src and writes the helper modules. Returns the helpers written.</summary>
    public static IReadOnlyList<string> Apply(string projectDir)
    {
        var src = Path.Combine(projectDir, "src");
        var files = new[] { "components", "services" }
            .Select(d => Path.Combine(src, d)).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.ts*", SearchOption.TopDirectoryOnly))
            .Where(f => !f.EndsWith("boundary.ts", StringComparison.Ordinal)).ToList();

        // Call sites: Type.Method with the argument count at the call (counted from the text that follows).
        var texts = files.ToDictionary(f => f, File.ReadAllText);
        var built = new Dictionary<string, Built?>(StringComparer.Ordinal);   // "Type.Method/arity" -> function
        foreach (var text in texts.Values)
            foreach (Match m in CallSite.Matches(text))
                Resolve(m.Groups["type"].Value, m.Groups["method"].Value, ArgCount(text, m), built, 0);

        var byType = built.Values.Where(b => b is not null).Select(b => b!).GroupBy(b => b.Type).ToList();
        if (byType.Count == 0) return Array.Empty<string>();

        Directory.CreateDirectory(Path.Combine(src, "helpers"));
        foreach (var g in byType)
        {
            var sb = new StringBuilder();
            sb.Append("// Translated from the static class '" + g.Key + "' found in the migrated project (rule-based; original C# is kept as a comment on each function).\n");
            sb.Append("// LLM-translated — verify\n");
            if (g.Any(b => b.UsesBoundary)) sb.Append("import { boundaryCall, boundaryNew } from '../services/boundary';\n");
            sb.Append('\n');
            foreach (var b in g.OrderBy(b => b.Function, StringComparer.Ordinal)) sb.Append(b.Code).Append('\n');
            File.WriteAllText(Path.Combine(src, "helpers", g.Key + ".ts"), sb.ToString());
        }

        foreach (var (file, original) in texts)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            var rewritten = CallSite.Replace(original, m =>
            {
                var type = m.Groups["type"].Value;
                var method = m.Groups["method"].Value;
                var fn = built.GetValueOrDefault(Key(type, method, ArgCount(original, m)));
                if (fn is null) return m.Value;
                used.Add(type);
                return $"h_{type}.{fn.Function}(" + (m.Groups["rest"].Value.TrimStart().StartsWith(",") ? "" : ")");
            });
            if (used.Count == 0) continue;
            var depth = file.Contains(Path.DirectorySeparatorChar + "components" + Path.DirectorySeparatorChar) ? "../helpers/" : "../helpers/";
            var imports = string.Concat(used.OrderBy(u => u, StringComparer.Ordinal).Select(u => $"import * as h_{u} from '{depth}{u}';\n"));
            File.WriteAllText(file, InsertImports(rewritten, imports));
        }
        return byType.Select(g => g.Key).ToList();
    }

    private static string Key(string type, string method, int arity) => $"{type}.{method}/{arity}";

    /// <summary>The number of arguments of the call whose name is matched by <paramref name="m"/>, counted at top nesting level.</summary>
    private static int ArgCount(string text, Match m)
    {
        var i = m.Index + m.Length;
        if (m.Groups["rest"].Value.Trim() == ")") return 0;
        var depth = 0; var count = 1; var inStr = '\0';
        for (; i < text.Length; i++)
        {
            var c = text[i];
            if (inStr != '\0') { if (c == '\\') i++; else if (c == inStr) inStr = '\0'; continue; }
            if (c is '\'' or '"' or '`') { inStr = c; continue; }
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') { if (depth == 0) break; depth--; }
            else if (c == ',' && depth == 0) count++;
        }
        return count;
    }

    private static string InsertImports(string source, string imports)
    {
        var idx = 0;
        foreach (Match m in Regex.Matches(source, @"^import .*;[ \t]*\r?\n", RegexOptions.Multiline)) idx = m.Index + m.Length;
        return source.Insert(idx, imports);
    }

    private static void Resolve(string type, string method, int arity, Dictionary<string, Built?> built, int depth)
    {
        var key = Key(type, method, arity);
        if (built.ContainsKey(key)) return;
        built[key] = null;   // guards recursion; replaced below when translated
        if (depth > 6) return;
        var m = EnumCatalog.FindStatic(type, method, arity);
        // Overloaded names would need distinct function names at every call site: left as boundary calls.
        if (m is null || EnumCatalog.StaticsOf(type, method).Count != 1) return;

        // Bare calls inside the body go to sibling static methods of the same class: those must translate too, or this one stays a boundary.
        var siblings = Regex.Matches(m.Body, @"(?<![\w.])([A-Za-z_]\w*)\s*\(").Select(x => x.Groups[1].Value).Distinct()
            .Where(n => EnumCatalog.StaticsOf(type, n).Count > 0).ToList();
        var callable = new HashSet<string>(siblings.Select(n => char.ToLowerInvariant(n[0]) + n[1..]), StringComparer.Ordinal);
        var options = new EmitOptions
        {
            Parameters = m.Parameters,
            Controls = new Dictionary<string, ControlBinding>(StringComparer.Ordinal),
            CallableMethods = callable
        };
        if (!CSharpToTsEmitter.TryEmitBody(m.Body, options, out var ts)) return;

        foreach (var sibling in siblings.Where(n => n != method))
        {
            var sm = EnumCatalog.StaticsOf(type, sibling);
            foreach (var overload in sm) Resolve(type, sibling, overload.Parameters.Count, built, depth + 1);
            if (sm.Count == 0 || sm.Any(o => built.GetValueOrDefault(Key(type, sibling, o.Parameters.Count)) is null)) return;
        }

        var fn = char.ToLowerInvariant(m.Name[0]) + m.Name[1..];
        var usesBoundary = ts.Contains("boundaryCall(") || ts.Contains("boundaryNew(");
        var ret = CSharpTypeMapper.BuildReturnAnnotation(m.ReturnType == "void" ? null : m.ReturnType, m.IsAsync);
        var original = string.Join("\n", m.Body.Replace("\r\n", "\n").Split('\n').Select(l => "// " + l));
        var code = new StringBuilder()
            .Append("// Original C# (").Append(m.Type).Append('.').Append(m.Name).Append("):\n").Append(original).Append('\n')
            .Append("export ").Append(m.IsAsync ? "async " : "").Append("function ").Append(fn).Append(CSharpTypeMapper.BuildParameterList(m.Parameters)).Append(ret).Append(" {\n")
            .Append(string.Join("\n", ts.Split('\n').Select(l => "  " + l))).Append("\n}\n").ToString();
        built[key] = new Built(type, fn, code, usesBoundary);
    }
}
