using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Shared adapter plumbing: provider identity, capability gating, grounding
/// serialization and structured-response validation. Derived adapters only own
/// their wire format.
/// </summary>
public abstract class ProviderAdapterBase : IProviderAdapter, IProviderModel
{
    protected const string SystemInstructions =
        "You are SplashDown, a computer-use agent that operates the user's desktop through structured action intents. " +
        "You receive the user's command, a UI element map (id, name, control type, bounding box) and a screenshot of the target window. " +
        "For an actionable command you MUST return at least one concrete intent in the \"intents\" array that makes progress toward the goal; never return an empty intents array for an actionable command. " +
        "If the command cannot be acted on from this screen, return a short natural-language answer instead of an empty plan. " +
        "Each intent has actionType, target and optional parameters. target MUST be an element Id from the UI element map. Never return raw screen coordinates. " +
        "Never return shell commands or shell text; use only structured action intents. " +
        "Example: command \"click the Save button\" with element map [{\"id\":\"btn-save\",\"name\":\"Save\",\"controlType\":\"Button\"}] -> " +
        "{\"intents\":[{\"actionType\":\"click_element\",\"target\":\"btn-save\",\"parameters\":[]}]}.";

    protected ProviderAdapterBase(
        string providerId,
        ProviderCapabilities capabilities,
        ICloudTransport transport,
        ProviderEndpoint endpoint,
        ISecretStore? secretStore,
        IRunLogSink? runLog = null)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            throw new ArgumentException("Provider id must not be empty.", nameof(providerId));
        }

        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(endpoint);

        if (!string.Equals(providerId, endpoint.ProviderId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Endpoint provider '{endpoint.ProviderId}' does not match adapter '{providerId}'.",
                nameof(endpoint));
        }

        ProviderId = providerId;
        Capabilities = capabilities;
        Transport = transport;
        Endpoint = endpoint;
        SecretStore = secretStore;
        RunLog = runLog;
    }

    public string ProviderId { get; }

    public string Model => Endpoint.Model;

    public ProviderCapabilities Capabilities { get; }

    public abstract Task<PlannerResponse> PlanAsync(PlannerRequest request, CancellationToken ct);

    protected ICloudTransport Transport { get; }

    protected ProviderEndpoint Endpoint { get; }

    protected ISecretStore? SecretStore { get; }

    protected IRunLogSink? RunLog { get; }

    protected void EnsureModelConfigured()
    {
        if (string.IsNullOrWhiteSpace(Endpoint.Model))
        {
            throw new CloudPlannerException($"{DisplayName} model is not configured.");
        }
    }

    protected void LogProviderSuccess(PlannerResponse response)
    {
        RunLog?.Log(
            $"provider:{ProviderId}",
            $"provider={ProviderId} model={Endpoint.Model} status=ok " +
            $"intents={response.Intents.Count} " +
            $"types={string.Join(',', response.Intents.Select(intent => intent.ActionType))} " +
            $"usedVideo={response.UsedVideo}");
    }

    protected void LogProviderFailure(Exception exception)
    {
        RunLog?.LogException(
            $"provider:{ProviderId}",
            exception,
            $"provider={ProviderId} model={Endpoint.Model}");
    }

    protected string DisplayName => ProviderId switch
    {
        "gemini" => "Gemini",
        "openrouter" => "OpenRouter",
        "nemotron" => "Nemotron",
        _ => ProviderId
    };

    /// <summary>
    /// Reads the key at call time. A null store means the transport owns
    /// authentication (used by the legacy Gemini-only wiring); an empty key is
    /// a configuration error and never sent.
    /// </summary>
    protected string? ReadApiKey()
    {
        if (SecretStore is null)
        {
            return null;
        }

        var key = SecretStore.GetApiKey();
        return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }

    /// <summary>
    /// Capability gate: only providers that declare video support ever receive
    /// the clip. Non-Gemini adapters always drop it.
    /// </summary>
    protected byte[]? SelectVideo(PlannerRequest request)
    {
        return Capabilities.SupportsVideo ? request.VideoClip : null;
    }

    protected static void ValidateRequest(PlannerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Grounding);
        ArgumentNullException.ThrowIfNull(request.Screenshots);

        if (string.IsNullOrWhiteSpace(request.UserCommand))
        {
            throw new CloudPlannerException("User command must not be empty.");
        }
    }

    protected static string BuildUserText(PlannerRequest request)
    {
        var elementMap = request.Grounding.Select(element =>
        {
            var safe = SafeJson.Sanitize(element);
            return new
            {
                safe.Id,
                safe.Name,
                safe.ControlType,
                safe.BoundingBox
            };
        }).ToList();

        var elementMapJson = SafeJson.Serialize(elementMap);
        return $"User command: {request.UserCommand}\nUI element map: {elementMapJson}";
    }

    /// <summary>
    /// Logs the outgoing planner request shape for diagnostics. Screenshot
    /// bytes and API keys are never included.
    /// </summary>
    protected void LogOutgoingRequest(
        PlannerRequest request,
        string schemaShape,
        string? thinkingLevel = null)
    {
        var command = request.UserCommand ?? string.Empty;
        if (command.Length > 200)
        {
            command = command[..200] + "…";
        }

        var thinking = string.IsNullOrWhiteSpace(thinkingLevel)
            ? string.Empty
            : $" thinking_level={thinkingLevel}";

        RunLog?.Log(
            $"request:{ProviderId}",
            $"provider={ProviderId} model={Endpoint.Model}{thinking} " +
            $"command=\"{command}\" grounding={request.Grounding.Count} " +
            $"screenshots={request.Screenshots.Count} screenshot=attached-bytes-omitted " +
            $"schema={schemaShape} system=\"{SystemInstructions}\"");
    }

    protected PlannerResponse ParsePlannerResponse(
        string? payload,
        PlannerRequest request,
        bool usedVideo)
    {
        var intents = IntentGuard.TryParseIntents(payload, request.Grounding, out var failureReason);
        if (intents.Count > 0)
        {
            return new PlannerResponse(intents, usedVideo, payload);
        }

        // A natural-language reply is an answer, not a failure. Raw JSON is
        // never treated as an answer and never surfaced.
        if (PlannerText.IsAnswer(payload))
        {
            var answer = payload!.Trim();
            RunLog?.Log(
                $"provider:{ProviderId}",
                $"provider={ProviderId} model={Endpoint.Model} answer chars={answer.Length}");
            return new PlannerResponse(Array.Empty<ActionIntent>(), usedVideo, answer);
        }

        RunLog?.Log(
            $"provider:{ProviderId}",
            $"provider={ProviderId} model={Endpoint.Model} unusable-reply " +
            $"reason=\"{failureReason}\"");
        throw new CloudPlannerException(
            failureReason ?? "The planner reply didn't contain a usable action.");
    }
}
