using System.Text;
using System.Text.RegularExpressions;
using Migrator.Engine.Support;
using Migrator.Target.Core.Ir;
using Migrator.Target.Core.Schema;
using Migrator.Target.Core.Translation;
using WebFormsMigrator.IR.Models;

namespace Migrator.Target.Core.Generation;

/// <summary>Where the rows of a grid come from: the SELECT of a server operation, and the columns it gives (from the inferred schema).</summary>
public sealed record GridSource(string Class, string Method, string Table, bool Parameterless, string Sql, IReadOnlyList<GridSourceColumn> Columns);

public sealed record GridSourceColumn(string Field, string Header, string SqlType);

internal sealed record DataSetMapping(SchemaNaming.TableName Table, string ResponseKey, IReadOnlyList<string>? Columns);

/// <summary>
/// The client service layer of an app generated with `--api`: one service per page (`src/services/&lt;Page&gt;Service.ts`) over the generated API, typed DTOs
/// of the inferred tables (`src/dto`), and the columns of grids inferred from the SELECT behind them. Everything derives from the support IR and the inferred
/// schema, never from an application name.
/// </summary>
public sealed class ClientServices
{
    private readonly SupportFileIr _support;
    private readonly IReadOnlyDictionary<string, ServerClass> _api;
    private readonly DbSchema _schema;
    private readonly SchemaNaming _naming;
    private readonly Dictionary<string, UnitService> _units = new(StringComparer.Ordinal);
    private readonly HashSet<string> _usedTables = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex Select = new(@"select\s+(?<cols>.+?)\s+from\s+\[?(?<table>\w+)\]?(?<rest>.{0,120})", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    public ClientServices(SupportFileIr support, IReadOnlyDictionary<string, ServerClass> api, DbSchema schema)
    {
        _support = support;
        _api = api;
        _schema = schema;
        _naming = new SchemaNaming(schema);
    }

    public DbSchema Schema => _schema;

    public static string MemberName(ServerMethod m) => m.Route.Replace('-', '_');

    // ------------------------------------------------------------------------------------------------ per unit

    /// <summary>The service of a unit: the operations of the API classes its code calls. Null when it calls none.</summary>
    public UnitService? For(UnitIr unit, string component)
    {
        var service = Get(unit, component);
        return service.IsEmpty ? null : service;
    }

    /// <summary>The unit's service object, possibly with no operation yet (a grid can add a table later).</summary>
    public UnitService Get(UnitIr unit, string component)
    {
        if (_units.TryGetValue(unit.Name, out var existing)) return existing;
        var text = UnitText(unit);
        var ops = new Dictionary<string, List<ServerMethod>>(StringComparer.Ordinal);
        foreach (var cls in _api.Values)
        {
            if (!Regex.IsMatch(text, $@"\b{Regex.Escape(cls.Name)}\b")) continue;
            var used = cls.Methods.Where(m => !m.HasByRefParameters && Regex.IsMatch(text, $@"\b{Regex.Escape(m.Name)}\s*\(")).ToList();
            if (used.Count > 0) ops[cls.Name] = used;
        }
        var created = new UnitService(this, unit.Name, component.EndsWith("Page", StringComparison.Ordinal) && component.Length > 4 ? component[..^4] + "Service" : component + "Service", ops);
        _units[unit.Name] = created;
        return created;
    }

    private static string UnitText(UnitIr unit) =>
        string.Join("\n", unit.Page.Members.SelectMany(m => new[] { m.Body, m.Type }.Concat(m.Parameters.Select(p => p.Type))).Where(t => !string.IsNullOrEmpty(t)));

    public IEnumerable<UnitService> Used => _units.Values.Where(u => u.Used).OrderBy(u => u.ClassName, StringComparer.Ordinal);

    // ------------------------------------------------------------------------------------------------ grids

    /// <summary>The SELECT behind a grid: `grid.DataSource = X`, X traced (through fields and locals) to a call of a server operation whose SQL selects from a known table.</summary>
    public GridSource? InferGrid(UnitIr unit, string gridId)
    {
        var bodies = unit.Page.Members.Select(m => m.Body).Where(b => !string.IsNullOrEmpty(b)).Cast<string>().ToList();
        foreach (var body in bodies)
            foreach (Match m in Regex.Matches(body, $@"(?<!\w){Regex.Escape(gridId)}\.DataSource\s*=\s*(?<expr>[^;]+);"))
                if (Resolve(m.Groups["expr"].Value, bodies, 0, new HashSet<string>(StringComparer.Ordinal)) is { } source) return source;
        return null;
    }

    private GridSource? Resolve(string expr, List<string> bodies, int depth, HashSet<string> seen)
    {
        if (expr.Trim() == "null") return null;
        foreach (Match call in Regex.Matches(expr, @"\.(?<name>\w+)\s*\("))
            if (SourceOf(call.Groups["name"].Value) is { } source) return source;
        if (depth >= 3) return null;
        var id = Regex.Match(expr, @"^\s*(?:\(\s*\w+\s*\)\s*)?(?:this\.)?(?<id>[A-Za-z_]\w*)");
        if (!id.Success || !seen.Add(id.Groups["id"].Value)) return null;
        var name = id.Groups["id"].Value;
        foreach (var body in bodies)
            foreach (Match a in Regex.Matches(body, $@"(?<![\w.])(?:this\.)?{Regex.Escape(name)}\s*=(?!=)\s*(?<rhs>[^;]+);"))
                if (Resolve(a.Groups["rhs"].Value, bodies, depth + 1, seen) is { } source) return source;
        return null;
    }

    /// <summary>The server operation of that name (first class that has it) when its SQL selects from a table of the schema.</summary>
    private GridSource? SourceOf(string method)
    {
        foreach (var cls in _api.Values)
        {
            if (cls.Methods.All(m => m.Name != method)) continue;
            var member = _support.Classes.FirstOrDefault(c => c.Name == cls.Name)?.Members.FirstOrDefault(m => m.Kind == MemberKind.Method && m.Name == method && m.Body != null);
            if (member?.Body is not { } body) continue;
            var sql = Select.Match(body);
            if (!sql.Success) continue;
            var table = _schema.Tables.FirstOrDefault(t => t.Name.Equals(sql.Groups["table"].Value, StringComparison.OrdinalIgnoreCase));
            if (table is null) continue;

            var columns = SelectColumns(sql, table);
            if (columns is null) continue;
            var parameterless = member.Parameters.Count == 0 && !Regex.IsMatch(sql.Groups["rest"].Value, @"\bwhere\b", RegexOptions.IgnoreCase);
            var text = Regex.Replace(sql.Value, @"\s+", " ").Trim();
            return new GridSource(cls.Name, method, table.Name, parameterless, text.Length > 90 ? text[..90] + "…" : text, columns);
        }
        return null;
    }

    private static IReadOnlyList<GridSourceColumn>? SelectColumns(Match sql, DbTable table)
    {
        var columns = new List<GridSourceColumn>();
        var list = sql.Groups["cols"].Value.Trim();
        if (list == "*" || list.EndsWith(".*", StringComparison.Ordinal))
            columns.AddRange(table.Columns.Where(c => !c.IsSurrogate).Select(c => new GridSourceColumn(c.Name, Header(c.Name), c.SqlType)));
        else
            foreach (var item in list.Split(','))
            {
                var part = Regex.Match(item.Trim(), @"^(?:\w+\.)?\[?(?<col>\w+)\]?(?:\s+(?:as\s+)?\[?(?<alias>\w+)\]?)?$", RegexOptions.IgnoreCase);
                if (!part.Success) return null;
                var col = table.Find(part.Groups["col"].Value);
                var field = part.Groups["alias"].Success ? part.Groups["alias"].Value : col?.Name ?? part.Groups["col"].Value;
                columns.Add(new GridSourceColumn(field, Header(field), col?.SqlType ?? "nvarchar(255)"));
            }
        return columns.Count > 0 ? columns : null;
    }

    private static string Header(string column)
    {
        var words = Regex.Replace(column, @"(?<=[a-z0-9])(?=[A-Z])|_+", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", words.Select(w => w == w.ToUpperInvariant() && w.Length <= 3 ? w : char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));
    }

    // ------------------------------------------------------------------------------------------------ files

    private void UseTable(string table) => _usedTables.Add(table);

    /// <summary>`src/dto/&lt;Name&gt;Dto.ts` per table a used service touches, and `src/dto/index.ts`.</summary>
    public List<(string Path, string Content)> DtoFiles()
    {
        var files = new List<(string, string)>();
        var tables = _naming.Tables.Where(t => _usedTables.Contains(t.Table.Name)).OrderBy(t => t.Dto, StringComparer.Ordinal).ToList();
        foreach (var t in tables)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"// DTO of table {t.Table.Name} as the generated API serializes it (camelCase). Columns and types are inferred from the application's SQL - check against the real schema.");
            sb.AppendLine($"export interface {t.Dto} {{");
            foreach (var c in t.Table.Columns)
                sb.AppendLine($"  {t.Props[c.Name]}{(c.IsKey ? "" : "?")}: {SchemaNaming.TsType(c.SqlType)}{(c.IsKey ? "" : " | null")};{(c.IsKey ? "   // key" : "   // inferred")}");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine($"/** Database column name -> DTO property, so grids keep the column names of the original DataTable. */");
            sb.AppendLine($"export const {t.Dto}Columns: Record<string, keyof {t.Dto} & string> = {{ {string.Join(", ", t.Table.Columns.Select(c => $"{Quote(c.Name)}: '{t.Props[c.Name]}'"))} }};");
            sb.AppendLine();
            sb.AppendLine($"export type {RowType(t)} = Partial<{t.Dto}> & Record<string, unknown>;");
            sb.AppendLine($"export function {RowMapper(t)}(row: Record<string, unknown>): {RowType(t)} {{");
            sb.AppendLine("  const mapped: Record<string, unknown> = { ...row };");
            var index = 0;
            foreach (var c in t.Table.Columns)
            {
                var property = t.Props[c.Name];
                sb.AppendLine($"  const value{index} = Object.prototype.hasOwnProperty.call(row, {Quote(c.Name)}) ? row[{Quote(c.Name)}] : row[{Quote(property)}];");
                sb.AppendLine($"  mapped[{Quote(c.Name)}] = value{index};");
                sb.AppendLine($"  mapped[{Quote(property)}] = value{index};");
                index++;
            }
            sb.AppendLine("  return mapped as " + RowType(t) + ";");
            sb.AppendLine("}");
            files.Add(($"src/dto/{t.Dto}.ts", sb.ToString()));
        }
        files.Add(("src/dto/index.ts", string.Join("\n", tables.Select(t => $"export * from './{t.Dto}';")) + (tables.Count > 0 ? "\n" : "export {};\n")));
        return files;
    }

    public List<(string Path, string Content)> ServiceFiles()
    {
        var files = Used.Select(u => ($"src/services/{u.ClassName}.ts", u.Source())).ToList();
        files.Add(("src/services/index.ts", string.Join("\n", Used.Select(u => $"export {{ {u.ClassName} }} from './{u.ClassName}';")) + "\n"));
        return files;
    }

    internal SchemaNaming Naming => _naming;
    internal ServerClass? Class(string name) => _api.GetValueOrDefault(name);
    internal bool IsProjectType(string name) => _support.Classes.Any(c => !c.External && c.Name == name && c.Kind != "enum");
    internal IEnumerable<DbTable> TablesOf(string cls, string method) => _schema.Tables.Where(t => t.UsedBy.Contains($"{cls}.{method}"));
    internal SchemaNaming.TableName? DataTableResult(ServerClass cls, ServerMethod method)
    {
        if (SimpleType(method.ReturnType) != "DataTable") return null;
        var tables = TablesOf(cls.Name, method.Name)
            .Select(t => _naming.Find(t.Name))
            .Where(t => t is not null)
            .Cast<SchemaNaming.TableName>()
            .DistinctBy(t => t.Table.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return tables.Count == 1 ? tables[0] : null;
    }

    internal DataSetMapping? DataSetResult(ServerClass cls, ServerMethod method)
    {
        if (SimpleType(method.ReturnType) != "DataSet") return null;
        var tables = TablesOf(cls.Name, method.Name)
            .Select(t => _naming.Find(t.Name))
            .Where(t => t is not null)
            .Cast<SchemaNaming.TableName>()
            .DistinctBy(t => t.Table.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (tables.Count != 1) return null;

        var body = _support.Classes.FirstOrDefault(c => c.Name == cls.Name)?.Members
            .FirstOrDefault(m => m.Kind == MemberKind.Method && m.Name == method.Name && m.Body != null)?.Body;
        if (body is null) return null;

        var sql = Select.Match(body);
        var columns = sql.Success && sql.Groups["table"].Value.Equals(tables[0].Table.Name, StringComparison.OrdinalIgnoreCase)
            ? SelectColumns(sql, tables[0].Table)?.Select(c => c.Field).ToList()
            : null;
        var fills = Regex.Matches(body, @"\bFill\s*\((?<args>[^()]*)\)");
        if (fills.Count != 1) return null;
        var args = fills[0].Groups["args"].Value;
        var namedTable = Regex.Match(args, @",\s*""(?<name>[^""]+)""\s*$");
        if (namedTable.Success) return new DataSetMapping(tables[0], namedTable.Groups["name"].Value, columns);

        return args.Contains(',') || string.IsNullOrWhiteSpace(args)
            ? null
            : new DataSetMapping(tables[0], "Table", columns);
    }

    internal static string SimpleType(string type)
    {
        var simple = type.Trim().TrimEnd('?');
        var task = Regex.Match(simple, @"^(?:\w+\.)*Task<(.+)>$");
        if (task.Success) simple = task.Groups[1].Value.Trim();
        return simple[(simple.LastIndexOf('.') + 1)..];
    }

    internal static string RowType(SchemaNaming.TableName table) => table.Dto[..^3] + "Row";
    internal static string RowMapper(SchemaNaming.TableName table) => "map" + table.Dto[..^3] + "Row";

    private static string Quote(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    // ------------------------------------------------------------------------------------------------ one unit's service

    public sealed class UnitService
    {
        private readonly ClientServices _owner;
        private readonly Dictionary<string, List<ServerMethod>> _ops;
        private readonly HashSet<string> _tables = new(StringComparer.OrdinalIgnoreCase);

        internal UnitService(ClientServices owner, string unit, string className, Dictionary<string, List<ServerMethod>> ops)
        {
            _owner = owner;
            Unit = unit;
            ClassName = className;
            _ops = ops;
            foreach (var (cls, methods) in ops)
                foreach (var m in methods)
                    foreach (var t in owner.TablesOf(cls, m.Name)) _tables.Add(t.Name);
        }

        public string Unit { get; }
        public string ClassName { get; }
        public bool Used { get; private set; }
        internal bool IsEmpty => _ops.Count == 0 && _tables.Count == 0;

        /// <summary>Marks the service as imported by its page (only used services are written).</summary>
        public void MarkUsed()
        {
            Used = true;
            foreach (var t in _tables) _owner.UseTable(t);
        }

        /// <summary>Adds a table the page loads directly (an inferred grid).</summary>
        public void AddTable(string table) { _tables.Add(table); if (Used) _owner.UseTable(table); }

        /// <summary>The operation `cls.method(args)` as the service names it; NeedsSelf when the object itself is the first argument (a class with instance data).</summary>
        public (string Member, bool NeedsSelf)? Resolve(string cls, string method, int argc)
        {
            if (!_ops.TryGetValue(cls, out var methods)) return null;
            var server = _owner.Class(cls);
            if (server is null) return null;
            var candidates = methods.Where(m => m.Name == method && m.Parameters.Count == argc).ToList();
            // A class with instance data passes the object: its data travels with the call and the changed data comes back into it.
            return candidates.Count == 1 ? ($"{cls}.{MemberName(candidates[0])}", server.State.Count > 0 && !server.IsStatic && !candidates[0].IsStatic) : null;
        }

        public string? TableAccess(string table) => _owner.Naming.Find(table) is { } n && _tables.Contains(n.Table.Name) ? $"data.{Member(n)}" : null;

        private static string Member(SchemaNaming.TableName n) => SchemaNaming.Camel(n.Dto[..^3]);

        public string Source()
        {
            var sb = new StringBuilder();
            var projectTypes = new SortedSet<string>(StringComparer.Ordinal);
            var body = new StringBuilder();
            var tables = _tables.Select(t => _owner.Naming.Find(t)).Where(n => n is not null).Cast<SchemaNaming.TableName>().OrderBy(n => n.Dto, StringComparer.Ordinal).ToList();
            var sbHeader = sb;
            sb = body;
            sb.AppendLine($"export class {ClassName} {{");
            foreach (var (cls, methods) in _ops.OrderBy(o => o.Key, StringComparer.Ordinal))
            {
                var server = _owner.Class(cls)!;
                sb.AppendLine($"  /** Operations of {cls}{(server.State.Count > 0 ? " (instance data travels with the call: use the support class)" : "")}. */");
                sb.AppendLine($"  readonly {cls} = {{");
                foreach (var m in methods)
                {
                    var stateful = server.State.Count > 0 && !server.IsStatic && !m.IsStatic;
                    var args = m.Parameters.Select(p => $"{PageTranslator.ParameterName(p.Name)}: {Ts(p.Type, projectTypes)}").ToList();
                    if (stateful) args.Insert(0, $"self: {cls}");
                    if (stateful) projectTypes.Add(cls);
                    var names = string.Join(", ", m.Parameters.Select(p => PageTranslator.ParameterName(p.Name)));
                    var mappedTable = _owner.DataTableResult(server, m);
                    var mappedDataSet = _owner.DataSetResult(server, m);
                    var rawReturn = ReturnTs(m.ReturnType, projectTypes);
                    var ret = mappedTable is not null
                        ? ClientServices.RowType(mappedTable) + "[] | null"
                        : mappedDataSet is not null
                            ? DataSetType(mappedDataSet)
                            : rawReturn;
                    var call = m.IsStatic || server.IsStatic
                        ? $"api.callStatic<{rawReturn}>('{cls}', '{m.Route}', [{names}])"
                        : $"api.call<{rawReturn}>('{cls}', '{m.Route}', {(stateful ? "self" : "{}")}, [{names}], [{string.Join(", ", server.State.Select(s => "'" + s.Name + "'"))}])";
                    sb.AppendLine($"    /** POST /api/{cls}/{m.Route} */");
                    if (ClientServices.SimpleType(m.ReturnType) == "DataSet" && mappedDataSet is null)
                        sb.AppendLine("    // TODO: DataSet table names must be checked against the inferred DTOs before mapping.");
                    if (ClientServices.SimpleType(m.ReturnType) == "DataTable" && mappedTable is null)
                        sb.AppendLine("    // TODO: DataTable return has no single inferred SQL table for a safe DTO mapping.");
                    if (mappedTable is not null)
                    {
                        sb.AppendLine($"    {MemberName(m)}: async ({string.Join(", ", args)}): Promise<{ret}> => {{");
                        sb.AppendLine($"      const result = await {call};");
                        sb.AppendLine($"      return result === null ? null : result.map({ClientServices.RowMapper(mappedTable)});");
                        sb.AppendLine("    },");
                    }
                    else if (mappedDataSet is not null)
                    {
                        sb.AppendLine($"    {MemberName(m)}: async ({string.Join(", ", args)}): Promise<{ret}> => {{");
                        sb.AppendLine($"      const result = await {call};");
                        sb.AppendLine("      return result === null ? null : {");
                        sb.AppendLine("        ...result,");
                        sb.AppendLine($"        [{Quote(mappedDataSet.ResponseKey)}]: (result[{Quote(mappedDataSet.ResponseKey)}] ?? []).map({ClientServices.RowMapper(mappedDataSet.Table)}),");
                        sb.AppendLine("      };");
                        sb.AppendLine("    },");
                    }
                    else
                    {
                        sb.AppendLine($"    {MemberName(m)}: ({string.Join(", ", args)}): Promise<{ret}> => {call},");
                    }
                }
                sb.AppendLine("  };");
            }
            if (tables.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("  /** Tables behind those operations: list / get / find / create / update / remove / nextId / rows. */");
                sb.AppendLine("  readonly data = {");
                foreach (var n in tables)
                    sb.AppendLine($"    {Member(n)}: resource<{n.Dto}>('{n.Table.Name}', {n.Dto}Columns),");
                sb.AppendLine("  };");
            }
            sb.AppendLine("}");

            sbHeader.AppendLine($"// Client service of {Unit}: the server operations its code calls (POST /api/<Class>/<Method>) and the tables behind them (/api/data/<table>), through fetch. Generated; typed from the extracted C# and the inferred schema.");
            sbHeader.AppendLine("import { api } from '../lib/api';");
            if (projectTypes.Count > 0) sbHeader.AppendLine($"import type {{ {string.Join(", ", projectTypes)} }} from '../support';");
            if (tables.Count > 0)
            {
                sbHeader.AppendLine("import { resource } from '../lib/http';");
                var mappedResults = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (className, methods) in _ops)
                    if (_owner.Class(className) is { } apiClass)
                        foreach (var method in methods)
                        {
                            if (_owner.DataTableResult(apiClass, method) is { } resultTable)
                                mappedResults.Add(resultTable.Table.Name);
                            if (_owner.DataSetResult(apiClass, method) is { } dataSetTable)
                                mappedResults.Add(dataSetTable.Table.Table.Name);
                        }
                var imports = tables.SelectMany(n => mappedResults.Contains(n.Table.Name)
                    ? new[] { "type " + n.Dto, n.Dto + "Columns", "type " + ClientServices.RowType(n), ClientServices.RowMapper(n) }
                    : new[] { "type " + n.Dto, n.Dto + "Columns" });
                sbHeader.AppendLine($"import {{ {string.Join(", ", imports)} }} from '../dto';");
            }
            sbHeader.AppendLine();
            return sbHeader.Append(body).ToString();
        }

        private string Ts(string csType, ISet<string> projectTypes)
        {
            var t = csType.Trim().TrimEnd('?');
            if (t.EndsWith("[]", StringComparison.Ordinal)) return Ts(t[..^2], projectTypes) + "[]";
            var generic = Regex.Match(t, @"^(?:\w+\.)*(?:List|IList|IEnumerable|ICollection|HashSet)<(.+)>$");
            if (generic.Success) return Ts(generic.Groups[1].Value, projectTypes) + "[]";
            var simple = t[(t.LastIndexOf('.') + 1)..];
            if (_owner.IsProjectType(simple)) { projectTypes.Add(simple); return simple; }
            return simple switch
            {
                "int" or "long" or "short" or "byte" or "double" or "float" or "decimal" or "uint" or "ulong" or "ushort" or "sbyte" or "Int32" or "Int64" or "Int16" or "Single" or "Double" or "Decimal" => "number",
                "string" or "String" or "char" or "Char" or "DateTime" or "Guid" or "TimeSpan" or "DateTimeOffset" => "string",
                "bool" or "Boolean" => "boolean",
                "DataTable" or "DataView" => "Record<string, unknown>[] | null",
                "DataSet" => "Record<string, Record<string, unknown>[]> | null",
                "DataRow" => "Record<string, unknown>",
                _ => "unknown"
            };
        }

        private string ReturnTs(string csType, ISet<string> projectTypes)
        {
            var t = csType.Trim();
            var task = Regex.Match(t, @"^(?:\w+\.)*Task<(.+)>$");
            if (task.Success) t = task.Groups[1].Value;
            return t is "void" or "Task" ? "void" : Ts(t, projectTypes);
        }

        private static string DataSetType(DataSetMapping mapping) =>
            $"Record<string, Record<string, unknown>[]> & {{ {ClientServices.Quote(mapping.ResponseKey)}: {ClientServices.RowType(mapping.Table)}[] }} | null";

        internal DataSetMapping? DataSetResult(string cls, string method, int argumentCount)
        {
            if (!_ops.TryGetValue(cls, out var methods)) return null;
            var candidates = methods.Where(m => m.Name == method && m.Parameters.Count == argumentCount).ToList();
            return candidates.Count == 1 && _owner.Class(cls) is { } server ? _owner.DataSetResult(server, candidates[0]) : null;
        }

        internal SchemaNaming.TableName? DataTableResult(string cls, string method, int argumentCount)
        {
            if (!_ops.TryGetValue(cls, out var methods)) return null;
            var candidates = methods.Where(m => m.Name == method && m.Parameters.Count == argumentCount).ToList();
            return candidates.Count == 1 && _owner.Class(cls) is { } server ? _owner.DataTableResult(server, candidates[0]) : null;
        }
    }
}
