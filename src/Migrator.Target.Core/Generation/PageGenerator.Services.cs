using System.Text.RegularExpressions;
using Migrator.Target.Core.Ir;
using WebFormsMigrator.IR.Models;

namespace Migrator.Target.Core.Generation;

// `--api`: grid columns from the SELECT behind the grid (inferred schema). Designer columns always win.
public sealed partial class PageGenerator
{
    private (List<string> Defs, List<GridField> Fields)? InferGridColumns(ControlNodeIr node, Ctx c, string columnsConst)
    {
        if (_translation?.Services is not { } services) return null;
        if (services.InferGrid(c.Unit, node.Id) is not { } source) return null;
        c.InferredGrids[node.Id] = source;
        var defs = source.Columns.Select(col => $"  {{ field: {Str(col.Field)}, header: {Str(col.Header)} }},").ToList();
        var fields = source.Columns.Select(col => new GridField(col.Field, col.Header, false, null)).ToList();
        c.Issue("grid-inferred", $"{node.Id}: {source.Columns.Count} column(s) from {source.Class}.{source.Method} ({source.Sql}), table {source.Table}{(source.Parameterless ? "; rows load from the table on open" : "; rows come from the page code")}");
        if (source.Parameterless)
        {
            services.Get(c.Unit, c.Component).AddTable(source.Table);
            c.GridLoads.Add((node.Id, source.Table, columnsConst));
        }
        return (defs, fields);
    }
}
