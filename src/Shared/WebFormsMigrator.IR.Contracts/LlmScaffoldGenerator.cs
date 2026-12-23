using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using WebFormsMigrator.IR.Models;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// An IIrGenerator that sends a PageIr to a configured local LLM (via LlmRegistry) and writes
/// back whatever files the model returns. Produces a best-effort "minimum working app" scaffold
/// with LLM-translated logic meant for human review, not a guaranteed-correct migration — see
/// docs/ir-platform for the full scope/limits of this generator.
/// </summary>
public class LlmScaffoldGenerator : IIrGenerator
{
    /// <summary>
    /// Default prompt key for the Controls-IR-only path (see docs/ir-platform/UI_ONLY_IR.md):
    /// only Name/Text/ControlType go to the model, and it designs layout/styling itself instead
    /// of inheriting attributes/semantics from the IR. Any prompt key with this prefix (e.g. the
    /// dedicated "ui-only-preview" single-HTML-preview prompt) gets the same treatment — see
    /// <see cref="IsControlsOnlyPromptKey"/> — so new controls-only prompts need no code change,
    /// just a new "ui-only-{name}.txt" file under llm-config/ui-prompts.
    /// </summary>
    public const string UiOnlyPromptKey = "ui-only-template";

    private static readonly Regex FileStartRegex = new(
        @"===FILE:\s*(?<path>[^\r\n=]+?)\s*===\r?\n",
        RegexOptions.Compiled);

    private readonly LlmRegistry _registry;
    private readonly string _modelName;
    private readonly string _promptKey;
    private readonly string _templatesRootDir;

    public LlmScaffoldGenerator(LlmRegistry registry, string target, string promptKey, string modelName, string? templatesRootDir = null)
    {
        _registry = registry;
        Target = target;
        _promptKey = promptKey;
        _modelName = modelName;
        _templatesRootDir = templatesRootDir ?? Path.Combine(Directory.GetCurrentDirectory(), "templates");
    }

    public string Target { get; }

    public void Generate(PageIr source, string outputDirectory)
    {
        var componentName = DeriveComponentName(source.Name);
        var isUiOnly = IsControlsOnlyPromptKey(_promptKey);
        var values = new Dictionary<string, string>
        {
            ["pageIrJson"] = isUiOnly ? BuildControlsOnlyPromptJson(source) : BuildCompactPromptJson(source),
            ["componentName"] = componentName
        };
        var framework = isUiOnly ? DeriveTargetFramework(Target) : null;
        if (framework is not null)
        {
            values["targetFramework"] = framework;
        }

        Console.WriteLine($"   🧠 Scaffold generation: target={Target}, promptKey={_promptKey}, model={_modelName}, component={componentName}, irJson={values["pageIrJson"].Length} chars");

        var response = _registry.RunAsync(_modelName, _promptKey, values).GetAwaiter().GetResult();
        var files = WriteResponse(response, componentName, outputDirectory, framework);

        if (framework is "Angular" or "React")
        {
            EmbedIntoProjectTemplate(outputDirectory, framework, componentName, files);
        }
    }

    /// <summary>
    /// Small local models (e.g. phi4-mini) reliably use `signal()`/`standalone`/`imports` in an
    /// Angular component's body/decorator but inconsistently declare them — fixing this via prompt
    /// wording alone is not reliable, so guarantee the invariants deterministically here instead.
    /// </summary>
    internal static string PatchAngularComponentTs(string content)
    {
        if (Regex.IsMatch(content, @"\bsignal\s*[<(]") && !Regex.IsMatch(content, @"import\s*\{[^}]*\bsignal\b[^}]*\}\s*from\s*'@angular/core'"))
        {
            content = Regex.Replace(
                content,
                @"import\s*\{([^}]*)\}\s*from\s*'@angular/core';",
                m => m.Groups[1].Value.Contains("signal")
                    ? m.Value
                    : $"import {{{m.Groups[1].Value.TrimEnd()}, signal }} from '@angular/core';",
                RegexOptions.None, TimeSpan.FromSeconds(1));
        }

        if (Regex.IsMatch(content, @"@Component\s*\(\s*\{") && !Regex.IsMatch(content, @"standalone\s*:\s*true"))
        {
            content = Regex.Replace(content, @"(@Component\s*\(\s*\{)", "$1\n  standalone: true,");
        }

        if (content.Contains("FormsModule") && content.Contains("CommonModule")
            && !Regex.IsMatch(content, @"imports\s*:\s*\[[^\]]*\]"))
        {
            content = Regex.Replace(content, @"(standalone\s*:\s*true,)", "$1\n  imports: [CommonModule, FormsModule],");
        }

        return content;
    }

