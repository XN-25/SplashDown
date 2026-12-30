using SplashDown.Cloud;
using SplashDown.Cloud.Decisions;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;
using SplashDown.Orchestration;
using SplashDown.Screen;

namespace SplashDown.Orchestration.Tests;

public class RestBatchingTests
{
    private sealed class ScriptedPlanner : ICloudPlanner, IPlannerAvailability, IDetailedCloudPlanner
    {
        private readonly Func<int, PlannerResponse> _responder;

        public ScriptedPlanner(Func<int, PlannerResponse> responder)
        {
            _responder = responder;
        }

        public bool IsAvailable => true;

        public int Calls { get; private set; }

        public List<PlannerRequest> Requests { get; } = [];

        public Task<ActionIntent> PlanAsync(string userCommand, List<UIElement> context)
        {
            throw new InvalidOperationException("REST batching tests use the detailed planner path.");
        }

        public Task<PlannerResponse> PlanDetailedAsync(PlannerRequest request, CancellationToken ct)
        {
            Calls++;
            Requests.Add(request);
            return Task.FromResult(_responder(Calls));
        }
    }

    private sealed class ScriptedWindowProvider : IWindowProvider
    {
        private readonly Queue<CapturedFrame?> _frames;

        public ScriptedWindowProvider(IEnumerable<CapturedFrame?> frames)
        {
            _frames = new Queue<CapturedFrame?>(frames);
            Windows = [TestData.Window()];
        }

        public List<CapturedWindow> Windows { get; }

        public int CaptureCalls { get; private set; }

        public IReadOnlyList<CapturedWindow> Enumerate() => Windows;

        public CapturedFrame? CaptureTarget(Func<CapturedWindow, bool> filter)
        {
            CaptureCalls++;
            if (!Windows.Any(filter))
            {
                return null;
            }

            return _frames.Count > 0 ? _frames.Dequeue() : null;
        }
    }

    private sealed class Harness
    {
        public Harness(
            ICloudPlanner planner,
            IActionExecutor? executor = null,
            FakeGrounding? grounding = null,
            IWindowProvider? windowProvider = null,
            IGoalJudge? judge = null)
        {
            Hud = new FakeHud();
            RunLog = new FakeRunLog();
            Grounding = grounding ?? new FakeGrounding(
            [
                new UIElement
                {
                    Id = "btn-save",
                    Name = "Save",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box()
                }
            ]);
            WindowProvider = windowProvider ?? new ScriptedWindowProvider(
                Enumerable.Range(0, 80)
                    .Select(index => (CapturedFrame?)TestData.Frame([(byte)index, 1, 2])));
            Orchestrator = new Orchestrator(
                Hud,
                Grounding,
                planner,
                new FakeSafety(),
                executor ?? new FakeExecutor(),
                new FakeSettleWatcher(),
                new FakeVerificationService(),
                WindowProvider,
                runLog: RunLog,
                judge: judge);
        }

        public FakeHud Hud { get; }
        public FakeRunLog RunLog { get; }
        public FakeGrounding Grounding { get; }
        public IWindowProvider WindowProvider { get; }
        public Orchestrator Orchestrator { get; }
    }

    private static Task NextTerminalAsync(FakeHud hud, string expected)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        hud.IdleStatusSet += status =>
        {
            if (status == expected)
            {
                tcs.TrySetResult(status);
            }
        };
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static ActionIntent Intent(
        string action,
        string target,
        params (string Key, string Value)[] parameters)
    {
        return new ActionIntent
        {
            ActionType = action,
            Target = target,
            Parameters = parameters.ToDictionary(pair => pair.Key, pair => pair.Value)
        };
    }

    private static PlannerResponse Plan(params ActionIntent[] intents)
    {
        return new PlannerResponse(intents, false, null);
    }

