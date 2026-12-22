using System.Text.Json;
using SplashDown.Cloud;
using SplashDown.Cloud.Live;
using SplashDown.Core.Models;
using SplashDown.Orchestration;

namespace SplashDown.Orchestration.Tests;

public class HybridLiveOrchestratorTests
{
    private static JsonElement Args(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class FakeLiveSession : ILiveSession
    {
        private readonly Queue<LiveServerEvent?> _events = new();

        public Exception? ReceiveException { get; set; }
        public int ConnectCount { get; private set; }
        public bool Closed { get; private set; }
        public List<string> SentTexts { get; } = [];
        public List<byte[]> SentFrames { get; } = [];
        public List<IReadOnlyList<LiveToolResult>> ToolResponses { get; } = [];

        public void Enqueue(params LiveServerEvent?[] events)
        {
            foreach (var evt in events)
            {
                _events.Enqueue(evt);
            }
        }

        public Task ConnectAsync(CancellationToken ct = default)
        {
            ConnectCount++;
            return Task.CompletedTask;
        }

        public Task SendClientTextAsync(string text, bool turnComplete = true, CancellationToken ct = default)
        {
            SentTexts.Add(text);
            return Task.CompletedTask;
        }

        public Task SendRealtimeTextAsync(string text, CancellationToken ct = default)
        {
            SentTexts.Add(text);
            return Task.CompletedTask;
        }

        public Task SendImageFrameAsync(byte[] imageBytes, string mimeType = "image/jpeg", CancellationToken ct = default)
        {
            SentFrames.Add(imageBytes);
            return Task.CompletedTask;
        }

        public Task SendToolResponsesAsync(IEnumerable<LiveToolResult> results, CancellationToken ct = default)
        {
            ToolResponses.Add(results.ToList());
            return Task.CompletedTask;
        }

        public Task<LiveServerEvent?> ReceiveEventAsync(CancellationToken ct = default)
        {
            if (ReceiveException is { } exception)
            {
                ReceiveException = null;
                throw exception;
            }

            return Task.FromResult(_events.Count > 0 ? _events.Dequeue() : null);
        }

        public Task CloseAsync(CancellationToken ct = default)
        {
            Closed = true;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Closed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeLiveSessionFactory : IGeminiLiveSessionFactory
    {
        private readonly FakeLiveSession _session;

        public FakeLiveSessionFactory(FakeLiveSession session)
        {
            _session = session;
        }

        public int Created { get; private set; }
        public GeminiLiveOptions? LastOptions { get; private set; }

        public ILiveSession Create(GeminiLiveOptions options)
        {
            Created++;
            LastOptions = options;
            return _session;
        }
    }

    private sealed class Harness
    {
        public Harness(
            IEnumerable<LiveServerEvent?> liveEvents,
            ActionIntent? headIntent = null,
            PolicyResult? policy = null,
            VerificationResult? verification = null,
            Exception? receiveException = null,
            bool isLivePreferred = true)
        {
            Hud = new FakeHud();
            RunLog = new FakeRunLog();
            Live = new FakeLiveSession { ReceiveException = receiveException };
            Live.Enqueue(liveEvents.ToArray());
            Factory = new FakeLiveSessionFactory(Live);
            Planner = new FakePlanner(headIntent ?? TestData.ClickIntent());
            IsLivePreferred = isLivePreferred;
            Now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

            var provider = new FakeWindowProvider(
                [TestData.Window()],
                Enumerable.Range(0, 80)
                    .Select(index => TestData.Frame([(byte)index, (byte)(index + 1)]))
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
                Planner,
                new FakeSafety(policy),
                new FakeExecutor(),
                new FakeSettleWatcher(),
                new FakeVerificationService(verification),
                provider,
                runLog: RunLog,
                liveSessionFactory: Factory,
                isLivePreferred: () => IsLivePreferred,
                utcNow: () => Now,
                liveCooldown: TimeSpan.FromMinutes(5));
        }

        public FakeHud Hud { get; }
        public FakeRunLog RunLog { get; }
        public FakeLiveSession Live { get; }
        public FakeLiveSessionFactory Factory { get; }
        public FakePlanner Planner { get; }
        public Orchestrator Orchestrator { get; }
        public bool IsLivePreferred { get; }
        public DateTimeOffset Now { get; set; }
    }

    private static Task<string> NextTerminalAsync(FakeHud hud, string expected)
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

    private static LiveToolCall Tool(string name, string args)
    {
        return new LiveToolCall("call-" + name, name, Args(args));
    }

    [Fact]
    public async Task LiveGoal_ExecutesSafeIntent_Verifies_SendsUpdatedFrame_AndCompletesOnDone()
    {
        var harness = new Harness(
        [
            new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
            new LiveToolCallEvent([Tool("done", """{"summary":"All set."}""")])
        ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains("All set.", harness.Hud.Results);
        Assert.Single(harness.Live.ToolResponses);
        var responseJson = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("\"deterministicVerified\":true", responseJson, StringComparison.Ordinal);
        Assert.True(harness.Live.SentFrames.Count >= 2);
    }

    [Fact]
    public async Task LiveGoal_StreamingAudioChunksBeforeTurnComplete_DoesNotTripTurnLimit()
    {
        var events = new List<LiveServerEvent?>
        {
            new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")])
        };

        // More than MaxLiveTurns streaming chunks belonging to the same turn.
        for (var i = 0; i < 25; i++)
        {
            var fragment = i == 0 ? "Hel" : i == 1 ? "lo" : null;
            events.Add(new LiveServerContentEvent(
                OutputTranscript: fragment,
                Text: null,
                HasAudioChunk: true,
                TurnComplete: false,
                Interrupted: false,
                InteractionStatus: null));
        }

        events.Add(new LiveServerContentEvent(
            OutputTranscript: "!",
            Text: null,
            HasAudioChunk: false,
            TurnComplete: true,
            Interrupted: false,
            InteractionStatus: null));

        var harness = new Harness(events);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save and confirm");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains("Hello!", harness.Hud.Results);
        Assert.Equal(0, harness.Planner.Calls);
        Assert.Equal(1, harness.Factory.Created);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[live] fallback=rest", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_ExecutedActionWithPixelDiffFalse_PassesFreshFrameToLive_AndCompletesOnDone()
    {
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All set visually."}""")])
            ],
            verification: new VerificationResult(false, "Pixel diff below floor."));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains("All set visually.", harness.Hud.Results);
        Assert.Single(harness.Live.ToolResponses);
        var responseJson = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("\"deterministicVerified\":false", responseJson, StringComparison.Ordinal);
        Assert.Contains("\"executed\":true", responseJson, StringComparison.Ordinal);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("verify-failed", StringComparison.Ordinal));
        Assert.True(harness.Live.SentFrames.Count >= 2);
    }

