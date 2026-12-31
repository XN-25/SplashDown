using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SplashDown.Cloud.Live;

/// <summary>
/// Pure JSON builder/parser for the Gemini Live BidiGenerateContent protocol.
/// No network or credentials are involved, so every shape is unit-testable.
/// </summary>
public static class GeminiLiveProtocol
{
    public static string BuildSetupMessage(GeminiLiveOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var model = (options.Model ?? string.Empty).Trim();
        if (model.Length == 0)
        {
            model = GeminiLiveOptions.DefaultModel;
        }

        if (!model.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
        {
            model = "models/" + model;
        }

        var setup = new JsonObject
        {
            ["model"] = model,
            ["generationConfig"] = new JsonObject
            {
                ["responseModalities"] = JsonSerializer.SerializeToNode(options.ResponseModalities),
                ["mediaResolution"] = "MEDIA_RESOLUTION_HIGH"
            }
        };

        if (options.EnableOutputTranscription)
        {
            setup["outputAudioTranscription"] = new JsonObject();
        }

        if (options.EnableInputTranscription)
        {
            setup["inputAudioTranscription"] = new JsonObject();
        }

        setup["contextWindowCompression"] = new JsonObject
        {
            ["slidingWindow"] = new JsonObject()
        };

        if (!string.IsNullOrWhiteSpace(options.SystemInstruction))
        {
            setup["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(
                    new JsonObject { ["text"] = options.SystemInstruction })
            };
        }

        if (options.Tools.Count > 0)
        {
            var declarations = new JsonArray();
            foreach (var tool in options.Tools)
            {
                if (tool is null || string.IsNullOrWhiteSpace(tool.Name))
                {
                    continue;
                }

                var declaration = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description ?? string.Empty
                };
                if (tool.ParametersSchema is not null)
                {
                    declaration["parameters"] =
                        JsonSerializer.SerializeToNode(tool.ParametersSchema);
                }

                declarations.Add(declaration);
            }

            if (declarations.Count > 0)
            {
                setup["tools"] = new JsonArray(
                    new JsonObject { ["functionDeclarations"] = declarations });
            }
        }

