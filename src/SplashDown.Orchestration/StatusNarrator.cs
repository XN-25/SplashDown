namespace SplashDown.Orchestration;

/// <summary>
/// Pipeline phases that have user-facing status copy. Internal phase,
/// provider and mechanism names must never be surfaced to the HUD.
/// </summary>
public enum StatusPhase
{
    Capture,
    Ground,
    Plan,
    Execute,
    Settle,
    Verify,
    Success,
    Blocked,
    NoKey,
    TransientFailure,
    Ready,
    ReadyNoKey,
    Confirmation,
    Stopped,
    Settings,
    CannotSeeWindow,
    EmptyPlan,
    ServiceBusy,
    ExecuteFailed,
    VerifyFailed,
    StepLimit
}

/// <summary>
/// Maps orchestration phases to plain, human-facing copy. Every string that
/// can reach <c>IHud</c> or <c>StatusChanged</c> comes from this map.
/// </summary>
public static class StatusNarrator
{
    public static string For(StatusPhase phase)
    {
        return phase switch
        {
            StatusPhase.Capture or StatusPhase.Ground => "Looking at your screen…",
            StatusPhase.Plan => "Thinking…",
            StatusPhase.Execute => "Working on it…",
            StatusPhase.Settle or StatusPhase.Verify => "Checking it worked…",
            StatusPhase.Success => "Done.",
            StatusPhase.Blocked => "I can't do that safely.",
            StatusPhase.NoKey => "Add an AI key in Settings to get started.",
            StatusPhase.TransientFailure => "That didn't work. Try again.",
            StatusPhase.Ready => "Ready",
            StatusPhase.ReadyNoKey => "Ready — add an AI key in Settings",
            StatusPhase.Confirmation => "Waiting for your confirmation…",
            StatusPhase.Stopped => "Stopped.",
            StatusPhase.Settings => "Settings will be available soon.",
            StatusPhase.CannotSeeWindow => "I can't see a window to work with.",
            StatusPhase.EmptyPlan => "I couldn't work out how to do that on this screen.",
            StatusPhase.ServiceBusy =>
                "The AI service is busy right now. Try again, or add a backup AI in Settings.",
            StatusPhase.ExecuteFailed => "I couldn't perform that action.",
            StatusPhase.VerifyFailed => "I did it but couldn't confirm it worked.",
            StatusPhase.StepLimit => "I took as many steps as I can. Try a smaller request.",
            _ => "Ready"
        };
    }

    public static IReadOnlyList<string> All { get; } = Enum
        .GetValues<StatusPhase>()
        .Select(For)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
}
