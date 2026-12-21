using SplashDown.Cloud.Adapters;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud;

/// <summary>
/// Backwards-compatible facade over <see cref="ProviderRouter"/>. New wiring
/// should build a router with the full provider chain; this type keeps the
/// <see cref="ICloudPlanner"/> signature stable for existing callers.
/// </summary>
public sealed class CloudPlanner : ICloudPlanner, IDetailedCloudPlanner
{
    private readonly ProviderRouter _router;

    public CloudPlanner(ProviderRouter router)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
    }

    public CloudPlanner(
        ICloudTransport transport,
        ISecretStore? secretStore = null,
        ProviderEndpoint? endpoint = null,
        IRunLogSink? runLog = null)
        : this(new ProviderRouter(
            new IProviderAdapter[]
            {
                new GeminiProviderAdapter(transport, endpoint, secretStore, runLog)
            },
            runLog: runLog))
    {
    }

    public ProviderRouter Router => _router;

    public Task<PlannerResponse> PlanDetailedAsync(PlannerRequest request, CancellationToken ct)
    {
        return _router.PlanDetailedAsync(request, ct);
    }

    public Task<ActionIntent> PlanAsync(string userCommand, List<UIElement> context)
    {
        return _router.PlanAsync(userCommand, context);
    }

    public Task<ActionIntent> PlanAsync(
        string userCommand,
        List<UIElement> context,
        CancellationToken ct)
    {
        return _router.PlanAsync(userCommand, context, ct);
    }
}
