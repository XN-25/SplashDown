using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud;

/// <summary>Optional adapter capability exposing the model id for hop logs.</summary>
public interface IProviderModel
{
    string Model { get; }
}

/// <summary>
/// Ordered, provider-agnostic planner. The first adapter that returns at least
/// one safe intent wins. Rate limits, transport failures and malformed output
/// advance the fallback chain; if every adapter fails the caller receives a
/// safe noop instead of an exception.
/// </summary>
public sealed class ProviderRouter : ICloudPlanner, IDetailedCloudPlanner
{
    private readonly IReadOnlyList<IProviderAdapter> _adapters;
    private readonly IRunLogSink? _runLog;

    public ProviderRouter(
        IReadOnlyList<IProviderAdapter> adapters,
        ProviderConfig? config = null,
        IRunLogSink? runLog = null)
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
        _runLog = runLog;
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

        _runLog?.Log(
            "router",
            $"providers={string.Join(',', _adapters.Select(adapter => adapter.ProviderId))} " +
            $"screenshots={request.Screenshots.Count} video={request.VideoClip is not null}");

        for (var index = 0; index < _adapters.Count; index++)
        {
            var adapter = _adapters[index];
            var nextAdapter = index + 1 < _adapters.Count ? _adapters[index + 1] : null;
            ct.ThrowIfCancellationRequested();

            try
            {
                var response = await adapter
                    .PlanAsync(effectiveRequest, ct)
                    .ConfigureAwait(false);

                if (response.Intents.Count > 0)
                {
                    _runLog?.Log(
                        "router",
                        $"provider={adapter.ProviderId} selected " +
                        $"intents={response.Intents.Count} " +
                        $"types={string.Join(',', response.Intents.Select(intent => intent.ActionType))}");
                    return response;
                }

                if (response.IsAnswer)
                {
                    _runLog?.Log(
                        "router",
                        $"provider={adapter.ProviderId} answer " +
                        $"chars={response.AnswerText!.Length}");
                    return response;
                }

                // A valid 200 reply with zero intents is an empty plan, not a
                // transport failure: return it immediately so the orchestrator
                // can stop without burning another provider call.
                _runLog?.Log(
                    "router",
                    $"provider={adapter.ProviderId} empty-intents (no fallback)");
                return response;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (CloudPlannerHttpException ex) when (!ex.IsRetryable)
            {
                // Auth, missing model or bad request: the next provider would
                // fail the same way, so stop immediately instead of stacking
                // timeouts. The orchestrator turns this into a friendly
                // terminal status with details from the run log.
                _runLog?.LogException(
                    "router",
                    ex,
                    $"provider={adapter.ProviderId} fallback=none reason={ex.StatusCode}");
                throw;
            }
            catch (Exception ex)
            {
                // Rate limit, server error, timeout or transport failure: hop to
                // the next configured provider (already key-filtered).
                var reason = ex switch
                {
                    CloudPlannerHttpException http => http.StatusCode.ToString(),
                    CloudPlannerRateLimitException => "429",
                    OperationCanceledException => "timeout",
                    _ => ex.GetType().Name
                };
                _runLog?.Log(
                    "router",
                    $"hop {Describe(adapter)} -> {Describe(nextAdapter)} reason={reason}");
                _runLog?.LogException(
                    "router",
                    ex,
                    $"provider={adapter.ProviderId} fallback={(nextAdapter is null ? "none" : "next")}");
            }
        }

        _runLog?.Log("router", "all providers failed; returning noop");
        return new PlannerResponse(new[] { IntentGuard.CreateNoop() }, false, null);
    }

    private static string Describe(IProviderAdapter? adapter)
    {
        if (adapter is null)
        {
            return "none";
        }

        var model = adapter is IProviderModel withModel && !string.IsNullOrWhiteSpace(withModel.Model)
            ? withModel.Model
            : "-";
        return $"{adapter.ProviderId}/{model}";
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
