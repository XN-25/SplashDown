using System.Text;
using System.Text.Json;
using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Gemini planner adapter. Uses a declared response schema (and structured
/// contents) instead of asking the model for raw JSON in a prompt. Gemini is
/// the only adapter allowed to attach video.
/// </summary>
public sealed class GeminiProviderAdapter : ProviderAdapterBase
{
    private static readonly ProviderCapabilities CapabilitySet = new(
        SupportsImages: true,
        SupportsVideo: true,
        SupportsLiveAudio: false,
        SupportsStructuredOutput: true,
        SupportsToolCalling: true,
        SupportsThinking: true);

    private readonly string _thinkingLevel;

    public GeminiProviderAdapter(
        ICloudTransport transport,
        ProviderEndpoint? endpoint = null,
        ISecretStore? secretStore = null,
        IRunLogSink? runLog = null,
        string? thinkingLevel = null,
        bool allowRescueModel = false)
        : base(
            "gemini",
            CapabilitySet,
            transport,
            endpoint ?? ProviderConfig.Default.Get("gemini"),
            secretStore,
            runLog,
            allowRescueModel)
    {
        _thinkingLevel = NormalizeThinkingForModel(
            Endpoint.Model,
            ModelCatalog.NormalizeThinkingLevel(thinkingLevel));
    }

    /// <summary>
    /// Model-specific thinking constraints: Gemma 4 accepts only minimal/high,
    /// and Gemini 3.8 Flash rejects minimal. Prevents 400s and slow defaults.
    /// </summary>
    private static string NormalizeThinkingForModel(string? modelId, string level)
    {
        var model = modelId?.Trim() ?? string.Empty;

        if (model.StartsWith("gemma-4", StringComparison.OrdinalIgnoreCase))
        {
            return level is "high" or "xhigh" ? "high" : "minimal";
        }

        if (model.StartsWith("gemini-3.8", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(level, "minimal", StringComparison.Ordinal))
        {
            return "low";
        }

        return level;
    }

    /// <summary>Thinking level sent to Gemini (default medium).</summary>
    public string ThinkingLevel => _thinkingLevel;

    public override async Task<PlannerResponse> PlanAsync(PlannerRequest request, CancellationToken ct)
    {
        string? rawForLog = null;
        try
        {
            ValidateRequest(request);
            EnsureModelConfigured();

            var apiKey = ReadApiKey();
            if (SecretStore is not null && apiKey is null)
            {
                throw new CloudPlannerException("Gemini API key is not configured.");
            }

            var video = SelectVideo(request);
            var body = SafeJson.Serialize(
                await BuildRequestBodyAsync(SafeJson.Sanitize(request), video).ConfigureAwait(false));
            LogOutgoingRequest(request, "intents[actionType,target,parameters]", _thinkingLevel);

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (apiKey is not null)
            {
                headers["x-goog-api-key"] = apiKey;
            }

            var endpoint = new Uri(
                $"{Endpoint.BaseUrl.TrimEnd('/')}/{Uri.EscapeDataString(Endpoint.Model)}:generateContent");

            var responseText = await Transport
                .SendAsync(new ProviderHttpRequest(ProviderId, endpoint, body, headers), ct)
                .ConfigureAwait(false);
            rawForLog = responseText;

            var payload = ExtractPayload(responseText);
            rawForLog = payload;
            var response = ParsePlannerResponse(payload, request, video is not null);
            RunLog?.LogRawResponse(ProviderId, Endpoint.Model, payload);
            LogProviderSuccess(response);
            return response;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (rawForLog is not null)
            {
                RunLog?.LogRawResponse(ProviderId, Endpoint.Model, rawForLog);
            }

            LogProviderFailure(ex);
            throw;
        }
    }

    private async Task<object> BuildRequestBodyAsync(PlannerRequest request, byte[]? video)
    {
        var parts = new List<object>
        {
            new { text = BuildUserText(request) }
        };

        foreach (var screenshot in request.Screenshots)
        {
            var (bytes, mimeType) = await ScreenshotCompressor
                .CompressIfNeededAsync(
                    screenshot,
                    "image/png",
                    ScreenshotCompressor.DefaultThresholdBytes)
                .ConfigureAwait(false);
            parts.Add(new
            {
                inlineData = new
                {
                    mimeType,
                    data = Convert.ToBase64String(bytes)
                }
            });
        }

        if (video is not null)
        {
            parts.Add(new
            {
                inlineData = new
                {
                    mimeType = "video/mp4",
                    data = Convert.ToBase64String(video)
                }
            });
        }

        return new
        {
            systemInstruction = new
            {
                parts = new[] { new { text = SystemInstructions } }
            },
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts
                }
            },
            generationConfig = new
            {
                responseMimeType = "application/json",
                responseSchema = BuildResponseSchema(),
                temperature = 0,
                thinkingConfig = new
                {
                    thinkingLevel = _thinkingLevel
                }
            }
        };
    }

    /// <summary>
    /// Declared Gemini response schema. Parameters are an array of name/value
    /// pairs because Gemini's schema subset does not support free-form maps.
    /// </summary>
    private static object BuildResponseSchema()
    {
        return new
        {
            type = "OBJECT",
            properties = new
            {
                intents = new
                {
                    type = "ARRAY",
                    maxItems = 5,
                    items = new
                    {
                        type = "OBJECT",
                        properties = new
                        {
                            actionType = new { type = "STRING" },
                            target = new { type = "STRING" },
                            parameters = new
                            {
                                type = "ARRAY",
                                items = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        name = new { type = "STRING" },
                                        value = new { type = "STRING" }
                                    },
                                    required = new[] { "name", "value" }
                                }
                            }
                        },
                        required = new[] { "actionType", "target" }
                    }
                }
            },
            required = new[] { "intents" }
        };
    }

    /// <summary>
    /// Accepts either a full generateContent envelope or a bare plan payload.
    /// </summary>
    private static string ExtractPayload(string? responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText))
        {
            throw new CloudPlannerException("Planner response was empty.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(responseText);
        }
        catch (JsonException ex)
        {
            throw new CloudPlannerException("Planner returned malformed JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !IntentGuard.TryGetPropertyIgnoreCase(root, "candidates", out var candidates))
            {
                return responseText;
            }

            if (candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
            {
                throw new CloudPlannerException("Gemini response did not contain a candidate.");
            }

            var builder = new StringBuilder();
            string? functionPayload = null;
            foreach (var candidate in candidates.EnumerateArray())
            {
                if (!IntentGuard.TryGetPropertyIgnoreCase(candidate, "content", out var content) ||
                    !IntentGuard.TryGetPropertyIgnoreCase(content, "parts", out var parts) ||
                    parts.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    // Thinking models may emit reasoning parts; they are not
                    // the plan and must not be concatenated into the payload.
                    if (IntentGuard.TryGetPropertyIgnoreCase(part, "thought", out var thought) &&
                        thought.ValueKind == JsonValueKind.True)
                    {
                        continue;
                    }

                    if (IntentGuard.TryGetPropertyIgnoreCase(part, "functionCall", out var functionCall) &&
                        functionCall.ValueKind == JsonValueKind.Object)
                    {
                        if (IntentGuard.TryGetPropertyIgnoreCase(functionCall, "args", out var args))
                        {
                            functionPayload = args.ValueKind == JsonValueKind.String
                                ? args.GetString()
                                : args.GetRawText();
                        }
                    }

                    if (IntentGuard.TryGetPropertyIgnoreCase(part, "text", out var text) &&
                        text.ValueKind == JsonValueKind.String)
                    {
                        builder.Append(text.GetString());
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(functionPayload))
            {
                return functionPayload;
            }

            if (builder.Length == 0)
            {
                throw new CloudPlannerException("Gemini response did not contain model text.");
            }

            return builder.ToString();
        }
    }
}
