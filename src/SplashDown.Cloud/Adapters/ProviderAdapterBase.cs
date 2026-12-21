using System.Text.Json;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Shared adapter plumbing: provider identity, capability gating, grounding
/// serialization and structured-response validation. Derived adapters only own
/// their wire format.
/// </summary>
public abstract class ProviderAdapterBase : IProviderAdapter
{
    protected const string SystemInstructions =
        "You are SplashDown's cloud planner. " +
        "Choose one or more actions from the UI element map. " +
        "The target must be an element Id from the UI element map. " +
        "Never return raw screen coordinates. Never return shell commands or shell text. " +
        "Use only structured action intents.";

    protected static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    protected ProviderAdapterBase(
        string providerId,
        ProviderCapabilities capabilities,
        ICloudTransport transport,
        ProviderEndpoint endpoint,
        ISecretStore? secretStore)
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
    }

    public string ProviderId { get; }

    public ProviderCapabilities Capabilities { get; }

    public abstract Task<PlannerResponse> PlanAsync(PlannerRequest request, CancellationToken ct);

    protected ICloudTransport Transport { get; }

    protected ProviderEndpoint Endpoint { get; }

    protected ISecretStore? SecretStore { get; }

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
        var elementMap = request.Grounding.Select(element => new
        {
            element.Id,
            element.Name,
            element.ControlType,
            element.BoundingBox
        }).ToList();

        var elementMapJson = JsonSerializer.Serialize(elementMap, JsonOptions);
        return $"User command: {request.UserCommand}\nUI element map: {elementMapJson}";
    }

    protected static PlannerResponse ParsePlannerResponse(
        string? payload,
        PlannerRequest request,
        bool usedVideo)
    {
        var intents = IntentGuard.ParseIntents(payload, request.Grounding);
        return new PlannerResponse(intents, usedVideo, payload);
    }
}
