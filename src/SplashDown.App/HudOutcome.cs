namespace SplashDown.App;

/// <summary>
/// Pure presentation rules for a terminal outcome inside the expanded pill.
/// The collapsed pill shows the same text through <c>StatusTextBlock</c>; this
/// helper makes sure an expanded pill never hides the outcome and exposes it
/// to UI Automation in every state.
/// </summary>
public static class HudOutcome
{
    public const string DefaultAutomationName = "Outcome";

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
    /// Automation name for the outcome block. When there is no outcome the
    /// block keeps a stable name so UIA never reads an empty string.
    /// </summary>
    public static string AutomationName(string? outcome)
    {
        return string.IsNullOrWhiteSpace(outcome) ? DefaultAutomationName : outcome.Trim();
    }
}
