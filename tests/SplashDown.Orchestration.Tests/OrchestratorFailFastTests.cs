using SplashDown.Core.Models;
using SplashDown.Orchestration;
using SplashDown.Screen;

namespace SplashDown.Orchestration.Tests;

public class OrchestratorFailFastTests
{
    private sealed class Harness
    {
        public Harness(
            FakePlanner planner,
            PolicyResult? policy = null,
            FakeExecutor? executor = null,
            FakeWindowProvider? provider = null)
        {
            Log = [];
            Hud = new FakeHud();
            Provider = provider ?? new FakeWindowProvider(
                [TestData.Window()],
                [TestData.Frame([1, 2, 3]), TestData.Frame([4, 5, 6])],
                Log);
            Grounding = new FakeGrounding(
                [
                    new UIElement
                    {
                        Id = "btn-save",
                        Name = "Save",
                        ControlType = "ControlType.Button",
                        BoundingBox = TestData.Box()
                    }
                ],
                Log);
            Planner = planner;
            Safety = new FakeSafety(policy, Log);
            Executor = executor ?? new FakeExecutor(log: Log);
            Settle = new FakeSettleWatcher(log: Log);
            Verification = new FakeVerificationService(log: Log);
            Orchestrator = new Orchestrator(
                Hud,
                Grounding,
                Planner,
                Safety,
                Executor,
                Settle,
                Verification,
                Provider);
        }

        public List<string> Log { get; }
        public FakeHud Hud { get; }
        public FakeWindowProvider Provider { get; }
        public FakeGrounding Grounding { get; }
        public FakePlanner Planner { get; }
        public FakeSafety Safety { get; }
        public FakeExecutor Executor { get; }
        public FakeSettleWatcher Settle { get; }
        public FakeVerificationService Verification { get; }
        public Orchestrator Orchestrator { get; }
    }

