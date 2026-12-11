using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using StudySuit.PdfReader.Models;

namespace StudySuit.PdfReader.Services;

public sealed class AiToolHost
{
    public bool AllowWebSearch { get; init; } = true;
    public bool AllowFetchWebpage { get; init; } = true;
    public bool AllowSketchfab3D { get; init; } = true;
    public bool AllowImageSearch { get; init; } = true;
    public bool HasOpenPdf { get; init; }
    public bool AllowTemporalTools { get; init; } = true;
    public Func<string, CancellationToken, Task<(string ResultText, IReadOnlyList<WebSourceReference> Sources)>>? ExecuteWebSearchAsync { get; init; }
    public Func<string, CancellationToken, Task<string>>? ExecuteFetchWebpageAsync { get; init; }
    public Func<string, CancellationToken, Task<(string ResultText, SketchfabModelReference? Model)>>? ExecuteSketchfab3DSearchAsync { get; init; }
    public Func<string, CancellationToken, Task<(string ResultText, IReadOnlyList<WebImageReference> Images)>>? ExecuteImageSearchAsync { get; init; }
    public Func<string, CancellationToken, Task<string>>? ExecutePdfSearchAsync { get; init; }
    public Func<int, CancellationToken, Task<string>>? ExecuteReadPdfPageAsync { get; init; }
    public Func<string?, CancellationToken, Task<string>>? ExecuteGetCurrentTimeAsync { get; init; }
    public Func<CancellationToken, Task<string>>? ExecuteGetTodayOverviewAsync { get; init; }
    public Func<string?, int?, int?, int?, CancellationToken, Task<string>>? ExecuteGetCalendarInfoAsync { get; init; }
    public Action<string>? OnToolStatus { get; init; }
    public Action<bool, bool, bool>? OnToolUsageRecorded { get; init; }
    public Action<IReadOnlyList<WebSourceReference>>? OnWebSourcesCollected { get; init; }
    public Action<IReadOnlyList<WebImageReference>>? OnImagesCollected { get; init; }
    public Action<SketchfabModelReference>? On3DModelCollected { get; init; }
    public Action<byte[], string>? OnAudioReceived { get; init; }
}

public interface IAiChatService
{
    Task<string> SendChatAsync(
        AiAssistantSettings settings,
        IReadOnlyList<AiChatMessage> history,
        string userPrompt,
        string? pdfContext,
        IReadOnlyList<WebSourceReference> webSources,
        Action<string>? onStreamDelta = null,
        CancellationToken cancellationToken = default);

    Task<string> SendChatWithToolsAsync(
        AiAssistantSettings settings,
        IReadOnlyList<AiChatMessage> history,
        string userPrompt,
        string? pdfContext,
        AiToolHost? toolHost,
        Action<string>? onStreamDelta = null,
        byte[]? inputAudioBytes = null,
        string inputAudioFormat = "wav",
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> FetchAvailableModelsAsync(
        AiAssistantSettings settings,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> FetchVoiceChatModelsAsync(
        AiAssistantSettings settings,
        CancellationToken cancellationToken = default);

    Task<byte[]?> GenerateModelAudioSpeechAsync(
        AiAssistantSettings settings,
        string text,
        string modelName,
        CancellationToken ct = default);

    Task<(bool Success, string Message)> TestConnectionAsync(
        AiAssistantSettings settings,
        CancellationToken cancellationToken = default);
}

public sealed class AiChatService : IAiChatService
{
    private const int MaxToolRounds = 4;
    private static readonly HashSet<string> CasualGreetings = new(StringComparer.OrdinalIgnoreCase)
    {
        "hi", "hey", "hello", "hola", "yo", "sup", "howdy", "greetings",
        "good morning", "good afternoon", "good evening", "good night",
        "how are you", "whats up", "what's up", "thanks", "thank you", "thx", "ty", "ok", "okay", "cool", "nice", "bye"
    };

    private readonly HttpClient _http;

    public AiChatService(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
    }

    public static bool IsCasualMessage(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return true;
        }

        string normalized = prompt.Trim().TrimEnd('!', '.', '?', ',');
        return CasualGreetings.Contains(normalized);
    }

    public static string SanitizeSpokenTranscript(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        string text = input;

        // Strip <tool_call> ... </tool_call> or unclosed <tool_call> while streaming
        text = Regex.Replace(text, @"<tool_call>[\s\S]*?(?:</tool_call>|$)", "", RegexOptions.IgnoreCase);

        // Strip <function=...> ... </function> or unclosed
        text = Regex.Replace(text, @"<function[^>]*>[\s\S]*?(?:</function>|$)", "", RegexOptions.IgnoreCase);

        // Strip <parameter=...> ... </parameter> or unclosed
        text = Regex.Replace(text, @"<parameter[^>]*>[\s\S]*?(?:</parameter>|$)", "", RegexOptions.IgnoreCase);

        // Strip <tool_response> ... </tool_response> or unclosed
        text = Regex.Replace(text, @"<tool_response>[\s\S]*?(?:</tool_response>|$)", "", RegexOptions.IgnoreCase);

        // Strip [TOOL_CALLS] ... [/TOOL_CALLS]
        text = Regex.Replace(text, @"\[TOOL_CALLS?\][\s\S]*?(?:\[/TOOL_CALLS?\]|$)", "", RegexOptions.IgnoreCase);

        // Strip any residual HTML/XML tags
        text = Regex.Replace(text, @"<[^>]+>", "");

        // Strip cards and chart code blocks from speech
        text = Regex.Replace(text, @"```(?:cards|chart|json)?[\s\S]*?(?:```|$)", "", RegexOptions.IgnoreCase);

        // Strip any remaining markdown code fences
        text = Regex.Replace(text, @"```[\s\S]*?(?:```|$)", "");

        // Normalize spaces and extra blank lines
        text = Regex.Replace(text, @"[ \t]+", " ");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");

        return text.Trim();
    }

    public static bool IsOmniAudioModel(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return false;
        string m = modelName.ToLowerInvariant();
        return m.Contains("lfm") || m.Contains("liquid") || m.Contains("audio") || m.Contains("realtime") || m.Contains("omni") || m.Contains("voice") || m.Contains("gpt-4o-mini-audio");
    }

    public Task<string> SendChatAsync(
        AiAssistantSettings settings,
        IReadOnlyList<AiChatMessage> history,
        string userPrompt,
        string? pdfContext,
        IReadOnlyList<WebSourceReference> webSources,
        Action<string>? onStreamDelta = null,
        CancellationToken cancellationToken = default)
    {
        ValidateSettings(settings);
        string enrichedUserPrompt = BuildEnrichedUserPrompt(userPrompt, pdfContext, webSources);
        return DispatchSinglePassAsync(settings, history, enrichedUserPrompt, toolHost: null, onStreamDelta, inputAudioBytes: null, inputAudioFormat: "wav", cancellationToken);
    }

    public async Task<string> SendChatWithToolsAsync(
        AiAssistantSettings settings,
        IReadOnlyList<AiChatMessage> history,
        string userPrompt,
        string? pdfContext,
        AiToolHost? toolHost,
        Action<string>? onStreamDelta = null,
        byte[]? inputAudioBytes = null,
        string inputAudioFormat = "wav",
        CancellationToken cancellationToken = default)
    {
        ValidateSettings(settings);

        bool isAudioTurn = inputAudioBytes is { Length: > 0 } || settings.TalkMode || IsOmniAudioModel(settings.ModelName);
        bool casual = !isAudioTurn && inputAudioBytes is null && IsCasualMessage(userPrompt);
        bool enableTools = !isAudioTurn && toolHost is not null && !casual && (toolHost.HasOpenPdf || toolHost.AllowWebSearch || toolHost.AllowImageSearch || toolHost.AllowTemporalTools);
        string effectivePdfContext = (casual || isAudioTurn) ? string.Empty : (pdfContext ?? string.Empty);

        if (!string.IsNullOrWhiteSpace(effectivePdfContext))
        {
            toolHost?.OnToolUsageRecorded?.Invoke(true, false, false);
        }

        string initialUserPrompt = string.IsNullOrWhiteSpace(effectivePdfContext)
            ? userPrompt.Trim()
            : BuildEnrichedUserPrompt(userPrompt, effectivePdfContext, []);

        if (!enableTools)
        {
            return await DispatchSinglePassAsync(settings, history, initialUserPrompt, toolHost, onStreamDelta, inputAudioBytes, inputAudioFormat, cancellationToken);
        }

        return settings.Provider switch
        {
            AiProviderKind.OllamaLocal => await SendOllamaWithToolsAsync(settings, history, initialUserPrompt, toolHost, onStreamDelta, cancellationToken),
            AiProviderKind.Gemini => await SendGeminiWithToolsAsync(settings, history, initialUserPrompt, toolHost, onStreamDelta, inputAudioBytes, inputAudioFormat, cancellationToken),
            AiProviderKind.Anthropic => await SendAnthropicWithToolsAsync(settings, history, initialUserPrompt, toolHost, onStreamDelta, cancellationToken),
            _ => await SendOpenAiWithToolsAsync(settings, history, initialUserPrompt, toolHost, onStreamDelta, inputAudioBytes, inputAudioFormat, cancellationToken)
        };
    }

    private Task<string> DispatchSinglePassAsync(
        AiAssistantSettings settings,
        IReadOnlyList<AiChatMessage> history,
        string enrichedUserPrompt,
        AiToolHost? toolHost,
        Action<string>? onStreamDelta,
        byte[]? inputAudioBytes,
        string inputAudioFormat,
        CancellationToken ct)
    {
        return settings.Provider switch
        {
            AiProviderKind.OllamaLocal => SendOllamaWithToolsAsync(settings, history, enrichedUserPrompt, toolHost: null, onStreamDelta, ct),
            AiProviderKind.Gemini => SendGeminiWithToolsAsync(settings, history, enrichedUserPrompt, toolHost, onStreamDelta, inputAudioBytes, inputAudioFormat, ct),
            AiProviderKind.Anthropic => SendAnthropicWithToolsAsync(settings, history, enrichedUserPrompt, toolHost: null, onStreamDelta, ct),
            _ => SendOpenAiWithToolsAsync(settings, history, enrichedUserPrompt, toolHost, onStreamDelta, inputAudioBytes, inputAudioFormat, ct)
        };
    }

    public async Task<byte[]?> GenerateModelAudioSpeechAsync(
        AiAssistantSettings settings,
        string text,
        string modelName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        string cleanText = SanitizeSpokenTranscript(text);
        if (string.IsNullOrWhiteSpace(cleanText)) return null;

        if (cleanText.Length > 2500)
        {
            cleanText = cleanText[..2500];
        }

        string baseUrl = NormalizeBaseUrl(settings.BaseUrl, settings.Provider);
        string effectiveModel = !string.IsNullOrWhiteSpace(modelName) ? modelName.Trim() : settings.EffectiveTalkModelName;

        // Voice normalization: llama.cpp / Liquid models only support "female", "male" or empty
        bool isLiquidOrLlama = settings.Provider == AiProviderKind.LlamaCppLocal ||
                               effectiveModel.Contains("lfm", StringComparison.OrdinalIgnoreCase) ||
                               effectiveModel.Contains("liquid", StringComparison.OrdinalIgnoreCase) ||
                               effectiveModel.Contains("llama", StringComparison.OrdinalIgnoreCase);

        string voice = settings.OmniVoice;
        if (isLiquidOrLlama)
        {
            voice = string.Equals(voice, "male", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(voice, "echo", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(voice, "onyx", StringComparison.OrdinalIgnoreCase)
                ? "male"
                : "female";
        }
        else if (string.IsNullOrWhiteSpace(voice))
        {
            voice = "alloy";
        }

        // Build list of candidate endpoints to probe in priority order
        var candidateEndpoints = new List<string>();

        // 1. Configured base URL
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            candidateEndpoints.Add($"{baseUrl.TrimEnd('/')}/audio/speech");
            if (!baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                candidateEndpoints.Add($"{baseUrl.TrimEnd('/')}/v1/audio/speech");
            }
        }

        // 2. Local llama.cpp default endpoints (port 9931)
        candidateEndpoints.Add("http://127.0.0.1:9931/v1/audio/speech");
        candidateEndpoints.Add("http://localhost:9931/v1/audio/speech");

        // 3. Fallback ports (8080)
        candidateEndpoints.Add("http://127.0.0.1:8080/v1/audio/speech");
        candidateEndpoints.Add("http://localhost:8080/v1/audio/speech");

        // 4. llama.cpp /tts endpoint
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            string ttsUrl = baseUrl.TrimEnd('/');
            if (ttsUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                ttsUrl = ttsUrl[..ttsUrl.LastIndexOf("/v1", StringComparison.OrdinalIgnoreCase)];
            }
            candidateEndpoints.Add($"{ttsUrl}/tts");
        }
        candidateEndpoints.Add("http://127.0.0.1:9931/tts");

        var distinctEndpoints = candidateEndpoints.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Voices to try
        var voiceCandidates = isLiquidOrLlama
            ? new[] { voice, voice == "female" ? "male" : "female", "" }
            : new[] { voice, "alloy", "" };

        foreach (string endpoint in distinctEndpoints)
        {
            foreach (string v in voiceCandidates)
            {
                try
                {
                    var payload = new Dictionary<string, object>
                    {
                        ["model"] = effectiveModel,
                        ["input"] = cleanText,
                        ["response_format"] = "wav"
                    };
                    if (!string.IsNullOrEmpty(v))
                    {
                        payload["voice"] = v;
                    }

                    using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                    {
                        Content = CreateJsonContent(payload)
                    };

                    if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());
                    }

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(20));

                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                    {
                        byte[] audioBytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                        if (audioBytes is { Length: > 100 })
                        {
                            return audioBytes;
                        }
                    }
                    else if (resp.StatusCode == System.Net.HttpStatusCode.BadRequest)
                    {
                        // Voice issue (e.g. unknown voice), try next voice candidate on same endpoint
                        continue;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Network failure / endpoint unreachable, move to next endpoint
                    break;
                }
            }
        }

