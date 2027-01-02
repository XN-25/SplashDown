using System.Text;
using System.Text.Json;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;
using SplashDown.Screen;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Groq <c>openai/gpt-oss-120b</c> text-only UIA App-API compiler. Sends a
/// compact UIA element summary (no screenshots) with a strict json_schema
/// response and returns a validated, cached-ready <see cref="AppApiSpec"/>,
/// or <c>null</c> safely on missing key / HTTP / timeout / parse failures.
/// </summary>
public sealed class GroqAppApiCompiler : IAppApiCompiler
{
    public const string ModelId = "openai/gpt-oss-120b";
    public const string DefaultHost = "api.groq.com";
    public const int MaxTokens = 1800;
    public const int TimeoutSeconds = 12;
    public const int MaxSummaryElements = 90;
    public const int MaxActions = 24;

    private static readonly HashSet<string> BlockedHotkeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "alt+f4",
        "ctrl+w",
        "ctrl+shift+w",
        "del",
        "delete"
    };

    private static readonly HashSet<string> ValidKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "hotkey",
        "uia_click",
        "uia_type"
    };

    private const string SystemPrompt =
        "You compile a compact App API for one Windows desktop app from its UIA controls. " +
        "Control lines are id|name|help|type|key. " +
        "Return at most 24 actions. Each action name is lowercase snake_case (e.g. find, replace, save, play_pause). " +
        "Kinds: hotkey (set keys only, other fields empty), uia_click (set target_id/target_name/control_type from one control line), uia_type (same, for editable controls). " +
        "Use empty strings for unused fields. Prefer real accelerator keys shown in the key field for hotkey actions. " +
        "Never emit alt+f4, ctrl+w, ctrl+shift+w, del or delete. " +
        "Ignore generic OS window chrome (System Menu Bar, Minimize, Maximize, Close, title bar); use action slots only for real app controls. " +
        "Keep description ultra-short (2-4 words, e.g. 'Press 1', 'Equals') and prioritize core operators/actions (equals, square, clear, add, subtract, multiply, divide, play_pause, save, find) alongside key digits so all 24 actions fit within budget. " +
        "Only use target ids/names that appear in the control lines. " +
        "JSON: {actions:[{name,kind,keys,target_id,target_name,control_type,description}]}.";

    private readonly ICloudTransport _transport;
    private readonly ISecretStore? _secretStore;
    private readonly ProviderEndpoint _endpoint;
    private readonly IRunLogSink? _runLog;

    public GroqAppApiCompiler(
        ICloudTransport transport,
        ProviderEndpoint? endpoint = null,
        ISecretStore? secretStore = null,
        IRunLogSink? runLog = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _secretStore = secretStore;
        _endpoint = ResolveEndpoint(endpoint);
        EndpointPairing.Validate("groq", _endpoint);
        _runLog = runLog;
    }

    private static ProviderEndpoint ResolveEndpoint(ProviderEndpoint? endpoint)
    {
        return endpoint ?? ProviderConfig.Default.Get("groq") with { Model = ModelId };
    }

    public async Task<AppApiSpec?> CompileAsync(
        string processName,
        IReadOnlyList<UIElement> grounding,
        CancellationToken ct)
    {
        string? apiKey;
        try { apiKey = _secretStore?.GetApiKey(); }
        catch { return null; }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return null;
        }

        var summary = BuildSummary(grounding);
        if (summary.Count == 0)
        {
            return null;
        }

        var app = (processName ?? string.Empty).Trim();
        var model = string.IsNullOrWhiteSpace(_endpoint.Model) ? ModelId : _endpoint.Model;
        var endpoint = new Uri($"{_endpoint.BaseUrl.TrimEnd('/')}/chat/completions");

        var userContent = $"App: {app}\nControls (id|name|help|type|key):\n{string.Join("\n", summary)}";
        var requestBody = SafeJson.Serialize(new
        {
            model,
            temperature = 0,
            max_tokens = MaxTokens,
            reasoning_effort = "low",
            response_format = new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = "app_api_spec",
                    strict = true,
                    schema = new
                    {
                        type = "object",
                        additionalProperties = false,
                        required = new[] { "actions" },
                        properties = new
                        {
                            actions = new
                            {
                                type = "array",
                                maxItems = MaxActions,
                                items = new
                                {
                                    type = "object",
                                    additionalProperties = false,
                                    required = new[] { "name", "kind", "keys", "target_id", "target_name", "control_type", "description" },
                                    properties = new
                                    {
                                        name = new { type = "string" },
                                        kind = new { type = "string" },
                                        keys = new { type = "string" },
                                        target_id = new { type = "string" },
                                        target_name = new { type = "string" },
                                        control_type = new { type = "string" },
                                        description = new { type = "string" }
                                    }
                                }
                            }
                        }
                    }
                }
            },
            messages = new object[]
            {
                new { role = "system", content = SystemPrompt },
                new { role = "user", content = userContent }
            }
        });

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = $"Bearer {apiKey.Trim()}"
        };

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
            var responseText = await _transport.SendAsync(
                new ProviderHttpRequest("groq", endpoint, requestBody, headers),
                cts.Token).ConfigureAwait(false);
            var spec = ParseSpec(app, responseText);
            if (spec is not null)
            {
                _runLog?.Log("app-api", $"compiled app={app} actions={spec.Actions.Count} model={model}");
            }

            return spec;
        }
        catch
        {
            return null;
        }
    }

    internal static List<string> BuildSummary(IReadOnlyList<UIElement>? grounding)
    {
        var lines = new List<string>();
        if (grounding is null)
        {
            return lines;
        }

        var chromeLines = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in grounding)
        {
            if (lines.Count >= MaxSummaryElements)
            {
                break;
            }

            if (element is null)
            {
                continue;
            }

            var id = (element.Id ?? string.Empty).Trim();
            var name = Compact(element.Name);
            var help = element is GroundedElement grounded ? Compact(grounded.HelpText) : string.Empty;
            if (id.Length == 0 || (name.Length == 0 && help.Length == 0))
            {
                continue;
            }

            if (!seen.Add(id))
            {
                continue;
            }

            var key = element is GroundedElement withKey ? Compact(withKey.AcceleratorKey) : string.Empty;
            var line = $"{id}|{name}|{help}|{(element.ControlType ?? string.Empty).Trim()}|{key}";
            if (IsGenericWindowChrome(id, name))
            {
                chromeLines.Add(line);
                continue;
            }

            lines.Add(line);
        }

        foreach (var chromeLine in chromeLines)
        {
            if (lines.Count >= MaxSummaryElements)
            {
                break;
            }

            lines.Add(chromeLine);
        }

        return lines;
    }

    private static readonly HashSet<string> GenericWindowChromeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SystemMenuBar",
        "Minimize",
        "Maximize",
        "Close",
        "TitleBar"
    };

    private static bool IsGenericWindowChrome(string id, string name)
    {
        return GenericWindowChromeNames.Contains(id.Replace(" ", string.Empty)) ||
               GenericWindowChromeNames.Contains(name.Replace(" ", string.Empty));
    }

    private static AppApiSpec? ParseSpec(string app, string? response)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            var content = response;
            if (root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (first.TryGetProperty("message", out var message) &&
                    message.TryGetProperty("content", out var contentProp))
                {
                    content = contentProp.GetString() ?? response;
                }
            }

            using var specDoc = JsonDocument.Parse(content);
            var specRoot = specDoc.RootElement;
            var actions = new List<AppApiAction>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (specRoot.TryGetProperty("actions", out var actionsProp) &&
                actionsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in actionsProp.EnumerateArray())
                {
                    if (actions.Count >= MaxActions)
                    {
                        break;
                    }

                    var action = ParseAction(item);
                    if (action is null || !seenNames.Add(action.Name))
                    {
                        continue;
                    }

                    actions.Add(action);
                }
            }

            return new AppApiSpec(app, actions, DateTimeOffset.UtcNow);
        }
        catch
        {
            return null;
        }
    }

    private static AppApiAction? ParseAction(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var name = NormalizeActionName(GetString(item, "name"));
        var kind = GetString(item, "kind").Trim().ToLowerInvariant();
        if (name.Length == 0 || !ValidKinds.Contains(kind))
        {
            return null;
        }

        var keys = NormalizeCombo(GetString(item, "keys"));
        var targetId = GetString(item, "target_id").Trim();
        var targetName = GetString(item, "target_name").Trim();
        var controlType = GetString(item, "control_type").Trim();
        var description = GetString(item, "description").Trim();

        if (kind == "hotkey")
        {
            if (keys.Length == 0 || BlockedHotkeys.Contains(keys))
            {
                return null;
            }
        }
        else if (targetId.Length == 0 && targetName.Length == 0)
        {
            return null;
        }

        return new AppApiAction(name, kind, keys, targetId, targetName, controlType, description);
    }

    internal static string NormalizeActionName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        var lastWasUnderscore = true;
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(ch);
                lastWasUnderscore = false;
            }
            else if (!lastWasUnderscore)
            {
                builder.Append('_');
                lastWasUnderscore = true;
            }
        }

        var name = builder.ToString().Trim('_');
        return name.Length <= 40 ? name : name[..40].TrimEnd('_');
    }

    internal static string NormalizeCombo(string? rawCombo)
    {
        if (string.IsNullOrWhiteSpace(rawCombo))
        {
            return string.Empty;
        }

        var parts = rawCombo
            .Split(['+', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.ToLowerInvariant() switch
            {
                "control" => "ctrl",
                "return" => "enter",
                "escape" => "esc",
                var other => other
            })
            .ToArray();
        return parts.Length == 0 ? string.Empty : string.Join('+', parts);
    }

    private static string GetString(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static string Compact(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