    private static Task<string> NextStatusAsync(Orchestrator orchestrator, string expected)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        orchestrator.StatusChanged += status =>
        {
            if (status == expected)
            {
                tcs.TrySetResult(status);
            }
        };
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static Task<ExecutionReceipt> NextReceiptAsync(Orchestrator orchestrator)
    {
        var tcs = new TaskCompletionSource<ExecutionReceipt>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        orchestrator.ReceiptProduced += receipt => tcs.TrySetResult(receipt);
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static readonly string[] InternalTerms =
    [
        "orchestrat",
        "capturing",
        "target window",
        "retrying",
        "retry",
        "provider",
        "mechanism",
        "gemini",
        "openrouter",
        "nemotron",
        "settlewatcher",
        "executor",
        "grounding",
        "intent",
        "transport",
    ];

    private static void AssertNoInternalTerms(IEnumerable<string> values)
    {
        foreach (var value in values)
        {
            foreach (var term in InternalTerms)
            {
                Assert.DoesNotContain(term, value, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public async Task NoApiKey_EmitsFriendlyStatusOnce_NoRetry_ExecutorNotCalled()
    {
        var planner = new FakePlanner(TestData.ClickIntent(), isAvailable: false);
        var harness = new Harness(planner);
        var noKey = StatusNarrator.For(StatusPhase.NoKey);

        await harness.Orchestrator.StartAsync(CancellationToken.None);

        // First-run idle nudge is shown while the planner has no key.
        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.ReadyNoKey));

        var events = new List<string>();
        harness.Orchestrator.StatusChanged += events.Add;
        var terminalTask = NextStatusAsync(harness.Orchestrator, noKey);

        harness.Hud.RaisePrompt("open the website and buy tickets");
        var terminal = await terminalTask;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(noKey, terminal);
        Assert.Equal(0, planner.Calls);
        Assert.Empty(planner.Commands);
        Assert.Empty(harness.Executor.Executed);
        Assert.Empty(harness.Safety.Evaluated);
        Assert.Equal(1, events.Count(status => status == noKey));
        Assert.Equal(1, harness.Hud.IdleStatuses.Count(status => status == noKey));
        AssertNoInternalTerms(events);
        AssertNoInternalTerms(harness.Hud.IdleStatuses);
    }

    [Fact]
    public async Task TransientPlannerFailure_RetriesBoundedThenTerminalFriendlyFailure()
    {
        var planner = new FakePlanner(
            TestData.ClickIntent(),
            handler: (_, _) => throw new InvalidOperationException("transport offline"));
        var harness = new Harness(planner);
        var transient = StatusNarrator.For(StatusPhase.TransientFailure);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        var events = new List<string>();
        harness.Orchestrator.StatusChanged += events.Add;
        var terminalTask = NextStatusAsync(harness.Orchestrator, transient);

        harness.Hud.RaisePrompt("click save");
        var terminal = await terminalTask;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(transient, terminal);
        Assert.Equal(2, planner.Calls);
        Assert.Empty(harness.Executor.Executed);
        Assert.Empty(harness.Safety.Evaluated);
        Assert.Equal(1, events.Count(status => status == transient));
        Assert.Contains(harness.Hud.IdleStatuses, status => status == transient);
        AssertNoInternalTerms(events);
        AssertNoInternalTerms(harness.Hud.IdleStatuses);
    }

    [Fact]
    public async Task PlannerNoopFallback_RetriesBoundedThenTerminalFriendlyFailure()
    {
        var noop = new ActionIntent
        {
            ActionType = "noop",
            Target = string.Empty,
            Parameters = new Dictionary<string, string>()
        };
        var planner = new FakePlanner(noop);
        var harness = new Harness(planner);
        var transient = StatusNarrator.For(StatusPhase.TransientFailure);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        var terminalTask = NextStatusAsync(harness.Orchestrator, transient);

        harness.Hud.RaisePrompt("click save");
        var terminal = await terminalTask;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(transient, terminal);
        Assert.Equal(2, planner.Calls);
        Assert.Empty(harness.Executor.Executed);
        Assert.Empty(harness.Safety.Evaluated);
    }

    [Fact]
    public async Task LocalRoute_SkipsCloudPlanner_ButStillPassesSafetyGateAndPipeline()
    {
        // Planner is unavailable: local routing must still work offline.
        var planner = new FakePlanner(TestData.ClickIntent(), isAvailable: false);
        var harness = new Harness(planner);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(harness.Orchestrator);
        harness.Hud.RaisePrompt("open notepad");
        var receipt = await receiptTask;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(0, planner.Calls);
        Assert.DoesNotContain("plan", harness.Log);
        Assert.DoesNotContain("ground", harness.Log);

        var evaluated = Assert.Single(harness.Safety.Evaluated);
        Assert.Equal("launch_app", evaluated.ActionType);
        Assert.Equal("notepad.exe", evaluated.Target);

        var executed = Assert.Single(harness.Executor.Executed);
        Assert.Contains("safety", harness.Log);
        Assert.Contains("execute", harness.Log);
        Assert.True(harness.Log.IndexOf("safety") < harness.Log.IndexOf("execute"));

        Assert.Equal(1, harness.Settle.Calls);
        Assert.Single(harness.Verification.Calls);
        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.True(receipt.Verified);
        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Success));
        Assert.Equal("launch_app", executed.ActionType);
    }

    [Fact]
    public async Task LocalRoute_SafetyPolicyBlocks_ExecutorNeverCalled()
    {
        var planner = new FakePlanner(TestData.ClickIntent(), isAvailable: false);
        var blocked = new PolicyResult
        {
            Decision = PolicyDecision.Blocked,
            Reason = "Blocked by test policy."
        };
        var harness = new Harness(planner, policy: blocked);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(harness.Orchestrator);
        harness.Hud.RaisePrompt("open notepad");
        var receipt = await receiptTask;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(0, planner.Calls);
        Assert.Single(harness.Safety.Evaluated);
        Assert.Empty(harness.Executor.Executed);
        Assert.True(receipt.Blocked);
        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Blocked));
        AssertNoInternalTerms(harness.Hud.IdleStatuses);
    }
}
