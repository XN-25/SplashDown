using System.Text.Json;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Groq <c>openai/gpt-oss-120b</c> text-only App-API sequence planner. Given a
/// natural-language task and the compact cached App API action list, returns
/// a strict-json_schema ordered list of at most 12 app actions, or <c>null</c>
/// safely on missing key / HTTP / timeout / parse failures.
/// </summary>
public sealed class GroqAppAgentClient : IAppAgentPlanner
{
    public const string ModelId = "openai/gpt-oss-120b";
    public const string DefaultHost = "api.groq.com";
    public const int MaxTokens = 850;
    public const int TimeoutSeconds = 12;
    public const int MaxSteps = 12;

    private const string SystemPrompt =
        "You are an App API sequence specialist. Given a task and the active app's compact App API action list, plan a short ordered sequence of actions that completes the task in one pass. " +
        "Use ONLY action names listed in the App API context; never invent or use any action absent from the App API. " +
        "Use the exact action names in the exact order they must run, and set text to \"\" when the action needs no text. " +
        "For uia_type actions set text to the exact value to enter. For hotkey and uia_click actions use an empty text string. " +
        "Repeat an action when the task requires it (for example pressing the same key twice). " +
        "Plan at most 12 steps. " +
        "If the listed actions can complete the task, set done=true and fill steps in execution order. " +
        "If required actions are missing from the App API, set done=false, steps=[], and explain the missing action in summary. " +
        "JSON: {done, summary, steps:[{action, text}]}. " +
        "For calculator input tasks, start with 'clear' if available in the App API so leftover digits do not corrupt the calculation. ";

    private readonly ICloudTransport _transport;
    private readonly ISecretStore? _secretStore;
    private readonly ProviderEndpoint _endpoint;
    private readonly IRunLogSink? _runLog;

    public GroqAppAgentClient(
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

    public async Task<AppAgentPlan?> PlanAsync(
        string task,
        AppApiSpec spec,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(task) || spec is null)
        {
            return null;
        }

        string? apiKey;
        try { apiKey = _secretStore?.GetApiKey(); }
        catch { return null; }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return null;
        }

        var actionLines = new List<string>();
        if (spec.Actions is not null)
        {
            foreach (var action in spec.Actions)
            {
                if (action is null)
                {
                    continue;
                }

                var name = (action.Name ?? string.Empty).Trim();
                if (name.Length == 0)
                {
                    continue;
                }

                actionLines.Add(
                    $"{name}|{(action.Kind ?? string.Empty).Trim()}|{Compact(action.Description)}");
            }
        }

        if (actionLines.Count == 0)
        {
            return null;
        }

        var model = string.IsNullOrWhiteSpace(_endpoint.Model) ? ModelId : _endpoint.Model;
        var endpoint = new Uri($"{_endpoint.BaseUrl.TrimEnd('/')}/chat/completions");
        var userContent =
            $"Task: {task.Trim()}\n" +
            $"App: {(spec.App ?? string.Empty).Trim()}\n" +
            "App API actions (name|kind|description):\n" +
            string.Join("\n", actionLines);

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
                    name = "app_agent_plan",
                    strict = true,
                    schema = new
                    {
                        type = "object",
                        additionalProperties = false,
                        required = new[] { "done", "summary", "steps" },
                        properties = new
                        {
                            done = new { type = "boolean" },
                            summary = new { type = "string" },
                            steps = new
                            {
                                type = "array",
                                maxItems = MaxSteps,
                                items = new
                                {
                                    type = "object",
                                    additionalProperties = false,
                                    required = new[] { "action", "text" },
                                    properties = new
                                    {
                                        action = new { type = "string" },
                                        text = new { type = "string" }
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
            var plan = ParsePlan(responseText);
            if (plan is not null)
            {
                _runLog?.Log(
                    "app-agent-plan",
                    $"app={(spec.App ?? string.Empty).Trim()} done={plan.Done} steps={plan.Steps.Count} model={model}");
            }

            return plan;
        }
        catch
        {
            return null;
        }
    }

    private static AppAgentPlan? ParsePlan(string? response)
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

            using var planDoc = JsonDocument.Parse(content);
            var planRoot = planDoc.RootElement;
            if (planRoot.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var done = planRoot.TryGetProperty("done", out var doneProp) &&
                       doneProp.ValueKind == JsonValueKind.True;
            var summary = planRoot.TryGetProperty("summary", out var summaryProp) &&
                          summaryProp.ValueKind == JsonValueKind.String
                ? summaryProp.GetString()?.Trim() ?? string.Empty
                : string.Empty;

            var steps = new List<AppAgentStep>();
            if (planRoot.TryGetProperty("steps", out var stepsProp) &&
                stepsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in stepsProp.EnumerateArray())
                {
                    if (steps.Count >= MaxSteps)
                    {
                        break;
                    }

                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var action = item.TryGetProperty("action", out var actionProp) &&
                                 actionProp.ValueKind == JsonValueKind.String
                        ? actionProp.GetString()?.Trim() ?? string.Empty
                        : string.Empty;
                    var text = item.TryGetProperty("text", out var textProp) &&
                               textProp.ValueKind == JsonValueKind.String
                        ? textProp.GetString()?.Trim() ?? string.Empty
                        : string.Empty;
                    steps.Add(new AppAgentStep(action, text));
                }
            }

            return new AppAgentPlan(done, summary, steps);
        }
        catch
        {
            return null;
        }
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
