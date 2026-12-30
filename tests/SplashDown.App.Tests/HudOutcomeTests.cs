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

    [Theory]
    [InlineData(false, false, null, "Close")]
    [InlineData(true, false, true, "Stop")]
    [InlineData(false, true, true, "Stop")]
    [InlineData(true, true, true, "Stop")]
    [InlineData(false, false, false, "Close")]
    public void CloseButtonLabel_IsStopWhileRunningOrRecording_ElseClose(
        bool isRunning,
        bool isRecording,
        bool? showsStop,
        string expected)
    {
        if (showsStop is { } stop)
        {
            Assert.Equal(stop, HudOutcome.IsStopState(isRunning, isRecording));
        }

        Assert.Equal(expected, HudOutcome.CloseButtonLabel(isRunning, isRecording));
        if (expected == HudOutcome.StopAutomationName)
        {
            Assert.Equal("Stop", HudOutcome.StopAutomationName);
        }
        else
        {
            Assert.Equal("Close", HudOutcome.CloseAutomationName);
        }
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    public void ShouldShowCloseButton_StaysVisibleWhileRunningOrRecordingWhenCollapsed(
        bool collapsed,
        bool isRunning,
        bool isRecording,
        bool expected)
    {
        Assert.Equal(
            expected,
            HudOutcome.ShouldShowCloseButton(collapsed, isRunning, isRecording));
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, true, false)]
    public void CloseButtonAction_CancelsRecordingFirst_ElseStopsRun(
        bool isRecording,
        bool isRunning,
        bool expectedCancelRecording,
        bool expectedStopRun)
    {
        Assert.Equal(
            expectedCancelRecording,
            HudOutcome.ShouldCancelRecordingOnClose(isRecording));
        Assert.Equal(
            expectedStopRun,
            HudOutcome.ShouldStopRunOnClose(isRunning, isRecording));
    }
    [Theory]
    [InlineData(false, 44, 16)]
    [InlineData(true, 40, 40)]
    public void IdleStatusMargins_CompactWithoutResult_SymmetricWithResult(
        bool hasVisibleResult,
        double expectedLeft,
        double expectedRight)
    {
        var margins = HudOutcome.IdleStatusMargins(hasVisibleResult);

        Assert.Equal(expectedLeft, margins.Left);
        Assert.Equal(expectedRight, margins.Right);
    }

    [Fact]
    public void IdleStatusMargins_ClearMedallionAndBalanceRightEdge()
    {
        var compact = HudOutcome.IdleStatusMargins(hasVisibleResult: false);
        Assert.Equal(28 + 16, compact.Left);
        Assert.Equal(compact.Left - 28, compact.Right);
    }

    [Theory]
    [InlineData(true, true, 46)]
    [InlineData(false, false, 0)]
    public void ExpandedOutcomeLayout_AlignsUnderPromptTextOnlyForExpandedInput(
        bool expandedInput,
        bool expectedAlign,
        double expectedLeftMargin)
    {
        Assert.Equal(
            expectedAlign,
            HudOutcome.ShouldAlignExpandedOutcomeWithInput(expandedInput));
        Assert.Equal(
            expectedLeftMargin,
            HudOutcome.ExpandedOutcomeLeftMargin(expectedAlign));
    }
}
