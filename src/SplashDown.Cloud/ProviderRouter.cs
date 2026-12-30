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
/// safe noop instead of an exception. When every active provider fails
/// retryably, cooled-down providers are retried once as a last resort so a
/// recent throttle never locks the user out of a working provider.
/// </summary>
public sealed class ProviderRouter : ICloudPlanner, IDetailedCloudPlanner
{
    private readonly IReadOnlyList<IProviderAdapter> _adapters;
    private readonly IRunLogSink? _runLog;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _fallbackCooldown;
    private readonly TimeSpan _fallbackHopTimeout;
    private readonly object _cooldownSync = new();
    private readonly Dictionary<string, DateTimeOffset> _cooldowns =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan RateLimitEmptyFallbackCooldown = TimeSpan.FromSeconds(60);

    public ProviderRouter(
        IReadOnlyList<IProviderAdapter> adapters,
        ProviderConfig? config = null,
        IRunLogSink? runLog = null,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? fallbackCooldown = null,
        TimeSpan? fallbackHopTimeout = null)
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
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _fallbackCooldown = fallbackCooldown ?? TimeSpan.FromMinutes(5);
        if (_fallbackCooldown <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(fallbackCooldown),
                "Fallback cooldown must be positive.");
        }

        _fallbackHopTimeout = fallbackHopTimeout ?? TimeSpan.FromSeconds(20);
        if (_fallbackHopTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(fallbackHopTimeout),
                "Fallback hop timeout must be positive.");
        }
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

        var now = _utcNow();
        var useCooldown = !request.IsDiagnosticPing;
        var candidates = BuildCandidates(useCooldown, now, out var cooledDown);
        var failedRetryably = new List<IProviderAdapter>();
        var failedRateLimited = new List<IProviderAdapter>();

        async Task<PlannerResponse?> TryCandidateAsync(
            IProviderAdapter adapter,
            IProviderAdapter? nextAdapter)
        {
            var adapterRequest = effectiveRequest;
            if (!adapter.Capabilities.SupportsImages)
            {
                if (effectiveRequest.Grounding.Count == 0)
                {
                    // A text-only model cannot see anything without a UI
                    // element map; skip it instead of sending a blind prompt.
                    _runLog?.Log(
                        "router",
                        $"skip {Describe(adapter)} reason=no-grounding-for-text-only-model");
                    return null;
                }

                adapterRequest = effectiveRequest with
                {
                    Screenshots = Array.Empty<byte[]>(),
                    VideoClip = null
                };
            }

            try
            {
                using var hopCts = nextAdapter is null
                    ? null
                    : CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (hopCts is not null)
                {
                    hopCts.CancelAfter(_fallbackHopTimeout);
                }

                var response = await adapter
                    .PlanAsync(adapterRequest, hopCts?.Token ?? ct)
                    .ConfigureAwait(false);

                if (response.Intents.Count > 0)
                {
                    _runLog?.Log(
                        "router",
                        $"provider={adapter.ProviderId} selected " +
                        $"intents={response.Intents.Count} " +
                        $"types={string.Join(',', response.Intents.Select(intent => intent.ActionType))}");
                    PinFallbackCooldown(useCooldown, now, failedRetryably, adapter);
                    return response;
                }

                if (response.IsAnswer)
                {
                    _runLog?.Log(
                        "router",
                        $"provider={adapter.ProviderId} answer " +
                        $"chars={response.AnswerText!.Length}");
                    PinFallbackCooldown(useCooldown, now, failedRetryably, adapter);
                    return response;
                }

                // A valid 200 reply with zero intents is an empty plan, not a
                // transport failure: return it immediately so the orchestrator
                // can stop without burning another provider call. If an
                // earlier provider was rate-limited (429), still remember that
                // briefly so the next prompt skips it instead of hitting 429
                // again; cap at the configured fallback cooldown.
                _runLog?.Log(
                    "router",
                    $"provider={adapter.ProviderId} empty-intents (no fallback)");
                PinShortCooldownForRateLimits(useCooldown, now, failedRateLimited, adapter);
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
                failedRetryably.Add(adapter);
                if (IsRateLimitFailure(ex))
                {
                    failedRateLimited.Add(adapter);
                }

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
                return null;
            }
        }

        for (var index = 0; index < candidates.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var adapter = candidates[index];
            var nextAdapter = index + 1 < candidates.Count ? candidates[index + 1] : null;
            var response = await TryCandidateAsync(adapter, nextAdapter).ConfigureAwait(false);
            if (response is not null)
            {
                return response;
            }
        }

        // Every active provider failed retryably. Before giving up, give the
        // cooled-down providers one last chance (users should never be locked
        // out of a working provider just because it was recently throttled).
        if (useCooldown && failedRetryably.Count > 0 && cooledDown.Count > 0)
        {
            _runLog?.Log(
                "router",
                $"all active failed; last-resort retry of cooled-down " +
                $"{string.Join(',', cooledDown.Select(Describe))}");

            for (var index = 0; index < cooledDown.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var adapter = cooledDown[index];
                var nextAdapter = index + 1 < cooledDown.Count
                    ? cooledDown[index + 1]
                    : null;
                var response = await TryCandidateAsync(adapter, nextAdapter).ConfigureAwait(false);
                if (response is not null)
                {
                    ClearCooldown(adapter);
                    return response;
                }
            }
        }

        _runLog?.Log("router", "all providers failed; returning noop");
        return new PlannerResponse(new[] { IntentGuard.CreateNoop() }, false, null);
    }

    private IReadOnlyList<IProviderAdapter> BuildCandidates(
        bool useCooldown,
        DateTimeOffset now,
        out List<IProviderAdapter> cooledDown)
    {
        cooledDown = new List<IProviderAdapter>();
        if (!useCooldown)
        {
            return _adapters.ToArray();
        }

        List<IProviderAdapter> candidates;
        List<string> skipped;
        lock (_cooldownSync)
        {
            foreach (var expired in _cooldowns
                         .Where(pair => pair.Value <= now)
                         .Select(pair => pair.Key)
                         .ToList())
            {
                _cooldowns.Remove(expired);
            }

            candidates = _adapters
                .Where(adapter => !_cooldowns.ContainsKey(Describe(adapter)))
                .ToList();
            cooledDown = _adapters
                .Where(adapter => _cooldowns.ContainsKey(Describe(adapter)))
                .ToList();
            skipped = cooledDown.Select(Describe).ToList();

            if (candidates.Count == 0)
            {
                // Never lock the user out: if everything is cooling down, try
                // the full order again.
                _runLog?.Log("router", "all providers in cooldown; clearing cooldowns");
                _cooldowns.Clear();
                candidates = _adapters.ToList();
                cooledDown.Clear();
                skipped.Clear();
            }
        }

        if (skipped.Count > 0)
        {
            _runLog?.Log(
                "router",
                $"cooldown active; skipping {string.Join(',', skipped)} " +
                $"using={Describe(candidates[0])}");
        }

        return candidates;
    }

    private void ClearCooldown(IProviderAdapter adapter)
    {
        lock (_cooldownSync)
        {
            if (!_cooldowns.Remove(Describe(adapter)))
            {
                return;
            }
        }

        _runLog?.Log("router", $"cooldown cleared for {Describe(adapter)}");
    }

    private static bool IsRateLimitFailure(Exception exception)
    {
        return exception is CloudPlannerRateLimitException ||
               exception is CloudPlannerHttpException { StatusCode: 429 };
    }

    private void PinShortCooldownForRateLimits(
        bool useCooldown,
        DateTimeOffset now,
        List<IProviderAdapter> rateLimited,
        IProviderAdapter fallback)
    {
        if (!useCooldown || rateLimited.Count == 0)
        {
            return;
        }

        var duration = _fallbackCooldown < RateLimitEmptyFallbackCooldown
            ? _fallbackCooldown
            : RateLimitEmptyFallbackCooldown;
        var until = now + duration;
        var names = rateLimited
            .Select(Describe)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        lock (_cooldownSync)
        {
            foreach (var adapter in rateLimited)
            {
                _cooldowns[Describe(adapter)] = until;
            }
        }

        _runLog?.Log(
            "router",
            $"cooldown set {(int)duration.TotalSeconds}s for " +
            $"{string.Join(',', names)}; fallback={Describe(fallback)}");
    }

    private void PinFallbackCooldown(
        bool useCooldown,
        DateTimeOffset now,
        List<IProviderAdapter> failed,
        IProviderAdapter winner)
    {
        if (!useCooldown || failed.Count == 0)
        {
            return;
        }

        var until = now + _fallbackCooldown;
        var names = failed
            .Select(Describe)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        lock (_cooldownSync)
        {
            foreach (var adapter in failed)
            {
                _cooldowns[Describe(adapter)] = until;
            }
        }

        _runLog?.Log(
            "router",
            $"cooldown set {(int)_fallbackCooldown.TotalSeconds}s for " +
            $"{string.Join(',', names)}; fallback={Describe(winner)}");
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