        return new JsonObject { ["setup"] = setup }.ToJsonString();
    }

    public static string BuildClientTextMessage(string text, bool turnComplete = true)
    {
        ArgumentNullException.ThrowIfNull(text);
        return JsonSerializer.Serialize(new
        {
            clientContent = new
            {
                turns = new[]
                {
                    new
                    {
                        role = "user",
                        parts = new[] { new { text } }
                    }
                },
                turnComplete
            }
        });
    }

    public static string BuildRealtimeTextMessage(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return JsonSerializer.Serialize(new { realtimeInput = new { text } });
    }

    public static string BuildVideoFrameMessage(
        byte[] imageBytes,
        string mimeType = "image/jpeg")
    {
        if (imageBytes is null || imageBytes.Length == 0)
        {
            throw new ArgumentException("Image bytes must not be empty.", nameof(imageBytes));
        }

        if (string.IsNullOrWhiteSpace(mimeType))
        {
            throw new ArgumentException("Mime type must not be blank.", nameof(mimeType));
        }

        return JsonSerializer.Serialize(new
        {
            realtimeInput = new
            {
                video = new
                {
                    mimeType,
                    data = Convert.ToBase64String(imageBytes)
                }
            }
        });
    }

    public static string BuildAudioInputMessage(
        byte[] pcmBytes,
        string mimeType = "audio/pcm;rate=16000")
    {
        if (pcmBytes is null || pcmBytes.Length == 0)
        {
            throw new ArgumentException("Audio bytes must not be empty.", nameof(pcmBytes));
        }

        if (string.IsNullOrWhiteSpace(mimeType))
        {
            throw new ArgumentException("Mime type must not be blank.", nameof(mimeType));
        }

        return JsonSerializer.Serialize(new
        {
            realtimeInput = new
            {
                audio = new
                {
                    mimeType,
                    data = Convert.ToBase64String(pcmBytes)
                }
            }
        });
    }

    public static string BuildAudioStreamEndMessage()
    {
        return JsonSerializer.Serialize(new
        {
            realtimeInput = new
            {
                audioStreamEnd = true
            }
        });
    }

    public static string BuildToolResponseMessage(IEnumerable<LiveToolResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        var responses = results
            .Where(result => result is not null)
            .Select(result => new
            {
                id = result.Id,
                name = result.Name,
                response = result.Response
            })
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            toolResponse = new
            {
                functionResponses = responses
            }
        });
    }

    public static LiveServerEvent ParseServerEvent(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return new LiveUnknownEvent(json);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new LiveUnknownEvent(json);
            }

            if (TryGetProperty(root, "setupComplete", out _))
            {
                return new LiveSetupComplete();
            }

            if (TryGetProperty(root, "toolCall", out var toolCall))
            {
                return new LiveToolCallEvent(ParseToolCalls(toolCall));
            }

            if (TryGetProperty(root, "toolCallCancellation", out var cancellation))
            {
                return new LiveToolCallCancellationEvent(
                    ParseStringArray(cancellation, "ids"));
            }

            if (TryGetProperty(root, "serverContent", out var serverContent))
            {
                return ParseServerContent(serverContent);
            }

            if (TryGetProperty(root, "goAway", out var goAway))
            {
                return new LiveGoAwayEvent(ReadString(goAway, "timeLeft"));
            }

            return new LiveUnknownEvent(json);
        }
    }

    private static List<LiveToolCall> ParseToolCalls(JsonElement toolCall)
    {
        var calls = new List<LiveToolCall>();
        if (!TryGetProperty(toolCall, "functionCalls", out var functionCalls) ||
            functionCalls.ValueKind != JsonValueKind.Array)
        {
            return calls;
        }

        foreach (var functionCall in functionCalls.EnumerateArray())
        {
            var args = TryGetProperty(functionCall, "args", out var argsElement)
                ? argsElement.Clone()
                : default;
            calls.Add(new LiveToolCall(
                ReadString(functionCall, "id") ?? string.Empty,
                ReadString(functionCall, "name") ?? string.Empty,
                args));
        }

        return calls;
    }

    private static LiveServerContentEvent ParseServerContent(JsonElement serverContent)
    {
        var transcript = TryGetProperty(serverContent, "outputTranscription", out var output)
            ? ReadString(output, "text")
            : null;
        var inputTranscript = TryGetProperty(serverContent, "inputTranscription", out var input)
            ? ReadString(input, "text")
            : null;

        var text = new StringBuilder();
        var hasAudioChunk = false;
        byte[]? audioPcm = null;
        if (TryGetProperty(serverContent, "modelTurn", out var modelTurn) &&
            TryGetProperty(modelTurn, "parts", out var parts) &&
            parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                var partText = ReadString(part, "text");
                if (!string.IsNullOrEmpty(partText))
                {
                    text.Append(partText);
                }

                if (TryGetProperty(part, "inlineData", out var inlineData))
                {
                    var mime = ReadString(inlineData, "mimeType");
                    if (mime?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        hasAudioChunk = true;
                        var encoded = ReadString(inlineData, "data");
                        if (!string.IsNullOrWhiteSpace(encoded))
                        {
                            try
                            {
                                audioPcm = Convert.FromBase64String(encoded);
                            }
                            catch (FormatException)
                            {
                                // Malformed audio payload: keep the event but
                                // never surface partial/garbage PCM.
                                audioPcm = null;
                            }
                        }
                    }
                }
            }
        }

        return new LiveServerContentEvent(
            transcript,
            text.Length > 0 ? text.ToString() : null,
            hasAudioChunk,
            ReadBool(serverContent, "turnComplete"),
            ReadBool(serverContent, "interrupted"),
            ReadString(serverContent, "interactionStatus") ??
            ReadString(serverContent, "interaction_status"),
            inputTranscript,
            audioPcm);
    }

    private static IReadOnlyList<string> ParseStringArray(JsonElement element, string propertyName)
    {
        if (!TryGetProperty(element, propertyName, out var array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        return array
            .EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? string.Empty)
            .ToArray();
    }

    private static bool TryGetProperty(
        JsonElement element,
        string name,
        out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string name)
    {
        return TryGetProperty(element, name, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static bool ReadBool(JsonElement element, string name)
    {
        return TryGetProperty(element, name, out var value) &&
               value.ValueKind is JsonValueKind.True or JsonValueKind.False &&
               value.GetBoolean();
    }
}
