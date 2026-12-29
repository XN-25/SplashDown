using SplashDown.Orchestration;

namespace SplashDown.Orchestration.Tests;

public sealed class TaskContextTests
{
    [Fact]
    public void Create_SeedsBoundedChecklistAndTracksVerifiedDestinationProgress()
    {
        var context = TaskContext.Create(
            "open the portal, then open payment history, then read the balance, then tell me the due date, then open help",
            new IntPtr(42),
            "browser.exe");

        Assert.Equal(TaskContext.MaxChecklistItems, context.Checklist.Count);
        Assert.Contains("date", context.DestinationKeywords);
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
}
