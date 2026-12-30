using SplashDown.Orchestration;

namespace SplashDown.App;

/// <summary>Idle HUD state to apply when the expanded input opens.</summary>
public readonly record struct HudExpandedInputState(string? ExpandedOutcome, string StatusText);

/// <summary>Physical-pixel placement for the top-center HUD window.</summary>
internal readonly record struct HudPlacement(int X, int Y, int Width, int Height);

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

    // Collapsed idle status padding. With a visible result/reply line the
    // label keeps symmetric 40px margins so it stays centered over the result;
    // without one it uses compact padding that clears the 28px rocket medallion
    // by 16px on the left and leaves 16px on the right.
    public const double IdleStatusSymmetricMargin = 40;
    public const double IdleStatusCompactLeftMargin = 44;
    public const double IdleStatusCompactRightMargin = 16;

    // The expanded input text starts 46px from the content edge:
    // 28px medallion + 10px column spacing + 8px PromptTextBox left padding.
    public const double ExpandedOutcomeInputLeftMargin = 46;

    /// <summary>
    /// Left/right margins for the collapsed idle status label.
    /// </summary>
    public static (double Left, double Right) IdleStatusMargins(bool hasVisibleResult)
    {
        return hasVisibleResult
            ? (IdleStatusSymmetricMargin, IdleStatusSymmetricMargin)
            : (IdleStatusCompactLeftMargin, IdleStatusCompactRightMargin);
    }

    /// <summary>
    /// Whether an expanded outcome line should sit left-aligned under the input
    /// prompt instead of centered.
    /// </summary>
    public static bool ShouldAlignExpandedOutcomeWithInput(bool expandedInput)
    {
        return expandedInput;
    }

    /// <summary>
    /// Left margin for the expanded outcome line. When the input is visible it
    /// matches the prompt text edge; otherwise the outcome stays centered with
    /// a zero margin.
    /// </summary>
    public static double ExpandedOutcomeLeftMargin(bool alignWithInput)
    {
        return alignWithInput ? ExpandedOutcomeInputLeftMargin : 0;
    }

    /// <summary>
    /// Adjusts the outer window Y so the client-area top lands on the desired
    /// screen Y after WinUI/DWM applies any non-client top inset.
    /// </summary>
    public static int ComputeTopCorrectedOuterY(
        int desiredClientTopPx,
        int actualClientTopPx,
        int currentOuterY)
    {
        return currentOuterY + (desiredClientTopPx - actualClientTopPx);
    }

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

    /// <summary>
    /// Returns true only when the HUD is idle, collapsed, not working or
    /// recording, and no outcome is currently shown — i.e. it is safe to
    /// surface a launch-time update notification without interrupting the
    /// user's flow.
    /// </summary>
    internal static bool ShouldNotifyLaunchUpdate(
        bool isRunning,
        bool isWorking,
        bool isRecording,
        HudState state,
        string? expandedOutcome)
    {
        return !isRunning &&
               !isWorking &&
               !isRecording &&
               state == HudState.Collapsed &&
               string.IsNullOrWhiteSpace(expandedOutcome);
    }

    /// <summary>
    /// Computes the physical-pixel origin and size for the top-center HUD notch.
    /// The notch is horizontally centered on the work area, flush with its top
    /// edge (compensating an optional transparent top shadow inset), and its
    /// height is clamped to the work area so downward expansion stays on-screen.
    /// Non-positive/non-finite scales and sizes fall back safely for DPI changes.
    /// </summary>
    internal static HudPlacement ComputeTopCenterOrigin(
        int workAreaX,
        int workAreaY,
        int workAreaWidth,
        int workAreaHeight,
        double logicalWidth,
        double logicalHeight,
        double scale,
        int topShadowInsetPx = 0)
    {
        var safeScale = double.IsFinite(scale) && scale > 0 ? scale : 1.0;
        var areaWidth = Math.Max(1, workAreaWidth);
        var areaHeight = Math.Max(1, workAreaHeight);

        var safeWidth = double.IsFinite(logicalWidth) && logicalWidth > 0 ? logicalWidth : 0;
        var safeHeight = double.IsFinite(logicalHeight) && logicalHeight > 0 ? logicalHeight : 0;

        var scaledWidth = safeWidth * safeScale;
        var scaledHeight = safeHeight * safeScale;

        var width = !double.IsFinite(scaledWidth) || scaledWidth >= areaWidth
            ? areaWidth
            : Math.Clamp((int)Math.Ceiling(scaledWidth), 1, areaWidth);
        var height = !double.IsFinite(scaledHeight) || scaledHeight >= areaHeight
            ? areaHeight
            : Math.Clamp((int)Math.Ceiling(scaledHeight), 1, areaHeight);

        var x = workAreaX + ((areaWidth - width) / 2);
        var inset = Math.Clamp(topShadowInsetPx, 0, areaHeight);
        var y = workAreaY - inset;

        return new HudPlacement(x, y, width, height);
    }
}
