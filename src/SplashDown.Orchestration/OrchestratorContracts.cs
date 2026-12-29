using SplashDown.Core.Models;
using SplashDown.Screen;

namespace SplashDown.Orchestration;

public interface IOrchestrator
{
    Task StartAsync(CancellationToken ct);

    Task StopAsync();

    event Action<string> StatusChanged;
}

public sealed record ExecutionReceipt(
    ActionIntent Intent,
    ActionStatus Status,
    string? Mechanism,
    string? Error,
    bool Verified)
{
    public bool Blocked { get; init; }
}

/// <summary>
/// Optional capability exposed by a planner that may be unable to run at all
/// (for example no API key configured yet). The orchestrator fails fast with
/// friendly copy instead of invoking or retrying an unavailable planner.
/// </summary>
public interface IPlannerAvailability
{
    bool IsAvailable { get; }
}

public interface IVerificationService
{
    Task<VerificationResult> VerifyAsync(
        CapturedFrame before,
        CapturedFrame after,
        ActionIntent intent);
}

public sealed record VerificationResult(bool Success, string? Reason);

/// <summary>
/// Grounding boundary used by the orchestrator. The Screen module's concrete
/// <see cref="GroundingService"/> is adapted to this interface by
/// <see cref="ScreenGroundingServiceAdapter"/>.
/// </summary>
public interface IGroundingService
{
    Task<IReadOnlyList<UIElement>> GroundAsync(CancellationToken ct = default);

    /// <summary>
    /// Optional same-HWND grounding overload. Fakes that only implement the
    /// original method keep compiling and fall back to <see cref="GroundAsync(CancellationToken)"/>.
    /// </summary>
    Task<IReadOnlyList<UIElement>> GroundAsync(
        CancellationToken ct,
        IntPtr preferredHwnd) => GroundAsync(ct);
}

/// <summary>
/// Optional executor capability so StopRequested can cancel an in-flight
/// action. Executors that only implement <see cref="Core.Interfaces.IActionExecutor"/>
/// are still supported, with cancellation observed around them.
/// </summary>
public interface ICancellableActionExecutor : Core.Interfaces.IActionExecutor
{
    Task<ActionReceipt> ExecuteAsync(ActionIntent intent, CancellationToken ct);
}
