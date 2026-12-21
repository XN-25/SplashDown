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
        "You receive the user's goal, the actions already completed, a UI element map (id, name, control type, bounding box) and a screenshot of the CURRENT screen. " +
        "Return the NEXT action(s) toward the goal given the current screen and the completed-steps history; do not repeat an action already listed as completed. " +
        "For an actionable command you MUST return at least one concrete intent in the \"intents\" array that makes progress toward the goal; never return an empty intents array for an actionable command. " +
        "When the goal is achieved (or cannot be acted on from this screen), return a short natural-language confirmation instead of more intents. " +
        "Each intent has actionType, target and optional parameters. target MUST be an element Id from the UI element map. Never return raw screen coordinates. " +
        "Never return shell commands or shell text; use only structured action intents. " +
        "Example: goal \"click the Save button\" with element map [{\"id\":\"btn-save\",\"name\":\"Save\",\"controlType\":\"Button\"}] -> " +
        "{\"intents\":[{\"actionType\":\"click_element\",\"target\":\"btn-save\",\"parameters\":[]}]}. " +
        "After the button is clicked, the next call includes history [\"click_element btn-save\"] and you should return a confirmation like \"Saved.\".";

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

        EndpointPairing.Validate(providerId, endpoint);

        ProviderId = providerId;
        Capabilities = capabilities;
        Transport = transport;
        Endpoint = endpoint;
        SecretStore = secretStore;
        RunLog = runLog;
    }

    public string ProviderId { get; }

    public string Model => Endpoint.Model;

    /// <summary>Host this adapter is allowed to talk to (logged for proof).</summary>
    public string BaseUrlHost => new Uri(Endpoint.BaseUrl, UriKind.Absolute).Host;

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
        var history = request.History is { Count: > 0 }
            ? string.Join("; ", request.History)
            : "(none)";
        return $"User goal: {request.UserCommand}\n" +
               $"Completed steps: {history}\n" +
               $"UI element map: {elementMapJson}";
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
            $"provider={ProviderId} model={Endpoint.Model}{thinking} host={BaseUrlHost} " +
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

        // A diagnostic ping only needs a parseable HTTP 200 reply: an empty
        // plan is not an error there.
        if (request.IsDiagnosticPing)
        {
            var pingIntents = IntentGuard.TryParseIntents(payload, request.Grounding, out _);
            if (pingIntents.Count > 0 || PlannerText.IsAnswer(payload))
            {
                return new PlannerResponse(pingIntents, usedVideo, payload);
            }

            RunLog?.Log(
                $"provider:{ProviderId}",
                $"provider={ProviderId} model={Endpoint.Model} ping=connected-empty-reply");
            return new PlannerResponse(Array.Empty<ActionIntent>(), usedVideo, null);
        }

        RunLog?.Log(
            $"provider:{ProviderId}",
            $"provider={ProviderId} model={Endpoint.Model} unusable-reply " +
            $"reason=\"{failureReason}\"");
        throw new CloudPlannerException(
            failureReason ?? "The planner reply didn't contain a usable action.");
    }
}
