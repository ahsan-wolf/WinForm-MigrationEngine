using System.Text.Json;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>Config for one local/remote model backend, e.g. phi4-mini via Ollama.</summary>
public class LlmModelConfig
{
    public string Name { get; set; } = string.Empty;
    public string Client { get; set; } = string.Empty; // matches an ILlmClient.Name
    public string Endpoint { get; set; } = string.Empty;
    public double Temperature { get; set; } = 0.2;
    public Dictionary<string, string> Options { get; set; } = new();
}

/// <summary>Registry-wide defaults, e.g. which registered model to use when the caller doesn't
/// pin one explicitly. Loaded from "settings.json" in a config directory.</summary>
public class LlmSettings
{
    public string? DefaultModel { get; set; }
}

/// <summary>A named, versionable prompt with {placeholder} tokens filled in at call time.</summary>
public class PromptTemplate
{
    public string Key { get; set; } = string.Empty;
    public string Template { get; set; } = string.Empty;

    public string Render(IReadOnlyDictionary<string, string> values)
    {
        var text = Template;
        foreach (var (k, v) in values)
        {
            text = text.Replace("{" + k + "}", v);
        }
        return text;
    }
}

/// <summary>One pluggable backend that can execute a prompt against a model.</summary>
public interface ILlmClient
{
    /// <summary>Stable key matching LlmModelConfig.Client, e.g. "ollama".</summary>
    string Name { get; }

    Task<string> CompleteAsync(LlmModelConfig model, string prompt, CancellationToken cancellationToken = default);
}

/// <summary>
/// Runtime-extensible registry of models, prompts, and client backends. New models/prompts are
/// added by dropping a *.model.json / *.prompt.json file into a watched directory and calling
/// LoadFromDirectory again (or at startup) — no rebuild or code change required. New client
/// backends (e.g. a different local runtime) register via RegisterClient from any assembly.
/// </summary>
public class LlmRegistry
{
    private readonly Dictionary<string, LlmModelConfig> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PromptTemplate> _prompts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ILlmClient> _clients = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> ModelNames => _models.Keys;
    public IReadOnlyCollection<string> PromptKeys => _prompts.Keys;

    /// <summary>The model to use when a caller doesn't pin one explicitly, from "settings.json"
    /// in the loaded config directory. Null if no settings file was found/loaded.</summary>
    public string? DefaultModelName { get; private set; }

    public LlmRegistry RegisterModel(LlmModelConfig model)
    {
        _models[model.Name] = model;
        return this;
    }

    public LlmRegistry RegisterPrompt(PromptTemplate prompt)
    {
        _prompts[prompt.Key] = prompt;
        return this;
    }

    public LlmRegistry RegisterClient(ILlmClient client)
    {
        _clients[client.Name] = client;
        return this;
    }

    public LlmModelConfig GetModel(string name) => _models[name];
    public PromptTemplate GetPrompt(string key) => _prompts[key];

    /// <summary>Runs a named prompt against a named model, resolving the model's registered client.</summary>
    public Task<string> RunAsync(string modelName, string promptKey, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken = default)
    {
        var model = GetModel(modelName);
        var prompt = GetPrompt(promptKey);
        if (!_clients.TryGetValue(model.Client, out var client))
        {
            throw new InvalidOperationException($"No ILlmClient registered for '{model.Client}' (model '{modelName}').");
        }
        return client.CompleteAsync(model, prompt.Render(values), cancellationToken);
    }

    /// <summary>
    /// Subdirectory of a config directory holding plain-text UI generation prompts (e.g.
    /// "default.txt"), one file per prompt, named by their registered key.
    /// </summary>
    public const string UiPromptsDirectoryName = "ui-prompts";

    /// <summary>
    /// Scans a directory for *.model.json and *.prompt.json files and (re-)registers each one.
    /// Safe to call again at runtime after adding/editing files — later files with the same
    /// Name/Key overwrite earlier registrations. Also loads any *.txt prompt under a
    /// "ui-prompts" subdirectory, keyed by file name (e.g. "ui-prompts/default.txt" -> "default").
    /// </summary>
    public LlmRegistry LoadFromDirectory(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return this;
        }

        foreach (var file in Directory.EnumerateFiles(directoryPath, "*.model.json"))
        {
            var model = JsonSerializer.Deserialize<LlmModelConfig>(File.ReadAllText(file));
            if (model is not null && !string.IsNullOrWhiteSpace(model.Name))
            {
                RegisterModel(model);
            }
        }

        foreach (var file in Directory.EnumerateFiles(directoryPath, "*.prompt.json"))
        {
            var prompt = JsonSerializer.Deserialize<PromptTemplate>(File.ReadAllText(file));
            if (prompt is not null && !string.IsNullOrWhiteSpace(prompt.Key))
            {
                RegisterPrompt(prompt);
            }
        }

        var uiPromptsDir = Path.Combine(directoryPath, UiPromptsDirectoryName);
        if (Directory.Exists(uiPromptsDir))
        {
            foreach (var file in Directory.EnumerateFiles(uiPromptsDir, "*.txt"))
            {
                RegisterPrompt(new PromptTemplate
                {
                    Key = Path.GetFileNameWithoutExtension(file),
                    Template = File.ReadAllText(file)
                });
            }
        }

        var settingsFile = Path.Combine(directoryPath, "settings.json");
        if (File.Exists(settingsFile))
        {
            var settings = JsonSerializer.Deserialize<LlmSettings>(File.ReadAllText(settingsFile));
            if (!string.IsNullOrWhiteSpace(settings?.DefaultModel))
            {
                DefaultModelName = settings.DefaultModel;
            }
        }

        return this;
    }
}
