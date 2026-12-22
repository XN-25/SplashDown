using SplashDown.Core.Models;
using SplashDown.Screen;

namespace SplashDown.Cloud.Decisions;

/// <summary>
/// Result of a visual goal judgment. <see cref="WasEvaluated"/> is false when
/// the judge could not run (missing API key, transport failure, malformed
/// response) so callers can distinguish "not achieved" from "not checked".
/// </summary>
public sealed record GoalJudgment(
    bool Achieved,
    double Probability,
    double Confidence,
    string? Reason,
    bool WasEvaluated);

/// <summary>Coarse task difficulty classification used by the Decision Judge.</summary>
public enum TaskDifficulty
{
    Simple,
    Hard
}

/// <summary>
/// Decision Judge boundary. Implementations must never throw for missing keys
/// or transport failures; they return <c>WasEvaluated = false</c> instead.
/// Both byte[] and CapturedFrame overloads are provided so callers and fakes
/// can use whichever representation they have on hand.
/// </summary>
public interface IGoalJudge
{
    Task<GoalJudgment> VerifyGoalAsync(
        string goal,
        CapturedFrame before,
        CapturedFrame after,
        IReadOnlyList<string>? history,
        CancellationToken ct = default)
    {
        return VerifyGoalAsync(
            goal,
            before?.PngBytes ?? Array.Empty<byte>(),
            after?.PngBytes ?? Array.Empty<byte>(),
            history,
            ct);
    }

    Task<GoalJudgment> VerifyGoalAsync(
        string goal,
        byte[] beforeImage,
        byte[] afterImage,
        IReadOnlyList<string>? history,
        CancellationToken ct = default)
    {
        return VerifyGoalAsync(
            goal,
            new CapturedFrame(beforeImage ?? Array.Empty<byte>(), 0, 0, 0, 0, string.Empty),
            new CapturedFrame(afterImage ?? Array.Empty<byte>(), 0, 0, 0, 0, string.Empty),
            history,
            ct);
    }

    Task<TaskDifficulty> ClassifyDifficultyAsync(
        string goal,
        byte[] frameImage,
        CancellationToken ct = default)
    {
        return ClassifyDifficultyAsync(
            goal,
            new CapturedFrame(frameImage ?? Array.Empty<byte>(), 0, 0, 0, 0, string.Empty),
            ct);
    }

    Task<TaskDifficulty> ClassifyDifficultyAsync(
        string goal,
        CapturedFrame frame,
        CancellationToken ct = default)
    {
        return ClassifyDifficultyAsync(
            goal,
            frame?.PngBytes ?? Array.Empty<byte>(),
            ct);
    }
}

/// <summary>
/// Evidence handed to the last-resort rescue planner after the Doer failed
/// twice: the goal, current grounding, a fresh annotated frame, completed
/// history and the reasons the primary attempts failed.
/// </summary>
public sealed record RescueRequest(
    string Goal,
    IReadOnlyList<UIElement> Grounding,
    byte[] AnnotatedFrame,
    IReadOnlyList<string> History,
    IReadOnlyList<string> FailureReasons);

/// <summary>
/// One-shot rescue planner boundary (Hydrogen). Implementations must report
/// unavailability instead of throwing when no key is configured.
/// </summary>
public interface IRescuePlanner
{
    bool IsAvailable { get; }

    Task<PlannerResponse> PlanRescueAsync(RescueRequest request, CancellationToken ct = default);
}
