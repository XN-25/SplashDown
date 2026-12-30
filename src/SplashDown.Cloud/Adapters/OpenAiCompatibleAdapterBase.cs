using System.Text;
using System.Text.Json;
using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Shared OpenAI-compatible chat-completions adapter. Groq uses this wire
/// format. Video is never attached: these providers declare
/// <c>SupportsVideo = false</c>, so <see cref="ProviderAdapterBase.SelectVideo"/>
/// always returns null and the body only carries screenshots when the adapter
/// declares image support.
/// </summary>
public abstract class OpenAiCompatibleAdapterBase : ProviderAdapterBase
{
    protected const string FunctionName = "splashdown_plan";

    protected OpenAiCompatibleAdapterBase(
        string providerId,
        ProviderCapabilities capabilities,
        ICloudTransport transport,
        ProviderEndpoint endpoint,
        ISecretStore? secretStore,
        IRunLogSink? runLog = null)
        : base(providerId, capabilities, transport, endpoint, secretStore, runLog)
    {
    }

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
                throw new CloudPlannerException($"{DisplayName} API key is not configured.");
            }

            var video = SelectVideo(request);
            var body = SafeJson.Serialize(
                await BuildRequestBodyAsync(SafeJson.Sanitize(request), ct).ConfigureAwait(false));
            LogOutgoingRequest(request, "intents[actionType,target,parameters]");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (apiKey is not null)
            {
                headers["Authorization"] = $"Bearer {apiKey}";
            }

            var endpoint = new Uri($"{Endpoint.BaseUrl.TrimEnd('/')}/chat/completions");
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

    /// <summary>Hard cap on screenshots attached to one request.</summary>
    protected virtual int MaxScreenshots => int.MaxValue;

    /// <summary>
    /// Hook for provider/model-specific request fields (for example Groq's
    /// Qwen reasoning effort). Default leaves the OpenAI-compatible body intact.
    /// </summary>
    protected virtual void AddExtraRequestFields(
        IDictionary<string, object> body,
        PlannerRequest request)
    {
    }

    private async Task<Dictionary<string, object>> BuildRequestBodyAsync(
        PlannerRequest request,
        CancellationToken ct)
    {
        var content = new List<object>
        {
            new { type = "text", text = BuildAdapterUserText(request) }
        };

        if (Capabilities.SupportsImages)
        {
            foreach (var screenshot in request.Screenshots.Take(MaxScreenshots))
            {
                if (screenshot is null or { Length: 0 })
                {
                    continue;
                }
                var (bytes, mimeType) = await ScreenshotCompressor
                    .EncodeForDecisionAsync(screenshot, ct)
                    .ConfigureAwait(false);
                content.Add(new
                {
                    type = "image_url",
                    image_url = new { url = $"data:{mimeType};base64,{Convert.ToBase64String(bytes)}" }
                });
            }
        }

        var schema = BuildPlanSchema();

        var body = new Dictionary<string, object>
        {
            ["model"] = Endpoint.Model,
            ["messages"] = new object[]
            {
                new { role = "system", content = AdapterSystemInstructions },
                new { role = "user", content }
            },
            ["tools"] = new object[]
            {
                new
                {
                    type = "function",
                    function = new
                    {
                        name = FunctionName,
                        description =
                            "Return structured SplashDown action intents grounded in the UI element map.",
                        parameters = schema
                    }
                }
            },
            ["tool_choice"] = new
            {
                type = "function",
                function = new { name = FunctionName }
            },
            ["response_format"] = new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = FunctionName,
                    strict = true,
                    schema
                }
            },
            ["temperature"] = 0
        };
        AddExtraRequestFields(body, request);
        return body;
    }

    private static object BuildPlanSchema()
    {
        return new
        {
            type = "object",
            properties = new
            {
                answer = new
                {
                    type = new[] { "string", "null" }
                },
                intents = new
                {
                    type = "array",
                    maxItems = 5,
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            actionType = new { type = "string" },
                            target = new { type = "string" },
                            parameters = new
                            {
                                type = "array",
                                items = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        name = new { type = "string" },
                                        value = new { type = "string" }
                                    },
                                    required = new[] { "name", "value" },
                                    additionalProperties = false
                                }
                            }
                        },
                        required = new[] { "actionType", "target", "parameters" },
                        additionalProperties = false
                    }
                }
            },
            required = new[] { "intents", "answer" },
            additionalProperties = false
        };
    }

    /// <summary>
    /// Pulls the structured plan out of a chat-completions response, preferring
    /// the declared function call and falling back to JSON content.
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
                !IntentGuard.TryGetPropertyIgnoreCase(root, "choices", out var choices))
            {
                // Already a plan payload (used by tests and simple gateways).
                return responseText;
            }

            if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                throw new CloudPlannerException("Planner response did not contain a choice.");
            }

            if (!IntentGuard.TryGetPropertyIgnoreCase(choices[0], "message", out var message) ||
                message.ValueKind != JsonValueKind.Object)
            {
                throw new CloudPlannerException("Planner response did not contain a message.");
            }

            if (IntentGuard.TryGetPropertyIgnoreCase(message, "tool_calls", out var toolCalls) &&
                toolCalls.ValueKind == JsonValueKind.Array)
            {
                foreach (var toolCall in toolCalls.EnumerateArray())
                {
                    if (!IntentGuard.TryGetPropertyIgnoreCase(toolCall, "function", out var function))
                    {
                        continue;
                    }

                    var arguments = IntentGuard.ReadStringProperty(function, "arguments");
                    if (!string.IsNullOrWhiteSpace(arguments))
                    {
                        return arguments;
                    }
                }
            }

            if (IntentGuard.TryGetPropertyIgnoreCase(message, "content", out var content))
            {
                var text = ReadContentText(content);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }

            throw new CloudPlannerException("Planner response did not contain a tool call or content.");
        }
    }

    private static string? ReadContentText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var builder = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object &&
                IntentGuard.TryGetPropertyIgnoreCase(part, "text", out var text) &&
                text.ValueKind == JsonValueKind.String)
            {
                builder.Append(text.GetString());
            }
        }

        return builder.Length > 0 ? builder.ToString() : null;
    }
}