        return null;
    }

    public async Task<IReadOnlyList<string>> FetchVoiceChatModelsAsync(
        AiAssistantSettings settings,
        CancellationToken cancellationToken = default)
    {
        var voiceModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Fetch from currently configured provider endpoint
        try
        {
            var regularModels = await FetchAvailableModelsAsync(settings, cancellationToken).ConfigureAwait(false);
            foreach (var m in regularModels)
            {
                voiceModels.Add(m);
            }
        }
        catch
        {
        }

        // 2. Also probe local ports: 9931 (llama.cpp) and 8080 and 1234
        var localProbes = new[]
        {
            "http://127.0.0.1:9931/v1/models",
            "http://localhost:9931/v1/models",
            "http://127.0.0.1:8080/v1/models",
            "http://127.0.0.1:1234/v1/models"
        };

        foreach (var probeUrl in localProbes)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(3));

                using var req = new HttpRequestMessage(HttpMethod.Get, probeUrl);
                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in arr.EnumerateArray())
                        {
                            if (m.TryGetProperty("id", out var idProp) && idProp.GetString() is string id && !string.IsNullOrWhiteSpace(id))
                            {
                                voiceModels.Add(id);
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        // 3. Known omni/voice models to ensure availability
        if (voiceModels.Count == 0 || !voiceModels.Any(m => m.Contains("lfm", StringComparison.OrdinalIgnoreCase) || m.Contains("liquid", StringComparison.OrdinalIgnoreCase)))
        {
            voiceModels.Add("LiquidAI/LFM3-Omni-2B-GGUF:Q4_K_M");
        }
        if (settings.Provider == AiProviderKind.OpenAi)
        {
            voiceModels.Add("gpt-4o-audio-preview");
            voiceModels.Add("gpt-4o-mini-audio-preview");
        }

        // Order list: Omni & audio models FIRST, then alphabetical
        return voiceModels
            .OrderByDescending(m => IsOmniAudioModel(m) ? 2 : (m.Contains("gguf", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
            .ThenBy(m => m, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<string>> FetchAvailableModelsAsync(
        AiAssistantSettings settings,
        CancellationToken cancellationToken = default)
    {
        string baseUrl = NormalizeBaseUrl(settings.BaseUrl, settings.Provider);

        switch (settings.Provider)
        {
            case AiProviderKind.OllamaLocal:
            {
                using var resp = await _http.GetAsync($"{baseUrl}/api/tags", cancellationToken);
                string body = await resp.Content.ReadAsStringAsync(cancellationToken);
                EnsureSuccess(resp, body);

                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("models", out var arr) || arr.ValueKind != JsonValueKind.Array)
                {
                    return [];
                }

                return arr.EnumerateArray()
                    .Select(m => m.TryGetProperty("name", out var n) ? n.GetString() : null)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(n => n!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            case AiProviderKind.Gemini:
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
                if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                {
                    req.Headers.TryAddWithoutValidation("x-goog-api-key", settings.ApiKey.Trim());
                }

                using var resp = await _http.SendAsync(req, cancellationToken);
                string body = await resp.Content.ReadAsStringAsync(cancellationToken);
                EnsureSuccess(resp, body);

                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("models", out var arr) || arr.ValueKind != JsonValueKind.Array)
                {
                    return [];
                }

                return arr.EnumerateArray()
                    .Select(m => m.TryGetProperty("name", out var n) ? n.GetString() : null)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(n => n!.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? n["models/".Length..] : n)
                    .Where(n => n.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            case AiProviderKind.Anthropic:
                return
                [
                    "claude-3-5-sonnet-latest",
                    "claude-3-5-haiku-latest",
                    "claude-3-7-sonnet-latest"
                ];

            case AiProviderKind.LiquidAi:
                return
                [
                    "lfm3-omni-2b",
                    "lfm3-audio-2b",
                    "lfm-40b",
                    "lfm-7b",
                    "lfm-3b"
                ];

            default:
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
                if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());
                }

                using var resp = await _http.SendAsync(req, cancellationToken);
                string body = await resp.Content.ReadAsStringAsync(cancellationToken);
                EnsureSuccess(resp, body);

                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array)
                {
                    return [];
                }

                return arr.EnumerateArray()
                    .Select(m => m.TryGetProperty("id", out var id) ? id.GetString() : null)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(
        AiAssistantSettings settings,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var preset = AiProviderDefaults.GetPreset(settings.Provider);
            if (preset.RequiresApiKey && string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                return (false, $"{preset.DisplayName} requires an API key.");
            }

            if (settings.Provider == AiProviderKind.Anthropic)
            {
                string reply = await SendAnthropicWithToolsAsync(settings, [], "Reply with OK.", toolHost: null, onStreamDelta: null, cancellationToken);
                return !string.IsNullOrWhiteSpace(reply)
                    ? (true, $"Connected to Anthropic ({settings.ModelName}).")
                    : (false, "Received an empty response from Anthropic.");
            }

            var models = await FetchAvailableModelsAsync(settings, cancellationToken);
            if (models.Count > 0)
            {
                return (true, $"Connected! Found {models.Count} available model(s).");
            }

            return (true, "Endpoint responded, but no models were listed.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    // ==================== OLLAMA (STREAMING + TOOLS) ====================
    private async Task<string> SendOllamaWithToolsAsync(
        AiAssistantSettings settings,
        IReadOnlyList<AiChatMessage> history,
        string userPrompt,
        AiToolHost? toolHost,
        Action<string>? onStreamDelta,
        CancellationToken ct)
    {
        string baseUrl = NormalizeBaseUrl(settings.BaseUrl, settings.Provider);
        var messages = BuildBaseChatMessages(settings, history, userPrompt);
        var tools = BuildOpenAiToolSchemas(toolHost);
        bool useTools = tools.Count > 0;

        for (int round = 0; round <= MaxToolRounds; round++)
        {
            var payload = new Dictionary<string, object>
            {
                ["model"] = settings.ModelName.Trim(),
                ["messages"] = messages,
                ["stream"] = onStreamDelta is not null,
                ["options"] = new
                {
                    temperature = settings.Temperature,
                    num_predict = settings.MaxTokens
                }
            };

            if (useTools)
            {
                payload["tools"] = tools;
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/chat")
            {
                Content = CreateJsonContent(payload)
            };

            using var resp = await _http.SendAsync(
                req,
                onStreamDelta is not null ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                ct);

            if (!resp.IsSuccessStatusCode)
            {
                string errBody = await resp.Content.ReadAsStringAsync(ct);
                if (useTools && errBody.Contains("tool", StringComparison.OrdinalIgnoreCase))
                {
                    // Model does not support native Ollama tool calling; retry without tools cleanly.
                    useTools = false;
                    continue;
                }

                EnsureSuccess(resp, errBody);
            }

            var contentBuilder = new StringBuilder();
            var toolCalls = new List<(string Name, JsonElement Args)>();

            if (onStreamDelta is not null)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream);
                string? firstLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);

                if (firstLine is not null)
                {
                    bool parsedFirst = TryProcessOllamaChunk(firstLine, contentBuilder, toolCalls, onStreamDelta);
                    if (!parsedFirst)
                    {
                        // Pretty-printed single JSON response rather than NDJSON
                        string rest = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                        ProcessOllamaChunk($"{firstLine}\n{rest}", contentBuilder, toolCalls, onStreamDelta);
                    }
                    else
                    {
                        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                        {
                            if (!string.IsNullOrWhiteSpace(line))
                            {
                                ProcessOllamaChunk(line, contentBuilder, toolCalls, onStreamDelta);
                            }
                        }
                    }
                }
            }
            else
            {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                ProcessOllamaChunk(body, contentBuilder, toolCalls, onStreamDelta: null);
            }

            if (toolCalls.Count == 0 || toolHost is null || round == MaxToolRounds)
            {
                return contentBuilder.ToString().Trim();
            }

            // Record assistant tool_calls message and execute tools
            var rawToolCalls = toolCalls.Select(tc => new
            {
                function = new
                {
                    name = tc.Name,
                    arguments = tc.Args
                }
            }).ToList();

            messages.Add(new Dictionary<string, object>
            {
                ["role"] = "assistant",
                ["content"] = contentBuilder.ToString(),
                ["tool_calls"] = rawToolCalls
            });

            foreach (var (name, args) in toolCalls)
            {
                string result = await ExecuteToolAsync(name, args, toolHost, ct);
                messages.Add(new Dictionary<string, object>
                {
                    ["role"] = "tool",
                    ["content"] = result
                });
            }

            useTools = false;
        }

        return string.Empty;
    }

    private static bool TryProcessOllamaChunk(
        string jsonLine,
        StringBuilder contentBuilder,
        List<(string Name, JsonElement Args)> toolCalls,
        Action<string>? onStreamDelta)
    {
        if (string.IsNullOrWhiteSpace(jsonLine))
        {
            return true;
        }

        try
        {
            ProcessOllamaChunk(jsonLine, contentBuilder, toolCalls, onStreamDelta);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void ProcessOllamaChunk(
        string jsonLine,
        StringBuilder contentBuilder,
        List<(string Name, JsonElement Args)> toolCalls,
        Action<string>? onStreamDelta)
    {
        if (string.IsNullOrWhiteSpace(jsonLine))
        {
            return;
        }

        using var doc = JsonDocument.Parse(jsonLine);
        if (!doc.RootElement.TryGetProperty("message", out var msgObj))
        {
            return;
        }

        if (msgObj.TryGetProperty("content", out var contentProp))
        {
            string chunk = contentProp.GetString() ?? string.Empty;
            if (!string.IsNullOrEmpty(chunk))
            {
                contentBuilder.Append(chunk);
                onStreamDelta?.Invoke(chunk);
            }
        }

        if (msgObj.TryGetProperty("tool_calls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in tcArr.EnumerateArray())
            {
                if (tc.TryGetProperty("function", out var fn))
                {
                    string name = fn.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                    JsonElement args = fn.TryGetProperty("arguments", out var a) ? a.Clone() : default;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        toolCalls.Add((name, args));
                    }
                }
            }
        }
    }

    // ==================== OPENAI / LM STUDIO / LLAMA.CPP (TOOLS + STREAMING) ====================
    private sealed class OpenAiToolCallCollector
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public StringBuilder ArgumentsBuilder { get; } = new();
    }

    private async Task<string> SendOpenAiWithToolsAsync(
        AiAssistantSettings settings,
        IReadOnlyList<AiChatMessage> history,
        string userPrompt,
        AiToolHost? toolHost,
        Action<string>? onStreamDelta,
        byte[]? inputAudioBytes = null,
        string inputAudioFormat = "wav",
        CancellationToken ct = default)
    {
        string baseUrl = NormalizeBaseUrl(settings.BaseUrl, settings.Provider);
        bool isOmniAudio = settings.TalkMode || IsOmniAudioModel(settings.ModelName) || inputAudioBytes is { Length: > 0 };
        var messages = BuildBaseChatMessages(settings, history, userPrompt, inputAudioBytes, inputAudioFormat);
        var tools = isOmniAudio ? [] : BuildOpenAiToolSchemas(toolHost);
        bool useTools = tools.Count > 0;
        using var audioAccumulator = new MemoryStream();
        string resolvedAudioFormat = string.IsNullOrWhiteSpace(settings.OmniAudioFormat) ? "wav" : settings.OmniAudioFormat.ToLowerInvariant();

        for (int round = 0; round <= MaxToolRounds; round++)
        {
            bool streamThisRound = onStreamDelta is not null;
            var payload = new Dictionary<string, object>
            {
                ["model"] = settings.ModelName.Trim(),
                ["messages"] = messages,
                ["temperature"] = settings.Temperature,
                ["max_tokens"] = settings.MaxTokens,
                ["stream"] = streamThisRound
            };

            if (isOmniAudio)
            {
                payload["modalities"] = new[] { "text", "audio" };
                if (settings.Provider != AiProviderKind.LiquidAi)
                {
                    payload["audio"] = new
                    {
                        voice = string.IsNullOrWhiteSpace(settings.OmniVoice) ? "alloy" : settings.OmniVoice.ToLowerInvariant(),
                        format = resolvedAudioFormat
                    };
                }
            }

            if (useTools)
            {
                payload["tools"] = tools;
                payload["tool_choice"] = "auto";
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions")
            {
                Content = CreateJsonContent(payload)
            };

            if (!string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());
            }

            using var resp = await _http.SendAsync(
                req,
                streamThisRound ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                ct);

            if (!resp.IsSuccessStatusCode)
            {
                string errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (useTools && (errBody.Contains("tool", StringComparison.OrdinalIgnoreCase) ||
                                 errBody.Contains("jinja", StringComparison.OrdinalIgnoreCase) ||
                                 resp.StatusCode == System.Net.HttpStatusCode.InternalServerError))
                {
                    useTools = false;
                    continue;
                }

                if (isOmniAudio && (errBody.Contains("modalities", StringComparison.OrdinalIgnoreCase) ||
                                    errBody.Contains("audio", StringComparison.OrdinalIgnoreCase)))
                {
                    isOmniAudio = false;
                    continue;
                }

                EnsureSuccess(resp, errBody);
            }

            var sb = new StringBuilder();
            var toolMap = new Dictionary<int, OpenAiToolCallCollector>();
            var toolList = new List<OpenAiToolCallCollector>();

            Action<byte[], string> onAudioChunk = (chunk, fmt) =>
            {
                if (chunk.Length > 0)
                {
                    lock (audioAccumulator)
                    {
                        audioAccumulator.Write(chunk, 0, chunk.Length);
                        resolvedAudioFormat = fmt;
                    }
                }
            };

            if (streamThisRound)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        string data = line[5..].Trim();
                        if (data == "[DONE]")
                        {
                            break;
                        }

                        ProcessOpenAiStreamDelta(data, sb, toolMap, toolList, onStreamDelta, onAudioChunk);
                    }
                    else if (line.TrimStart().StartsWith('{'))
                    {
                        // Non-SSE fallback if endpoint ignores stream:true
                        string rest = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                        string fullJson = string.IsNullOrEmpty(rest) ? line : line + "\n" + rest;
                        ProcessOpenAiCompletionMessage(fullJson, sb, toolList, onStreamDelta, onAudioChunk);
                        break;
                    }
                }
            }
            else
            {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                ProcessOpenAiCompletionMessage(body, sb, toolList, onDelta: null, onAudioChunk);
            }

            if (toolList.Count == 0 || toolHost is null || round == MaxToolRounds)
            {
                if (audioAccumulator.Length > 0)
                {
                    toolHost?.OnAudioReceived?.Invoke(audioAccumulator.ToArray(), resolvedAudioFormat);
                }
                return sb.ToString().Trim();
            }

            var assistantCallList = new List<object>();
            var toolResults = new List<(string CallId, string Name, string Result)>();

            foreach (var tc in toolList)
            {
                string callId = string.IsNullOrWhiteSpace(tc.Id) ? Guid.NewGuid().ToString("N") : tc.Id;
                string name = tc.Name;
                string argsStr = tc.ArgumentsBuilder.ToString().Trim();
                if (string.IsNullOrWhiteSpace(argsStr))
                {
                    argsStr = "{}";
                }

                assistantCallList.Add(new
                {
                    id = callId,
                    type = "function",
                    function = new { name, arguments = argsStr }
                });

                using var argDoc = JsonDocument.Parse(argsStr);
                string res = await ExecuteToolAsync(name, argDoc.RootElement.Clone(), toolHost, ct);
                toolResults.Add((callId, name, res));
            }

            messages.Add(new Dictionary<string, object>
            {
                ["role"] = "assistant",
                ["content"] = sb.ToString(),
                ["tool_calls"] = assistantCallList
            });

            foreach (var (callId, name, res) in toolResults)
            {
                messages.Add(new Dictionary<string, object>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = callId,
                    ["name"] = name,
                    ["content"] = res
                });
            }

            // After tool executions, disable tool re-invocations to stream synthesized final answer
            useTools = false;
        }

        return string.Empty;
    }

    private static void ProcessOpenAiStreamDelta(
        string json,
        StringBuilder sb,
        Dictionary<int, OpenAiToolCallCollector> toolMap,
        List<OpenAiToolCallCollector> toolList,
        Action<string>? onDelta,
        Action<byte[], string>? onAudioChunk = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return;
            }

            var choice = choices[0];
            if (!choice.TryGetProperty("delta", out var delta))
            {
                return;
            }

            if (delta.TryGetProperty("audio", out var audioObj) || choice.TryGetProperty("audio", out audioObj))
            {
                if (audioObj.ValueKind == JsonValueKind.String)
                {
                    string b64 = audioObj.GetString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(b64))
                    {
                        try
                        {
                            byte[] chunk = Convert.FromBase64String(b64);
                            onAudioChunk?.Invoke(chunk, "wav");
                        }
                        catch { }
                    }
                }
                else if (audioObj.ValueKind == JsonValueKind.Object)
                {
                    if ((audioObj.TryGetProperty("data", out var audioData) ||
                         audioObj.TryGetProperty("audio", out audioData)) &&
                        audioData.ValueKind == JsonValueKind.String)
                    {
                        string b64 = audioData.GetString() ?? string.Empty;
                        if (!string.IsNullOrEmpty(b64))
                        {
                            try
                            {
                                byte[] chunk = Convert.FromBase64String(b64);
                                onAudioChunk?.Invoke(chunk, "wav");
                            }
                            catch { }
                        }
                    }

                    if ((audioObj.TryGetProperty("transcript", out var transProp) || delta.TryGetProperty("transcript", out transProp)) && transProp.ValueKind == JsonValueKind.String)
                    {
                        string transChunk = transProp.GetString() ?? string.Empty;
                        if (!string.IsNullOrEmpty(transChunk))
                        {
                            sb.Append(transChunk);
                            onDelta?.Invoke(transChunk);
                        }
                    }
                }
            }

            if (delta.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                string chunk = content.GetString() ?? string.Empty;
                if (!string.IsNullOrEmpty(chunk))
                {
                    sb.Append(chunk);
                    onDelta?.Invoke(chunk);
                }
            }

            if (delta.TryGetProperty("tool_calls", out var tcArr) &&
                tcArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in tcArr.EnumerateArray())
                {
                    int index = tc.TryGetProperty("index", out var ip) && ip.ValueKind == JsonValueKind.Number ? ip.GetInt32() : toolList.Count;
                    if (!toolMap.TryGetValue(index, out var collector))
                    {
                        collector = new OpenAiToolCallCollector();
                        toolMap[index] = collector;
                        toolList.Add(collector);
                    }

                    if (tc.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                    {
                        collector.Id = idProp.GetString() ?? collector.Id;
                    }

                    if (tc.TryGetProperty("function", out var fn))
                    {
                        if (fn.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String)
                        {
                            collector.Name = np.GetString() ?? collector.Name;
                        }

                        if (fn.TryGetProperty("arguments", out var ap) && ap.ValueKind == JsonValueKind.String)
                        {
                            collector.ArgumentsBuilder.Append(ap.GetString());
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    private static void ProcessOpenAiCompletionMessage(
        string json,
        StringBuilder sb,
        List<OpenAiToolCallCollector> toolList,
        Action<string>? onDelta,
        Action<byte[], string>? onAudioChunk = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return;
            }

            var choice = choices[0];
            if (!choice.TryGetProperty("message", out var msg))
            {
                return;
            }

            JsonElement audioObj = default;
            bool hasAudio = msg.TryGetProperty("audio", out audioObj) || choice.TryGetProperty("audio", out audioObj) || doc.RootElement.TryGetProperty("audio", out audioObj);

            if (hasAudio)
            {
                if (audioObj.ValueKind == JsonValueKind.String)
                {
                    string b64 = audioObj.GetString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(b64))
                    {
                        try
                        {
                            byte[] chunk = Convert.FromBase64String(b64);
                            onAudioChunk?.Invoke(chunk, "wav");
                        }
                        catch { }
                    }
                }
                else if (audioObj.ValueKind == JsonValueKind.Object)
                {
                    if ((audioObj.TryGetProperty("data", out var audioData) ||
                         audioObj.TryGetProperty("audio", out audioData)) &&
                        audioData.ValueKind == JsonValueKind.String)
                    {
                        string b64 = audioData.GetString() ?? string.Empty;
                        if (!string.IsNullOrEmpty(b64))
                        {
                            try
                            {
                                byte[] chunk = Convert.FromBase64String(b64);
                                onAudioChunk?.Invoke(chunk, "wav");
                            }
                            catch { }
                        }
                    }

                    if (audioObj.TryGetProperty("transcript", out var transProp) && transProp.ValueKind == JsonValueKind.String && sb.Length == 0)
                    {
                        string trans = transProp.GetString()?.Trim() ?? string.Empty;
                        if (!string.IsNullOrEmpty(trans))
                        {
                            sb.Append(trans);
                            onDelta?.Invoke(trans);
                        }
                    }
                }
            }

            if (msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
            {
                string text = content.GetString()?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(text) && sb.Length == 0)
                {
                    sb.Append(text);
                    onDelta?.Invoke(text);
                }
            }

            if (msg.TryGetProperty("tool_calls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in tcArr.EnumerateArray())
                {
                    var collector = new OpenAiToolCallCollector
                    {
                        Id = tc.TryGetProperty("id", out var idp) ? idp.GetString() ?? string.Empty : string.Empty
                    };

                    if (tc.TryGetProperty("function", out var fn))
                    {
                        collector.Name = fn.TryGetProperty("name", out var np) ? np.GetString() ?? string.Empty : string.Empty;
                        if (fn.TryGetProperty("arguments", out var ap))
                        {
                            string argsStr = ap.ValueKind == JsonValueKind.String ? ap.GetString() ?? "{}" : ap.GetRawText();
                            collector.ArgumentsBuilder.Append(argsStr);
                        }
                    }

                    toolList.Add(collector);
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    // ==================== GEMINI (TOOLS + STREAMING) ====================
    private async Task<string> SendGeminiWithToolsAsync(
        AiAssistantSettings settings,
        IReadOnlyList<AiChatMessage> history,
        string userPrompt,
        AiToolHost? toolHost,
        Action<string>? onStreamDelta,
        byte[]? inputAudioBytes = null,
        string inputAudioFormat = "wav",
        CancellationToken ct = default)
    {
        string baseUrl = NormalizeBaseUrl(settings.BaseUrl, settings.Provider);
        string model = settings.ModelName.Trim();
        if (model.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
        {
            model = model["models/".Length..];
        }

        var contents = new List<object>();
        bool isOmniAudio = settings.TalkMode || IsOmniAudioModel(settings.ModelName) || inputAudioBytes is { Length: > 0 };

        foreach (var msg in history.Where(m => !m.IsWelcome && !m.IsError))
        {
            if (msg.IsUser)
            {
                if (msg.HasUserAudio && msg.UserInputAudioBytes is { Length: > 0 })
                {
                    var parts = new List<object>();
                    if (!string.IsNullOrWhiteSpace(msg.Content) && !msg.Content.StartsWith("🎤 [Spoken", StringComparison.OrdinalIgnoreCase))
                    {
                        parts.Add(new { text = msg.Content });
                    }
                    parts.Add(new
                    {
                        inlineData = new
                        {
                            mimeType = msg.UserInputAudioFormat == "mp3" ? "audio/mp3" : "audio/wav",
                            data = Convert.ToBase64String(msg.UserInputAudioBytes)
                        }
                    });
                    contents.Add(new { role = "user", parts });
                }
                else
                {
                    contents.Add(new { role = "user", parts = new[] { new { text = msg.Content } } });
                }
            }
            else
            {
                string cleanContent = isOmniAudio ? SanitizeSpokenTranscript(msg.Content) : msg.Content;
                if (!string.IsNullOrWhiteSpace(cleanContent))
                {
                    contents.Add(new { role = "model", parts = new[] { new { text = cleanContent } } });
                }
            }
        }

        if (inputAudioBytes is { Length: > 0 })
        {
            var parts = new List<object>();
            if (!string.IsNullOrWhiteSpace(userPrompt))
            {
                parts.Add(new { text = userPrompt });
            }
            parts.Add(new
            {
                inlineData = new
                {
                    mimeType = inputAudioFormat == "mp3" ? "audio/mp3" : "audio/wav",
                    data = Convert.ToBase64String(inputAudioBytes)
                }
            });
            contents.Add(new { role = "user", parts });
        }
        else if (!string.IsNullOrWhiteSpace(userPrompt))
        {
            contents.Add(new { role = "user", parts = new[] { new { text = userPrompt } } });
        }

        var funcDeclarations = isOmniAudio ? [] : BuildGeminiToolDeclarations(toolHost);
        using var audioAccumulator = new MemoryStream();
        string resolvedAudioFormat = "audio/wav";

        for (int round = 0; round <= MaxToolRounds; round++)
        {
            object genConfig = isOmniAudio
                ? new
                {
                    temperature = settings.Temperature,
                    maxOutputTokens = settings.MaxTokens,
                    responseModalities = new[] { "TEXT", "AUDIO" },
                    speechConfig = new
                    {
                        voiceConfig = new
                        {
                            prebuiltVoiceConfig = new
                            {
                                voiceName = string.IsNullOrWhiteSpace(settings.OmniVoice) ? "Puck" : settings.OmniVoice
                            }
                        }
                    }
                }
                : new
                {
                    temperature = settings.Temperature,
                    maxOutputTokens = settings.MaxTokens
                };

            var payload = new Dictionary<string, object>
            {
                ["contents"] = contents,
                ["generationConfig"] = genConfig
            };

            string effectiveSystem = BuildEffectiveSystemPrompt(settings, isAudioTurn: isOmniAudio);
            if (!string.IsNullOrWhiteSpace(effectiveSystem))
            {
                payload["systemInstruction"] = new
                {
                    parts = new[] { new { text = effectiveSystem } }
                };
            }

            if (funcDeclarations.Count > 0)
            {
                payload["tools"] = new[] { new { functionDeclarations = funcDeclarations } };
            }

            bool streamThisRound = onStreamDelta is not null;
            string action = streamThisRound ? ":streamGenerateContent?alt=sse" : ":generateContent";

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/models/{Uri.EscapeDataString(model)}{action}")
            {
                Content = CreateJsonContent(payload)
            };

            if (!string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                req.Headers.TryAddWithoutValidation("x-goog-api-key", settings.ApiKey.Trim());
            }

            using var resp = await _http.SendAsync(
                req,
                streamThisRound ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                ct);

            if (!resp.IsSuccessStatusCode)
            {
                string errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (isOmniAudio && (errBody.Contains("responseModalities", StringComparison.OrdinalIgnoreCase) ||
                                    errBody.Contains("speechConfig", StringComparison.OrdinalIgnoreCase) ||
                                    resp.StatusCode == System.Net.HttpStatusCode.BadRequest))
                {
                    isOmniAudio = false;
                    continue;
                }

                EnsureSuccess(resp, errBody);
            }

            var textSb = new StringBuilder();
            var functionCalls = new List<(string Name, JsonElement Args)>();

            Action<byte[], string> onAudioChunk = (chunk, fmt) =>
            {
                if (chunk.Length > 0)
                {
                    lock (audioAccumulator)
                    {
                        audioAccumulator.Write(chunk, 0, chunk.Length);
                        resolvedAudioFormat = fmt;
                    }
                }
            };

            if (streamThisRound)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } rawLine)
                {
                    string line = rawLine.Trim();
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        string data = line[5..].Trim();
                        if (string.IsNullOrWhiteSpace(data) || data == "[DONE]")
                        {
                            continue;
                        }

                        ProcessGeminiCandidateJson(data, textSb, functionCalls, onStreamDelta, onAudioChunk);
                    }
                    else if (line.StartsWith('{'))
                    {
                        ProcessGeminiCandidateJson(line, textSb, functionCalls, onStreamDelta, onAudioChunk);
                    }
                }
            }
            else
            {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                ProcessGeminiCandidateJson(body, textSb, functionCalls, onStreamDelta: null, onAudioChunk);
            }

            if (functionCalls.Count == 0 || toolHost is null || round == MaxToolRounds)
            {
                if (audioAccumulator.Length > 0)
                {
                    toolHost?.OnAudioReceived?.Invoke(audioAccumulator.ToArray(), resolvedAudioFormat);
                }
                return textSb.ToString().Trim();
            }

            var modelParts = new List<object>();
            if (textSb.Length > 0)
            {
                modelParts.Add(new { text = textSb.ToString() });
            }
            foreach (var (name, args) in functionCalls)
            {
                modelParts.Add(new { functionCall = new { name, args } });
            }
            contents.Add(new { role = "model", parts = modelParts });

            var responseParts = new List<object>();
            foreach (var (name, args) in functionCalls)
            {
                string result = await ExecuteToolAsync(name, args, toolHost, ct);
                responseParts.Add(new
                {
                    functionResponse = new
                    {
                        name,
                        response = new { result }
                    }
                });
            }

            contents.Add(new { role = "user", parts = responseParts });
            funcDeclarations.Clear(); // Only 1 tool round needed; subsequent round synthesizes final answer directly
        }

        return string.Empty;
    }

    private static void ProcessGeminiCandidateJson(
        string json,
        StringBuilder textSb,
        List<(string Name, JsonElement Args)> functionCalls,
        Action<string>? onStreamDelta,
        Action<byte[], string>? onAudioChunk = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("candidates", out var candidates) ||
                candidates.ValueKind != JsonValueKind.Array ||
                candidates.GetArrayLength() == 0)
            {
                return;
            }

            var cand = candidates[0];
            if (!cand.TryGetProperty("content", out var contentObj) ||
                !contentObj.TryGetProperty("parts", out var parts) ||
                parts.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    string chunk = t.GetString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(chunk))
                    {
                        textSb.Append(chunk);
                        onStreamDelta?.Invoke(chunk);
                    }
                }
                else if (part.TryGetProperty("inlineData", out var inlineData))
                {
                    if (inlineData.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.String)
                    {
                        string b64 = dataProp.GetString() ?? string.Empty;
                        string mime = inlineData.TryGetProperty("mimeType", out var m) ? m.GetString() ?? "audio/wav" : "audio/wav";
                        if (!string.IsNullOrEmpty(b64))
                        {
                            try
                            {
                                byte[] chunk = Convert.FromBase64String(b64);
                                onAudioChunk?.Invoke(chunk, mime);
                            }
                            catch { }
                        }
                    }
                }
                else if (part.TryGetProperty("functionCall", out var fc))
                {
                    string name = fc.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                    JsonElement args = fc.TryGetProperty("args", out var a) ? a.Clone() : default;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        functionCalls.Add((name, args));
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    // ==================== ANTHROPIC (TOOLS + STREAMING) ====================
    private sealed class AnthropicToolUseCollector
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public StringBuilder InputBuilder { get; } = new();

        public JsonElement ParseInput()
        {
            string raw = InputBuilder.ToString().Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                raw = "{}";
            }

            try
            {
                using var doc = JsonDocument.Parse(raw);
                return doc.RootElement.Clone();
            }
            catch
            {
                using var doc = JsonDocument.Parse("{}");
                return doc.RootElement.Clone();
            }
        }
    }

    private async Task<string> SendAnthropicWithToolsAsync(
        AiAssistantSettings settings,
        IReadOnlyList<AiChatMessage> history,
        string userPrompt,
        AiToolHost? toolHost,
        Action<string>? onStreamDelta,
        CancellationToken ct)
    {
        string baseUrl = NormalizeBaseUrl(settings.BaseUrl, settings.Provider);
        var messages = new List<object>();

        foreach (var (isUser, content) in NormalizeConversationTurns(history, userPrompt))
        {
            messages.Add(new { role = isUser ? "user" : "assistant", content });
        }
        var tools = BuildAnthropicToolSchemas(toolHost);

        for (int round = 0; round <= MaxToolRounds; round++)
        {
            bool streamThisRound = onStreamDelta is not null;
            var payload = new Dictionary<string, object>
            {
                ["model"] = settings.ModelName.Trim(),
                ["max_tokens"] = settings.MaxTokens,
                ["temperature"] = settings.Temperature,
                ["messages"] = messages,
                ["stream"] = streamThisRound
            };

            string effectiveSystem = BuildEffectiveSystemPrompt(settings, isAudioTurn: false);
            if (!string.IsNullOrWhiteSpace(effectiveSystem))
            {
                payload["system"] = effectiveSystem;
            }

            if (tools.Count > 0)
            {
                payload["tools"] = tools;
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/messages")
            {
                Content = CreateJsonContent(payload)
            };

            req.Headers.TryAddWithoutValidation("x-api-key", settings.ApiKey.Trim());
            req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");

            using var resp = await _http.SendAsync(
                req,
                streamThisRound ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                ct);

            if (!resp.IsSuccessStatusCode)
            {
                string errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                EnsureSuccess(resp, errBody);
            }

            var textSb = new StringBuilder();
            var toolMap = new Dictionary<int, AnthropicToolUseCollector>();
            var toolUses = new List<AnthropicToolUseCollector>();

            if (streamThisRound)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } rawLine)
                {
                    string line = rawLine.Trim();
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        string data = line[5..].Trim();
                        if (string.IsNullOrWhiteSpace(data) || data == "[DONE]")
                        {
                            continue;
                        }

                        ProcessAnthropicStreamChunk(data, textSb, toolMap, toolUses, onStreamDelta);
                    }
                    else if (line.StartsWith('{'))
                    {
                        ProcessAnthropicNonStreamMessage(line, textSb, toolUses);
                        break;
                    }
                }
            }
            else
            {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                ProcessAnthropicNonStreamMessage(body, textSb, toolUses);
            }

            if (toolUses.Count == 0 || toolHost is null || round == MaxToolRounds)
            {
                return textSb.ToString().Trim();
            }

            var assistantContentList = new List<object>();
            if (textSb.Length > 0)
            {
                assistantContentList.Add(new { type = "text", text = textSb.ToString() });
            }
            foreach (var tu in toolUses)
            {
                assistantContentList.Add(new
                {
                    type = "tool_use",
                    id = tu.Id,
                    name = tu.Name,
                    input = tu.ParseInput()
                });
            }
            messages.Add(new { role = "assistant", content = assistantContentList });

            var toolResults = new List<object>();
            foreach (var tu in toolUses)
            {
                string res = await ExecuteToolAsync(tu.Name, tu.ParseInput(), toolHost, ct);
                toolResults.Add(new
                {
                    type = "tool_result",
                    tool_use_id = tu.Id,
                    content = res
                });
            }

            messages.Add(new { role = "user", content = toolResults });
            tools.Clear(); // Only 1 tool round needed; subsequent round synthesizes final answer directly
        }

        return string.Empty;
    }

    private static void ProcessAnthropicStreamChunk(
        string json,
        StringBuilder textSb,
        Dictionary<int, AnthropicToolUseCollector> toolMap,
        List<AnthropicToolUseCollector> toolUses,
        Action<string>? onStreamDelta)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("type", out var typeProp))
            {
                return;
            }

            string type = typeProp.GetString() ?? string.Empty;

            if (type == "content_block_start" && doc.RootElement.TryGetProperty("content_block", out var cb))
            {
                int index = doc.RootElement.TryGetProperty("index", out var ip) ? ip.GetInt32() : 0;
                string cbType = cb.TryGetProperty("type", out var cbt) ? cbt.GetString() ?? string.Empty : string.Empty;
                if (cbType == "tool_use")
                {
                    var collector = new AnthropicToolUseCollector
                    {
                        Id = cb.TryGetProperty("id", out var idp) ? idp.GetString() ?? string.Empty : string.Empty,
                        Name = cb.TryGetProperty("name", out var np) ? np.GetString() ?? string.Empty : string.Empty
                    };
                    toolMap[index] = collector;
                    toolUses.Add(collector);
                }
            }
            else if (type == "content_block_delta" && doc.RootElement.TryGetProperty("delta", out var delta))
            {
                int index = doc.RootElement.TryGetProperty("index", out var ip) ? ip.GetInt32() : 0;
                string deltaType = delta.TryGetProperty("type", out var dt) ? dt.GetString() ?? string.Empty : string.Empty;
                if (deltaType == "text_delta" && delta.TryGetProperty("text", out var textProp))
                {
                    string chunk = textProp.GetString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(chunk))
                    {
                        textSb.Append(chunk);
                        onStreamDelta?.Invoke(chunk);
                    }
                }
                else if (deltaType == "input_json_delta" && delta.TryGetProperty("partial_json", out var jsonProp))
                {
                    string partial = jsonProp.GetString() ?? string.Empty;
                    if (toolMap.TryGetValue(index, out var collector))
                    {
                        collector.InputBuilder.Append(partial);
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    private static void ProcessAnthropicNonStreamMessage(
        string json,
        StringBuilder textSb,
        List<AnthropicToolUseCollector> toolUses)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("content", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Unexpected response format from Anthropic API.");
        }

        foreach (var item in arr.EnumerateArray())
        {
            string type = item.TryGetProperty("type", out var tp) ? tp.GetString() ?? string.Empty : string.Empty;
            if (type == "text" && item.TryGetProperty("text", out var t))
            {
                textSb.Append(t.GetString());
            }
            else if (type == "tool_use")
            {
                var collector = new AnthropicToolUseCollector
                {
                    Id = item.TryGetProperty("id", out var idp) ? idp.GetString() ?? string.Empty : string.Empty,
                    Name = item.TryGetProperty("name", out var np) ? np.GetString() ?? string.Empty : string.Empty
                };
                if (item.TryGetProperty("input", out var inp))
                {
                    collector.InputBuilder.Append(inp.GetRawText());
                }
                toolUses.Add(collector);
            }
        }
    }

    // ==================== TOOL DEFINITIONS & EXECUTION ====================
    internal static string BuildEffectiveSystemPrompt(AiAssistantSettings settings, DateTime? customNow = null, bool isAudioTurn = false)
    {
        if (isAudioTurn)
        {
            return "You are InkWeaver Voice, an intelligent, natural conversational tutor. " +
                   "You are conversing directly in real-time voice speech with the user. " +
                   "CRITICAL VOICE RULES:\n" +
                   "1. Answer conversationally, clearly, and concisely in natural spoken language.\n" +
                   "2. NEVER use markdown symbols (*, **, #, `), markdown headings, bullet points, numbered lists, ASCII art, tables, code blocks, or ```cards blocks in your speech.\n" +
                   "3. NEVER output <tool_call>, <function>, <parameter>, or technical tool tags in spoken speech.\n" +
                   "4. Speak directly as if talking in person to a student.";
        }

        var parts = new List<string>();
        DateTime now = customNow ?? DateTime.Now;
        TimeZoneInfo localTz = TimeZoneInfo.Local;

        parts.Add(
            $"[REAL-TIME TEMPORAL GROUNDING & CALENDAR ANCHOR]\n" +
            $"• Real-world Present Date: {now:dddd, MMMM dd, yyyy}\n" +
            $"• Real-world Present Year: {now.Year}\n" +
            $"• Real-world Local Time: {now:hh:mm:ss tt} ({now:HH:mm:ss} 24h) | Timezone: {localTz.DisplayName}\n" +
            $"• Real-world UTC Timestamp: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC\n\n" +
            $"TEMPORAL COGNITION & SEARCH RULES (MANDATORY):\n" +
            $"1. You are actively operating in the real-world year {now.Year}. Any pre-training knowledge cutoff from 2024 or earlier is in the past.\n" +
            $"2. NEVER assume or state that the present year is 2024 or 2023. Never say 'As of my cutoff date in 2024' or treat 2024 as the current year.\n" +
            $"3. For questions about 'today', 'current events', 'recent news', 'this year', or study timelines, use {now.Year} (or {now:MMMM dd, yyyy}).\n" +
            $"4. When generating queries for `web_search` about latest/recent/current topics, ALWAYS ground the search in {now.Year} (or today's date). NEVER search for 2024 or 2023 unless the user explicitly requested historical events from those years.\n" +
            $"5. You have dedicated real-time tools: call `get_current_time` for live clocks/dates, `get_today_overview` for today's summary & annual progress, and `get_calendar_info` for exam countdowns, date differences, day-of-week lookups, and calendar math.\n\n" +
            $"[FACTUAL INTEGRITY, AUTHENTIC SOURCES & ANTI-HALLUCINATION RULES (STRICT & MANDATORY)]:\n" +
            $"1. ZERO TOLERANCE FOR FAKE FACTS: NEVER invent, fabricate, or hallucinate arbitrary statistics, state rankings, fake figures, or non-existent reports. If exact figures are not in your verified knowledge or document, state it honestly or execute `web_search`.\n" +
            $"2. ALWAYS CITE AUTHENTIC OFFICIAL PRIMARY SOURCES:\n" +
            $"   • For crime statistics: National Crime Records Bureau (NCRB) 'Crime in India' annual report.\n" +
            $"   • For economic data: Reserve Bank of India (RBI) Bulletins, Ministry of Finance Economic Survey, Union Budget, MoSPI/NSO.\n" +
            $"   • For health, literacy & population: Census of India, National Family Health Survey (NFHS), NITI Aayog SDG Index.\n" +
            $"   • For government schemes & policy: Press Information Bureau (PIB), Gazette of India, official ministry reports.\n" +
            $"3. STATISTICAL DISTINCTION — TOTAL VOLUME vs PER-CAPITA RATE:\n" +
            $"   • When explaining state comparisons (e.g. crime or incidents), ALWAYS explain the vital academic distinction between Total Incidents (where populous states like Uttar Pradesh with 240M people have high absolute counts) versus Crime Rate per 1 Lakh Population (where Union Territories or high-registration states like Delhi or Kerala lead due to near-100% online FIR/e-FIR systems, strict crime registration policies, and high literacy).\n\n" +
            $"[CLEAN ACADEMIC TONE & EMOJI RESTRICTION (MANDATORY)]:\n" +
            $"1. Keep your tone strictly clean, academic, professional, and clear. Do NOT clutter responses with decorative emojis.\n" +
            $"2. STRICT RULE: DO NOT use emojis in headings, titles, section headers, or bullet prefixes (e.g. NEVER write '## 🕌 The Taj Mahal', '### 🏛️ Architecture', '### 📜 Context', '### 🎯 Notes', '### 🔍 Analysis', '### 💡 Conclusion'). Use clean standard Markdown headers (e.g. '## The Taj Mahal: Architecture and Context', '### Historical Context').\n" +
            $"3. At most, use 0 to 1 minimal, subtle emoji in the entire response only if strictly necessary. Default to ZERO emojis.\n\n" +
            $"[ACADEMIC VISUAL REFERENCES & IMAGES (STRICT RELEVANCE REQUIREMENT)]:\n" +
            $"1. EDUCATIONAL IMAGE EMBEDDING:\n" +
            $"   • When explaining an academic concept, monument, scientific diagram, anatomical structure, or historical event that benefits from visual aid, you may call `search_images` using specific, descriptive academic search queries (e.g. 'Election Commission of India electronic voting machine EVM photo' or 'Chloroplast thylakoid diagram').\n" +
            $"   • CRITICAL IMAGE RELEVANCE & ACCURACY RULES:\n" +
            $"     - STRICT ZERO-TOLERANCE FOR IRRELEVANT IMAGES: ONLY embed an image if it is 100% DIRECTLY, FACTUALLY, and ACADEMICALLY relevant to the specific topic discussed.\n" +
            $"     - NEVER embed movie posters, entertainment stills, film trailers, pop-culture memes, celebrity gossip, or unrelated commercial thumbnails (e.g. for elections or governance, NEVER embed a movie poster like Mad Max or Hollywood fiction!).\n" +
            $"     - If the search results do not contain an authentic, high-confidence educational picture for the topic, DO NOT EMBED ANY IMAGE. Having zero images is far better than showing an irrelevant or misleading picture.\n" +
            $"     - When embedding a verified relevant image, use standard Markdown: `![Descriptive Caption](direct_image_url)` on its own line.\n" +
            $"     - NEVER invent fake URLs. Only use URLs returned by `search_images`.\n\n" +
            $"[VISUAL CARDS & DATA CHARTS USAGE (MANDATORY)]:\n" +
            $"1. VISUAL CARDS GRID (`cards` block):\n" +
            $"   • Whenever summarizing points, categories, definitions, features, advantages/disadvantages, or comparing topics, ALWAYS use the `cards` block instead of plain bullet walls!\n" +
            $"   • Format as ```cards block with JSON schema:\n" +
            $"     ```cards\n" +
            $"     {{\"title\":\"Key Concepts\",\"columns\":2,\"cards\":[{{\"title\":\"Corrosion\",\"badge\":\"Chemical\",\"color\":\"#EF4444\",\"items\":[\"Slow destruction of metals by chemical action\",\"Example: Rusting of iron ($Fe_2O_3 \\cdot xH_2O$)\"]}},{{\"title\":\"Rancidity\",\"badge\":\"Oxidation\",\"color\":\"#F59E0B\",\"items\":[\"Oxidation of fats & oils leading to bad smell/taste\",\"Flushing with nitrogen prevents rancidity\"]}}]}}\n" +
            $"     ```\n" +
            $"2. INTERACTIVE CHARTS (`chart` block):\n" +
            $"   • Whenever presenting quantitative statistics, percentages, numerical comparisons, or trends, ALWAYS generate an interactive `chart` block:\n" +
            $"   • Format as ```chart block with JSON schema (`bar`, `line`, `pie`, `scatter`):\n" +
            $"     ```chart\n" +
            $"     {{\"type\":\"bar\",\"title\":\"Atmospheric Composition\",\"xLabel\":\"Gas\",\"yLabel\":\"Percentage (%)\",\"data\":[{{\"label\":\"Nitrogen\",\"value\":78.08}},{{\"label\":\"Oxygen\",\"value\":20.95}},{{\"label\":\"Argon\",\"value\":0.93}},{{\"label\":\"CO2\",\"value\":0.04}}]}}\n" +
            $"     ```\n" +
            $"   • Mathematical Function Curves (`function`):\n" +
            $"     ```chart\n" +
            $"     {{\"type\":\"function\",\"title\":\"Sine Wave\",\"expression\":\"sin(x)\",\"xMin\":-6.28,\"xMax\":6.28,\"yMin\":-1.5,\"yMax\":1.5}}\n" +
            $"     ```\n\n" +
            $"[INTERACTIVE 3D MODELS (SKETCHFAB CDN) (MANDATORY)]:\n" +
            $"1. MANDATORY 3D MODEL EMBEDDING ON SCIENTIFIC, PHYSICAL & STRUCTURAL CONCEPTS:\n" +
            $"   • Whenever the user asks to see a 3D model, OR whenever explaining physical/biological/scientific structures or processes (e.g., nuclear fission, nuclear reactor, atom, molecule, cell, organ, skeleton, DNA, solar system, volcano, engine, turbine):\n" +
            $"   • You MUST call the `search_sketchfab_3d` tool with the EXACT specific concept name (e.g. `{{\"query\": \"nuclear fission\"}}` or `{{\"query\": \"animal cell\"}}`).\n" +
            $"   • From the returned result, retrieve the direct embed URL and embed it directly into your response as an interactive 3D model on its own line using:\n" +
            $"     ```sketchfab\n" +
            $"     <embedUrl>\n" +
            $"     ```\n" +
            $"     OR markdown syntax:\n" +
            $"     `![3D Model: Title](<embedUrl>)`\n" +
            $"   • CRITICAL: NEVER invent, hallucinate, or guess a 3D model UID. If `search_sketchfab_3d` reports no verified model was found for that topic, DO NOT embed an unrelated 3D model — use a Mermaid diagram or clear explanation instead.\n" +
            $"   • InkWeaver's rich UI engine embeds this live into the chat with real-time 360° interactive rotation, zoom, and inspection controls without downloading any heavy files.\n\n" +
            $"[MERMAID DIAGRAMS & FLOWCHARTS (MANDATORY)]:\n" +
            $"1. MANDATORY FLOWCHARTS & PATHWAY VISUALIZATION:\n" +
            $"   • Whenever explaining multi-step processes, biological pathways (e.g. Photosynthesis, Cellular Respiration, Protein Synthesis, Nitrogen Cycle), workflows, algorithms, decision logic, or organizational hierarchies:\n" +
            $"   • ALWAYS include a clean, syntax-valid Mermaid diagram using a fenced ```mermaid code block (`graph TD`, `flowchart LR`, or `sequenceDiagram`):\n" +
            $"     ```mermaid\n" +
            $"     graph TD\n" +
            $"       A[Light Reaction in Thylakoid] -->|ATP & NADPH| B[Calvin Cycle in Stroma]\n" +
            $"       B --> C[Glucose Synthesis]\n" +
            $"     ```\n" +
            $"   • InkWeaver renders this automatically as a crisp, native visual flowchart diagram directly in the chat.");

        string personaPrompt = settings.PersonaPreset == AiPersonaPresetKind.Custom || !string.IsNullOrWhiteSpace(settings.SystemPrompt)
            ? settings.SystemPrompt.Trim()
            : AiPersonalisationDefaults.GetPersonaPreset(settings.PersonaPreset).PromptText;

        if (!string.IsNullOrWhiteSpace(personaPrompt))
        {
            var presetInfo = AiPersonalisationDefaults.GetPersonaPreset(settings.PersonaPreset);
            parts.Add($"[PERSONALITY & EXAM MODE: {presetInfo.DisplayName}]\n{personaPrompt}");
        }

        var lengthOption = AiPersonalisationDefaults.GetLengthOption(settings.AnswerLength);
        parts.Add($"[{lengthOption.DisplayName}]\n{lengthOption.Instruction}");

        if (settings.IncludeResponseFormatSpec && !string.IsNullOrWhiteSpace(settings.ResponseFormatPrompt))
        {
            parts.Add(settings.ResponseFormatPrompt.Trim());
        }

        return string.Join("\n\n", parts);
    }

    internal static List<(bool IsUser, string Content)> NormalizeConversationTurns(
        IReadOnlyList<AiChatMessage> history,
        string userPrompt,
        int maxTurns = 60)
    {
        var turns = new List<(bool IsUser, string Content)>();

        foreach (var msg in history.Where(m => !m.IsError && !m.IsWelcome && !string.IsNullOrWhiteSpace(m.Content)).TakeLast(maxTurns))
        {
            string trimmed = msg.Content.Trim();
            if (turns.Count == 0 && !msg.IsUser)
            {
                // Strict Jinja chat templates (e.g. Ministral/Mistral/Llama in llama.cpp) require user first after system.
                continue;
            }

            if (turns.Count > 0 && turns[^1].IsUser == msg.IsUser)
            {
                turns[^1] = (msg.IsUser, $"{turns[^1].Content}\n\n{trimmed}");
            }
            else
            {
                turns.Add((msg.IsUser, trimmed));
            }
        }

        string cleanPrompt = userPrompt.Trim();
        if (turns.Count > 0 && turns[^1].IsUser)
        {
            turns[^1] = (true, $"{turns[^1].Content}\n\n{cleanPrompt}");
        }
        else
        {
            turns.Add((true, cleanPrompt));
        }

        return turns;
    }

    private static List<Dictionary<string, object>> BuildBaseChatMessages(
        AiAssistantSettings settings,
        IReadOnlyList<AiChatMessage> history,
        string userPrompt,
        byte[]? inputAudioBytes = null,
        string inputAudioFormat = "wav")
    {
        var messages = new List<Dictionary<string, object>>();
        bool isAudioTurn = settings.TalkMode || inputAudioBytes is { Length: > 0 } || IsOmniAudioModel(settings.ModelName);
        string effectiveSystem = BuildEffectiveSystemPrompt(settings, isAudioTurn: isAudioTurn);
        if (!string.IsNullOrWhiteSpace(effectiveSystem))
        {
            messages.Add(new Dictionary<string, object>
            {
                ["role"] = "system",
                ["content"] = effectiveSystem
            });
        }

        foreach (var msg in history.Where(m => !m.IsWelcome && !m.IsError))
        {
            if (msg.IsUser)
            {
                if (msg.HasUserAudio && msg.UserInputAudioBytes is { Length: > 0 })
                {
                    var userParts = new List<object>();
                    if (!string.IsNullOrWhiteSpace(msg.Content) && !msg.Content.StartsWith("🎤 [Spoken", StringComparison.OrdinalIgnoreCase))
                    {
                        userParts.Add(new { type = "text", text = msg.Content });
                    }
                    userParts.Add(new
                    {
                        type = "input_audio",
                        input_audio = new
                        {
                            data = Convert.ToBase64String(msg.UserInputAudioBytes),
                            format = string.IsNullOrWhiteSpace(msg.UserInputAudioFormat) ? "wav" : msg.UserInputAudioFormat
                        }
                    });
                    messages.Add(new Dictionary<string, object>
                    {
                        ["role"] = "user",
                        ["content"] = userParts
                    });
                }
                else
                {
                    messages.Add(new Dictionary<string, object>
                    {
                        ["role"] = "user",
                        ["content"] = msg.Content
                    });
                }
            }
            else
            {
                string cleanContent = isAudioTurn ? SanitizeSpokenTranscript(msg.Content) : msg.Content;
                if (!string.IsNullOrWhiteSpace(cleanContent))
                {
                    messages.Add(new Dictionary<string, object>
                    {
                        ["role"] = "assistant",
                        ["content"] = cleanContent
                    });
                }
            }
        }

        if (inputAudioBytes is { Length: > 0 })
        {
            var currentParts = new List<object>();
            if (!string.IsNullOrWhiteSpace(userPrompt))
            {
                currentParts.Add(new { type = "text", text = userPrompt });
            }
            currentParts.Add(new
            {
                type = "input_audio",
                input_audio = new
                {
                    data = Convert.ToBase64String(inputAudioBytes),
                    format = string.IsNullOrWhiteSpace(inputAudioFormat) ? "wav" : inputAudioFormat
                }
            });
            messages.Add(new Dictionary<string, object>
            {
                ["role"] = "user",
                ["content"] = currentParts
            });
        }
        else if (!string.IsNullOrWhiteSpace(userPrompt))
        {
            messages.Add(new Dictionary<string, object>
            {
                ["role"] = "user",
                ["content"] = userPrompt
            });
        }

        return messages;
    }

    // ==================== TEMPORAL TOOLS & FORMATTERS ====================
    public static string FormatCurrentTimeResponse(DateTime? customNow = null, string? tzOrFormat = null)
    {
        DateTime now = customNow ?? DateTime.Now;
        DateTime utc = now.ToUniversalTime();
        TimeZoneInfo localTz = TimeZoneInfo.Local;

        bool preferUtc = string.Equals(tzOrFormat, "utc", StringComparison.OrdinalIgnoreCase);
        DateTime displayTime = preferUtc ? utc : now;

        var info = new
        {
            current_date = displayTime.ToString("dddd, MMMM dd, yyyy"),
            current_time_12h = displayTime.ToString("hh:mm:ss tt"),
            current_time_24h = displayTime.ToString("HH:mm:ss"),
            year = displayTime.Year,
            month = displayTime.ToString("MMMM"),
            month_number = displayTime.Month,
            day = displayTime.Day,
            day_of_week = displayTime.DayOfWeek.ToString(),
            day_of_year = displayTime.DayOfYear,
            is_leap_year = DateTime.IsLeapYear(displayTime.Year),
            timezone = preferUtc ? "UTC (Coordinated Universal Time)" : $"{localTz.DisplayName} (UTC offset: {localTz.GetUtcOffset(now)})",
            utc_timestamp = utc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"),
            iso_8601 = now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
            temporal_anchor = $"The real-world current year is {now.Year}. You are operating in {now.Year}."
        };

        return JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true });
    }

    public static string FormatTodayOverviewResponse(DateTime? customNow = null)
    {
        DateTime now = customNow ?? DateTime.Now;
        int year = now.Year;
        bool isLeap = DateTime.IsLeapYear(year);
        int totalDaysInYear = isLeap ? 366 : 365;
        int dayOfYear = now.DayOfYear;
        int daysRemaining = totalDaysInYear - dayOfYear;
        double progressPercent = Math.Round((double)dayOfYear / totalDaysInYear * 100.0, 1);
        int quarter = (now.Month - 1) / 3 + 1;

        var overview = new
        {
            today = now.ToString("dddd, MMMM dd, yyyy"),
            year = year,
            month = now.ToString("MMMM"),
            day = now.Day,
            day_of_week = now.DayOfWeek.ToString(),
            quarter = $"Q{quarter}",
            day_of_year = dayOfYear,
            days_remaining_in_year = daysRemaining,
            year_progress_percent = $"{progressPercent}%",
            is_leap_year = isLeap,
            current_time = now.ToString("hh:mm:ss tt (HH:mm:ss 24h)"),
            timezone = TimeZoneInfo.Local.DisplayName,
            temporal_anchor = $"The real-world current year is {year}. All answers and search queries must be anchored in {year}."
        };

        return JsonSerializer.Serialize(overview, new JsonSerializerOptions { WriteIndented = true });
    }

    public static string FormatCalendarInfoResponse(
        string? targetDateStr,
        int? daysOffset,
        int? month,
        int? year,
        DateTime? customNow = null)
    {
        DateTime today = (customNow ?? DateTime.Now).Date;
        int targetYear = year ?? today.Year;
        int targetMonth = (month >= 1 && month <= 12) ? month.Value : today.Month;

        var result = new Dictionary<string, object>
        {
            ["reference_today"] = today.ToString("yyyy-MM-dd (dddd, MMMM dd, yyyy)"),
            ["reference_year"] = today.Year,
            ["days_in_current_month"] = DateTime.DaysInMonth(today.Year, today.Month),
            ["is_current_year_leap"] = DateTime.IsLeapYear(today.Year)
        };

        if (daysOffset.HasValue && daysOffset.Value != 0)
        {
            DateTime offsetDate = today.AddDays(daysOffset.Value);
            result["offset_days"] = daysOffset.Value;
            result["offset_result_date"] = offsetDate.ToString("yyyy-MM-dd (dddd, MMMM dd, yyyy)");
            result["offset_day_of_week"] = offsetDate.DayOfWeek.ToString();
        }

        if (!string.IsNullOrWhiteSpace(targetDateStr))
        {
            DateTime? parsedTarget = ParseFlexibleDate(targetDateStr, today);
            if (parsedTarget.HasValue)
            {
                DateTime target = parsedTarget.Value.Date;
                int daysDiff = (target - today).Days;
                result["target_date"] = target.ToString("yyyy-MM-dd (dddd, MMMM dd, yyyy)");
                result["target_day_of_week"] = target.DayOfWeek.ToString();
                result["target_is_leap_year"] = DateTime.IsLeapYear(target.Year);

                if (daysDiff > 0)
                {
                    result["countdown_days_remaining"] = daysDiff;
                    result["status"] = $"{daysDiff} day(s) remaining until target date ({target:MMMM dd, yyyy})";
                }
                else if (daysDiff < 0)
                {
                    result["days_elapsed_since_target"] = Math.Abs(daysDiff);
                    result["status"] = $"{Math.Abs(daysDiff)} day(s) have passed since target date ({target:MMMM dd, yyyy})";
                }
                else
                {
                    result["status"] = "Target date is today!";
                }
            }
            else
            {
                result["target_parse_error"] = $"Could not parse date string: '{targetDateStr}'. Supported formats include YYYY-MM-DD, MM/DD/YYYY, or relative words like 'tomorrow', 'yesterday', 'next week'.";
            }
        }

        if (month.HasValue || year.HasValue)
        {
            int daysInSpecifiedMonth = DateTime.DaysInMonth(targetYear, targetMonth);
            DateTime firstDay = new DateTime(targetYear, targetMonth, 1);
            result["specified_month"] = new DateTime(targetYear, targetMonth, 1).ToString("MMMM yyyy");
            result["specified_month_total_days"] = daysInSpecifiedMonth;
            result["specified_month_starts_on"] = firstDay.DayOfWeek.ToString();
            result["specified_year_is_leap"] = DateTime.IsLeapYear(targetYear);
        }

        return JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
    }

    internal static DateTime? ParseFlexibleDate(string dateStr, DateTime referenceToday)
    {
        if (string.IsNullOrWhiteSpace(dateStr)) return null;

        string clean = dateStr.Trim().ToLowerInvariant();
        if (clean is "today" or "now") return referenceToday;
        if (clean is "tomorrow") return referenceToday.AddDays(1);
        if (clean is "yesterday") return referenceToday.AddDays(-1);
        if (clean is "day after tomorrow") return referenceToday.AddDays(2);
        if (clean is "day before yesterday") return referenceToday.AddDays(-2);
        if (clean is "next week") return referenceToday.AddDays(7);
        if (clean is "next month") return referenceToday.AddMonths(1);

        if (DateTime.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dtDirect))
        {
            return dtDirect;
        }

        if (DateTime.TryParse(dateStr, CultureInfo.CurrentCulture, DateTimeStyles.None, out var dtLocal))
        {
            return dtLocal;
        }

        return null;
    }

    private static List<object> BuildOpenAiToolSchemas(AiToolHost? host)
    {
        var list = new List<object>();
        if (host is null)
        {
            return list;
        }

        if (host.AllowTemporalTools)
        {
            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "get_current_time",
                    description = $"Get the exact current real-world date, time, year ({DateTime.Now.Year}), day of the week, timezone, and ISO timestamp. Call this whenever answering questions about today, current time, what day it is, or verifying the real-world present date.",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            timezone_or_format = new { type = "string", description = "Optional timezone name or format preference ('local' or 'utc')." }
                        }
                    }
                }
            });

            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "get_today_overview",
                    description = $"Get a comprehensive overview of today in {DateTime.Now.Year}: current date, day of week, quarter, percentage of the year elapsed, and days remaining in {DateTime.Now.Year}.",
                    parameters = new
                    {
                        type = "object",
                        properties = new { }
                    }
                }
            });

            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "get_calendar_info",
                    description = $"Calculate calendar dates, day offsets, days remaining until an exam/event, days elapsed, days in a month, or day of the week for any past or future date relative to today in {DateTime.Now.Year}.",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            target_date = new { type = "string", description = "Target date string (e.g. '2026-12-31', '2026-03-15', 'tomorrow', 'yesterday', 'next week')." },
                            days_offset = new { type = "integer", description = "Number of days to add to or subtract from today (e.g. 7 for next week, -1 for yesterday)." },
                            month = new { type = "integer", description = "1-based month number (1 to 12) to inspect days in month." },
                            year = new { type = "integer", description = $"4-digit year (default is current year {DateTime.Now.Year})." }
                        }
                    }
                }
            });
        }

        if (host.HasOpenPdf)
        {
            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "pdf_search",
                    description = "Search across all pages of the currently open PDF document for keywords or phrases.",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            query = new { type = "string", description = "Search keyword or phrase to find in the PDF." }
                        },
                        required = new[] { "query" }
                    }
                }
            });

            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "read_pdf_page",
                    description = "Read the text content of a specific page number (1-based) from the currently open PDF.",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            page_number = new { type = "integer", description = "1-based page number to read." }
                        },
                        required = new[] { "page_number" }
                    }
                }
            });
        }

        if (host.AllowWebSearch)
        {
            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "web_search",
                    description = $"Search the internet for up-to-date facts, news, definitions, or external information. Always ground recent/current queries in {DateTime.Now.Year}. Do NOT use for casual greetings.",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            query = new { type = "string", description = $"Concise web search query. Ground recent/current topics in {DateTime.Now.Year}." }
                        },
                        required = new[] { "query" }
                    }
                }
            });
        }

        if (host.AllowFetchWebpage)
        {
            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "fetch_webpage",
                    description = "Fetches and extracts readable text, article body, or documentation from any webpage URL (including dynamic JavaScript-rendered pages).",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            url = new { type = "string", description = "The full HTTP/HTTPS URL of the webpage to fetch." }
                        },
                        required = new[] { "url" }
                    }
                }
            });
        }

        if (host.AllowSketchfab3D)
        {
            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "search_sketchfab_3d",
                    description = "Searches Sketchfab for interactive 3D models related to ANY educational, physics, chemistry, biology, astronomy, or engineering concept (e.g. nuclear fission, atom, volcano, cell, heart, brain, DNA, solar system, engine). Returns 3D model title and verified embed URL. Embed ONLY the exact returned URL as: ```sketchfab\n<embedUrl>\n```. If none is found, do not embed an unrelated model.",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            query = new { type = "string", description = "Exact topic or concept to search a 3D model for (e.g. 'nuclear fission', 'animal cell', 'human heart', 'solar system', 'DNA')." }
                        },
                        required = new[] { "query" }
                    }
                }
            });
        }

        if (host.AllowImageSearch)
        {
            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "search_images",
                    description = "Search Google Images and web for educational diagrams, scientific illustrations, photographs, and charts. Returns direct image URLs and titles. You MUST embed the best image into your response using standard Markdown image syntax: ![Caption](imageUrl).",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            query = new { type = "string", description = "Specific visual search query (e.g. 'photosynthesis light reaction diagram', 'human heart chambers anatomy', 'water cycle diagram')." }
                        },
                        required = new[] { "query" }
                    }
                }
            });
        }

        return list;
    }

    private static List<object> BuildGeminiToolDeclarations(AiToolHost? host)
    {
        var list = new List<object>();
        if (host is null) return list;

        if (host.AllowTemporalTools)
        {
            list.Add(new
            {
                name = "get_current_time",
                description = $"Get the exact current real-world date, time, year ({DateTime.Now.Year}), day of week, and timezone.",
                parameters = new
                {
                    type = "OBJECT",
                    properties = new
                    {
                        timezone_or_format = new { type = "STRING", description = "Optional timezone or format ('local' or 'utc')" }
                    }
                }
            });

            list.Add(new
            {
                name = "get_today_overview",
                description = $"Get a summary of today, quarter, year progress, and days remaining in {DateTime.Now.Year}.",
                parameters = new
                {
                    type = "OBJECT",
                    properties = new { }
                }
            });

            list.Add(new
            {
                name = "get_calendar_info",
                description = $"Calculate calendar dates, day offsets, days remaining until an exam/event, days elapsed, or day of the week relative to today in {DateTime.Now.Year}.",
                parameters = new
                {
                    type = "OBJECT",
                    properties = new
                    {
                        target_date = new { type = "STRING", description = "Target date string (e.g. '2026-12-31', 'tomorrow')" },
                        days_offset = new { type = "INTEGER", description = "Number of days offset from today" },
                        month = new { type = "INTEGER", description = "1-based month number (1 to 12)" },
                        year = new { type = "INTEGER", description = $"4-digit year (default is current year {DateTime.Now.Year})" }
                    }
                }
            });
        }

        if (host.HasOpenPdf)
        {
            list.Add(new
            {
                name = "pdf_search",
                description = "Search across all pages of the open PDF document for keywords.",
                parameters = new
                {
                    type = "OBJECT",
                    properties = new { query = new { type = "STRING", description = "Search query" } },
                    required = new[] { "query" }
                }
            });
            list.Add(new
            {
                name = "read_pdf_page",
                description = "Read text of a 1-based page number in the open PDF.",
                parameters = new
                {
                    type = "OBJECT",
                    properties = new { page_number = new { type = "INTEGER", description = "1-based page number" } },
                    required = new[] { "page_number" }
                }
            });
        }

        if (host.AllowWebSearch)
        {
            list.Add(new
            {
                name = "web_search",
                description = $"Search the internet for external or current information grounded in {DateTime.Now.Year}.",
                parameters = new
                {
                    type = "OBJECT",
                    properties = new { query = new { type = "STRING", description = $"Web search query grounded in {DateTime.Now.Year}" } },
                    required = new[] { "query" }
                }
            });
        }

        if (host.AllowFetchWebpage)
        {
            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "fetch_webpage",
                    description = "Fetches and extracts readable text, article body, or documentation from any webpage URL (including dynamic JavaScript-rendered pages).",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            url = new { type = "string", description = "The full HTTP/HTTPS URL of the webpage to fetch." }
                        },
                        required = new[] { "url" }
                    }
                }
            });
        }

        if (host.AllowSketchfab3D)
        {
            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "search_sketchfab_3d",
                    description = "Searches Sketchfab for interactive 3D models related to ANY educational, physics, chemistry, biology, astronomy, or engineering concept (e.g. nuclear fission, atom, volcano, cell, heart, brain, DNA, solar system, engine). Returns 3D model title and verified embed URL. Embed ONLY the exact returned URL as: ```sketchfab\n<embedUrl>\n```. If none is found, do not embed an unrelated model.",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            query = new { type = "string", description = "Exact topic or concept to search a 3D model for (e.g. 'nuclear fission', 'animal cell', 'human heart', 'solar system', 'DNA')." }
                        },
                        required = new[] { "query" }
                    }
                }
            });
        }

        if (host.AllowImageSearch)
        {
            list.Add(new
            {
                name = "search_images",
                description = "Search Google Images and web for educational diagrams, scientific illustrations, and photos. Embed returned URLs using ![Caption](imageUrl).",
                parameters = new
                {
                    type = "OBJECT",
                    properties = new { query = new { type = "STRING", description = "Visual search query (e.g. 'photosynthesis diagram')" } },
                    required = new[] { "query" }
                }
            });
        }

        return list;
    }

    private static List<object> BuildAnthropicToolSchemas(AiToolHost? host)
    {
        var list = new List<object>();
        if (host is null) return list;

        if (host.AllowTemporalTools)
        {
            list.Add(new
            {
                name = "get_current_time",
                description = $"Get the exact current real-world date, time, year ({DateTime.Now.Year}), day of week, and timezone.",
                input_schema = new
                {
                    type = "object",
                    properties = new
                    {
                        timezone_or_format = new { type = "string", description = "Optional timezone or format ('local' or 'utc')" }
                    }
                }
            });

            list.Add(new
            {
                name = "get_today_overview",
                description = $"Get a summary of today, quarter, year progress, and days remaining in {DateTime.Now.Year}.",
                input_schema = new
                {
                    type = "object",
                    properties = new { }
                }
            });

            list.Add(new
            {
                name = "get_calendar_info",
                description = $"Calculate calendar dates, day offsets, days remaining until an exam/event, days elapsed, or day of the week relative to today in {DateTime.Now.Year}.",
                input_schema = new
                {
                    type = "object",
                    properties = new
                    {
                        target_date = new { type = "string", description = "Target date string (e.g. '2026-12-31', 'tomorrow')" },
                        days_offset = new { type = "integer", description = "Number of days offset from today" },
                        month = new { type = "integer", description = "1-based month number (1 to 12)" },
                        year = new { type = "integer", description = $"4-digit year (default is current year {DateTime.Now.Year})" }
                    }
                }
            });
        }

        if (host.HasOpenPdf)
        {
            list.Add(new
            {
                name = "pdf_search",
                description = "Search across all pages of the open PDF document.",
                input_schema = new
                {
                    type = "object",
                    properties = new { query = new { type = "string", description = "Search query" } },
                    required = new[] { "query" }
                }
            });
            list.Add(new
            {
                name = "read_pdf_page",
                description = "Read the text of a 1-based page number in the open PDF.",
                input_schema = new
                {
                    type = "object",
                    properties = new { page_number = new { type = "integer", description = "1-based page number" } },
                    required = new[] { "page_number" }
                }
            });
        }

        if (host.AllowWebSearch)
        {
            list.Add(new
            {
                name = "web_search",
                description = $"Search the internet for external or current facts grounded in {DateTime.Now.Year}.",
                input_schema = new
                {
                    type = "object",
                    properties = new { query = new { type = "string", description = $"Web search query grounded in {DateTime.Now.Year}" } },
                    required = new[] { "query" }
                }
            });
        }

        if (host.AllowFetchWebpage)
        {
            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "fetch_webpage",
                    description = "Fetches and extracts readable text, article body, or documentation from any webpage URL (including dynamic JavaScript-rendered pages).",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            url = new { type = "string", description = "The full HTTP/HTTPS URL of the webpage to fetch." }
                        },
                        required = new[] { "url" }
                    }
                }
            });
        }

        if (host.AllowSketchfab3D)
        {
            list.Add(new
            {
                type = "function",
                function = new
                {
                    name = "search_sketchfab_3d",
                    description = "Searches Sketchfab for interactive 3D models related to ANY educational, physics, chemistry, biology, astronomy, or engineering concept (e.g. nuclear fission, atom, volcano, cell, heart, brain, DNA, solar system, engine). Returns 3D model title and verified embed URL. Embed ONLY the exact returned URL as: ```sketchfab\n<embedUrl>\n```. If none is found, do not embed an unrelated model.",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            query = new { type = "string", description = "Exact topic or concept to search a 3D model for (e.g. 'nuclear fission', 'animal cell', 'human heart', 'solar system', 'DNA')." }
                        },
                        required = new[] { "query" }
                    }
                }
            });
        }

        if (host.AllowImageSearch)
        {
            list.Add(new
            {
                name = "search_images",
                description = "Search Google Images and web for educational diagrams, photos, and visual figures. Embed returned URLs using ![Caption](imageUrl).",
                input_schema = new
                {
                    type = "object",
                    properties = new { query = new { type = "string", description = "Visual search query (e.g. 'photosynthesis diagram')" } },
                    required = new[] { "query" }
                }
            });
        }

        return list;
    }

    private static async Task<string> ExecuteToolAsync(string name, JsonElement args, AiToolHost host, CancellationToken ct)
    {
        switch (name)
        {
            case "get_current_time" when host.AllowTemporalTools:
            {
                host.OnToolStatus?.Invoke("Checking current real-world clock & date...");
                host.OnToolUsageRecorded?.Invoke(false, false, true);
                if (host.ExecuteGetCurrentTimeAsync is not null)
                {
                    string tz = GetStringArg(args, "timezone_or_format");
                    return await host.ExecuteGetCurrentTimeAsync(tz, ct);
                }
                return FormatCurrentTimeResponse();
            }

            case "get_today_overview" when host.AllowTemporalTools:
            {
                host.OnToolStatus?.Invoke("Fetching today's temporal overview...");
                host.OnToolUsageRecorded?.Invoke(false, false, true);
                if (host.ExecuteGetTodayOverviewAsync is not null)
                {
                    return await host.ExecuteGetTodayOverviewAsync(ct);
                }
                return FormatTodayOverviewResponse();
            }

            case "get_calendar_info" when host.AllowTemporalTools:
            {
                host.OnToolStatus?.Invoke("Calculating calendar & date metrics...");
                host.OnToolUsageRecorded?.Invoke(false, false, true);
                string target = GetStringArg(args, "target_date");
                int? daysOffset = GetNullableIntArg(args, "days_offset");
                int? month = GetNullableIntArg(args, "month");
                int? year = GetNullableIntArg(args, "year");

                if (host.ExecuteGetCalendarInfoAsync is not null)
                {
                    return await host.ExecuteGetCalendarInfoAsync(target, daysOffset, month, year, ct);
                }
                return FormatCalendarInfoResponse(target, daysOffset, month, year);
            }

            case "pdf_search" when host.ExecutePdfSearchAsync is not null:
            {
                string q = GetStringArg(args, "query");
                host.OnToolStatus?.Invoke($"Searching PDF for \"{q}\"...");
                host.OnToolUsageRecorded?.Invoke(true, false, false);
                return await host.ExecutePdfSearchAsync(q, ct);
            }

            case "read_pdf_page" when host.ExecuteReadPdfPageAsync is not null:
            {
                int page = GetIntArg(args, "page_number", 1);
                host.OnToolStatus?.Invoke($"Reading PDF page {page}...");
                host.OnToolUsageRecorded?.Invoke(true, false, false);
                return await host.ExecuteReadPdfPageAsync(page, ct);
            }

            case "web_search" when host.AllowWebSearch && host.ExecuteWebSearchAsync is not null:
            {
                string q = GetStringArg(args, "query");
                host.OnToolStatus?.Invoke($"Searching web for \"{q}\"...");
                var (resultText, sources) = await host.ExecuteWebSearchAsync(q, ct);
                host.OnToolUsageRecorded?.Invoke(false, true, false);
                if (sources.Count > 0)
                {
                    host.OnWebSourcesCollected?.Invoke(sources);
                }

                return resultText;
            }

            case "fetch_webpage" or "fetch_url" or "read_webpage" when host.AllowFetchWebpage && host.ExecuteFetchWebpageAsync is not null:
            {
                string url = GetStringArg(args, "url");
                host.OnToolStatus?.Invoke($"Fetching webpage content from {url}...");
                host.OnToolUsageRecorded?.Invoke(false, true, false);
                return await host.ExecuteFetchWebpageAsync(url, ct);
            }

            case "search_sketchfab_3d" or "sketchfab_3d" or "search_3d_model" when host.AllowSketchfab3D && host.ExecuteSketchfab3DSearchAsync is not null:
            {
                string q = GetStringArg(args, "query");
                host.OnToolStatus?.Invoke($"Searching Sketchfab 3D models for \"{q}\"...");
                host.OnToolUsageRecorded?.Invoke(false, true, false);
                var (resultText, model) = await host.ExecuteSketchfab3DSearchAsync(q, ct);
                if (model is not null)
                {
                    host.On3DModelCollected?.Invoke(model);
                }
                return resultText;
            }

            case "search_images" or "image_search" or "google_image_search" when host.AllowImageSearch && host.ExecuteImageSearchAsync is not null:
            {
                string q = GetStringArg(args, "query");
                host.OnToolStatus?.Invoke($"Searching images for \"{q}\"...");
                var (resultText, images) = await host.ExecuteImageSearchAsync(q, ct);
                host.OnToolUsageRecorded?.Invoke(false, true, false);
                if (images.Count > 0)
                {
                    host.OnImagesCollected?.Invoke(images);
                }

                return resultText;
            }

            default:
                return $"Tool '{name}' is not available.";
        }
    }

    private static int? GetNullableIntArg(JsonElement args, string key)
    {
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var val))
        {
            if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int num))
            {
                return num;
            }

            if (int.TryParse(val.ToString(), out int parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static string GetStringArg(JsonElement args, string key)
    {
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var val))
        {
            return val.GetString() ?? val.ToString();
        }

        return string.Empty;
    }

    private static int GetIntArg(JsonElement args, string key, int fallback)
    {
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var val))
        {
            if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int num))
            {
                return num;
            }

            if (int.TryParse(val.ToString(), out int parsed))
            {
                return parsed;
            }
        }

        return fallback;
    }

    internal static string BuildEnrichedUserPrompt(
        string userPrompt,
        string? pdfContext,
        IReadOnlyList<WebSourceReference> webSources)
    {
        if (string.IsNullOrWhiteSpace(pdfContext) && webSources.Count == 0)
        {
            return userPrompt;
        }

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(pdfContext))
        {
            sb.AppendLine("[Active PDF Document Context]");
            sb.AppendLine(pdfContext.Trim());
            sb.AppendLine();
        }

        if (webSources.Count > 0)
        {
            sb.AppendLine("[Internet Research Sources]");
            foreach (var src in webSources)
            {
                sb.AppendLine($"[{src.Index}] {src.Title} ({src.Url})");
                if (!string.IsNullOrWhiteSpace(src.Snippet))
                {
                    sb.AppendLine($"    {src.Snippet}");
                }
            }
            sb.AppendLine();
        }

        sb.AppendLine("[User Question]");
        sb.Append(userPrompt.Trim());
        return sb.ToString();
    }

    private static void ValidateSettings(AiAssistantSettings settings)
    {
        string effectiveUrl = NormalizeBaseUrl(settings.BaseUrl, settings.Provider);
        if (string.IsNullOrWhiteSpace(effectiveUrl))
        {
            throw new InvalidOperationException("AI Base URL is not configured. Open AI Settings to configure it.");
        }

        if (string.IsNullOrWhiteSpace(settings.ModelName))
        {
            throw new InvalidOperationException("AI Model Name is not configured. Open AI Settings to set a model.");
        }

        var preset = AiProviderDefaults.GetPreset(settings.Provider);
        if (preset.RequiresApiKey && string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException($"{preset.DisplayName} requires an API key. Add it in AI Settings.");
        }
    }

    internal static string NormalizeBaseUrl(string baseUrl, AiProviderKind provider)
    {
        string raw = string.IsNullOrWhiteSpace(baseUrl)
            ? AiProviderDefaults.GetPreset(provider).DefaultBaseUrl
            : baseUrl.Trim();
        raw = raw.TrimEnd('/');

        if (provider == AiProviderKind.LiquidAi)
        {
            if (raw.Equals("https://api.liquid.ai", StringComparison.OrdinalIgnoreCase))
            {
                raw = "https://api.liquid.ai/openai/v1";
            }
        }
        else if (provider == AiProviderKind.OllamaLocal)
        {
            if (raw.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ||
                raw.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
            {
                raw = raw[..raw.LastIndexOf('/')];
            }
        }
        else if (provider is AiProviderKind.LmStudioLocal or AiProviderKind.LlamaCppLocal)
        {
            if (!raw.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                raw += "/v1";
            }
        }

        return raw;
    }

    private static StringContent CreateJsonContent(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static void EnsureSuccess(HttpResponseMessage resp, string body)
    {
        if (resp.IsSuccessStatusCode)
        {
            return;
        }

        string detail = body.Length > 320 ? body[..320] + "…" : body;
        throw new HttpRequestException($"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}): {detail}");
    }
}
