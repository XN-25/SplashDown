using SplashDown.Cloud;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;
using SplashDown.Orchestration;
using SplashDown.Screen;

namespace SplashDown.Orchestration.Tests;

public class ResponseSurfacingTests
{
    private sealed class FakeDetailedPlanner : ICloudPlanner, IPlannerAvailability, IDetailedCloudPlanner
    {
        private readonly string? _rawText;
        private readonly IReadOnlyList<ActionIntent> _intents;
        private readonly Exception? _error;
        private readonly Queue<Exception?>? _errorSequence;
        private readonly Func<int, PlannerResponse>? _responder;

        public FakeDetailedPlanner(
            string? rawText = null,
            IReadOnlyList<ActionIntent>? intents = null,
            Exception? error = null,
            IEnumerable<Exception?>? errorSequence = null,
            Func<int, PlannerResponse>? responder = null)
        {
            _rawText = rawText;
            _intents = intents ?? new[] { TestData.ClickIntent() };
            _error = error;
            _errorSequence = errorSequence is null ? null : new Queue<Exception?>(errorSequence);
            _responder = responder;
        }

        public bool IsAvailable => true;

        public int Calls { get; private set; }

        public List<PlannerRequest> Requests { get; } = [];

        public Task<ActionIntent> PlanAsync(string userCommand, List<UIElement> context)
        {
            Calls++;
            return Task.FromResult(
                _intents.Count > 0 ? _intents[0] : TestData.ClickIntent());
        }

        public Task<PlannerResponse> PlanDetailedAsync(PlannerRequest request, CancellationToken ct)
        {
            Calls++;
            Requests.Add(request);

            if (_responder is not null)
            {
                return Task.FromResult(_responder(Calls));
            }

            Exception? error = _error;
            if (_errorSequence is { Count: > 0 })
            {
                error = _errorSequence.Dequeue();
            }

            if (error is not null)
            {
                return Task.FromException<PlannerResponse>(error);
            }

            return Task.FromResult(new PlannerResponse(_intents, false, _rawText));
        }
    }

    private sealed class Harness
    {
        public Harness(ICloudPlanner planner, FakeRunLog? runLog = null)
        {
            Hud = new FakeHud();
            RunLog = runLog ?? new FakeRunLog();
            var provider = new FakeWindowProvider(
                [TestData.Window()],
                Enumerable.Range(0, 40)
                    .Select(index => TestData.Frame([(byte)index, (byte)(index + 1), (byte)(index + 2)]))
                    .ToList());
            var grounding = new FakeGrounding(
                [
                    new UIElement
                    {
                        Id = "btn-save",
                        Name = "Save",
                        ControlType = "ControlType.Button",
                        BoundingBox = TestData.Box()
                    }
                ]);
            Orchestrator = new Orchestrator(
                Hud,
                grounding,
                planner,
                new FakeSafety(),
                new FakeExecutor(),
                new FakeSettleWatcher(),
                new FakeVerificationService(),
                provider,
                runLog: RunLog);
        }

        public FakeHud Hud { get; }
        public FakeRunLog RunLog { get; }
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

