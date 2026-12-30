using SplashDown.Core.Models;
using SplashDown.Orchestration;
using SplashDown.Safety;
using SplashDown.Screen;

namespace SplashDown.Orchestration.Tests;

public class OrchestratorFlowTests
{
    private sealed class Harness
    {
        public Harness(
            ActionIntent intent,
            PolicyResult? policy = null,
            FakeExecutor? executor = null,
            FakeWindowProvider? provider = null,
            IWindowProvider? customProvider = null,
            FakeSettleWatcher? settle = null,
            FakeVerificationService? verification = null,
            FakeGrounding? grounding = null,
            TimeSpan? minPostActionSettle = null,
            TimeSpan? launchPollInterval = null,
            TimeSpan? launchWindowTimeout = null,
            TimeSpan? launchPaintSettleDelay = null)
        {
            Log = [];
            Hud = new FakeHud();
            RunLog = new FakeRunLog();
            Provider = provider ?? new FakeWindowProvider(
                [TestData.Window()],
                [TestData.Frame([1, 2, 3]), TestData.Frame([4, 5, 6])],
                Log);
            Grounding = grounding ?? new FakeGrounding(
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
            Planner = new FakePlanner(intent, Log);
            Safety = new FakeSafety(policy, Log);
            Executor = executor ?? new FakeExecutor(log: Log);
            Settle = settle ?? new FakeSettleWatcher(log: Log);
            Verification = verification ?? new FakeVerificationService(log: Log);
            Orchestrator = new Orchestrator(
                Hud,
                Grounding,
                Planner,
                Safety,
                Executor,
                Settle,
                Verification,
                customProvider ?? Provider,
                runLog: RunLog,
                minPostActionSettle: minPostActionSettle,
                launchPollInterval: launchPollInterval,
                launchWindowTimeout: launchWindowTimeout,
                launchPaintSettleDelay: launchPaintSettleDelay);
        }

        public List<string> Log { get; }
        public FakeHud Hud { get; }
        public FakeRunLog RunLog { get; }
        public FakeWindowProvider Provider { get; }
        public FakeGrounding Grounding { get; }
        public FakePlanner Planner { get; }
        public FakeSafety Safety { get; }
        public FakeExecutor Executor { get; }
        public FakeSettleWatcher Settle { get; }
        public FakeVerificationService Verification { get; }
        public Orchestrator Orchestrator { get; }
    }

