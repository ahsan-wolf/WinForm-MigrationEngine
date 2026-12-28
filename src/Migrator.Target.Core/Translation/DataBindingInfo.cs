using System.Text.RegularExpressions;
using Migrator.Engine.Projections;
using Migrator.Target.Core.Ir;
using WebFormsMigrator.IR.Models;

namespace Migrator.Target.Core.Translation;

internal sealed record DataBindingTarget(string SourceId, string Member);

internal static partial class DataBindingInfo
{
    public static bool IsBindingSource(ControlNodeIr node) =>
        node.Effective().EndsWith(".BindingSource", StringComparison.Ordinal);

    public static bool TryParse(string key, string value, out string property, out DataBindingTarget target)
    {
        property = "";
        target = new DataBindingTarget("", "");
        if (!key.StartsWith("DataBinding.", StringComparison.Ordinal)) return false;

        var separator = value.IndexOf('.');
        if (separator <= 0 || separator == value.Length - 1) return false;
        var source = value[..separator].Trim();
        if (source.StartsWith("this.", StringComparison.Ordinal)) source = source[5..];
        var member = value[(separator + 1)..].Trim();
        if (!Identifier().IsMatch(source) || !Identifier().IsMatch(member)) return false;

        property = key["DataBinding.".Length..];
        target = new DataBindingTarget(source, member);
        return property.Length > 0;
    }

    [GeneratedRegex(@"^[A-Za-z_]\w*$")]
    private static partial Regex Identifier();
}
