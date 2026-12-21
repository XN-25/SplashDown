namespace SplashDown.App.Tests;

public class HudOutcomeTests
{
    [Theory]
    [InlineData("Done.", false, true, "Done.")]
    [InlineData("That didn't work. Try again.", false, true, "That didn't work. Try again.")]
    [InlineData("Done.", false, false, null)]
    [InlineData("Thinking…", true, true, null)]
    [InlineData("   ", false, true, null)]
    [InlineData(null, false, true, null)]
    public void ForExpanded_ShowsTerminalOnlyWhileExpandedAndIdle(
        string? idleText,
        bool isRunning,
        bool isExpanded,
        string? expected)
    {
        Assert.Equal(expected, HudOutcome.ForExpanded(idleText, isRunning, isExpanded));
    }

    [Fact]
    public void AutomationName_IsOutcome_OrStableDefault()
    {
        Assert.Equal("Done.", HudOutcome.AutomationName("Done."));
        Assert.Equal("Done.", HudOutcome.AutomationName("  Done.  "));
        Assert.Equal(HudOutcome.DefaultAutomationName, HudOutcome.AutomationName(null));
        Assert.Equal(HudOutcome.DefaultAutomationName, HudOutcome.AutomationName("  "));
    }
}
