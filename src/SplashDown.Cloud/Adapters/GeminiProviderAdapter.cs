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

    public const string TiebreakModelId = "gemini-3.5-flash-lite";

    private const string TiebreakSystemInstruction =
        "You are a strict but practical visual completion tiebreaker for SplashDown, a Windows desktop assistant. " +
        "Look at the AFTER screenshot and the completed steps. Decide whether the ENTIRE user goal is visibly achieved. " +
        "Treat a cleared chat input with the message shown in the thread or listed in completed steps as submitted. " +
        "Return ONLY concise JSON with shape {\"achieved\": true|false, \"missing\": \"short specific missing step or empty\"}.";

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

    /// <summary>
    /// Direct low-thinking visual tiebreaker on the adapter's configured
    /// endpoint/model (gemini-3.5-flash-lite in production). Returns
    /// <c>(true, null)</c> when achieved; otherwise <c>(false, missing)</c>
    /// with the model's concise missing-step reason when provided.
    /// </summary>
    public async Task<(bool Achieved, string? MissingReason)> VerifyGoalTiebreakAsync(
        string goal,
        byte[] afterImage,
        IReadOnlyList<string>? completedSteps,
        string? assistantAnswer = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureModelConfigured();

        var apiKey = ReadApiKey();
        if (SecretStore is not null && apiKey is null)
        {
            throw new CloudPlannerException("Gemini API key is not configured.");
        }

        var steps = completedSteps is { Count: > 0 }
            ? string.Join("; ", completedSteps)
            : "(none)";
        var answerLine = string.IsNullOrWhiteSpace(assistantAnswer)
            ? string.Empty
            : $"Assistant answer delivered: \"{assistantAnswer.Trim()}\"\n";
        var prompt =
            $"User goal: {goal ?? string.Empty}\n" +
            $"Completed steps: {steps}\n" +
            answerLine +
            "Decide from the AFTER screenshot whether the ENTIRE user goal is achieved. " +
            "A cleared chat input with the message shown in the thread or listed in Completed steps counts as submitted. " +
            "Return concise JSON: {\"achieved\":true|false,\"missing\":\"short specific missing step, or empty when achieved\"}.";

        var parts = new List<object>
        {
            new { text = prompt }
        };
        if (afterImage is { Length: > 0 })
        {
            parts.Add(new
            {
                inlineData = new
                {
                    mimeType = "image/png",
                    data = Convert.ToBase64String(afterImage)
                }
            });
        }

        var body = SafeJson.Serialize(new
        {
            systemInstruction = new
            {
                parts = new[] { new { text = TiebreakSystemInstruction } }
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
                responseSchema = new
                {
                    type = "OBJECT",
                    properties = new
                    {
                        achieved = new { type = "BOOLEAN" },
                        missing = new { type = "STRING" }
                    },
                    required = new[] { "achieved", "missing" }
                },
                temperature = 0,
                thinkingConfig = new
                {
                    thinkingLevel = _thinkingLevel
                }
            }
        });

        RunLog?.Log(
            $"provider:{ProviderId}",
            $"provider={ProviderId} model={Endpoint.Model} phase=tiebreaker " +
            $"thinking_level={_thinkingLevel} steps={completedSteps?.Count ?? 0} " +
            "screenshot=attached-bytes-omitted");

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
        var payload = ExtractPayload(responseText);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException ex)
        {
            throw new CloudPlannerException("Tiebreaker returned malformed JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !IntentGuard.TryGetPropertyIgnoreCase(root, "achieved", out var achievedElement))
            {
                throw new CloudPlannerException("Tiebreaker response did not contain achieved.");
            }

            bool achieved;
            if (achievedElement.ValueKind == JsonValueKind.True)
            {
                achieved = true;
            }
            else if (achievedElement.ValueKind == JsonValueKind.False)
            {
                achieved = false;
            }
            else if (achievedElement.ValueKind == JsonValueKind.String)
            {
                var text = achievedElement.GetString()?.Trim() ?? string.Empty;
                achieved = text.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                           text.Equals("yes", StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                throw new CloudPlannerException("Tiebreaker response had an invalid achieved value.");
            }

            if (achieved)
            {
                return (true, null);
            }

            string? missing = null;
            if (IntentGuard.TryGetPropertyIgnoreCase(root, "missing", out var missingElement) &&
                missingElement.ValueKind == JsonValueKind.String)
            {
                var value = missingElement.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    missing = value;
                }
            }

            return (false, missing);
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
            if (screenshot is null or { Length: 0 })
            {
                continue;
            }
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
                answer = new { type = "STRING" },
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