    private static Task<ExecutionReceipt> NextReceiptAsync(Orchestrator orchestrator)
    {
        var tcs = new TaskCompletionSource<ExecutionReceipt>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        orchestrator.ReceiptProduced += receipt => tcs.TrySetResult(receipt);
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Foreground ghost window (82-byte blank capture) in front of a real
    /// window, mirroring a cloaked helper HWND such as 0x2015A.
    /// </summary>
    private sealed class GhostThenRealWindowProvider : IWindowProvider, IForegroundWindowSource
    {
        public const int GhostHwndValue = 0x2015A;
        public const int RealHwndValue = 0x200;

        public static readonly IntPtr GhostHwnd = new(GhostHwndValue);
        public static readonly IntPtr RealHwnd = new(RealHwndValue);
        public static readonly byte[] GhostBytes = new byte[82];
        public static readonly byte[] RealBytes = Enumerable.Repeat((byte)0x42, 1024).ToArray();

        public List<CapturedWindow> Windows { get; } =
        [
            new(GhostHwnd, "ghost.exe", "Ghost", 0, 0, 800, 600),
            new(RealHwnd, "notepad.exe", "Notes", 10, 20, 640, 480)
        ];

        public IntPtr Foreground { get; set; } = GhostHwnd;

        public List<IntPtr> Requests { get; } = [];

        public IReadOnlyList<CapturedWindow> Enumerate() => Windows;

        public IntPtr GetForegroundHwnd() => Foreground;

        public CapturedFrame? CaptureTarget(Func<CapturedWindow, bool> filter)
        {
            var window = Windows.FirstOrDefault(item => filter(item) && item.Hwnd == Foreground) ??
                         Windows.FirstOrDefault(filter);
            if (window is null)
            {
                return null;
            }

            Requests.Add(window.Hwnd);
            return window.Hwnd == GhostHwnd
                ? new CapturedFrame(GhostBytes, 0, 0, 800, 600, "ghost.exe")
                : new CapturedFrame(RealBytes, 10, 20, 640, 480, "notepad.exe");
        }
    }

    [Fact]
    public async Task Prompt_GhostForegroundCapture_IsSkippedForNextUsableWindow()
    {
        var provider = new GhostThenRealWindowProvider();
        var hud = new FakeHud();
        var verification = new FakeVerificationService();
        var runLog = new FakeRunLog();
        var intent = TestData.ClickIntent();
        var orchestrator = new Orchestrator(
            hud,
            new FakeGrounding(
            [
                new UIElement
                {
                    Id = "btn-save",
                    Name = "Save",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box()
                }
            ]),
            new FakePlanner(intent),
            new FakeSafety(),
            new FakeExecutor(),
            new FakeSettleWatcher(),
            verification,
            provider,
            runLog: runLog);

        var receipt = new TaskCompletionSource<ExecutionReceipt>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        orchestrator.ReceiptProduced += r => receipt.TrySetResult(r);

        await orchestrator.StartAsync(CancellationToken.None);
        hud.RaisePrompt("click save");
        await receipt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await orchestrator.StopAsync();

        // The ghost is tried first but its 82-byte frame is rejected; the real
        // window supplies the frame that reaches verification.
        Assert.Equal(
            new[] { GhostThenRealWindowProvider.GhostHwnd, GhostThenRealWindowProvider.RealHwnd },
            provider.Requests.Take(2));
        Assert.Equal(
            GhostThenRealWindowProvider.RealBytes,
            Assert.Single(verification.Calls).Before.PngBytes);
        Assert.DoesNotContain(
            runLog.Lines,
            line => line.Contains("hwnd=0x2015A", StringComparison.Ordinal));
        Assert.Contains(
            runLog.Lines,
            line => line.Contains("hwnd=0x200", StringComparison.Ordinal) &&
                    line.Contains("bytes=1024", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HappyPath_PlanAllowed_ExecuteSettleVerifySuccess()
    {
        var intent = TestData.ClickIntent();
        var harness = new Harness(intent);

        // Subscribe before processing; consume the next receipt after prompting.
        var nextReceipt = new TaskCompletionSource<ExecutionReceipt>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Orchestrator.ReceiptProduced += receipt => nextReceipt.TrySetResult(receipt);
        var statusEvents = new List<string>();
        harness.Orchestrator.StatusChanged += statusEvents.Add;

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        var receipt = await nextReceipt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.Orchestrator.StopAsync();

        Assert.Same(intent, receipt.Intent);
        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Equal("Test", receipt.Mechanism);
        Assert.Null(receipt.Error);
        Assert.True(receipt.Verified);

        Assert.Single(harness.Planner.Commands);
        Assert.Equal("click save", harness.Planner.Commands[0]);
        Assert.NotNull(harness.Planner.LastContext);
        Assert.Equal("btn-save", Assert.Single(harness.Planner.LastContext!).Id);
        Assert.Equal(intent, Assert.Single(harness.Safety.Evaluated));
        Assert.Equal(intent, Assert.Single(harness.Executor.Executed));
        Assert.Equal(1, harness.Settle.Calls);
        var verification = Assert.Single(harness.Verification.Calls);
        Assert.Same(intent, verification.Intent);
        Assert.NotSame(verification.Before, verification.After);
        Assert.Equal(2, harness.Provider.Filters.Count);

        Assert.Equal(
            new[]
            {
                "capture", "ground", "plan", "safety", "execute", "settle", "capture", "verify"
            },
            harness.Log);
        Assert.Contains(statusEvents, status => status == StatusNarrator.For(StatusPhase.Success));
        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Success));
        Assert.Contains(StatusNarrator.For(StatusPhase.Capture), harness.Hud.RunningSteps);
        Assert.Contains(StatusNarrator.For(StatusPhase.Ground), harness.Hud.RunningSteps);
        Assert.Contains(StatusNarrator.For(StatusPhase.Plan), harness.Hud.RunningSteps);
        Assert.Contains(StatusNarrator.For(StatusPhase.Execute), harness.Hud.RunningSteps);
        Assert.Contains(StatusNarrator.For(StatusPhase.Settle), harness.Hud.RunningSteps);
        Assert.Contains(StatusNarrator.For(StatusPhase.Verify), harness.Hud.RunningSteps);
        Assert.Single(harness.Orchestrator.Receipts);
    }

    [Fact]
    public async Task SafetyBlocked_PlannerIntentBlocked_NoExecutionNoSettleNoVerify()
    {
        var intent = TestData.ClickIntent("btn-delete");
        var blocked = new PolicyResult
        {
            Decision = PolicyDecision.Blocked,
            Reason = "Blocked due to prohibited keyword 'format'."
        };
        var harness = new Harness(intent, policy: blocked);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(harness.Orchestrator);
        harness.Hud.RaisePrompt("click delete");
        var receipt = await receiptTask;
        await harness.Orchestrator.StopAsync();

        Assert.Same(intent, receipt.Intent);
        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.Null(receipt.Mechanism);
        Assert.Contains("Blocked", receipt.Error, StringComparison.Ordinal);
        Assert.False(receipt.Verified);
        Assert.Empty(harness.Executor.Executed);
        Assert.Equal(0, harness.Settle.Calls);
        Assert.Empty(harness.Verification.Calls);
        Assert.Empty(harness.Hud.Confirmations);
        Assert.DoesNotContain("execute", harness.Log);
        Assert.Equal(intent, Assert.Single(harness.Safety.Evaluated));
        Assert.True(receipt.Blocked);
        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Blocked));
    }

