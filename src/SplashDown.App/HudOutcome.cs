using SplashDown.Orchestration;

namespace SplashDown.App;

/// <summary>Idle HUD state to apply when the expanded input opens.</summary>
public readonly record struct HudExpandedInputState(string? ExpandedOutcome, string StatusText);

/// <summary>
/// Pure presentation rules for a terminal outcome inside the expanded pill.
/// The collapsed pill shows the same text through <c>StatusTextBlock</c>; this
/// helper makes sure an expanded pill never hides the outcome and exposes it
/// to UI Automation in every state.
/// </summary>
public static class HudOutcome
{
    public const string DefaultAutomationName = "Outcome";
    public const string StopAutomationName = "Stop";
    public const string CloseAutomationName = "Close";

    /// <summary>Running tasks and active voice recordings expose a Stop action.</summary>
    public static bool IsStopState(bool isRunning, bool isRecording)
    {
        return isRunning || isRecording;
    }

    /// <summary>Automation name and tooltip for the pill's close/stop button.</summary>
    public static string CloseButtonLabel(bool isRunning, bool isRecording)
    {
        return IsStopState(isRunning, isRecording)
            ? StopAutomationName
            : CloseAutomationName;
    }

    /// <summary>
    /// The close/stop button stays visible while a task or recording is active
    /// even when the pill is collapsed, so work can always be cancelled.
    /// </summary>
    public static bool ShouldShowCloseButton(
        bool collapsed,
        bool isRunning,
        bool isRecording)
    {
        return !collapsed || IsStopState(isRunning, isRecording);
    }

    /// <summary>An active recording is cancelled before any run stop.</summary>
    public static bool ShouldCancelRecordingOnClose(bool isRecording)
    {
        return isRecording;
    }

    /// <summary>An active run without a recording raises a stop request.</summary>
    public static bool ShouldStopRunOnClose(bool isRunning, bool isRecording)
    {
        return isRunning && !isRecording;
    }

    /// <summary>A non-empty prompt should flip the pill to running immediately.</summary>
    public static bool ShouldStartRunningOnSubmit(string? prompt)
    {
        return !string.IsNullOrWhiteSpace(prompt);
    }

    /// <summary>Friendly running copy shown the instant a prompt is submitted.</summary>
    public static string RunningOnSubmit()
    {
        return StatusNarrator.For(StatusPhase.Capture);
    }

    /// <summary>
    /// Opening the input clears any stale terminal outcome and resets the idle
    /// status to Ready (or the no-key nudge when no provider key is usable).
    /// </summary>
    public static HudExpandedInputState OnExpandToInput(bool hasUsablePlanner)
    {
        return new HudExpandedInputState(
            ExpandedOutcome: null,
            StatusText: StatusNarrator.For(
                hasUsablePlanner ? StatusPhase.Ready : StatusPhase.ReadyNoKey));
    }

    /// <summary>
    /// Outcome text to render in the expanded layout, or null when collapsed,
    /// running, or there is nothing to show.
    /// </summary>
    public static string? ForExpanded(string? idleText, bool isRunning, bool isExpanded)
    {
        if (isRunning || !isExpanded || string.IsNullOrWhiteSpace(idleText))
        {
            return null;
        }

        return idleText.Trim();
    }

    /// <summary>
    /// Mic button visibility: only while the input pill is expanded and idle,
    /// and only when Voice is enabled in settings.
    /// </summary>
    public static bool ShouldShowMicButton(
        bool expandedInput,
        bool isRunning,
        bool voiceEnabled)
    {
        return expandedInput && !isRunning && voiceEnabled;
    }

    /// <summary>
    /// Applies an Open-at-login toggle to the startup registration. On failure
    /// the toggle rolls back to <paramref name="current"/> and the friendly
    /// error is returned through <paramref name="error"/>.
    /// </summary>
    public static bool ApplyOpenAtLogin(
        IStartupRegistration registration,
        bool requested,
        bool current,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (registration.TrySetEnabled(requested, out error))
        {
            return requested;
        }

        error ??= "Couldn't update Windows startup.";
        return current;
    }

    /// <summary>
    /// Automation name for the outcome block. When there is no outcome the
    /// block keeps a stable name so UIA never reads an empty string.
    /// </summary>
    public static string AutomationName(string? outcome)
    {
        return string.IsNullOrWhiteSpace(outcome) ? DefaultAutomationName : outcome.Trim();
    }
}
