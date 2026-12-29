using System.Text;
using System.Text.Json;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Lightweight direct Gemini request used to discover shortcut names. This
/// intentionally stays outside the action planner and its intents schema.
/// </summary>
public sealed class GeminiShortcutDiscoveryClient
{
    public const string ModelId = "gemini-3.5-flash-lite";
    public const string SystemInstruction =
        "Return ONLY a flat JSON object mapping short action labels to lowercase Windows keyboard shortcuts (e.g. {\"Save\":\"ctrl+s\",\"Find\":\"ctrl+f\"}). No prose, no intents array.";

    private const string EndpointBase = "https://generativelanguage.googleapis.com/v1beta/models";
    private readonly HttpClient? _httpClient;
    private readonly ICloudTransport? _transport;
    private readonly ISecretStore? _secretStore;

    public GeminiShortcutDiscoveryClient(HttpClient httpClient, ISecretStore? secretStore)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _secretStore = secretStore;
    }

    public GeminiShortcutDiscoveryClient(ICloudTransport transport, ISecretStore? secretStore)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _secretStore = secretStore;
    }

    public async Task<IReadOnlyDictionary<string, string>> DiscoverAsync(
        string processName,
        CancellationToken ct = default)
    {
        var empty = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? apiKey;
        try
        {
            apiKey = _secretStore?.GetApiKey();
        }
        catch
        {
            return empty;
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return empty;
        }

        var requestBody = SafeJson.Serialize(new
        {
            systemInstruction = new
            {
                parts = new[] { new { text = SystemInstruction } }
            },
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new[]
                    {
                        new
                        {
                            text = $"List up to 8 safe, common keyboard shortcuts for the Windows app '{processName}'. Exclude alt+f4, ctrl+w, ctrl+shift+w, and delete."
                        }
                    }
                }
            },
            generationConfig = new
            {
                responseMimeType = "application/json",
                maxOutputTokens = 256,
                thinkingConfig = new { thinkingLevel = "low" }
            }
        });

        try
        {
            var endpoint = new Uri($"{EndpointBase}/{ModelId}:generateContent");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["x-goog-api-key"] = apiKey.Trim()
            };
            if (_transport is not null)
            {
                var responseText = await _transport.SendAsync(
                        new ProviderHttpRequest("gemini", endpoint, requestBody, headers),
                        ct)
                    .ConfigureAwait(false);
                return ParseShortcuts(responseText);
            }

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                endpoint)
            {
                Content = new StringContent(requestBody, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey.Trim());
            using var response = await _httpClient!.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return empty;
            }

            return ParseShortcuts(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch
        {
            // Discovery is opportunistic and must never fail a user turn.
            return empty;
        }
    }

    private static IReadOnlyDictionary<string, string> ParseShortcuts(string? response)
    {
        var empty = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(response))
        {
            return empty;
        }

        var text = ExtractCandidateText(response) ?? response;
        text = text.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstLine = text.IndexOf('\n');
            var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (firstLine >= 0 && lastFence > firstLine)
            {
                text = text[(firstLine + 1)..lastFence].Trim();
            }
        }

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return empty;
        }

        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)]);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return empty;
            }

            var shortcuts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(property.Name) ||
                    string.IsNullOrWhiteSpace(property.Value.GetString()))
                {
                    continue;
                }

                shortcuts[property.Name.Trim()] = property.Value.GetString()!.Trim();
                if (shortcuts.Count >= 8)
                {
                    break;
                }
            }

            return shortcuts;
        }
        catch (JsonException)
        {
            return empty;
        }
    }

    private static string? ExtractCandidateText(string response)
    {
        try
        {
            using var document = JsonDocument.Parse(response);
            if (!document.RootElement.TryGetProperty("candidates", out var candidates) ||
                candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0 ||
                !candidates[0].TryGetProperty("content", out var content) ||
                !content.TryGetProperty("parts", out var parts) ||
                parts.ValueKind != JsonValueKind.Array)
            {
                return response;
            }

            return string.Join(
                string.Empty,
                parts.EnumerateArray()
                    .Where(part => part.TryGetProperty("text", out _))
                    .Select(part => part.GetProperty("text").GetString() ?? string.Empty));
        }
        catch (JsonException)
        {
            return response;
        }
    }
}