    [Fact]
    public async Task NaturalLanguageRawText_IsSurfacedAsLastAnswer()
    {
        const string answer = "The Save button is in the top-right corner.";
        var planner = new FakeDetailedPlanner(
            rawText: answer,
            intents: Array.Empty<ActionIntent>());
        var harness = new Harness(planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("where is save?");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(answer, harness.Hud.LastAnswer);
        Assert.Contains(answer, harness.Hud.Results);
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("answer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IntentPlan_DoesNotSurfaceRawJson()
    {
        const string raw = """{"intents":[{"actionType":"click_element","target":"btn-save"}]}""";
        var planner = new FakeDetailedPlanner(raw);
        var harness = new Harness(planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(harness.Hud.Results);
        Assert.Null(harness.Hud.LastAnswer);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("types=click", StringComparison.Ordinal));
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("[intent]", StringComparison.Ordinal));
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("[mechanism]", StringComparison.Ordinal));
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("[invoke]", StringComparison.Ordinal));
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("[verify]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task JsonOnlyRawText_WithNoIntents_IsNeverSurfaced()
    {
        const string raw = """{"intents":[]}""";
        var planner = new FakeDetailedPlanner(
            rawText: raw,
            intents: Array.Empty<ActionIntent>());
        var harness = new Harness(planner);
        var emptyPlan = StatusNarrator.For(StatusPhase.EmptyPlan);
        var failed = NextTerminalAsync(harness.Hud, emptyPlan);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await failed;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(harness.Hud.Results);
        Assert.Null(harness.Hud.LastAnswer);
        Assert.Equal(1, planner.Calls);
        Assert.Contains(harness.Hud.IdleStatuses, status => status == emptyPlan);
        Assert.DoesNotContain(
            harness.Hud.IdleStatuses,
            status => status == StatusNarrator.For(StatusPhase.TransientFailure));
    }

    [Fact]
    public async Task EmptyPlan_IsNonRetryable_WithDistinctFriendlyTerminal()
    {
        var planner = new FakeDetailedPlanner(
            rawText: null,
            intents: Array.Empty<ActionIntent>());
        var harness = new Harness(planner);
        var emptyPlan = StatusNarrator.For(StatusPhase.EmptyPlan);
        var failed = NextTerminalAsync(harness.Hud, emptyPlan);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await failed;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, planner.Calls);
        Assert.Contains(harness.Hud.IdleStatuses, status => status == emptyPlan);
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("reason=empty-intents", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlannerFailure_KeepsFriendlyStatus_AndLogsRealError()
    {
        var planner = new FakeDetailedPlanner(
            error: new InvalidOperationException("transport offline"));
        var harness = new Harness(planner);
        var busy = StatusNarrator.For(StatusPhase.ServiceBusy);
        var failed = NextTerminalAsync(harness.Hud, busy);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await failed;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(harness.Hud.IdleStatuses, status => status == busy);
        Assert.DoesNotContain(
            harness.Hud.IdleStatuses,
            status => status.Contains("transport offline", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            harness.RunLog.ExceptionLines,
            line => line.Contains("InvalidOperationException", StringComparison.Ordinal) &&
                    line.Contains("transport offline", StringComparison.Ordinal));
        Assert.Contains("InvalidOperationException", harness.RunLog.LastError, StringComparison.Ordinal);
        Assert.Contains("transport offline", harness.RunLog.LastError, StringComparison.Ordinal);
        Assert.Empty(harness.Hud.Results);
    }

    [Fact]
    public async Task NonRetryable404_TerminatesAfterSingleAttempt()
    {
        var planner = new FakeDetailedPlanner(
            error: new CloudPlannerHttpException(404, "Provider 'gemini' request failed with status 404."));
        var harness = new Harness(planner);
        var transient = StatusNarrator.For(StatusPhase.TransientFailure);
        var failed = NextTerminalAsync(harness.Hud, transient);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await failed;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, planner.Calls);
        Assert.Contains("404", harness.RunLog.LastError, StringComparison.Ordinal);
        Assert.Contains("CloudPlannerHttpException", harness.RunLog.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RateLimit429_RetriesBoundedThenTerminates()
    {
        var planner = new FakeDetailedPlanner(
            errorSequence:
            [
                new CloudPlannerRateLimitException("Provider 'gemini' rate-limited the request."),
                new CloudPlannerRateLimitException("Provider 'gemini' rate-limited the request."),
                new CloudPlannerRateLimitException("Provider 'gemini' rate-limited the request.")
            ]);
        var harness = new Harness(planner);
        var busy = StatusNarrator.For(StatusPhase.ServiceBusy);
        var failed = NextTerminalAsync(harness.Hud, busy);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await failed;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(3, planner.Calls);
        Assert.Single(harness.Hud.IdleStatuses.Where(status => status == busy));
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("backoff 1s", StringComparison.Ordinal));
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("backoff 2s", StringComparison.Ordinal));
    }

    [Fact]
    public void PerAttemptTimeout_Is45Seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(45), Orchestrator.PlannerAttemptTimeout);
    }

    [Fact]
    public async Task EmptyRawText_DoesNotOverwriteLastAnswer()
    {
        var planner = new FakeDetailedPlanner(rawText: null);
        var harness = new Harness(planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(harness.Hud.Results);
        Assert.Null(harness.Hud.LastAnswer);
    }

    private static PlannerResponse Step(string action, string target)
    {
        return new PlannerResponse(
            new[]
            {
                new ActionIntent
                {
                    ActionType = action,
                    Target = target,
                    Parameters = new Dictionary<string, string>()
                }
            },
            false,
            null);
    }

    [Fact]
    public async Task MultiStep_ReplansEachStep_WithHistory_UntilAnswer()
    {
        var planner = new FakeDetailedPlanner(
            responder: call => call switch
            {
                1 => Step("click_element", "btn-one"),
                2 => Step("click_element", "btn-two"),
                _ => new PlannerResponse(Array.Empty<ActionIntent>(), false, "All done.")
            });
        var harness = new Harness(planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("do the two-step thing");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(3, planner.Calls);
        Assert.Equal("All done.", harness.Hud.LastAnswer);
        Assert.Contains("click_element btn-one", planner.Requests[1].History);
        Assert.Contains("click_element btn-two", planner.Requests[2].History);
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("[step] 1 action=click_element target=btn-one", StringComparison.Ordinal));
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("[step] 2 action=click_element target=btn-two", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MultiStep_StopsAtMaxSteps()
    {
        var planner = new FakeDetailedPlanner(
            responder: call => Step("click_element", $"btn-{call}"));
        var harness = new Harness(planner);
        var limit = StatusNarrator.For(StatusPhase.StepLimit);
        var done = NextTerminalAsync(harness.Hud, limit);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("never finish");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(10, planner.Calls);
        Assert.Contains(harness.Hud.IdleStatuses, status => status == limit);
    }
}
