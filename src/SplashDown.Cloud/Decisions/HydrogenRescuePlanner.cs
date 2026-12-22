using SplashDown.Cloud.Adapters;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Decisions;

/// <summary>
/// Last-resort rescue planner backed by <c>gemini-4-hydrogen</c>. The model is
/// deliberately absent from <see cref="ModelCatalog"/>: it is never part of the
/// normal provider rotation and is only reachable through this one-shot
/// planner after the Doer has failed twice.
/// </summary>
public sealed class HydrogenRescuePlanner : IRescuePlanner
{
    public const string ModelId = EndpointPairing.HydrogenModel;

    private const string RescueInstruction =
        "Rescue mode: the primary Doer failed twice. Diagnose the failure reasons, " +
        "look at the annotated screenshot and element map, and return the single " +
        "most likely corrective action(s). Do not repeat an action that already failed.";

    private readonly GeminiProviderAdapter _adapter;
    private readonly ISecretStore? _secretStore;

    public HydrogenRescuePlanner(
        ICloudTransport transport,
        ISecretStore? secretStore = null,
        IRunLogSink? runLog = null,
        ProviderEndpoint? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _secretStore = secretStore;
        _adapter = new GeminiProviderAdapter(
            transport,
            endpoint ?? new ProviderEndpoint(
                "gemini",
                ModelId,
                "https://generativelanguage.googleapis.com/v1beta/models"),
            secretStore,
            runLog,
            thinkingLevel: null,
            allowRescueModel: true);
    }

    public bool IsAvailable
    {
        get
        {
            try
            {
                return !string.IsNullOrWhiteSpace(_secretStore?.GetApiKey());
            }
            catch
            {
                return false;
            }
        }
    }

    public Task<PlannerResponse> PlanRescueAsync(
        RescueRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var history = request.History is { Count: > 0 }
            ? string.Join("; ", request.History)
            : "(none)";
        var failures = request.FailureReasons is { Count: > 0 }
            ? string.Join("; ", request.FailureReasons)
            : "(none)";
        var command =
            $"{request.Goal}\n" +
            $"{RescueInstruction}\n" +
            $"Failure reasons: {failures}\n" +
            $"Completed steps: {history}";

        var plannerRequest = new PlannerRequest(
            command,
            request.Grounding?.ToList() ?? new List<UIElement>(),
            new[] { request.AnnotatedFrame ?? Array.Empty<byte>() },
            null)
        {
            History = request.History ?? Array.Empty<string>()
        };

        return _adapter.PlanAsync(plannerRequest, ct);
    }
}
