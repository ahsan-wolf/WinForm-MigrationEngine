using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace WebFormsMigrator.IR.Contracts;

/// <summary>
/// Default local-model client, talking to an Ollama-compatible backend. Uses the single-turn
/// /api/generate endpoint by default (the existing scaffold-generation path); a model config with
/// <c>Options["apiStyle"] = "chat"</c> switches this same client to /api/chat with a system/user
/// message split, for callers (e.g. single-method translation) that need stricter, more
/// deterministic behavior than a bare completion prompt gives a small CPU-only model.
/// </summary>
public class OllamaLlmClient : ILlmClient
{
    /// <summary>
    /// Marker the caller's rendered prompt uses to separate the system instructions from the
    /// user content when a model opts into chat mode (<c>Options["apiStyle"] = "chat"</c>).
    /// Everything before this marker (minus an optional leading "&lt;&lt;&lt;SYSTEM&gt;&gt;&gt;" marker)
    /// becomes the system message; everything after becomes the user message. If the marker is
    /// absent, the whole prompt is sent as the user message with an empty system message.
    /// </summary>
    public const string ChatUserMarker = "<<<USER>>>";
    private const string ChatSystemMarker = "<<<SYSTEM>>>";

    private readonly HttpClient _http;

    // Local CPU inference for a multi-file scaffold response routinely exceeds HttpClient's
    // 100s default timeout; a caller-supplied HttpClient is trusted to set its own.
    public OllamaLlmClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    }

    public string Name => "ollama";

    public Task<string> CompleteAsync(LlmModelConfig model, string prompt, CancellationToken cancellationToken = default)
    {
        var isChat = string.Equals(model.Options.GetValueOrDefault("apiStyle"), "chat", StringComparison.OrdinalIgnoreCase);
        return isChat ? CompleteChatAsync(model, prompt, cancellationToken) : CompleteGenerateAsync(model, prompt, cancellationToken);
    }

    private async Task<string> CompleteGenerateAsync(LlmModelConfig model, string prompt, CancellationToken cancellationToken)
    {
        var modelId = model.Options.GetValueOrDefault("modelId", model.Name);
        var endpoint = $"{model.Endpoint.TrimEnd('/')}/api/generate";
        var request = new OllamaGenerateRequest
        {
            Model = modelId,
            Prompt = prompt,
            Stream = false,
            Options = new OllamaOptions { Temperature = model.Temperature }
        };

        Console.WriteLine($"      🌐 Ollama request -> {endpoint} (model: {modelId}, prompt: {prompt.Length} chars, timeout: {_http.Timeout})");
        Console.WriteLine("      ----- PROMPT START -----");
        Console.WriteLine(prompt);
        Console.WriteLine("      ----- PROMPT END -----");
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var response = await _http.PostAsJsonAsync(endpoint, request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<OllamaGenerateResponse>(cancellationToken: cancellationToken);

        stopwatch.Stop();
        var responseText = result?.Response ?? string.Empty;
        Console.WriteLine($"      ✅ Ollama response <- {responseText.Length} chars in {stopwatch.Elapsed.TotalSeconds:F1}s");

        return responseText;
    }

    private async Task<string> CompleteChatAsync(LlmModelConfig model, string prompt, CancellationToken cancellationToken)
    {
        var modelId = model.Options.GetValueOrDefault("modelId", model.Name);
        var endpoint = $"{model.Endpoint.TrimEnd('/')}/api/chat";
        var (systemMessage, userMessage) = SplitChatPrompt(prompt);

        var numThread = model.Options.TryGetValue("numThread", out var numThreadRaw) && int.TryParse(numThreadRaw, out var parsedThreads)
            ? parsedThreads
            : Environment.ProcessorCount;
        int? numPredict = model.Options.TryGetValue("numPredict", out var numPredictRaw) && int.TryParse(numPredictRaw, out var parsedPredict)
            ? parsedPredict
            : 400;
        // Fixed to reduce run-to-run variance, not to guarantee it: on CPU-only multi-threaded
        // inference, float summation order still varies, which can flip greedy-decode tie-breaks
        // even at seed 0 / temperature 0. Expected on this stack — do not chase byte-identical output.
        int? seed = model.Options.TryGetValue("seed", out var seedRaw) && int.TryParse(seedRaw, out var parsedSeed) ? parsedSeed : 0;
        var keepAlive = model.Options.GetValueOrDefault("keepAlive", "30m");
        var format = model.Options.GetValueOrDefault("format");

        var request = new OllamaChatRequest
        {
            Model = modelId,
            Stream = false,
            Format = string.IsNullOrWhiteSpace(format) ? null : format,
            KeepAlive = keepAlive,
            Messages = new[]
            {
                new OllamaChatMessage { Role = "system", Content = systemMessage },
                new OllamaChatMessage { Role = "user", Content = userMessage }
            },
            Options = new OllamaOptions
            {
                Temperature = model.Temperature,
                NumPredict = numPredict,
                NumThread = numThread,
                Seed = seed
            }
        };

        Console.WriteLine($"      🌐 Ollama chat request -> {endpoint} (model: {modelId}, system: {systemMessage.Length} chars, user: {userMessage.Length} chars, numThread: {numThread}, numPredict: {numPredict}, timeout: {_http.Timeout})");
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var response = await _http.PostAsJsonAsync(endpoint, request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<OllamaChatResponse>(cancellationToken: cancellationToken);

        stopwatch.Stop();
        var responseText = result?.Message?.Content ?? string.Empty;
        Console.WriteLine($"      ✅ Ollama chat response <- {responseText.Length} chars in {stopwatch.Elapsed.TotalSeconds:F1}s");
        Console.WriteLine("      ----- RAW RESPONSE START -----");
        Console.WriteLine(responseText);
        Console.WriteLine("      ----- RAW RESPONSE END -----");

        return responseText;
    }

    internal static (string SystemMessage, string UserMessage) SplitChatPrompt(string prompt)
    {
        var markerIndex = prompt.IndexOf(ChatUserMarker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return (string.Empty, prompt.Trim());
        }

        var systemPart = prompt[..markerIndex];
        var systemMarkerIndex = systemPart.IndexOf(ChatSystemMarker, StringComparison.Ordinal);
        if (systemMarkerIndex >= 0)
        {
            systemPart = systemPart[(systemMarkerIndex + ChatSystemMarker.Length)..];
        }

        var userPart = prompt[(markerIndex + ChatUserMarker.Length)..];
        return (systemPart.Trim(), userPart.Trim());
    }

    private class OllamaGenerateRequest
    {
        [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
        [JsonPropertyName("prompt")] public string Prompt { get; set; } = string.Empty;
        [JsonPropertyName("stream")] public bool Stream { get; set; }
        [JsonPropertyName("options")] public OllamaOptions? Options { get; set; }
    }

    private class OllamaGenerateResponse
    {
        [JsonPropertyName("response")] public string? Response { get; set; }
    }

    private class OllamaChatMessage
    {
        [JsonPropertyName("role")] public string Role { get; set; } = string.Empty;
        [JsonPropertyName("content")] public string Content { get; set; } = string.Empty;
    }

    private class OllamaChatRequest
    {
        [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
        [JsonPropertyName("messages")] public OllamaChatMessage[] Messages { get; set; } = Array.Empty<OllamaChatMessage>();
        [JsonPropertyName("stream")] public bool Stream { get; set; }
        [JsonPropertyName("format")] public string? Format { get; set; }
        [JsonPropertyName("keep_alive")] public string? KeepAlive { get; set; }
        [JsonPropertyName("options")] public OllamaOptions? Options { get; set; }
    }

    private class OllamaChatResponseMessage
    {
        [JsonPropertyName("content")] public string? Content { get; set; }
    }

    private class OllamaChatResponse
    {
        [JsonPropertyName("message")] public OllamaChatResponseMessage? Message { get; set; }
    }

    private class OllamaOptions
    {
        [JsonPropertyName("temperature")] public double Temperature { get; set; }
        [JsonPropertyName("num_predict")] public int? NumPredict { get; set; }
        [JsonPropertyName("num_thread")] public int? NumThread { get; set; }
        [JsonPropertyName("seed")] public int? Seed { get; set; }
    }
}
