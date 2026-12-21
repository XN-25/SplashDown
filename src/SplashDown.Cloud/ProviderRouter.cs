using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud;

/// <summary>
/// Ordered, provider-agnostic planner. The first adapter that returns at least
/// one safe intent wins. Rate limits, transport failures and malformed output
/// advance the fallback chain; if every adapter fails the caller receives a
/// safe noop instead of an exception.
/// </summary>
public sealed class ProviderRouter : ICloudPlanner
{
    private readonly IReadOnlyList<IProviderAdapter> _adapters;

    public ProviderRouter(IReadOnlyList<IProviderAdapter> adapters, ProviderConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(adapters);

        if (adapters.Count == 0)
        {
            throw new ArgumentException("At least one provider adapter is required.", nameof(adapters));
        }

        foreach (var adapter in adapters)
        {
            if (adapter is null)
            {
                throw new ArgumentException("Provider adapters must not be null.", nameof(adapters));
            }
        }

        _adapters = adapters.ToArray();
        Config = config ?? ProviderConfig.Default;
    }

    public ProviderConfig Config { get; }

    public IReadOnlyList<string> ProviderIds =>
        _adapters.Select(adapter => adapter.ProviderId).ToArray();

    public Task<ActionIntent> PlanAsync(string userCommand, List<UIElement> context)
    {
        return PlanAsync(userCommand, context, CancellationToken.None);
    }

    public async Task<ActionIntent> PlanAsync(
        string userCommand,
        List<UIElement> context,
        CancellationToken ct)
    {
        var response = await PlanDetailedAsync(
                new PlannerRequest(userCommand, context, Array.Empty<byte[]>(), null),
                ct)
            .ConfigureAwait(false);

        return response.Intents.Count > 0 ? response.Intents[0] : IntentGuard.CreateNoop();
    }

    /// <summary>
    /// Full planner entry point used by the capture pipeline. Video is attached
    /// only when the first adapter is Gemini and declares video support; every
    /// non-Gemini adapter drops it again defensively.
    /// </summary>
    public async Task<PlannerResponse> PlanDetailedAsync(PlannerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.UserCommand))
        {
            throw new ArgumentException("User command must not be empty.", nameof(request));
        }

        ArgumentNullException.ThrowIfNull(request.Grounding);
        ArgumentNullException.ThrowIfNull(request.Screenshots);

        var effectiveRequest = request with
        {
            VideoClip = SelectVideoForFirstAdapter(request)
        };

        foreach (var adapter in _adapters)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var response = await adapter
                    .PlanAsync(effectiveRequest, ct)
                    .ConfigureAwait(false);

                if (response.Intents.Count > 0)
                {
                    return response;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Rate limit, transport failure or malformed output: try the
                // next provider in the chain.
            }
        }

        return new PlannerResponse(new[] { IntentGuard.CreateNoop() }, false, null);
    }

    private byte[]? SelectVideoForFirstAdapter(PlannerRequest request)
    {
        if (request.VideoClip is null)
        {
            return null;
        }

        var first = _adapters[0];
        return first.Capabilities.SupportsVideo &&
               string.Equals(first.ProviderId, "gemini", StringComparison.OrdinalIgnoreCase)
            ? request.VideoClip
            : null;
    }
}
