using System.Text.RegularExpressions;
using Migrator.Engine.Projections;
using Migrator.Target.Core.Ir;
using WebFormsMigrator.IR.Models;

namespace Migrator.Target.Core.Generation;

/// <summary>
/// Columns for a grid whose designer declares none (a third-party grid rendered as <c>WfDataGrid</c>, or a DataGridView filled in code).
/// Sources, in order: the columns of the DataTable the grid is bound to (<c>dt.Columns.Add("Name")</c>, <c>new DataColumn("Name")</c>), then the public
/// properties of the row type of the bound list (<c>List&lt;Row&gt;</c>, <c>Row[]</c>, the return type of the method that produces it). Designer columns always win,
/// and a grid whose code creates columns itself (<c>grid.Columns.Add</c>) is left to the translator. Changes the unit's IR in memory only; the columns carry
/// <c>Archetype.Inferred</c> so the report lists them. Pure function of the unit: no names from any application.
/// </summary>
public static partial class GridInference
{
    private static bool IsGrid(ControlNodeIr n)
    {
        var type = n.Effective();
        return type.EndsWith(".DataGridView", StringComparison.Ordinal) || type.EndsWith(".DataGrid", StringComparison.Ordinal);
    }

    private static IEnumerable<ControlNodeIr> Walk(ControlNodeIr node)
    {
        foreach (var child in node.Children)
        {
            yield return child;
            foreach (var d in Walk(child)) yield return d;
        }
    }