    /// <summary>
    /// Copies the matching static skeleton from templates/{framework}-app into
    /// outputDirectory/project, drops the generated component files into its
    /// src/.../generated/{kebab-name}/ folder, and patches the GENERATED_COMPONENT_* markers
    /// in the shell's root component so the result is a runnable project, not just loose files.
    /// </summary>
    private void EmbedIntoProjectTemplate(string outputDirectory, string framework, string componentName, List<(string RelativePath, string Content)> files)
    {
        var templateDir = Path.Combine(_templatesRootDir, $"{framework.ToLowerInvariant()}-app");
        if (!Directory.Exists(templateDir))
        {
            Console.WriteLine($"   ⚠️  No project template found at {templateDir}; skipping project embedding.");
            return;
        }
        if (files.Count == 0)
        {
            Console.WriteLine("   ⚠️  No parsed files to embed; skipping project embedding.");
            return;
        }

        var projectDir = Path.Combine(outputDirectory, "project");
        CopyDirectory(templateDir, projectDir);

        var kebabName = NameCasing.ToKebabCase(componentName);
        var className = $"{componentName}Component";
        var shellFile = framework == "Angular"
            ? Path.Combine(projectDir, "src", "app", "app.component.ts")
            : Path.Combine(projectDir, "src", "App.tsx");
        var generatedDir = framework == "Angular"
            ? Path.Combine(projectDir, "src", "app", "generated", kebabName)
            : Path.Combine(projectDir, "src", "generated", kebabName);

        Directory.CreateDirectory(generatedDir);
        foreach (var file in files)
        {
            File.WriteAllText(Path.Combine(generatedDir, Path.GetFileName(file.RelativePath)), file.Content);
        }

        var importLine = framework == "Angular"
            ? $"import {{ {className} }} from './generated/{kebabName}/{kebabName}.component';"
            : $"import {className} from './generated/{kebabName}/{kebabName}';";
        var slot = framework == "Angular" ? $"<app-{kebabName}></app-{kebabName}>" : $"<{className} />";

        var shellContent = File.ReadAllText(shellFile);
        shellContent = shellContent.Replace("/* GENERATED_COMPONENT_IMPORT */", importLine);
        shellContent = shellContent.Replace("/* GENERATED_COMPONENT_IMPORTS_ARRAY */", className);
        shellContent = shellContent.Replace("<!-- GENERATED_COMPONENT_SLOT -->", slot);
        shellContent = shellContent.Replace("{/* GENERATED_COMPONENT_SLOT */}", slot);
        File.WriteAllText(shellFile, shellContent);

        Console.WriteLine($"   📦 Embedded {className} into {framework} project template -> {projectDir}");
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var dirPath in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(dirPath.Replace(sourceDir, destDir));
        }
        foreach (var filePath in Directory.GetFiles(sourceDir, "*.*", SearchOption.AllDirectories))
        {
            File.Copy(filePath, filePath.Replace(sourceDir, destDir), overwrite: true);
        }
    }

    /// <summary>Any "ui-only-*" prompt key gets the Controls-IR-only JSON payload.</summary>
    internal static bool IsControlsOnlyPromptKey(string promptKey) =>
        promptKey.StartsWith("ui-only-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reduces the IR to the same Name/Text/ControlType-only control tree as
    /// <see cref="ControlsIrGenerator"/>, for the UI-only generation path: no attributes,
    /// semantics, workflows, or navigations, so the model designs layout/styling itself.
    /// </summary>
    internal static string BuildControlsOnlyPromptJson(PageIr source)
    {
        var controlsOnly = new
        {
            source.Name,
            RootControl = ControlsIrGenerator.Strip(source.RootControl)
        };
        return JsonSerializer.Serialize(controlsOnly);
    }

    /// <summary>
    /// Reads the target framework out of a "ui-only-{framework}" target (e.g. "ui-only-angular"
    /// -&gt; "Angular", "ui-only-react" -&gt; "React"), so adding a new framework needs no code
    /// change, just a new WFM_LLM_TARGET value.
    /// </summary>
    internal static string DeriveTargetFramework(string target)
    {
        const string prefix = "ui-only-";
        var framework = target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? target[prefix.Length..]
            : target;
        return framework.Length == 0 ? framework : char.ToUpperInvariant(framework[0]) + framework[1..];
    }

    /// <summary>
    /// Strips code-behind bodies, raw markup, and inlined CSS/JS out of the IR before it goes into
    /// the prompt — the design-system prompt only needs the control tree, attributes, and inferred
    /// semantics to build a UI, and the full PageIr for a real page can run 10x larger than a small
    /// local model's context window.
    /// </summary>
    internal static string BuildCompactPromptJson(PageIr source)
    {
        var compact = new
        {
            source.Name,
            source.MasterPageName,
            RootControl = StripControl(source.RootControl),
            Workflows = source.Workflows.Select(w => new
            {
                w.Name,
                w.TriggerControlId,
                w.TriggerEvent,
                w.Semantic
            }),
            Navigations = source.Navigations.Select(n => new
            {
                n.SourceControlId,
                n.TriggerEvent,
                n.Target,
                n.TargetType,
                n.Semantic
            })
        };
        return JsonSerializer.Serialize(compact);
    }

    private static object? StripControl(ControlNodeIr? node)
    {
        if (node is null)
        {
            return null;
        }

        return new
        {
            node.Id,
            node.TagName,
            node.Attributes,
            node.Semantic,
            Children = node.Children.Select(StripControl)
        };
    }

    internal static List<(string RelativePath, string Content)> WriteResponse(string response, string componentName, string outputDirectory, string? framework = null)
    {
        var files = ParseFiles(response).ToList();
        Directory.CreateDirectory(outputDirectory);

        if (files.Count == 0)
        {
            Console.WriteLine($"   ⚠️  No ===FILE:=== blocks parsed from response; writing raw output to {componentName}.generated.txt");
            File.WriteAllText(Path.Combine(outputDirectory, $"{componentName}.generated.txt"), response);
            return files;
        }

        if (framework == "Angular")
        {
            for (var i = 0; i < files.Count; i++)
            {
                if (files[i].RelativePath.EndsWith(".component.ts", StringComparison.OrdinalIgnoreCase))
                {
                    files[i] = (files[i].RelativePath, PatchAngularComponentTs(files[i].Content));
                }
            }
        }

        Console.WriteLine($"   📝 Parsed {files.Count} file(s): {string.Join(", ", files.Select(f => f.RelativePath))}");

        foreach (var file in files)
        {
            var fullPath = Path.Combine(outputDirectory, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(fullPath, file.Content);
        }

        return files;
    }

    private static readonly Regex MarkdownFenceRegex = new(
        @"\A\s*```[^\r\n]*\r?\n(?<inner>.*?)\r?\n?```\s*\z",
        RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>
    /// Splits on "===FILE: path===" start markers only — a small local model (e.g. phi4-mini)
    /// frequently drops the matching "===END FILE===" closing marker on multi-file responses,
    /// either for every file (leaving no marker to match at all) or partway through (silently
    /// merging the next file's content into the previous one). Treating the next "===FILE:===" —
    /// or end of response — as the real content boundary recovers correctly-named, separate files
    /// in both cases; a trailing "===END FILE===" within a slice (the well-formed case) is simply
    /// trimmed off along with anything after it.
    /// </summary>
    internal static IEnumerable<(string RelativePath, string Content)> ParseFiles(string llmResponse)
    {
        var starts = FileStartRegex.Matches(llmResponse).Cast<Match>().ToArray();
        for (var i = 0; i < starts.Length; i++)
        {
            var contentStart = starts[i].Index + starts[i].Length;
            var contentEnd = i + 1 < starts.Length ? starts[i + 1].Index : llmResponse.Length;
            var raw = llmResponse[contentStart..contentEnd];

            var endMarkerIndex = raw.IndexOf("===END FILE===", StringComparison.Ordinal);
            var content = endMarkerIndex >= 0 ? raw[..endMarkerIndex] : raw;

            yield return (starts[i].Groups["path"].Value.Trim(), StripMarkdownFence(content.TrimEnd('\r', '\n')));
        }
    }

    /// <summary>
    /// Small local models (e.g. phi4-mini) sometimes wrap file content in a markdown code fence
    /// even when the prompt explicitly says not to. If the entire file content is one fenced
    /// block, unwrap it. Otherwise (e.g. a merged multi-file response left only a stray leading
    /// or trailing fence line on one side), strip just that lone fence line rather than leaving
    /// it embedded in the written file.
    /// </summary>
    internal static string StripMarkdownFence(string content)
    {
        var wholeMatch = MarkdownFenceRegex.Match(content);
        if (wholeMatch.Success)
        {
            return wholeMatch.Groups["inner"].Value;
        }

        var result = LeadingFenceLineRegex.Replace(content, "", 1);
        return TrailingFenceLineRegex.Replace(result, "", 1);
    }

    private static readonly Regex LeadingFenceLineRegex = new(
        @"\A\s*```[^\r\n]*\r?\n", RegexOptions.Compiled);

    private static readonly Regex TrailingFenceLineRegex = new(
        @"\r?\n```\s*\z", RegexOptions.Compiled);

    internal static string DeriveComponentName(string pageName)
    {
        var name = Path.GetFileNameWithoutExtension(pageName);
        return string.IsNullOrWhiteSpace(name) ? "Page" : name;
    }
}