    [Fact]
    public async Task Confirmation_UserConfirms_ThenExecutesAndVerifies()
    {
        var intent = TestData.ClickIntent("btn-delete");
        var needsConfirmation = new PolicyResult
        {
            Decision = PolicyDecision.NeedsConfirmation,
            Reason = "Requires confirmation due to sensitive keyword 'delete'."
        };
        var harness = new Harness(intent, policy: needsConfirmation);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(harness.Orchestrator);
        harness.Hud.RaisePrompt("delete item");

        var description = await harness.Hud.ConfirmationShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(needsConfirmation.Reason, description);
        Assert.Empty(harness.Executor.Executed);

        harness.Hud.RaiseConfirmation(true);
        var receipt = await receiptTask;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.True(receipt.Verified);
        Assert.Equal(intent, Assert.Single(harness.Executor.Executed));
        Assert.Equal(1, harness.Settle.Calls);
        Assert.Single(harness.Verification.Calls);
        Assert.Single(harness.Hud.Confirmations);
    }

    [Fact]
    public async Task Confirmation_UserCancels_NoExecutionCancelledReceipt()
    {
        var intent = TestData.ClickIntent("btn-delete");
        var needsConfirmation = new PolicyResult
        {
            Decision = PolicyDecision.NeedsConfirmation,
            Reason = "Requires confirmation."
        };
        var harness = new Harness(intent, policy: needsConfirmation);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(harness.Orchestrator);
        harness.Hud.RaisePrompt("delete item");
        await harness.Hud.ConfirmationShown.Task.WaitAsync(TimeSpan.FromSeconds(5));

        harness.Hud.RaiseConfirmation(false);
        var receipt = await receiptTask;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.False(receipt.Verified);
        Assert.Contains("Cancelled", receipt.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(harness.Executor.Executed);
        Assert.Equal(0, harness.Settle.Calls);
        Assert.Empty(harness.Verification.Calls);
        Assert.DoesNotContain("execute", harness.Log);
    }

    [Fact]
    public async Task LocalPower_SleepAfterConfirmation_SucceedsImmediately_WithoutJudgeOrFallback()
    {
        var hud = new FakeHud();
        var runLog = new FakeRunLog();
        var planner = new FakePlanner(TestData.ClickIntent());
        var executor = new FakeExecutor();
        var settle = new FakeSettleWatcher();
        var verification = new FakeVerificationService();
        var judge = new FakeGoalJudge();
        var rescue = new FakeRescuePlanner();
        var provider = new FakeWindowProvider(
            [TestData.Window()],
            Enumerable.Range(0, 4)
                .Select(index => TestData.Frame([(byte)(index + 1)]))
                .ToList());
        var orchestrator = new Orchestrator(
            hud,
            new FakeGrounding(
            [
                new UIElement
                {
                    Id = "btn-save",
                    Name = "Save",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box()
                }
            ]),
            planner,
            new SafetyPolicy(),
            executor,
            settle,
            verification,
            provider,
            runLog: runLog,
            judge: judge,
            rescuePlanner: rescue);

        await orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(orchestrator);
        hud.RaisePrompt("sleep my laptop");

        var description = await hud.ConfirmationShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Confirm Windows action: sleep?", description);
        Assert.Empty(executor.Executed);

        hud.RaiseConfirmation(true);
        var receipt = await receiptTask;
        await orchestrator.StopAsync();

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.True(receipt.Verified);
        Assert.Null(receipt.Error);
        var executed = Assert.Single(executor.Executed);
        Assert.Equal("system_power", executed.ActionType);
        Assert.Equal("sleep", executed.Target);
        Assert.Equal("sleep", executed.Parameters["action"]);
        Assert.Equal(0, settle.Calls);
        Assert.Empty(verification.Calls);
        Assert.Equal(0, planner.Calls);
        Assert.Equal(0, judge.CallsCount);
        Assert.Empty(rescue.Requests);
        Assert.Contains("Done.", hud.Results);
        Assert.Contains(hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Success));
        Assert.Contains(
            runLog.Lines,
            line => line.Contains("reason=system-power", StringComparison.Ordinal));
        Assert.DoesNotContain(
            runLog.Lines,
            line => line.StartsWith("[settle]", StringComparison.Ordinal) ||
                    line.StartsWith("[verify]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SystemPower_ConfirmationDenied_DoesNotExecute_AndStopsCleanly()
    {
        var hud = new FakeHud();
        var runLog = new FakeRunLog();
        var planner = new FakePlanner(TestData.ClickIntent());
        var executor = new FakeExecutor();
        var settle = new FakeSettleWatcher();
        var verification = new FakeVerificationService();
        var provider = new FakeWindowProvider(
            [TestData.Window()],
            Enumerable.Range(0, 4)
                .Select(index => TestData.Frame([(byte)(index + 1)]))
                .ToList());
        var orchestrator = new Orchestrator(
            hud,
            new FakeGrounding(),
            planner,
            new SafetyPolicy(),
            executor,
            settle,
            verification,
            provider,
            runLog: runLog);

        await orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(orchestrator);
        hud.RaisePrompt("shutdown my laptop");

        var description = await hud.ConfirmationShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Confirm Windows action: shutdown?", description);
        Assert.Empty(executor.Executed);

        hud.RaiseConfirmation(false);
        var receipt = await receiptTask;
        await orchestrator.StopAsync();

        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.False(receipt.Verified);
        Assert.Contains("Cancelled by user.", receipt.Error, StringComparison.Ordinal);
        Assert.Empty(executor.Executed);
        Assert.Equal(0, settle.Calls);
        Assert.Empty(verification.Calls);
        Assert.Equal(0, planner.Calls);
        Assert.Empty(hud.Results);
        Assert.Contains(hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Stopped));
        Assert.DoesNotContain(hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Success));
    }

    [Fact]
    public async Task Safety_ResolvedTargetNameLeave_AsksConfirmationBeforeExecuting()
    {
        var intent = new ActionIntent
        {
            ActionType = "click_element",
            Target = "uia-12",
            Parameters = new Dictionary<string, string> { ["elementId"] = "uia-12" }
        };
        var hud = new FakeHud();
        var executor = new FakeExecutor();
        var orchestrator = new Orchestrator(
            hud,
            new FakeGrounding(
            [
                new UIElement
                {
                    Id = "uia-12",
                    Name = "Leave",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box()
                }
            ]),
            new FakePlanner(intent),
            new SafetyPolicy(),
            executor,
            new FakeSettleWatcher(),
            new FakeVerificationService(),
            new FakeWindowProvider(
                [TestData.Window()],
                [TestData.Frame([1, 2, 3]), TestData.Frame([4, 5, 6])]));

        await orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(orchestrator);
        hud.RaisePrompt("click leave");

        var description = await hud.ConfirmationShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Leave", description, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(executor.Executed);

        hud.RaiseConfirmation(false);
        var receipt = await receiptTask;
        await orchestrator.StopAsync();

        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.Empty(executor.Executed);
    }

    [Fact]
    public async Task Safety_ClickCoordsTopRightCloseZone_AsksConfirmation()
    {
        var intent = new ActionIntent
        {
            ActionType = "click_coords",
            Target = string.Empty,
            Parameters = new Dictionary<string, string> { ["x"] = "0.98", ["y"] = "0.02" }
        };
        var hud = new FakeHud();
        var executor = new FakeExecutor();
        var orchestrator = new Orchestrator(
            hud,
            new FakeGrounding(),
            new FakePlanner(intent),
            new SafetyPolicy(),
            executor,
            new FakeSettleWatcher(),
            new FakeVerificationService(),
            new FakeWindowProvider(
                [TestData.Window(width: 1280, height: 720)],
                Enumerable.Range(0, 10)
                    .Select(index => TestData.Frame([(byte)index], width: 1280, height: 720))));

        await orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(orchestrator);
        hud.RaisePrompt("click top right");

        var description = await hud.ConfirmationShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Close (×)", description, StringComparison.Ordinal);
        Assert.Empty(executor.Executed);

        hud.RaiseConfirmation(false);
        await receiptTask;
        await orchestrator.StopAsync();

        Assert.Empty(executor.Executed);
    }

    [Fact]
    public async Task Safety_ClickCoordsCenter_DoesNotAskConfirmation()
    {
        var intent = new ActionIntent
        {
            ActionType = "click_coords",
            Target = string.Empty,
            Parameters = new Dictionary<string, string> { ["x"] = "0.50", ["y"] = "0.50" }
        };
        var hud = new FakeHud();
        var executor = new FakeExecutor();
        var orchestrator = new Orchestrator(
            hud,
            new FakeGrounding(),
            new FakePlanner(intent),
            new SafetyPolicy(),
            executor,
            new FakeSettleWatcher(),
            new FakeVerificationService(),
            new FakeWindowProvider(
                [TestData.Window(width: 1280, height: 720)],
                Enumerable.Range(0, 10)
                    .Select(index => TestData.Frame([(byte)index], width: 1280, height: 720))));

        await orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(orchestrator);
        hud.RaisePrompt("click center");
        var receipt = await receiptTask;
        await orchestrator.StopAsync();

        Assert.Empty(hud.Confirmations);
        Assert.Single(executor.Executed);
        Assert.Equal(ActionStatus.Success, receipt.Status);
    }

    [Fact]
    public async Task StopRequested_MidExecution_CancelsCleanlyAndLoopRemainsUsable()
    {
        var log = new List<string>();
        var provider = new FakeWindowProvider(
            [TestData.Window()],
            [
                TestData.Frame([1]),
                TestData.Frame([2]),
                TestData.Frame([3]),
                TestData.Frame([4])
            ],
            log);
        var executor = new FakeExecutor(
            handler: async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new ActionReceipt { Status = ActionStatus.Success };
            },
            log: log);
        var harness = new Harness(TestData.ClickIntent(), executor: executor, provider: provider);

        var statusEvents = new List<string>();
        harness.Orchestrator.StatusChanged += statusEvents.Add;

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        var cancelledReceiptTask = NextReceiptAsync(harness.Orchestrator);
        harness.Hud.RaisePrompt("click save");
        await executor.ExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        harness.Hud.RaiseStop();
        var cancelled = await cancelledReceiptTask;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(ActionStatus.Failed, cancelled.Status);
        Assert.False(cancelled.Verified);
        Assert.Contains("Cancelled", cancelled.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, harness.Settle.Calls);
        Assert.Empty(harness.Verification.Calls);
        Assert.Contains(statusEvents, status => status == StatusNarrator.For(StatusPhase.Stopped));
    }

