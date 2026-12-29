using SplashDown.Core.Models;

namespace SplashDown.Cloud;

/// <summary>
/// Provider-neutral planner input. Video is optional and only forwarded by
/// adapters whose capabilities allow it.
/// </summary>
public sealed record PlannerRequest(
    string UserCommand,
    IReadOnlyList<UIElement> Grounding,
    IReadOnlyList<byte[]> Screenshots,
    byte[]? VideoClip)
{
    /// <summary>
    /// Short descriptions of actions already completed for this goal, oldest
    /// first, so a multi-step plan does not repeat finished work.
    /// </summary>
    public IReadOnlyList<string> History { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Diagnostic ping: any parseable HTTP 200 reply counts as connected, so an
    /// empty plan is not reported as a scary failure.
    /// </summary>
    public bool IsDiagnosticPing { get; init; }

    /// <summary>
    /// Request a light reasoning pass on retries when the provider supports
    /// reasoning effort (for example Groq Qwen on fallback/retry).
    /// </summary>
    public bool EnableThinking { get; init; }

    /// <summary>Captured frame geometry used to normalize planner grounding bounds.</summary>
    public int FrameX { get; init; }
    public int FrameY { get; init; }
    public int FrameWidth { get; init; }
    public int FrameHeight { get; init; }
}

/// <summary>
/// Provider-neutral planner output. <see cref="UsedVideo"/> records whether the
/// adapter actually attached the video clip so callers can log the choice.
/// </summary>
public sealed record PlannerResponse(
    IReadOnlyList<ActionIntent> Intents,
    bool UsedVideo,
    string? RawText)
{
    /// <summary>True when the response carries at least one executable intent.</summary>
    public bool HasIntents => Intents is { Count: > 0 };

    /// <summary>
    /// True when the model replied with natural language instead of a plan.
    /// Raw JSON is never treated as an answer.
    /// </summary>
    public bool IsAnswer => !HasIntents && PlannerText.IsAnswer(RawText);

    /// <summary>Natural-language answer text safe to surface, or null.</summary>
    public string? AnswerText => IsAnswer ? RawText!.Trim() : null;
}

public interface IProviderAdapter
{
    string ProviderId { get; }

    ProviderCapabilities Capabilities { get; }

    Task<PlannerResponse> PlanAsync(PlannerRequest request, CancellationToken ct);
}

/// <summary>
/// Optional planner capability that returns the full response metadata
/// (including raw model text) rather than only the first parsed intent.
/// </summary>
public interface IDetailedCloudPlanner
{
    Task<PlannerResponse> PlanDetailedAsync(PlannerRequest request, CancellationToken ct);
}
