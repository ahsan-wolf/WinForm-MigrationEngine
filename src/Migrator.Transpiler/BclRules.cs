using System.Text.Json;

namespace Migrator.Transpiler;

/// <summary>
/// The library mapping (data file `rules/transpile-bcl.json`): .NET types -> runtime classes, and member templates. Built-in defaults come from the embedded copy;
/// a project file given with `--rules` is merged over them (its entries win).
/// </summary>
internal sealed class BclRules
{
    public Dictionary<string, string> Types { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Members { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Implementable { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> EnumerableRenames { get; } = new(StringComparer.Ordinal);

    public static BclRules Load(string? projectFile)
    {
        var rules = new BclRules();
        rules.Merge(Resources.ReadText("transpile-bcl.json"));
        if (!string.IsNullOrEmpty(projectFile)) rules.Merge(File.ReadAllText(projectFile));
        return rules;
    }

    private void Merge(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        var groups = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (root.TryGetProperty("groups", out var g))
            foreach (var p in g.EnumerateObject()) groups[p.Name] = p.Value.EnumerateArray().Select(x => x.GetString()!).ToArray();
        if (root.TryGetProperty("types", out var t)) foreach (var p in t.EnumerateObject()) Types[p.Name] = p.Value.GetString()!;
        if (root.TryGetProperty("implementable", out var im)) foreach (var x in im.EnumerateArray()) Implementable.Add(x.GetString()!);
        if (root.TryGetProperty("enumerableRenames", out var er)) foreach (var p in er.EnumerateObject()) EnumerableRenames[p.Name] = p.Value.GetString()!;
        if (root.TryGetProperty("members", out var m))
            foreach (var p in m.EnumerateObject())
            {
                var key = p.Name;
                if (key.StartsWith('$') && key.IndexOf('.') is var dot and > 0 && groups.TryGetValue(key[..dot], out var types))
                    foreach (var ty in types) Members[ty + key[dot..]] = p.Value.GetString()!;
                else Members[key] = p.Value.GetString()!;
            }
    }

    /// <summary>The template for `type.member` with this argument count (most specific key first).</summary>
    public string? Member(string type, string member, int argc, bool lastArgIsEnum)
    {
        var baseKey = type + "." + member;
        if (lastArgIsEnum && Members.TryGetValue($"{baseKey}/{argc}:enum", out var e)) return e;
        if (Members.TryGetValue($"{baseKey}/{argc}", out var a)) return a;
        return Members.TryGetValue(baseKey, out var b) ? b : null;
    }
}

internal static class Resources
{
    public static string ReadText(string name)
    {
        var asm = typeof(Resources).Assembly;
        using var s = asm.GetManifestResourceStream(name) ?? throw new InvalidOperationException("embedded resource missing: " + name);
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}
