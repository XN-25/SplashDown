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
        private readonly Exception? _error;

        public FakeDetailedPlanner(string? rawText = null, Exception? error = null)
        {
            _rawText = rawText;
            _error = error;
        }

        public bool IsAvailable => true;

        public int Calls { get; private set; }

        public Task<ActionIntent> PlanAsync(string userCommand, List<UIElement> context)
        {
            Calls++;
            if (_error is not null)
            {
                return Task.FromException<ActionIntent>(_error);
            }

            return Task.FromResult(TestData.ClickIntent());
        }

        public Task<PlannerResponse> PlanDetailedAsync(PlannerRequest request, CancellationToken ct)
        {
            Calls++;
            if (_error is not null)
            {
                return Task.FromException<PlannerResponse>(_error);
            }

            return Task.FromResult(new PlannerResponse(
                new[] { TestData.ClickIntent() },
                false,
                _rawText));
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
                [TestData.Frame([1, 2, 3]), TestData.Frame([4, 5, 6])]);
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
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task PlannerRawText_IsSurfacedAsLastAnswer()
    {
        const string raw = """{"intents":[{"actionType":"click_element","target":"btn-save"}]}""";
        var planner = new FakeDetailedPlanner(raw);
        var harness = new Harness(planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(raw, harness.Hud.LastAnswer);
        Assert.Contains(raw, harness.Hud.Results);
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("[plan]", StringComparison.Ordinal));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("types=click", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlannerFailure_KeepsFriendlyStatus_AndLogsRealError()
    {
        var planner = new FakeDetailedPlanner(
            error: new InvalidOperationException("transport offline"));
        var harness = new Harness(planner);
        var transient = StatusNarrator.For(StatusPhase.TransientFailure);
        var failed = NextTerminalAsync(harness.Hud, transient);

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await failed;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(harness.Hud.IdleStatuses, status => status == transient);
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
}