    [Fact]
    public async Task LiveGoal_BlockedBySafetyPolicy_StopsImmediately_DoesNotFallbackToRest()
    {
        var blocked = new PolicyResult
        {
            Decision = PolicyDecision.Blocked,
            Reason = "Blocked by test policy."
        };
        var harness = new Harness(
            [new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")])],
            policy: blocked);
        var terminal = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Blocked));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await terminal;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Blocked));
        Assert.Equal(0, harness.Planner.Calls);
    }

    [Fact]
    public async Task LiveGoal_ConsultPlanner_CallsHeadPlanner_AndReturnsResultToLive()
    {
        var harness = new Harness(
        [
            new LiveToolCallEvent([Tool("consult_planner", """{"question":"Which button saves?"}""")]),
            new LiveToolCallEvent([Tool("done", """{"summary":"Answered."}""")])
        ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save the file");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.Planner.Commands,
            command => command.Contains("Which button saves?", StringComparison.Ordinal));
        Assert.NotEmpty(harness.Live.ToolResponses);
        var responseJson = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("\"ok\":true", responseJson, StringComparison.Ordinal);
        Assert.Contains("intents", responseJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_WebSocketFailure_FallsBackToRest_AndSetsFiveMinuteCooldown()
    {
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            receiveException: new CloudPlannerException("live transport down"));

        var first = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));
        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await first;
        Assert.Equal(1, harness.Factory.Created);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] fallback=rest", StringComparison.Ordinal));

        // Within five minutes: skip Live, go straight to REST.
        var second = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));
        harness.Hud.RaisePrompt("click save again");
        await second;
        Assert.Equal(1, harness.Factory.Created);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("cooldown active; using REST planner", StringComparison.Ordinal));

        // After five minutes: Live is attempted again.
        harness.Now = harness.Now.AddMinutes(6);
        var third = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));
        harness.Hud.RaisePrompt("click save after cooldown");
        await third;
        Assert.Equal(2, harness.Factory.Created);

        await harness.Orchestrator.StopAsync();
    }

    [Fact]
    public async Task LiveNotPreferred_WhenOpenRouterSelected_UsesRestDirectly()
    {
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            isLivePreferred: false);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(0, harness.Factory.Created);
        Assert.Equal(1, harness.Planner.Calls);
    }
}