    [Fact]
    public async Task RestBatch_ExecutesSequentialIntents_AndStopsAtMidBatchFailure()
    {
        var planner = new ScriptedPlanner(call => call == 1
            ? Plan(
                Intent("click_element", "btn-one"),
                Intent("click_element", "btn-two"),
                Intent("click_element", "btn-three"))
            : new PlannerResponse(Array.Empty<ActionIntent>(), false, "All done."));
        var receipts = new Queue<ActionReceipt>(
        [
            new ActionReceipt { Status = ActionStatus.Success, Message = "Mechanism=Test; ok" },
            new ActionReceipt { Status = ActionStatus.Failed, Message = "Mechanism=Test; failed" }
        ]);
        var executor = new FakeExecutor(handler: (_, _) => Task.FromResult(receipts.Dequeue()));
        var grounding = new FakeGrounding(
        [
            new UIElement
            {
                Id = "btn-one",
                Name = "One",
                ControlType = "ControlType.Button",
                BoundingBox = TestData.Box()
            }
        ]);
        var harness = new Harness(planner, executor, grounding);
        var failed = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.ExecuteFailed));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click all three");
        await failed;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, planner.Calls);
        Assert.Equal(2, executor.Executed.Count);
        Assert.Equal("btn-one", executor.Executed[0].Target);
        Assert.Equal("btn-two", executor.Executed[1].Target);
        Assert.DoesNotContain(executor.Executed, intent => intent.Target == "btn-three");
        Assert.Equal(2, grounding.Calls);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[ground] elements=1 batch-step=2", StringComparison.Ordinal));
        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.ExecuteFailed));
        Assert.DoesNotContain(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Success));
    }

    [Fact]
    public async Task RestBatch_CapsEachPlanAtFiveSequentialSteps()
    {
        var intents = Enumerable.Range(1, 7)
            .Select(index => Intent("click_element", $"btn-{index}"))
            .ToArray();
        var planner = new ScriptedPlanner(call => call == 1
            ? new PlannerResponse(intents, false, null)
            : new PlannerResponse(Array.Empty<ActionIntent>(), false, "All done."));
        var executor = new FakeExecutor();
        var harness = new Harness(planner, executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click seven");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, planner.Calls);
        Assert.Equal(5, executor.Executed.Count);
        Assert.Equal(
            new[] { "btn-1", "btn-2", "btn-3", "btn-4", "btn-5" },
            executor.Executed.Select(intent => intent.Target).ToArray());
        Assert.Equal("All done.", harness.Hud.LastAnswer);
    }

    [Fact]
    public async Task RestBatch_TargetDisappearsMidBatch_StopsBeforeExecutingRemainingSteps()
    {
        var planner = new ScriptedPlanner(_ => Plan(
            Intent("click_element", "btn-one"),
            Intent("click_element", "btn-two"),
            Intent("click_element", "btn-three")));
        var executor = new FakeExecutor();
        var windowProvider = new ScriptedWindowProvider(
        [
            TestData.Frame([1, 2, 3]),
            TestData.Frame([4, 5, 6]),
            null
        ]);
        var harness = new Harness(planner, executor, windowProvider: windowProvider);
        var cannotSee = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.CannotSeeWindow));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click all three");
        await cannotSee;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, planner.Calls);
        Assert.Single(executor.Executed);
        Assert.Equal("btn-one", executor.Executed[0].Target);
        Assert.Equal(3, windowProvider.CaptureCalls);
        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.CannotSeeWindow));
        Assert.DoesNotContain(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Success));
    }

    [Fact]
    public async Task RestBatch_DistinctKeyCombosOnSameTarget_AreNotBlockedAsRepeats()
    {
        var planner = new ScriptedPlanner(call => call switch
        {
            1 => Plan(Intent("key_combo", "RootWebArea", ("keys", "up"))),
            2 => Plan(Intent("key_combo", "RootWebArea", ("keys", "right"))),
            _ => new PlannerResponse(Array.Empty<ActionIntent>(), false, "All done.")
        });
        var executor = new FakeExecutor();
        var judge = new FakeGoalJudge();
        var harness = new Harness(planner, executor, judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("navigate");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(3, planner.Calls);
        Assert.Equal(2, executor.Executed.Count);
        Assert.Equal("up", executor.Executed[0].Parameters["keys"]);
        Assert.Equal("right", executor.Executed[1].Parameters["keys"]);
        Assert.Equal(1, judge.CallsCount);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[step]", StringComparison.Ordinal) &&
                    line.Contains("repeat", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("rest completion rejected", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.Hud.IdleStatuses,
            status => status == StatusNarrator.For(StatusPhase.VerifyFailed));
    }

    [Fact]
    public async Task RestBatch_DistinctClickCoords_AreNotBlockedAsRepeats()
    {
        var planner = new ScriptedPlanner(call => call switch
        {
            1 => Plan(Intent("click_coords", string.Empty, ("x", "0.2"), ("y", "0.3"))),
            2 => Plan(Intent("click_coords", string.Empty, ("x", "0.8"), ("y", "0.7"))),
            _ => new PlannerResponse(Array.Empty<ActionIntent>(), false, "All done.")
        });
        var executor = new FakeExecutor();
        var judge = new FakeGoalJudge();
        var harness = new Harness(planner, executor, judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click both");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(3, planner.Calls);
        Assert.Equal(2, executor.Executed.Count);
        Assert.Equal("0.2", executor.Executed[0].Parameters["x"]);
        Assert.Equal("0.8", executor.Executed[1].Parameters["x"]);
        Assert.Equal(1, judge.CallsCount);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[step]", StringComparison.Ordinal) &&
                    line.Contains("repeat", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("rest completion rejected", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.Hud.IdleStatuses,
            status => status == StatusNarrator.For(StatusPhase.VerifyFailed));
    }

    [Fact]
    public async Task RestBatch_IdenticalClickElementRepeat_StopsAndConsultsJudge()
    {
        var planner = new ScriptedPlanner(_ => Plan(Intent("click_element", "btn-save")));
        var executor = new FakeExecutor();
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.2d, 0.9d, "Not visible yet.", WasEvaluated: true),
            new GoalJudgment(true, 0.95d, 0.9d, "Visible now.", WasEvaluated: true));
        var harness = new Harness(planner, executor, judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(3, planner.Calls);
        Assert.Single(executor.Executed);
        Assert.Equal(2, judge.CallsCount);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[step]", StringComparison.Ordinal) &&
                    line.Contains("repeat click_element btn-save", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestJudgeRejectsCompletion_ReplansWithJudgeHistoryUntilApproved()
    {
        var planner = new ScriptedPlanner(call => call switch
        {
            1 => Plan(Intent("click_element", "btn-save")),
            2 => new PlannerResponse(Array.Empty<ActionIntent>(), false, "All done."),
            _ => new PlannerResponse(Array.Empty<ActionIntent>(), false, "All done.")
        });
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.2, 0.9, "Not visible yet.", WasEvaluated: true),
            new GoalJudgment(true, 0.93, 0.9, "Visible now.", WasEvaluated: true));
        var harness = new Harness(planner, judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(3, planner.Calls);
        Assert.Equal(2, judge.CallsCount);
        Assert.Contains("click_element btn-save", planner.Requests[1].History);
        Assert.Contains("click_element btn-save", planner.Requests[2].History);
        Assert.Contains("Judge check: goal not yet visibly achieved", planner.Requests[2].History);
        Assert.Equal("All done.", harness.Hud.LastAnswer);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("rest completion rejected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestJudgeRejectsFinalStepCompletion_TerminatesVerifyFailed()
    {
        var planner = new ScriptedPlanner(call => call < 25
            ? Plan(Intent("click_element", $"btn-{call}"))
            : new PlannerResponse(Array.Empty<ActionIntent>(), false, "All done."));
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.1, 0.95, "Never achieved.", WasEvaluated: true));
        var harness = new Harness(planner, judge: judge);
        var verifyFailed = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.VerifyFailed));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("never finishes");
        await verifyFailed;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(25, planner.Calls);
        Assert.Equal(1, judge.CallsCount);
        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.VerifyFailed));
        Assert.DoesNotContain(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Success));
        Assert.Empty(harness.Hud.Results);
    }

    [Fact]
    public async Task RestJudgeNotEvaluated_AllowsCompletion()
    {
        var planner = new ScriptedPlanner(call => call == 1
            ? Plan(Intent("click_element", "btn-save"))
            : new PlannerResponse(Array.Empty<ActionIntent>(), false, "All done."));
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0d, 0d, "unavailable", WasEvaluated: false));
        var harness = new Harness(planner, judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, planner.Calls);
        Assert.Equal(1, judge.CallsCount);
        Assert.Equal("All done.", harness.Hud.LastAnswer);
        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Success));
    }

    [Fact]
    public async Task RestEmptyIntents_AfterCompletedStep_JudgeAchieved_Succeeds()
    {
        var planner = new ScriptedPlanner(call => call == 1
            ? Plan(Intent("click_element", "btn-save"))
            : new PlannerResponse(Array.Empty<ActionIntent>(), false, """{"intents":[]}"""));
        var judge = new FakeGoalJudge();
        var harness = new Harness(planner, judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, planner.Calls);
        Assert.Equal(1, judge.CallsCount);
        Assert.Contains(
            judge.Calls[0].History,
            entry => entry.Contains("click_element btn-save", StringComparison.Ordinal) &&
                     entry.Contains("notepad.exe", StringComparison.Ordinal));
        Assert.Equal("Done.", harness.Hud.LastAnswer);
        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Success));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("status=completed reason=empty-intents", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestRetryAttempt_EnablesThinkingOnSecondAttempt()
    {
        var planner = new ScriptedPlanner(call => call == 1
            ? throw new HttpRequestException("Planner busy.")
            : new PlannerResponse(Array.Empty<ActionIntent>(), false, "All done."));
        var harness = new Harness(planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, planner.Calls);
        Assert.False(planner.Requests[0].EnableThinking);
        Assert.True(planner.Requests[1].EnableThinking);
        Assert.Equal("All done.", harness.Hud.LastAnswer);
    }

    [Fact]
    public async Task RestStructuredAnswer_IsSurfacedWithoutExecutingIntents()
    {
        const string answer = "Combinations are used because order does not matter.";
        var planner = new ScriptedPlanner(_ =>
            new PlannerResponse(Array.Empty<ActionIntent>(), false, answer));
        var judge = new FakeGoalJudge(
            new GoalJudgment(true, 0.97d, 0.95d, "Answer is visible.", WasEvaluated: true));
        var executor = new FakeExecutor();
        var harness = new Harness(planner, executor: executor, judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("what's the answer to the question on screen?");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(answer, harness.Hud.LastAnswer);
        Assert.Equal(1, planner.Calls);
        var judgeCall = Assert.Single(judge.Calls);
        Assert.Equal(answer, judgeCall.AssistantAnswer);
        Assert.Empty(executor.Executed);
    }

    [Fact]
    public async Task RestAfterFailure_EnablesThinkingOnNextPlanningCall()
    {
        var planner = new ScriptedPlanner(call => call <= 2
            ? Plan(Intent("click_element", "btn-save"))
            : new PlannerResponse(Array.Empty<ActionIntent>(), false, "All done."));
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.2, 0.9, "Still not achieved.", WasEvaluated: true),
            new GoalJudgment(true, 0.93, 0.9, "Achieved.", WasEvaluated: true));
        var harness = new Harness(planner, judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(3, planner.Calls);
        Assert.False(planner.Requests[0].EnableThinking);
        Assert.False(planner.Requests[1].EnableThinking);
        Assert.True(planner.Requests[2].EnableThinking);
        Assert.Equal("All done.", harness.Hud.LastAnswer);
    }

    [Fact]
    public async Task RestEmptyIntents_WithNoHistory_ReturnsEmptyPlanWithoutJudgeCheck()
    {
        var planner = new ScriptedPlanner(_ =>
            new PlannerResponse(Array.Empty<ActionIntent>(), false, """{"intents":[]}"""));
        var judge = new FakeGoalJudge();
        var harness = new Harness(planner, judge: judge);
        var empty = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.EmptyPlan));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save");
        await empty;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, planner.Calls);
        Assert.Equal(0, judge.CallsCount);
        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.EmptyPlan));
        Assert.DoesNotContain(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Success));
    }

    [Fact]
    public async Task RestEmptyDesktop_PureQuestion_DoesNotSendZeroByteScreenshot()
    {
        var planner = new ScriptedPlanner(_ =>
            new PlannerResponse(Array.Empty<ActionIntent>(), false, "Done."));
        var emptyWindows = new ScriptedWindowProvider(Array.Empty<CapturedFrame?>());
        emptyWindows.Windows.Clear();
        var harness = new Harness(planner, windowProvider: emptyWindows);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("hi");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Single(planner.Requests);
        Assert.Empty(planner.Requests[0].Screenshots);
    }
}