    [Fact]
    public async Task StopRequested_MidExecution_LoopAcceptsNextPromptAfterCancel()
    {
        var log = new List<string>();
        var provider = new FakeWindowProvider(
            [TestData.Window()],
            [
                TestData.Frame([1]),
                TestData.Frame([2]),
                TestData.Frame([3]),
                TestData.Frame([4])
            ],
            log);
        var executor = new FakeExecutor(
            handler: async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new ActionReceipt { Status = ActionStatus.Success };
            },
            log: log);
        var harness = new Harness(TestData.ClickIntent(), executor: executor, provider: provider);

        await harness.Orchestrator.StartAsync(CancellationToken.None);

        var firstReceipt = new TaskCompletionSource<ExecutionReceipt>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReceipt = new TaskCompletionSource<ExecutionReceipt>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var receiptCount = 0;
        harness.Orchestrator.ReceiptProduced += receipt =>
        {
            if (Interlocked.Increment(ref receiptCount) == 1)
            {
                firstReceipt.TrySetResult(receipt);
            }
            else
            {
                secondReceipt.TrySetResult(receipt);
            }
        };

        harness.Hud.RaisePrompt("click save");
        await executor.ExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        harness.Hud.RaiseStop();
        var cancelled = await firstReceipt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Cancelled", cancelled.Error, StringComparison.OrdinalIgnoreCase);

