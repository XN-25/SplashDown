using SplashDown.Orchestration;

namespace SplashDown.Orchestration.Tests;

public sealed class TaskContextTests
{
    [Fact]
    public void Create_SeedsBoundedChecklistAndTracksVerifiedDestinationProgress()
    {
        var context = TaskContext.Create(
            "open the portal, then open payment history, then read the balance, then tell me the due date, then open help, then open settings, then open profile, then open billing, then open exit",
            new IntPtr(42),
            "browser.exe");

        Assert.Equal(TaskContext.MaxChecklistItems, context.Checklist.Count);
        Assert.Contains("billing", context.DestinationKeywords);
        Assert.True(TaskContext.IsReadOrAnswerItem(context.Checklist[2]));
        Assert.True(TaskContext.IsReadOrAnswerItem(context.Checklist[3]));

        context.CompleteChecklistItem(1);
        Assert.Contains("[x]", context.FormatChecklist());
        Assert.Equal(new IntPtr(42), context.PinnedHwnd);
    }

    [Fact]
    public void RecordOutcome_KeepsSixAndFindsUnchangedTargetHint()
    {
        var context = TaskContext.Create("click save", IntPtr.Zero, "");
        context.RecordOutcome(new TaskActionOutcome("click", "id:save", false, false, 11));

        Assert.Contains("Previous attempt", context.FindStrategyHint("click", "id:save"));
        Assert.Null(context.FindStrategyHint("type", "id:save"));

        for (var index = 0; index < 8; index++)
        {
            context.RecordOutcome(new TaskActionOutcome("scroll", $"id:{index}", true, true, index));
        }

        Assert.Equal(TaskContext.OutcomeCapacity, context.RecentOutcomes.Count);
        Assert.Null(context.FindStrategyHint("click", "id:save"));
    }

    [Fact]
    public void FormatActiveProgress_MarksCompletedCurrentAndPendingSteps()
    {
        var context = TaskContext.Create(
            "open the portal, then open payment history, then tell me the balance",
            new IntPtr(42),
            "browser.exe");
        context.CompleteChecklistItem(0);

        var progress = context.FormatActiveProgress();

        Assert.Contains("[✓] 1. open the portal", progress, StringComparison.Ordinal);
        Assert.Contains("[→ CURRENT] 2. open payment history", progress, StringComparison.Ordinal);
        Assert.Contains("[ ] 3. tell me the balance", progress, StringComparison.Ordinal);
        Assert.True(context.HasPendingActionSteps());
        Assert.Empty(context.FailedOrUnverifiedSteps);

        var single = TaskContext.Create("click save", IntPtr.Zero, "notepad.exe");
        Assert.Equal(string.Empty, single.FormatActiveProgress());
        Assert.False(single.HasPendingActionSteps());
    }

    [Fact]
    public void FindBestActionMatchIndex_CyclicStopwatchGoal_DoesNotCompleteStopStepFromStartClick()
    {
        var context = TaskContext.Create(
            "start the stopwatch then search greenwashing then write in word then stop the stopwatch",
            IntPtr.Zero,
            "clock.exe");
        Assert.Equal(4, context.Checklist.Count);

        var matched = context.FindBestActionMatchIndex(
            "Start StopwatchPlayPauseButton",
            out var skippedEarlierIndex);
        Assert.Equal(0, matched);
        Assert.Null(skippedEarlierIndex);

        context.CompleteChecklistItem(0);
        Assert.Equal(
            -1,
            context.FindBestActionMatchIndex("Start StopwatchPlayPauseButton", out _));
    }

    [Fact]
    public void FindBestActionMatchIndex_OutOfOrderJumpRequiresUniqueKeywordAndVerb()
    {
        var context = TaskContext.Create(
            "start the stopwatch then search greenwashing then stop the stopwatch",
            IntPtr.Zero,
            "clock.exe");

        var jumped = context.FindBestActionMatchIndex("greenwashing", out var skippedEarlierIndex);
        Assert.Equal(1, jumped);
        Assert.Equal(0, skippedEarlierIndex);

        context.CompleteChecklistItem(0);
        Assert.Equal(
            1,
            context.FindBestActionMatchIndex(
                "Click the Greenwashing Search Button",
                out _));

        var guarded = TaskContext.Create(
            "fill the form then stop the stopwatch",
            IntPtr.Zero,
            "clock.exe");
        Assert.Equal(
            -1,
            guarded.FindBestActionMatchIndex("Start StopwatchPlayPauseButton", out _));
        Assert.Equal(1, guarded.FindBestActionMatchIndex("Stopwatch Pause Button", out var pausedSkip));
        Assert.Equal(0, pausedSkip);
    }

    [Fact]
    public void MatchesFileAgentStep_IgnoresFailedLinesAndGatesOpenStepOnOpenedPaths()
    {
        var context = TaskContext.Create(
            "create notes.txt on desktop and open it",
            IntPtr.Zero,
            string.Empty);
        var createStep = context.Checklist[0];
        var openStep = context.Checklist[1];

        Assert.False(context.MatchesFileAgentStep(
            createStep,
            hasOpenedPaths: false,
            "FAILED write_file: created notes.txt on desktop"));
        Assert.False(context.MatchesFileAgentStep(
            openStep,
            hasOpenedPaths: false,
            "write_file: created notes.txt on desktop"));
        Assert.True(context.MatchesFileAgentStep(
            createStep,
            hasOpenedPaths: false,
            "write_file: created notes.txt on desktop"));
        Assert.True(context.MatchesFileAgentStep(
            openStep,
            hasOpenedPaths: true,
            "write_file: created notes.txt on desktop\nC:\\Desktop\\notes.txt"));
    }

    [Fact]
    public void ReplaceChecklist_MarksModelAuthored_ResetsStateAndCapsAtEight()
    {
        var context = TaskContext.Create("click save", IntPtr.Zero, "notepad.exe");
        context.CompleteChecklistItem(0);
        context.ChecklistNudgesUsed[0] = 1;
        context.FailedOrUnverifiedSteps.Add(0);

        context.ReplaceChecklist(
        [
            "  Start stopwatch  ", "", "Write in Word", "Stop stopwatch",
            "Four", "Five", "Six", "Seven", "Eight", "Nine"
        ]);

        Assert.True(context.IsModelAuthored);
        Assert.Equal(8, context.Checklist.Count);
        Assert.Equal("Start stopwatch", context.Checklist[0].Text);
        Assert.Equal("Stop stopwatch", context.Checklist[2].Text);
        Assert.All(context.Checklist, item => Assert.False(item.Completed));
        Assert.Empty(context.ChecklistNudgesUsed);
        Assert.Empty(context.FailedOrUnverifiedSteps);
        Assert.Contains("Eight", context.DestinationKeywords);
        Assert.DoesNotContain("Nine", context.DestinationKeywords);
    }

    [Fact]
    public void SeedChecklist_SplitsSentenceBreaks()
    {
        var context = TaskContext.Create(
            "Open the portal. Read the balance; tell me the total.",
            IntPtr.Zero,
            "browser.exe");

        Assert.False(context.IsModelAuthored);
        Assert.Equal(3, context.Checklist.Count);
        Assert.Equal("Open the portal", context.Checklist[0].Text);
        Assert.Equal("Read the balance", context.Checklist[1].Text);
        Assert.Equal("tell me the total", context.Checklist[2].Text);
    }
}