    /// <returns>The number of grids that received columns.</returns>
    public static int Apply(UnitIr unit, ControlNodeIr root, Func<string, IReadOnlyList<string>?>? rowProperties, Func<string, bool>? skip = null)
    {
        var bodies = unit.Page.Members.Where(m => !string.IsNullOrEmpty(m.Body))
            .Select(m => string.Join("\n", m.Body!.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)))).ToList();
        var code = string.Join("\n", bodies);
        var count = 0;

        foreach (var grid in Walk(root).Where(IsGrid).ToList())
        {
            if (grid.Children.Any(ch => ch.Attributes.GetValueOrDefault("ParentSlot") == "Columns")) continue;
            if (Regex.IsMatch(code, $@"(?<!\w){Regex.Escape(grid.Id)}\s*\.\s*Columns\b")) continue; // created at run time by code the translator handles
            if (skip?.Invoke(grid.Id) == true) continue;

            var sources = DataSources(grid, code);
            if (sources.Count == 0) continue;

            (List<(string Field, string Header)> Columns, string How)? found = null;
            foreach (var expr in sources)
            {
                if (TableColumns(expr, code) is { Count: > 0 } table) { found = (table, "datatable"); break; }
                if (rowProperties is not null && RowProperties(expr, unit, code, rowProperties) is { Count: > 0 } props) { found = (props, "type"); break; }
            }
            if (found is not { } result) continue;

            foreach (var (field, header) in result.Columns)
            {
                var col = new ControlNodeIr { Id = grid.Id + "_col" + Naming.Pascal(field), TagName = "System.Windows.Forms.DataGridViewTextBoxColumn" };
                col.Attributes["ParentSlot"] = "Columns";
                col.Attributes["Name"] = col.Id;
                col.Attributes["HeaderText"] = header;
                col.Attributes["DataPropertyName"] = field;
                col.Attributes["Archetype.Inferred"] = result.How;
                grid.Children.Add(col);
            }
            count++;
        }
        return count;
    }

    /// <summary>Right-hand sides of <c>grid.DataSource = ...;</c> in the unit (also through a binding source's <c>DataSource</c>).</summary>
    private static List<string> DataSources(ControlNodeIr grid, string code)
    {
        var list = new List<string>();
        foreach (Match m in Regex.Matches(code, $@"(?<!\w){Regex.Escape(grid.Id)}\s*\.\s*DataSource\s*=(?!=)\s*(?<expr>[^;]+);"))
            list.Add(m.Groups["expr"].Value.Trim());
        // A designer binding: DataSource = typeof(Row) / a BindingSource that is bound to a row type.
        if (grid.Attributes.GetValueOrDefault("DataSource") is { Length: > 0 } designer)
        {
            var type = Regex.Match(designer, @"typeof\s*\(\s*([\w.]+)\s*\)");
            if (type.Success) list.Add($"new List<{type.Groups[1].Value.Split('.').Last()}>()");
        }
        return list;
    }

    /// <summary>Strips casts, <c>this.</c>, <c>.DefaultView</c> and <c>.Tables[...]</c>, giving the variable that holds the table (or null for a call).</summary>
    private static string? Variable(string expr)
    {
        var m = Regex.Match(expr, @"^\s*(?:\(\s*[\w.<>\[\]]+\s*\)\s*)?(?:this\.)?(?<id>[A-Za-z_]\w*)\s*(?:\.\s*(?:DefaultView|Tables\s*\[[^\]]*\](?:\s*\.\s*DefaultView)?|ToTable\s*\(\s*\)))?\s*$");
        return m.Success ? m.Groups["id"].Value : null;
    }

    private static List<(string Field, string Header)>? TableColumns(string expr, string code)
    {
        if (Variable(expr) is not { } name) return null;
        var key = Regex.Escape(name);
        var found = new List<(string Field, string Header)>();
        void Add(string field, string? header = null)
        {
            if (field.Length > 0 && found.All(f => f.Field != field)) found.Add((field, string.IsNullOrEmpty(header) ? ControlArchetypes.Humanize(field) : header));
        }
        foreach (Match m in Regex.Matches(code, $@"(?<![\w.])(?:this\.)?{key}\s*\.\s*Columns\s*\.\s*Add\s*\(\s*(?:new\s+(?:System\.Data\.)?DataColumn\s*\(\s*)?""([^""]+)"""))
            Add(m.Groups[1].Value);
        foreach (Match block in Regex.Matches(code, $@"(?<![\w.])(?:this\.)?{key}\s*\.\s*Columns\s*\.\s*AddRange\s*\((?<body>[^;]*)\)\s*;"))
            foreach (Match m in Regex.Matches(block.Groups["body"].Value, @"new\s+(?:System\.Data\.)?DataColumn\s*\(\s*""([^""]+)"""))
                Add(m.Groups[1].Value);
        return found;
    }

    private static List<(string Field, string Header)>? RowProperties(string expr, UnitIr unit, string code, Func<string, IReadOnlyList<string>?> rowProperties)
    {
        var types = new List<string>();
        var inline = Regex.Match(expr, @"^\s*new\s+(?:[\w.]+\.)?(?:BindingList|List)\s*<\s*(\w+)\s*>");
        if (inline.Success) types.Add(inline.Groups[1].Value);
        else if (Regex.Match(expr, @"^\s*new\s+(\w+)\s*\[") is { Success: true } arr) types.Add(arr.Groups[1].Value);
        else
        {
            if (Variable(expr) is { } name)
            {
                var memberType = unit.Page.Members.FirstOrDefault(x => x.Name == name)?.Type;
                types.Add(!string.IsNullOrEmpty(memberType) ? memberType : Regex.Match(code, $@"\b([\w<>\[\],.]+)\s+{Regex.Escape(name)}\s*(=|;)").Groups[1].Value);
            }
            else if (Regex.Match(expr, @"(?:^|\.)\s*(\w+)\s*\(") is { Success: true } call)
                types.Add(unit.Page.Members.FirstOrDefault(x => x.Name == call.Groups[1].Value && x.Kind == MemberKind.Method)?.Type ?? "");
        }

        foreach (var type in types)
        {
            var g = RowTypeRegex().Match(type.Trim());
            var row = g.Success ? (g.Groups[1].Success ? g.Groups[1].Value : g.Groups[2].Value) : type.Trim();
            if (row.Length > 0 && rowProperties(row.Split('.').Last()) is { Count: > 0 } props)
                return props.Select(p => (p, ControlArchetypes.Humanize(p))).ToList();
        }
        return null;
    }

    [GeneratedRegex(@"^(?:[\w.]+\.)?(?:BindingList|List|IList|IEnumerable|ICollection|Collection)\s*<\s*(\w+)\s*>$|^(\w+)\[\]$")]
    private static partial Regex RowTypeRegex();
}