        // After cancellation the loop is still alive and can accept the next prompt.
        executor.Handler = null;
        harness.Hud.RaisePrompt("click save again");
        var succeeded = await secondReceipt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.Orchestrator.StopAsync();

        Assert.Equal(ActionStatus.Success, succeeded.Status);
        Assert.True(succeeded.Verified);
        Assert.Equal(2, executor.Executed.Count);
    }

    [Fact]
    public async Task VerificationFailure_ReceiptMarkedUnverifiedWithError()
    {
        var intent = TestData.ClickIntent();
        var verification = new FakeVerificationService(
            new VerificationResult(false, "Pixel diff exceeded threshold."));
        var harness = new Harness(intent, verification: verification);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(harness.Orchestrator);
        harness.Hud.RaisePrompt("click save");
        var receipt = await receiptTask;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.False(receipt.Verified);
        Assert.Contains("Pixel diff exceeded", receipt.Error, StringComparison.Ordinal);
        Assert.Single(harness.Verification.Calls);
    }

    /// <summary>
    /// Simulates a launch that opens a second window after a configured number
    /// of settle polls. Before the action only the old window exists.
    /// </summary>
    private sealed class LaunchWindowProvider : IWindowProvider, IForegroundWindowSource
    {
        public const int OldHwndValue = 0x100;
        public const int NewHwndValue = 0x200;

