using System.Text;

namespace Migrator.Target.Core.Schema;

/// <summary>
/// Names of the inferred tables and columns as the generated API exposes them: the same rule the API target uses for its entities (PascalCase,
/// numbered when two collide), then camelCase as System.Text.Json serializes them. DTOs of the web apps use these names.
/// </summary>
public sealed class SchemaNaming
{
    public sealed record TableName(DbTable Table, string Entity, string Dto, IReadOnlyDictionary<string, string> Props);

    private readonly Dictionary<string, TableName> _tables = new(StringComparer.OrdinalIgnoreCase);

    public SchemaNaming(DbSchema schema)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in schema.Tables)
        {
            var baseName = Pascal(t.Name);
            var name = baseName;
            for (var i = 2; !used.Add(name); i++) name = baseName + i;
            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var propUsed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in t.Columns)
            {
                var p = Pascal(c.Name);
                var candidate = p;
                for (var i = 2; !propUsed.Add(candidate); i++) candidate = p + i;
                props[c.Name] = Camel(candidate);
            }
            _tables[t.Name] = new TableName(t, name + "Entity", name + "Dto", props);
        }
    }

    public IEnumerable<TableName> Tables => _tables.Values;

    public TableName? Find(string table) => _tables.GetValueOrDefault(table);

    public static string Pascal(string name)
    {
        var sb = new StringBuilder();
        foreach (var part in name.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            var sameCase = part == part.ToUpperInvariant() || part == part.ToLowerInvariant();
            var p = sameCase ? part.ToLowerInvariant() : part;
            sb.Append(char.ToUpperInvariant(p[0])).Append(p[1..]);
        }
        var result = sb.Length == 0 ? "Item" : sb.ToString();
        return char.IsDigit(result[0]) ? "N" + result : result;
    }

    public static string Camel(string pascal) => pascal.Length == 0 ? pascal : char.ToLowerInvariant(pascal[0]) + pascal[1..];

    /// <summary>The TypeScript type of a SQL column type (what the API serializes: numbers, strings, ISO dates, booleans).</summary>
    public static string TsType(string sqlType)
    {
        var t = sqlType.ToLowerInvariant();
        // Same mapping as the API entities (bigint, smallint, int, decimal, datetime, bit; everything else is a string).
        return t.StartsWith("bigint") || t.StartsWith("smallint") || t.StartsWith("int") || t.StartsWith("decimal") ? "number"
            : t.StartsWith("bit") ? "boolean" : "string";
    }
}
