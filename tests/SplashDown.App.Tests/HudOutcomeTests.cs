using SplashDown.Orchestration;

namespace SplashDown.App.Tests;

public class HudOutcomeTests
{
    [Fact]
    public void SubmitPrompt_NonEmpty_StartsRunningImmediately()
    {
        Assert.True(HudOutcome.ShouldStartRunningOnSubmit("open fullscreen"));
        Assert.False(HudOutcome.ShouldStartRunningOnSubmit("   "));
        Assert.False(HudOutcome.ShouldStartRunningOnSubmit(null));
        Assert.Equal(
            StatusNarrator.For(StatusPhase.Capture),
            HudOutcome.RunningOnSubmit());
    }

    [Fact]
    public void ExpandToInput_ClearsStaleOutcome_AndResetsIdleStatus()
    {
        var withKey = HudOutcome.OnExpandToInput(hasUsablePlanner: true);
        Assert.Null(withKey.ExpandedOutcome);
        Assert.Equal(StatusNarrator.For(StatusPhase.Ready), withKey.StatusText);
        Assert.Null(HudOutcome.ForExpanded(withKey.ExpandedOutcome, false, true));

        var noKey = HudOutcome.OnExpandToInput(hasUsablePlanner: false);
        Assert.Null(noKey.ExpandedOutcome);
        Assert.Equal(StatusNarrator.For(StatusPhase.ReadyNoKey), noKey.StatusText);
    }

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

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, true, false)]
    public void ShouldShowMicButton_RequiresExpandedIdleAndVoiceEnabled(
        bool expandedInput,
        bool isRunning,
        bool voiceEnabled,
        bool expected)
    {
        Assert.Equal(
            expected,
            HudOutcome.ShouldShowMicButton(expandedInput, isRunning, voiceEnabled));
    }
}