        public static readonly IntPtr OldHwnd = new(OldHwndValue);
        public static readonly IntPtr NewHwnd = new(NewHwndValue);
        public static readonly byte[] OldBytes = Enumerable.Repeat((byte)0x41, 1024).ToArray();
        public static readonly byte[] NewBytes = Enumerable.Repeat((byte)0x42, 2048).ToArray();

        public bool ActionStarted { get; set; }
        public int PollsUntilNewWindow { get; set; } = 1;
        public int PollsAfterAction { get; private set; }
        public IntPtr Foreground { get; set; } = OldHwnd;

        public CapturedWindow OldWindow { get; } =
            new(OldHwnd, "explorer.exe", "Old Window", 0, 0, 640, 480);

        public CapturedWindow NewWindow { get; } =
            new(NewHwnd, "notepad.exe", "New Window", 0, 0, 640, 480);

        private bool NewWindowVisible =>
            ActionStarted && PollsAfterAction >= PollsUntilNewWindow;

        public IReadOnlyList<CapturedWindow> Enumerate()
        {
            if (!ActionStarted)
            {
                return new[] { OldWindow };
            }

            PollsAfterAction++;
            if (NewWindowVisible)
            {
                Foreground = NewHwnd;
                return new[] { OldWindow, NewWindow };
            }

            return new[] { OldWindow };
        }

        public IntPtr GetForegroundHwnd() => Foreground;

        public CapturedFrame? CaptureTarget(Func<CapturedWindow, bool> filter)
        {
            var visible = NewWindowVisible
                ? new[] { OldWindow, NewWindow }
                : new[] { OldWindow };
            var window = visible.FirstOrDefault(filter);
            if (window is null)
            {
                return null;
            }

            var bytes = window.Hwnd == NewHwnd ? NewBytes : OldBytes;
            return new CapturedFrame(
                bytes,
                window.X,
                window.Y,
                window.Width,
                window.Height,
                window.ProcessName);
        }
    }

