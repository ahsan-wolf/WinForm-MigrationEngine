using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// Contributes one facet of a PageIr (members, css, js, control tree, ...) from raw source.
/// Implement one per concern so new extraction logic can be added without touching existing extractors.
/// </summary>
public interface IIrExtractor
{
    /// <summary>Stable key, e.g. "members", "css", "js", "controlTree".</summary>
    string Facet { get; }

    void Extract(IrExtractionContext context, PageIr target);
}

/// <summary>Raw inputs available to an extractor for a single page/control/master page.</summary>
public class IrExtractionContext
{
    public string FilePath { get; init; } = string.Empty;
    public string MarkupContent { get; init; } = string.Empty;
    public string? CodeBehindContent { get; init; }

    /// <summary>The page's <c>&lt;%@ Register %&gt;</c>-declared custom-control usages, already
    /// parsed by <c>AspxParser.ExtractUserControlReferences</c> (the same structured data the Blazor
    /// pipeline's <c>PageGenerator.ConvertUserControlReference</c> already consumes) — a
    /// project-independent shape so this project doesn't need a reference back to
    /// <c>WebFormsMigrator.Models</c>. <see cref="ControlTreeIrExtractor"/> uses this to synthesize
    /// real <see cref="ControlNodeIr"/> nodes for custom controls, out-of-band from
    /// <c>BuildControlTree</c> (TASK_user-control-ir-nodes.md).</summary>
    public List<UserControlReferenceInfo> UserControlReferences { get; init; } = new();
}

/// <summary>IR.Contracts-side mirror of <c>WebFormsMigrator.Models.UserControlReference</c> — same
/// shape, decoupled type, so this project isn't forced to reference back to the root project that
/// already depends on it.</summary>
public class UserControlReferenceInfo
{
    public string TagPrefix { get; init; } = string.Empty;
    public string TagName { get; init; } = string.Empty;
    public string Id { get; init; } = string.Empty;
    /// <summary>The <c>Src</c> of the Register directive (e.g. <c>~/Controls/OrderPartyList.ascx</c>); the tag name need not match the file name.</summary>
    public string Src { get; init; } = string.Empty;
    public Dictionary<string, string> Attributes { get; init; } = new();
}

/// <summary>
/// Consumes a PageIr and produces output for one target (Blazor, React, a visualizer, ...).
/// Implement one per target so new targets can be added without changing the IR or existing generators.
/// </summary>
public interface IIrGenerator
{
    /// <summary>Stable key, e.g. "blazor", "react".</summary>
    string Target { get; }

    void Generate(PageIr source, string outputDirectory);
}

/// <summary>
/// Registry of extractors/generators, resolved at runtime. Adding a new facet or target means
/// registering a new implementation here, not modifying the pipeline that calls this registry.
/// </summary>
public class IrPipelineRegistry
{
    private readonly List<IIrExtractor> _extractors = new();
    private readonly List<IIrGenerator> _generators = new();

    public IReadOnlyList<IIrExtractor> Extractors => _extractors;
    public IReadOnlyList<IIrGenerator> Generators => _generators;

    public IrPipelineRegistry AddExtractor(IIrExtractor extractor)
    {
        _extractors.Add(extractor);
        return this;
    }

    public IrPipelineRegistry AddGenerator(IIrGenerator generator)
    {
        _generators.Add(generator);
        return this;
    }

    public PageIr BuildIr(IrExtractionContext context, string pageName)
    {
        var ir = new PageIr { Name = pageName };
        foreach (var extractor in _extractors)
        {
            extractor.Extract(context, ir);
        }
        return ir;
    }

    public void GenerateAll(PageIr ir, string outputDirectory, IEnumerable<string>? targets = null)
    {
        var wanted = targets is null ? null : new HashSet<string>(targets, StringComparer.OrdinalIgnoreCase);
        foreach (var generator in _generators)
        {
            if (wanted is null || wanted.Contains(generator.Target))
            {
                generator.Generate(ir, outputDirectory);
            }
        }
    }
}