    private static ActionIntent LaunchIntent(string app = "notepad.exe")
    {
        return new ActionIntent
        {
            ActionType = "launch_app",
            Target = app,
            Parameters = new Dictionary<string, string> { ["app"] = app }
        };
    }

    [Fact]
    public async Task LaunchApp_WindowPresence_StopsOnSecondPollWhenPaintedWindowAppears()
    {
        var provider = new LaunchWindowProvider { PollsUntilNewWindow = 2 };
        var executor = new FakeExecutor(
            handler: (intent, ct) =>
            {
                if (intent.ActionType == "launch_app")
                {
                    provider.ActionStarted = true;
                }

                return Task.FromResult(new ActionReceipt
                {
                    Status = ActionStatus.Success,
                    Message = "Mechanism=Test; ok"
                });
            });
        var harness = new Harness(
            LaunchIntent(),
            executor: executor,
            customProvider: provider,
            minPostActionSettle: TimeSpan.FromMilliseconds(1),
            launchPollInterval: TimeSpan.FromMilliseconds(1),
            launchWindowTimeout: TimeSpan.FromMilliseconds(200),
            launchPaintSettleDelay: TimeSpan.Zero);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(harness.Orchestrator);
        harness.Hud.RaisePrompt("start notepad");
        var receipt = await receiptTask;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.True(receipt.Verified);
        Assert.Null(receipt.Error);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[settle] launch-window detected", StringComparison.Ordinal) &&
                    line.Contains("waited=2ms", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("launch-window timeout", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LaunchApp_WindowPresence_TimesOutAndMarksVerificationFailed()
    {
        var provider = new LaunchWindowProvider { PollsUntilNewWindow = int.MaxValue };
        var executor = new FakeExecutor(
            handler: (intent, ct) =>
            {
                if (intent.ActionType == "launch_app")
                {
                    provider.ActionStarted = true;
                }

                return Task.FromResult(new ActionReceipt
                {
                    Status = ActionStatus.Success,
                    Message = "Mechanism=Test; ok"
                });
            });
        var harness = new Harness(
            LaunchIntent(),
            executor: executor,
            customProvider: provider,
            minPostActionSettle: TimeSpan.FromMilliseconds(1),
            launchPollInterval: TimeSpan.FromMilliseconds(1),
            launchWindowTimeout: TimeSpan.FromMilliseconds(5),
            launchPaintSettleDelay: TimeSpan.Zero);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(harness.Orchestrator);
        harness.Hud.RaisePrompt("start notepad");
        var receipt = await receiptTask;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.False(receipt.Verified);
        Assert.Equal("Launched app, but no window appeared within 5s.", receipt.Error);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[settle] launch-window timeout", StringComparison.Ordinal) &&
                    line.Contains("waited=5ms", StringComparison.Ordinal));
    }

    /// <summary>
    /// Window provider for launch-focus tests: starts with only the old window,
    /// reveals the new window after the action starts, and tracks EnsureForeground calls.
    /// </summary>
    private sealed class FocusedLaunchWindowProvider : IWindowProvider, IForegroundWindowSource, IWindowFocuser
    {
        public const int OldHwndValue = 0x100;
        public const int NewHwndValue = 0x200;

        public static readonly IntPtr OldHwnd = new(OldHwndValue);
        public static readonly IntPtr NewHwnd = new(NewHwndValue);
        public static readonly byte[] OldBytes = Enumerable.Repeat((byte)0x41, 1024).ToArray();
        public static readonly byte[] NewBytes = Enumerable.Repeat((byte)0x42, 2048).ToArray();

        public bool ActionStarted { get; set; }
        public int PollsAfterAction { get; private set; }
        public IntPtr Foreground { get; set; } = OldHwnd;
        public List<IntPtr> Focused { get; } = [];

        public CapturedWindow OldWindow { get; } =
            new(OldHwnd, "explorer.exe", "Old Window", 0, 0, 640, 480);

        public CapturedWindow NewWindow { get; } =
            new(NewHwnd, "winword.exe", "Word", 0, 0, 640, 480);

        private bool NewWindowVisible => ActionStarted && PollsAfterAction >= 1;

        public IReadOnlyList<CapturedWindow> Enumerate()
        {
            if (!ActionStarted)
            {
                return new[] { OldWindow };
            }

            PollsAfterAction++;
            if (NewWindowVisible)
            {
                Foreground = NewHwnd;
                return new[] { OldWindow, NewWindow };
            }

            return new[] { OldWindow };
        }

        public IntPtr GetForegroundHwnd() => Foreground;

        public bool EnsureForeground(IntPtr hwnd)
        {
            Focused.Add(hwnd);
            Foreground = hwnd;
            return true;
        }

        public CapturedFrame? CaptureTarget(Func<CapturedWindow, bool> filter)
        {
            var visible = NewWindowVisible
                ? new[] { OldWindow, NewWindow }
                : new[] { OldWindow };
            var window = visible.FirstOrDefault(filter);
            if (window is null)
            {
                return null;
            }

            var bytes = window.Hwnd == NewHwnd ? NewBytes : OldBytes;
            return new CapturedFrame(
                bytes,
                window.X,
                window.Y,
                window.Width,
                window.Height,
                window.ProcessName);
        }
    }

    [Fact]
    public async Task LaunchApp_FocusesAndRetargetsToNewlyLaunchedWindow()
    {
        var provider = new FocusedLaunchWindowProvider();
        var executor = new FakeExecutor(
            handler: (intent, ct) =>
            {
                if (intent.ActionType == "launch_app")
                {
                    provider.ActionStarted = true;
                }

                return Task.FromResult(new ActionReceipt
                {
                    Status = ActionStatus.Success,
                    Message = "Mechanism=Test; ok"
                });
            });
        var harness = new Harness(
            LaunchIntent("winword.exe"),
            executor: executor,
            customProvider: provider,
            minPostActionSettle: TimeSpan.FromMilliseconds(1),
            launchPollInterval: TimeSpan.FromMilliseconds(1),
            launchWindowTimeout: TimeSpan.FromMilliseconds(200),
            launchPaintSettleDelay: TimeSpan.Zero);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        var receiptTask = NextReceiptAsync(harness.Orchestrator);
        harness.Hud.RaisePrompt("start winword");
        var receipt = await receiptTask;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.True(receipt.Verified);
        Assert.Null(receipt.Error);

        // EnsureForeground must have been called on the newly launched HWND
        Assert.Contains(provider.Focused, hwnd => hwnd == FocusedLaunchWindowProvider.NewHwnd);

        // Verification must have captured the new window, not the old one
        Assert.Contains(harness.Verification.Calls,
            call => call.After.PngBytes.SequenceEqual(FocusedLaunchWindowProvider.NewBytes));
    }

    [Fact]
    public async Task SettingsRequested_IsReportedThroughStatusOnly()
    {
        var harness = new Harness(TestData.ClickIntent());
        var statusEvents = new List<string>();
        harness.Orchestrator.StatusChanged += statusEvents.Add;

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaiseSettings();
        await harness.Orchestrator.StopAsync();

        Assert.Contains(statusEvents, status => status.Contains("Settings", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(harness.Executor.Executed);
        Assert.Empty(harness.Planner.Commands);
    }

    [Fact]
    public async Task NoCapturableWindow_ReportsStatusAndDoesNotPlanOrExecute()
    {
        var provider = new FakeWindowProvider([TestData.Window()], [null]);
        var harness = new Harness(TestData.ClickIntent(), provider: provider);
        var statusEvents = new List<string>();
        var noTarget = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Orchestrator.StatusChanged += status =>
        {
            statusEvents.Add(status);
            if (status == StatusNarrator.For(StatusPhase.CannotSeeWindow))
            {
                noTarget.TrySetResult(status);
            }
        };

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await noTarget.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.Orchestrator.StopAsync();

        Assert.Empty(harness.Planner.Commands);
        Assert.Empty(harness.Executor.Executed);
        Assert.Empty(harness.Orchestrator.Receipts);
    }
}
