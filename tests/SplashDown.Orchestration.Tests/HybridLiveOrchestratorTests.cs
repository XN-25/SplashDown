using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SplashDown.Automation;
using SplashDown.Cloud;
using SplashDown.Cloud.Decisions;
using SplashDown.Cloud.Live;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;
using SplashDown.Orchestration;
using SplashDown.Screen;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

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
        public Exception? ReceiveExceptionAfterEvents { get; set; }
        public int ConnectCount { get; private set; }
        public bool Closed { get; private set; }
        public List<string> SentTexts { get; } = [];
        public List<byte[]> SentFrames { get; } = [];
        public List<string> SentFrameMimeTypes { get; } = [];
        public List<byte[]> SentAudioChunks { get; } = [];
        public TaskCompletionSource<bool>? ConnectStarted { get; set; }
        public int AudioStreamEnds { get; private set; }
        public List<IReadOnlyList<LiveToolResult>> ToolResponses { get; } = [];
        public Action? BeforeReceive { get; set; }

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
            ConnectStarted?.TrySetResult(true);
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
            SentFrameMimeTypes.Add(mimeType);
            return Task.CompletedTask;
        }

        public Task SendAudioChunkAsync(
            byte[] pcmBytes,
            string mimeType = "audio/pcm;rate=16000",
            CancellationToken ct = default)
        {
            SentAudioChunks.Add(pcmBytes);
            return Task.CompletedTask;
        }

        public Task SendAudioStreamEndAsync(CancellationToken ct = default)
        {
            AudioStreamEnds++;
            return Task.CompletedTask;
        }

        public Task SendToolResponsesAsync(IEnumerable<LiveToolResult> results, CancellationToken ct = default)
        {
            ToolResponses.Add(results.ToList());
            return Task.CompletedTask;
        }

        public Task<LiveServerEvent?> ReceiveEventAsync(CancellationToken ct = default)
        {
            BeforeReceive?.Invoke();

            if (_events.Count == 0 && ReceiveExceptionAfterEvents is { } lateException)
            {
                ReceiveExceptionAfterEvents = null;
                throw lateException;
            }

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
        private readonly Queue<FakeLiveSession> _nextSessions = new();

        public FakeLiveSessionFactory(FakeLiveSession session)
        {
            _session = session;
        }

        public void EnqueueNext(FakeLiveSession session)
        {
            _nextSessions.Enqueue(session);
        }

        public int Created { get; private set; }
        public GeminiLiveOptions? LastOptions { get; private set; }

        public ILiveSession Create(GeminiLiveOptions options)
        {
            Created++;
            LastOptions = options;
            return _nextSessions.Count > 0 ? _nextSessions.Dequeue() : _session;
        }
    }

    private sealed class FakeCanvasExecutor :
        IActionExecutor,
        ICancellableActionExecutor,
        ICanvasAwareActionExecutor,
        IUiaControlledActionExecutor
    {
        private readonly Queue<ActionReceipt>? _receipts;
        private readonly Action<ActionIntent>? _onExecute;

        public FakeCanvasExecutor(
            IEnumerable<ActionReceipt>? receipts = null,
            ActionReceipt? receipt = null,
            Action<ActionIntent>? onExecute = null)
        {
            _receipts = receipts is null ? null : new Queue<ActionReceipt>(receipts);
            _onExecute = onExecute;
            Receipt = receipt ?? new ActionReceipt
            {
                Status = ActionStatus.Success,
                Message = "Mechanism=Test; ok"
            };
        }

        public ActionReceipt Receipt { get; set; }
        public List<ActionIntent> Intents { get; } = [];
        public List<CanvasRect?> CanvasRects { get; } = [];
        public List<bool> AllowUiaValues { get; } = [];
        public List<IReadOnlyList<UIElement>?> Groundings { get; } = [];

        public Task<ActionReceipt> ExecuteAsync(ActionIntent intent)
        {
            return ExecuteAsync(intent, CancellationToken.None);
        }

        public Task<ActionReceipt> ExecuteAsync(ActionIntent intent, CancellationToken ct)
        {
            return ExecuteAsync(intent, null, null, ct);
        }

        public Task<ActionReceipt> ExecuteAsync(
            ActionIntent intent,
            IReadOnlyList<UIElement>? grounding,
            CancellationToken ct)
        {
            return ExecuteAsync(intent, grounding, null, ct);
        }

        public Task<ActionReceipt> ExecuteAsync(
            ActionIntent intent,
            IReadOnlyList<UIElement>? grounding,
            CanvasRect? canvasRect,
            CancellationToken ct)
        {
            return ExecuteAsync(intent, grounding, canvasRect, allowUia: true, ct);
        }

        public Task<ActionReceipt> ExecuteAsync(
            ActionIntent intent,
            IReadOnlyList<UIElement>? grounding,
            CanvasRect? canvasRect,
            bool allowUia,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Intents.Add(intent);
            Groundings.Add(grounding);
            CanvasRects.Add(canvasRect);
            AllowUiaValues.Add(allowUia);
            _onExecute?.Invoke(intent);
            var receipt = _receipts is { Count: > 0 } ? _receipts.Dequeue() : Receipt;
            return Task.FromResult(receipt);
        }
    }

    private sealed class RetargetWindowProvider : IWindowProvider, IForegroundWindowSource
    {
        public const int EdgeHwnd = 0x100;
        public const int NotepadHwnd = 0x200;
        public static readonly byte[] EdgeMarker = Pad([(byte)'E', (byte)'D']);
        public static readonly byte[] NotepadMarker = Pad([(byte)'N', (byte)'P']);

        public byte[] EdgeBytes { get; set; } = EdgeMarker;

        public byte[] NotepadBytes { get; set; } = NotepadMarker;

        private static byte[] Pad(byte[] marker)
        {
            var payload = new byte[2048];
            marker.CopyTo(payload, 0);
            return payload;
        }

        public List<CapturedWindow> Windows { get; } =
        [
            new CapturedWindow(new IntPtr(EdgeHwnd), "msedge.exe", "Edge", 0, 0, 640, 480),
            new CapturedWindow(new IntPtr(NotepadHwnd), "notepad.exe", "Notepad", 0, 0, 640, 480)
        ];

        public IntPtr Foreground { get; set; } = new(EdgeHwnd);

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

            var marker = window.Hwnd == new IntPtr(NotepadHwnd) ? NotepadBytes : EdgeBytes;
            return new CapturedFrame(
                marker,
                window.X,
                window.Y,
                window.Width,
                window.Height,
                window.ProcessName);
        }
    }

    private sealed class FakeAudioPlayer : IAudioPlayer
    {
        public List<byte[]> Enqueued { get; } = [];
        public int Stops { get; private set; }

        public void EnqueuePcm24k(byte[] pcmBytes) => Enqueued.Add(pcmBytes);

        public void Stop() => Stops++;
    }

    private sealed class FakeAppApiCatalog : IAppApiCatalog
    {
        public FakeAppApiCatalog(
            AppApiSpec? spec,
            Func<string, string?, AppApiSpec?>? resolver = null)
        {
            Spec = spec;
            Resolver = resolver;
        }

        public AppApiSpec? Spec { get; set; }
        public Func<string, string?, AppApiSpec?>? Resolver { get; set; }
        public List<string> Invalidated { get; } = [];
        public List<string> ProcessNames { get; } = [];
        public List<string?> WindowTitles { get; } = [];
        public int Calls { get; private set; }

        public Task<AppApiSpec?> GetOrCompileAsync(
            string processName,
            IReadOnlyList<UIElement>? grounding,
            CancellationToken ct,
            string? windowTitle = null)
        {
            Calls++;
            ProcessNames.Add(processName);
            WindowTitles.Add(windowTitle);
            var spec = Resolver is not null ? Resolver(processName, windowTitle) : Spec;
            return Task.FromResult(spec);
        }

        public void Invalidate(string processName, string? windowTitle = null)
        {
            Invalidated.Add(processName);
        }

        public static AppApiSpec NotepadSpec()
        {
            return new AppApiSpec(
                "notepad",
                [
                    new AppApiAction("save", "hotkey", "ctrl+s", "", "", "", "Save"),
                    new AppApiAction("click_save", "uia_click", "", "btn-save", "Save", "Button", "Click Save"),
                    new AppApiAction("type_note", "uia_type", "", "edit-note", "Note", "Edit", "Type a note"),
                    new AppApiAction("ghost_click", "uia_click", "", "ghost-id", "Ghost", "Button", "Click Ghost")
                ],
                DateTimeOffset.UtcNow);
        }

        public static AppApiSpec CalculatorSpec()
        {
            return new AppApiSpec(
                "calculator",
                [
                    new AppApiAction("press_1", "hotkey", "1", "", "", "", "Press 1"),
                    new AppApiAction("add", "hotkey", "+", "", "", "", "Add"),
                    new AppApiAction("equals", "hotkey", "enter", "", "", "", "Equals")
                ],
                DateTimeOffset.UtcNow);
        }
    }

    private sealed class FakeFileAgent : IFileAgent
    {
        private readonly Queue<FileAgentResult> _results;

        public FakeFileAgent(params FileAgentResult[] results)
        {
            _results = new Queue<FileAgentResult>(results);
        }

        public List<string> Tasks { get; } = [];

        public Task<FileAgentResult> RunAsync(string task, CancellationToken ct = default)
        {
            Tasks.Add(task);
            return Task.FromResult(_results.Count > 0
                ? _results.Dequeue()
                : new FileAgentResult(false, "No scripted result.", [], [], "none"));
        }
    }

    private sealed class FakeAppAgentPlanner : IAppAgentPlanner
    {
        private readonly Queue<AppAgentPlan?> _plans;

        public FakeAppAgentPlanner(params AppAgentPlan?[] plans)
        {
            _plans = new Queue<AppAgentPlan?>(plans);
        }

        public List<string> Tasks { get; } = [];
        public List<AppApiSpec> Specs { get; } = [];

        public Task<AppAgentPlan?> PlanAsync(
            string task,
            AppApiSpec spec,
            CancellationToken ct = default)
        {
            Tasks.Add(task);
            Specs.Add(spec);
            return Task.FromResult(_plans.Count > 0 ? _plans.Dequeue() : null);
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
            bool isLivePreferred = true,
            IReadOnlyList<UIElement>? grounding = null,
            ICancellableActionExecutor? executor = null,
            IEnumerable<CapturedFrame?>? frames = null,
            CapturedWindow? window = null,
            IGoalJudge? judge = null,
            FakeGrounding? groundingService = null,
            IRescuePlanner? rescuePlanner = null,
            IAudioPlayer? audioPlayer = null,
            string speakReplies = SpeakRepliesMode.WhenSpokenTo,
            IWindowProvider? windowProvider = null,
            FakeSettleWatcher? settleWatcher = null,
            TimeSpan? minPostActionSettle = null,
            Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>>? judgeTiebreaker = null,
            IFileLookup? fileLookup = null,
            TimeSpan? turnStallTimeout = null,
            IUiElementFinder? uiElementFinder = null,
            IShortcutCatalog? shortcutCatalog = null,
            IAppApiCatalog? appApiCatalog = null,
            Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
            Func<(string Name, string ControlType)?>? focusedControlReader = null,
            IFileAgent? fileAgent = null,
            TimeSpan? minTurnLatencyForStreamedGuard = null,
            IAppAgentPlanner? appAgentPlanner = null)
        {
            Hud = new FakeHud();
            RunLog = new FakeRunLog();
            Live = new FakeLiveSession { ReceiveException = receiveException };
            Live.Enqueue(liveEvents.ToArray());
            Factory = new FakeLiveSessionFactory(Live);
            Planner = new FakePlanner(headIntent ?? TestData.ClickIntent());
            IsLivePreferred = isLivePreferred;
            Safety = new FakeSafety(policy);
            Executor = executor ?? new FakeExecutor();
            Verification = new FakeVerificationService(verification);
            Now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

            var provider = windowProvider ?? new FakeWindowProvider(
                [window ?? TestData.Window()],
                (frames ?? Enumerable.Range(0, 80)
                    .Select(index => TestData.Frame([(byte)index, (byte)(index + 1)])))
                    .ToList());
            Grounding = groundingService ?? new FakeGrounding(
                grounding ??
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
                Grounding,
                Planner,
                Safety,
                Executor,
                settleWatcher ?? new FakeSettleWatcher(),
                Verification,
                provider,
                runLog: RunLog,
                liveSessionFactory: Factory,
                isLivePreferred: () => IsLivePreferred,
                utcNow: () => Now,
                liveCooldown: TimeSpan.FromMinutes(5),
                minPostActionSettle: minPostActionSettle,
                judge: judge,
                rescuePlanner: rescuePlanner,
                audioPlayer: audioPlayer,
                getSpeakRepliesMode: () => speakReplies,
                judgeTiebreaker: judgeTiebreaker,
                fileLookup: fileLookup,
                turnStallTimeout: turnStallTimeout,
                uiElementFinder: uiElementFinder,
                shortcutCatalog: shortcutCatalog,
                delayAsync: delayAsync,
                appApiCatalog: appApiCatalog,
                focusedControlReader: focusedControlReader,
                fileAgent: fileAgent,
                minTurnLatencyForStreamedGuard: minTurnLatencyForStreamedGuard,
                appAgentPlanner: appAgentPlanner);
        }

        public FakeHud Hud { get; }
        public FakeRunLog RunLog { get; }
        public FakeLiveSession Live { get; }
        public FakeLiveSessionFactory Factory { get; }
        public FakePlanner Planner { get; }
        public FakeSafety Safety { get; }
        public ICancellableActionExecutor Executor { get; }
        public FakeVerificationService Verification { get; }
        public FakeGrounding Grounding { get; }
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

    private static List<string> NotesOf(LiveToolResult result)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result.Response));
        return document.RootElement
            .GetProperty("workingNotes")
            .EnumerateArray()
            .Select(item => item.GetString() ?? string.Empty)
            .ToList();
    }

    private static JsonDocument ResponseDocument(LiveToolResult result)
    {
        return JsonDocument.Parse(JsonSerializer.Serialize(result.Response));
    }

    private static ActionIntent SystemPowerIntent(string action)
    {
        return new ActionIntent
        {
            ActionType = "system_power",
            Target = action,
            Parameters = new Dictionary<string, string> { ["action"] = action }
        };
    }

    private static ActionIntent CloseShortcutIntent(string keys = "alt+f4")
    {
        return new ActionIntent
        {
            ActionType = "key_combo",
            Target = string.Empty,
            Parameters = new Dictionary<string, string> { ["keys"] = keys }
        };
    }

    /// <summary>
    /// Encodes a real decodable PNG at a usable window size so capture
    /// validation and Set-of-Marks annotation both exercise their real paths.
    /// </summary>
    private static async Task<byte[]> CreatePngAsync(int width, int height)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        var pixels = new byte[width * height * 4];
        var seed = 12345u;
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            // Deterministic noise resists deflate so the PNG stays a
            // realistically sized capture (> 1024 bytes).
            seed = (seed * 1664525u) + 1013904223u;
            pixels[offset] = (byte)(seed >> 24);
            pixels[offset + 1] = (byte)(seed >> 16);
            pixels[offset + 2] = (byte)(seed >> 8);
            pixels[offset + 3] = 255;
        }

        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            (uint)width,
            (uint)height,
            96,
            96,
            pixels);
        await encoder.FlushAsync();

        var bytes = new byte[stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    [Fact]
    public async Task LiveGoal_SystemPowerAfterConfirmation_CompletesImmediately_WithoutJudgeOrFurtherTurns()
    {
        var executor = new FakeCanvasExecutor();
        var settle = new FakeSettleWatcher();
        var judge = new FakeGoalJudge();
        var policy = new PolicyResult
        {
            Decision = PolicyDecision.NeedsConfirmation,
            Reason = "Confirm Windows action: lock?"
        };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("system_power", """{"action":"lock"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Should not run."}""")])
            ],
            policy: policy,
            executor: executor,
            judge: judge,
            settleWatcher: settle);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("lock my pc");

        var description = await harness.Hud.ConfirmationShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(policy.Reason, description);
        Assert.Empty(executor.Intents);

        harness.Hud.RaiseConfirmation(true);
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("system_power", intent.ActionType);
        Assert.Equal("lock", intent.Target);
        Assert.Equal("lock", intent.Parameters["action"]);
        Assert.Equal(0, judge.CallsCount);
        Assert.Equal(0, settle.Calls);
        Assert.Empty(harness.Verification.Calls);
        Assert.Empty(harness.Live.ToolResponses);
        Assert.Contains("Done.", harness.Hud.Results);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("reason=system-power", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[live] fallback=rest", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("escalate=doer", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("phase=live-verify-goal", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestGoal_SystemPowerAfterConfirmation_CompletesImmediately_WithoutJudgeOrFallback()
    {
        var executor = new FakeCanvasExecutor();
        var settle = new FakeSettleWatcher();
        var judge = new FakeGoalJudge();
        var rescue = new FakeRescuePlanner();
        var policy = new PolicyResult
        {
            Decision = PolicyDecision.NeedsConfirmation,
            Reason = "Confirm Windows action: lock?"
        };
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            headIntent: SystemPowerIntent("lock"),
            policy: policy,
            isLivePreferred: false,
            executor: executor,
            judge: judge,
            rescuePlanner: rescue,
            settleWatcher: settle);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("lock my pc");

        var description = await harness.Hud.ConfirmationShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(policy.Reason, description);
        Assert.Empty(executor.Intents);

        harness.Hud.RaiseConfirmation(true);
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("system_power", intent.ActionType);
        Assert.Equal("lock", intent.Target);
        Assert.Equal("lock", intent.Parameters["action"]);
        Assert.Equal(0, judge.CallsCount);
        Assert.Empty(rescue.Requests);
        Assert.Equal(0, settle.Calls);
        Assert.Empty(harness.Verification.Calls);
        Assert.Contains("Done.", harness.Hud.Results);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("reason=system-power", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("fallback=rest", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("escalate=doer", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("invoking gemini-4-hydrogen", StringComparison.Ordinal));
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
            OutputTranscript: "Done.",
            Text: null,
            HasAudioChunk: false,
            TurnComplete: true,
            Interrupted: false,
            InteractionStatus: null));
        events.Add(new LiveToolCallEvent([Tool("done", """{"summary":"All set."}""")]));

        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.2d, 0.85d, "Speech is not confirmation.", WasEvaluated: true),
            new GoalJudgment(true, 0.93d, 0.9d, "Goal visible.", WasEvaluated: true));
        var harness = new Harness(events, judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save and confirm");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains("All set.", harness.Hud.Results);
        Assert.Equal(2, judge.CallsCount);
        Assert.Contains(
            harness.Live.SentTexts,
            text => text.Contains("The visual Judge checked the screen", StringComparison.Ordinal));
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
    public async Task LiveGoal_SlowConsultPlanner_RefreshesProgressClock_AndDoesNotTripStallWatchdog()
    {
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("consult_planner", """{"question":"Which button saves?"}""")]),
                new LiveServerContentEvent("Hel", null, true, false, false, null),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ],
            turnStallTimeout: TimeSpan.FromSeconds(10));
        harness.Planner.Handler = (_, _) =>
        {
            harness.Now = harness.Now.AddSeconds(15);
            return Task.FromResult(TestData.ClickIntent());
        };
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save the file");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, harness.Planner.Calls);
        Assert.Equal(1, harness.Factory.Created);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("turn stall watchdog", StringComparison.Ordinal));
        var responseJson = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("\"ok\":true", responseJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_ConsultPlanner_FailureReturnsUnavailableAfterSingleAttempt()
    {
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("consult_planner", """{"question":"Which button saves?"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ]);
        harness.Planner.Handler = (_, _) =>
            throw new InvalidOperationException("mock planner down");
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save the file");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, harness.Planner.Calls);
        var responseJson = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("\"ok\":false", responseJson, StringComparison.Ordinal);
        Assert.Contains("planner unavailable", responseJson, StringComparison.Ordinal);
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
    public async Task LiveNotPreferred_WhenGroqSelected_UsesRestDirectly()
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

    [Fact]
    public async Task LiveGoal_ClickTag_ResolvesWindowRelativeCenter_AndRoutesThroughSafetyAndExecutor()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_tag", """{"tag":1}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Played."}""")])
            ],
            grounding:
            [
                new UIElement
                {
                    Id = "btn-tag",
                    Name = "Play",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box(170, 140, 80, 40)
                }
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("play the video");
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal("btn-tag", intent.Target);
        Assert.Empty(intent.Parameters);
        Assert.Equal(new CanvasRect(10, 20, 640, 480), Assert.Single(executor.CanvasRects));
        Assert.Equal("click_element", Assert.Single(harness.Safety.Evaluated).ActionType);
        Assert.Contains("Numbered visual tags", harness.Live.SentTexts[0], StringComparison.Ordinal);
        Assert.Contains(
            "[1] btn-tag|Play|ControlType.Button @top-left",
            harness.Live.SentTexts[0],
            StringComparison.Ordinal);
        var responseJson = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("\"executed\":true", responseJson, StringComparison.Ordinal);
        Assert.Contains("[Main Content]", responseJson, StringComparison.Ordinal);
        Assert.Contains(
            "[1] btn-tag|Play|ControlType.Button",
            responseJson,
            StringComparison.Ordinal);
        Assert.DoesNotContain("updatedTags", responseJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_TypeIntoTag_ClicksTypesAndPressesEnterInOrder()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                    [Tool("type_into_tag", """{"tag":1,"text":"hello world","press_enter":true}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Sent."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("type and submit");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Collection(
            executor.Intents,
            click =>
            {
                Assert.Equal("click_element", click.ActionType);
                Assert.Equal("btn-save", click.Target);
            },
            type =>
            {
                Assert.Equal("type_text", type.ActionType);
                Assert.Equal("btn-save", type.Target);
                Assert.Equal("hello world", type.Parameters["text"]);
            },
            enter =>
            {
                Assert.Equal("key_combo", enter.ActionType);
                Assert.Equal("enter", enter.Parameters["keys"]);
            });
        Assert.Equal(3, harness.Safety.Evaluated.Count);
    }

    [Fact]
    public async Task LiveGoal_ClickTagWithoutElementId_FallsBackToCoordinates()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_tag", """{"tag":1}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Played."}""")])
            ],
            grounding:
            [
                new UIElement
                {
                    Id = string.Empty,
                    Name = "Play",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box(170, 140, 80, 40)
                }
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("play the video");
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("click_coords", intent.ActionType);
        Assert.Equal(
            0.3125,
            double.Parse(intent.Parameters["x"], CultureInfo.InvariantCulture),
            10);
        // Screen center (210, 160) minus frame origin (10, 20) = (200, 140).
        Assert.Equal(
            140.0 / 480.0,
            double.Parse(intent.Parameters["y"], CultureInfo.InvariantCulture),
            10);
        Assert.Contains(
            "[1] |Play|ControlType.Button @top-left",
            harness.Live.SentTexts[0],
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_TypeIntoTagWithoutElementId_FallsBackToCoordinates()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                    [Tool("type_into_tag", """{"tag":1,"text":"hello world","press_enter":true}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Sent."}""")])
            ],
            grounding:
            [
                new UIElement
                {
                    Id = "   ",
                    Name = "Message",
                    ControlType = "ControlType.Edit",
                    BoundingBox = TestData.Box(170, 140, 80, 40)
                }
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("type and submit");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Collection(
            executor.Intents,
            click =>
            {
                Assert.Equal("click_coords", click.ActionType);
                Assert.Equal(
                    0.3125,
                    double.Parse(click.Parameters["x"], CultureInfo.InvariantCulture),
                    10);
                Assert.Equal(
                    140.0 / 480.0,
                    double.Parse(click.Parameters["y"], CultureInfo.InvariantCulture),
                    10);
            },
            type =>
            {
                Assert.Equal("type_text", type.ActionType);
                Assert.Equal(string.Empty, type.Target);
                Assert.Equal("hello world", type.Parameters["text"]);
            },
            enter =>
            {
                Assert.Equal("key_combo", enter.ActionType);
                Assert.Equal("enter", enter.Parameters["keys"]);
            });
    }

    [Fact]
    public async Task LiveGoal_LiveContextAndTags_FormatCompactHelpTextStateAndZone()
    {
        var harness = new Harness(
            [new LiveToolCallEvent([Tool("done", """{"summary":"Reviewed."}""")])],
            grounding:
            [
                new GroundedElement
                {
                    Id = "edit-msg",
                    Name = string.Empty,
                    ControlType = "ControlType.Edit",
                    BoundingBox = TestData.Box(500, 220, 120, 40),
                    Confidence = 0.98,
                    Source = "uia",
                    HelpText = "Enter message",
                    StateSummary = "Disabled"
                },
                new GroundedElement
                {
                    Id = "btn-send",
                    Name = "Send message",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box(580, 420, 60, 30),
                    Confidence = 0.97,
                    Source = "uia",
                    HelpText = "Press Enter to submit",
                    StateSummary = "On"
                },
                new GroundedElement
                {
                    Id = "btn-save",
                    Name = "Save (Ctrl+S)",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box(290, 245, 80, 30),
                    Confidence = 0.96,
                    Source = "uia",
                    HelpText = "ctrl+s",
                    StateSummary = "Off"
                }
            ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("review controls");
        await done;
        await harness.Orchestrator.StopAsync();

        var context = harness.Live.SentTexts[0];
        Assert.Contains(
            "Numbered visual tags on the screenshot ([tag] id|label(help)|controlType[state] @zone):",
            context,
            StringComparison.Ordinal);
        Assert.Contains(
            "[1] edit-msg|Enter message|ControlType.Edit[Disabled] @right",
            context,
            StringComparison.Ordinal);
        Assert.Contains(
            "[2] btn-send|Send message(Press Enter to submit)|ControlType.Button[On] @bottom-right",
            context,
            StringComparison.Ordinal);
        Assert.Contains(
            "[3] btn-save|Save (Ctrl+S)|ControlType.Button[Off] @center",
            context,
            StringComparison.Ordinal);
        Assert.Contains(
            "edit-msg|Enter message|ControlType.Edit[Disabled] @right",
            context,
            StringComparison.Ordinal);
        Assert.Contains(
            "btn-send|Send message(Press Enter to submit)|ControlType.Button[On] @bottom-right",
            context,
            StringComparison.Ordinal);
        Assert.Contains(
            "btn-save|Save (Ctrl+S)|ControlType.Button[Off] @center",
            context,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Save (Ctrl+S)(ctrl+s)", context, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LiveGoal_ContextAndTags_CapAt40InteractiveElements()
    {
        var elements = new List<UIElement>();
        for (var i = 0; i < 45; i++)
        {
            var col = i % 5;
            var row = i / 5;
            elements.Add(new UIElement
            {
                Id = $"btn-{i:00}",
                Name = $"Button {i:00}",
                ControlType = "ControlType.Button",
                BoundingBox = TestData.Box(20 + (col * 120), 30 + (row * 50), 40, 20)
            });
        }

        var harness = new Harness(
            [new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])],
            grounding: elements);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("review all buttons");
        await done;
        await harness.Orchestrator.StopAsync();

        var context = harness.Live.SentTexts[0];
        Assert.Contains("btn-00|", context, StringComparison.Ordinal);
        Assert.Contains("btn-29|", context, StringComparison.Ordinal);
        Assert.DoesNotContain("btn-30|", context, StringComparison.Ordinal);
        Assert.DoesNotContain("btn-34|", context, StringComparison.Ordinal);
        Assert.Equal(
            60,
            context.Split('\n').Count(line =>
                line.Contains("|ControlType.Button", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task LiveGoal_ClickTag_UnknownTag_ReturnsToolErrorWithoutExecuting()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_tag", """{"tag":99}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Unknown."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click the missing tag");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(executor.Intents);
        Assert.Empty(harness.Safety.Evaluated);
        var responseJson = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("\"ok\":false", responseJson, StringComparison.Ordinal);
        Assert.Contains("Unknown visual tag [99]", responseJson, StringComparison.Ordinal);
        Assert.Contains("Unknown.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_AnnotatedFramesAreSentSeparately_WhileVerificationUsesOriginalFrames()
    {
        var raw = await CreatePngAsync(width: 320, height: 200);
        var frame = new CapturedFrame(raw, 10, 20, 320, 200, "notepad.exe");
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_tag", """{"tag":1}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Clicked."}""")])
            ],
            grounding:
            [
                new UIElement
                {
                    Id = "small",
                    Name = "Small",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box(10, 20, 8, 8)
                }
            ],
            executor: executor,
            frames: Enumerable.Repeat<CapturedFrame?>(frame, 10).ToList());
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click small");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.NotEmpty(harness.Verification.Calls);
        Assert.Equal(raw, harness.Verification.Calls[0].Before.PngBytes);
        Assert.Equal(raw, harness.Verification.Calls[0].After.PngBytes);
        Assert.True(harness.Live.SentFrames.Count >= 2);
        Assert.All(harness.Live.SentFrames, sent => Assert.False(raw.AsSpan().SequenceEqual(sent)));
        Assert.All(
            harness.Live.SentFrames,
            sent => Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, sent[..3]));
        Assert.All(
            harness.Live.SentFrameMimeTypes,
            mime => Assert.Equal("image/jpeg", mime));
    }

    [Fact]
    public async Task LiveGoal_DoneAfterFailedAction_IsNudgedThenFinishesExecuteFailed()
    {
        var executor = new FakeCanvasExecutor(
            receipts:
            [
                new ActionReceipt
                {
                    Status = ActionStatus.Failed,
                    Message = "Mechanism=Test; boom"
                }
            ]);
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] escalate=doer reason=done-unverified", StringComparison.Ordinal));
        Assert.DoesNotContain("Done.", harness.Hud.Results);
        Assert.Equal(2, harness.Live.ToolResponses.Count);
        var actionJson = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("\"executed\":false", actionJson, StringComparison.Ordinal);
        var nudgeJson = JsonSerializer.Serialize(harness.Live.ToolResponses[1][0].Response);
        Assert.Contains("\"ok\":false", nudgeJson, StringComparison.Ordinal);
        Assert.Contains("No action succeeded yet", nudgeJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_DoneOnUnvisitedDestination_NudgesOnceBeforeJudge()
    {
        var judge = new FakeGoalJudge(new GoalJudgment(true, 0.95d, 0.9d, "Payment history is open.", WasEvaluated: true));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open the billing portal and open payment history");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, judge.CallsCount);
        Assert.Single(harness.Live.ToolResponses);
        var nudgeJson = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("incomplete", nudgeJson, StringComparison.Ordinal);
        Assert.Contains("open the billing portal", nudgeJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_DoneAfterLastFailedAction_IsNudgedThenFinishesExecuteFailed()
    {
        var executor = new FakeCanvasExecutor(
            receipts:
            [
                new ActionReceipt { Status = ActionStatus.Success, Message = "Mechanism=Test; ok" },
                new ActionReceipt { Status = ActionStatus.Failed, Message = "Mechanism=Test; boom" }
            ]);
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save twice");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] escalate=doer reason=done-unverified", StringComparison.Ordinal));
        Assert.DoesNotContain("Done.", harness.Hud.Results);
        Assert.Equal(3, harness.Live.ToolResponses.Count);
        var nudgeJson = JsonSerializer.Serialize(harness.Live.ToolResponses[2][0].Response);
        Assert.Contains("The last action failed", nudgeJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_MultiCallBatch_StopsBeforeSecondMutatingAction()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                [
                    Tool("click_element", """{"target":"btn-save"}"""),
                    Tool("key_combo", """{"keys":"enter"}""")
                ]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save and enter");
        await done;
        await harness.Orchestrator.StopAsync();

        // Only the first mutating action executes; second is skipped with skipped=true.
        Assert.Single(executor.Intents);
        Assert.Equal("click_element", executor.Intents[0].ActionType);
        Assert.Equal(2, harness.Live.ToolResponses.Count);
        var skipped = JsonSerializer.Serialize(harness.Live.ToolResponses[1][0].Response);
        Assert.Contains("\"skipped\":true", skipped, StringComparison.Ordinal);
        Assert.Contains(
            "Paused batch after first screen-changing action",
            skipped,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_MultiCallBatch_StopsAfterTypeIntoTagBeforeClickTag()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                [
                    Tool("type_into_tag", """{"tag":1,"text":"hello"}"""),
                    Tool("click_tag", """{"tag":1}""")
                ]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("type hello then click");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Collection(
            executor.Intents,
            click =>
            {
                Assert.Equal("click_element", click.ActionType);
                Assert.Equal("btn-save", click.Target);
            },
            type =>
            {
                Assert.Equal("type_text", type.ActionType);
                Assert.Equal("btn-save", type.Target);
                Assert.Equal("hello", type.Parameters["text"]);
            });
        Assert.Equal(2, harness.Live.ToolResponses.Count);
        using var skippedDoc = ResponseDocument(harness.Live.ToolResponses[1][0]);
        Assert.False(skippedDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(skippedDoc.RootElement.GetProperty("skipped").GetBoolean());
        Assert.Contains(
            "Paused batch after first screen-changing action",
            skippedDoc.RootElement.GetProperty("note").GetString(),
            StringComparison.Ordinal);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("live-batch-stopped after=previous-mutating-action skipped=click_tag", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_TypeIntoTag_TargetVanishingAfterClick_FallsBackToFocusedElementType()
    {
        var grounding = new FakeGrounding(
        [
            new GroundedElement
            {
                Id = "edit-focus",
                Name = "Message",
                ControlType = "ControlType.Edit",
                BoundingBox = TestData.Box(170, 140, 80, 40)
            }
        ]);
        var executor = new FakeCanvasExecutor(onExecute: intent =>
        {
            if (string.Equals(intent.ActionType, "click_element", StringComparison.Ordinal))
            {
                grounding.Elements.Clear();
            }
        });
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                    [Tool("type_into_tag", """{"tag":1,"text":"hello"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Typed."}""")])
            ],
            groundingService: grounding,
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("type hello");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Collection(
            executor.Intents,
            click =>
            {
                Assert.Equal("click_element", click.ActionType);
                Assert.Equal("edit-focus", click.Target);
            },
            type =>
            {
                Assert.Equal("type_text", type.ActionType);
                Assert.Equal(string.Empty, type.Target);
                Assert.Equal("hello", type.Parameters["text"]);
            });
        using var responseDoc = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.True(responseDoc.RootElement.GetProperty("executed").GetBoolean());
    }

    [Fact]
    public async Task LiveGoal_AppActionHotkey_ListsAppApiInContextAndRoutesThroughSafetyAndExecutor()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_action", """{"action":"save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Saved via app_action."}""")])
            ],
            executor: executor,
            appApiCatalog: new FakeAppApiCatalog(FakeAppApiCatalog.NotepadSpec()));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save the note");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            "App API (notepad): save[hotkey], click_save[uia_click], type_note[uia_type], ghost_click[uia_click]",
            string.Join("\n", harness.Live.SentTexts),
            StringComparison.Ordinal);
        var intent = Assert.Single(executor.Intents);
        Assert.Equal("key_combo", intent.ActionType);
        Assert.Equal("ctrl+s", intent.Parameters["keys"]);
        Assert.Contains(
            harness.Safety.Evaluated,
            evaluated => evaluated.ActionType == "key_combo" &&
                         evaluated.Parameters.TryGetValue("keys", out var keys) &&
                         keys == "ctrl+s");
        Assert.Contains("Saved via app_action.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_AppActionUiaClick_ResolvesCachedTargetInCurrentGrounding()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_action", """{"action":"click_save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Clicked via app_action."}""")])
            ],
            executor: executor,
            appApiCatalog: new FakeAppApiCatalog(FakeAppApiCatalog.NotepadSpec()));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal("btn-save", intent.Target);
        Assert.Contains("Clicked via app_action.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_AppActionUiaType_TypesTextIntoMatchedElement()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_action", """{"action":"type_note","text":"hello note"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Typed via app_action."}""")])
            ],
            grounding:
            [
                new UIElement
                {
                    Id = "btn-save",
                    Name = "Save",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box()
                },
                new UIElement
                {
                    Id = "edit-note",
                    Name = "Note",
                    ControlType = "ControlType.Edit",
                    BoundingBox = TestData.Box()
                }
            ],
            executor: executor,
            appApiCatalog: new FakeAppApiCatalog(FakeAppApiCatalog.NotepadSpec()));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("type hello note");
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("type_text", intent.ActionType);
        Assert.Equal("edit-note", intent.Target);
        Assert.Equal("hello note", intent.Parameters["text"]);
        Assert.Contains("Typed via app_action.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_AppActionBatch_StopsBeforeSecondMutatingAppAction()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                [
                    Tool("app_action", """{"action":"save"}"""),
                    Tool("app_action", """{"action":"click_save"}""")
                ]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            executor: executor,
            appApiCatalog: new FakeAppApiCatalog(FakeAppApiCatalog.NotepadSpec()));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save twice");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Single(executor.Intents);
        Assert.Equal("key_combo", executor.Intents[0].ActionType);
        Assert.Equal(2, harness.Live.ToolResponses.Count);
        var skipped = JsonSerializer.Serialize(harness.Live.ToolResponses[1][0].Response);
        Assert.Contains("\"skipped\":true", skipped, StringComparison.Ordinal);
        Assert.Contains(
            "Paused batch after first screen-changing action",
            skipped,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_AppActionUnknown_ReturnsCleanToolErrorWithoutExecuting()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_action", """{"action":"nope"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Gave up cleanly."}""")])
            ],
            executor: executor,
            appApiCatalog: new FakeAppApiCatalog(FakeAppApiCatalog.NotepadSpec()));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("do the unknown thing");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(executor.Intents);
        using var responseDoc = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.False(responseDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains(
            "Unknown app action 'nope'",
            responseDoc.RootElement.GetProperty("error").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_AppActionMissingTarget_InvalidatesCacheAndReturnsCleanToolError()
    {
        var executor = new FakeCanvasExecutor();
        var catalog = new FakeAppApiCatalog(FakeAppApiCatalog.NotepadSpec());
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_action", """{"action":"ghost_click"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Gave up cleanly."}""")])
            ],
            executor: executor,
            appApiCatalog: catalog);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click the ghost");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(executor.Intents);
        Assert.Contains("notepad.exe", catalog.Invalidated);
        using var responseDoc = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.False(responseDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains(
            "Action target 'Ghost' not visible on current screen; use UI tags or find_ui.",
            responseDoc.RootElement.GetProperty("error").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_AppActionUwpHost_PassesWindowTitleAndListsResolvedAppApiName()
    {
        var executor = new FakeCanvasExecutor();
        var catalog = new FakeAppApiCatalog(new AppApiSpec(
            "uwp_clock",
            [new AppApiAction("click_save", "uia_click", "", "btn-save", "Save", "Button", "Click Save")],
            DateTimeOffset.UtcNow));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_action", """{"action":"click_save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Clicked the clock button."}""")])
            ],
            frames: Enumerable.Range(0, 80)
                .Select(index => (CapturedFrame?)TestData.Frame(
                    [(byte)index, (byte)(index + 1)],
                    processName: "ApplicationFrameHost.exe"))
                .ToList(),
            window: TestData.Window(processName: "ApplicationFrameHost.exe", title: "Clock"),
            executor: executor,
            appApiCatalog: catalog);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click the clock button");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.NotEmpty(catalog.WindowTitles);
        Assert.Equal("Clock", catalog.WindowTitles[0]);
        Assert.Contains(
            "App API (uwp_clock): click_save[uia_click]",
            string.Join("\n", harness.Live.SentTexts),
            StringComparison.Ordinal);
        var intent = Assert.Single(executor.Intents);
        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal("btn-save", intent.Target);
        Assert.Contains("Clicked the clock button.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_LaunchAppActionFeedback_CompilesAndSurfacesAppApiOncePerKey()
    {
        var provider = new RetargetWindowProvider();
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (intent.ActionType == "launch_app")
                {
                    provider.Foreground = new IntPtr(RetargetWindowProvider.NotepadHwnd);
                }
            });
        var catalog = new FakeAppApiCatalog(
            null,
            (processName, _) => string.Equals(processName, "notepad.exe", StringComparison.OrdinalIgnoreCase)
                ? FakeAppApiCatalog.NotepadSpec()
                : null);
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("launch_app", """{"app":"notepad.exe"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened and clicked."}""")])
            ],
            executor: executor,
            windowProvider: provider,
            appApiCatalog: catalog);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open notepad and save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, harness.Live.ToolResponses.Count);
        using var launchDoc = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.True(launchDoc.RootElement.TryGetProperty("appApi", out var launchAppApi));
        Assert.Contains(
            "App API (notepad): save[hotkey]",
            launchAppApi.GetString(),
            StringComparison.Ordinal);
        using var clickDoc = ResponseDocument(harness.Live.ToolResponses[1][0]);
        Assert.False(clickDoc.RootElement.TryGetProperty("appApi", out _));
        Assert.Equal(
            1,
            catalog.ProcessNames.Count(name =>
                string.Equals(name, "notepad.exe", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task LiveGoal_ActionFeedback_BackgroundCompileSurfacesAppApiOnNextTurn()
    {
        var provider = new RetargetWindowProvider();
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (intent.ActionType == "launch_app")
                {
                    provider.Foreground = new IntPtr(RetargetWindowProvider.NotepadHwnd);
                }
            });
        var notepadCompileCalls = 0;
        var catalog = new FakeAppApiCatalog(
            null,
            (processName, _) =>
            {
                if (!string.Equals(processName, "notepad.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return Interlocked.Increment(ref notepadCompileCalls) == 1
                    ? null
                    : FakeAppApiCatalog.NotepadSpec();
            });
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("launch_app", """{"app":"notepad.exe"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened and clicked."}""")])
            ],
            executor: executor,
            windowProvider: provider,
            appApiCatalog: catalog);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open notepad and save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, harness.Live.ToolResponses.Count);
        Assert.Equal(2, notepadCompileCalls);
        using var launchDoc = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.False(launchDoc.RootElement.TryGetProperty("appApi", out _));
        using var clickDoc = ResponseDocument(harness.Live.ToolResponses[1][0]);
        Assert.True(clickDoc.RootElement.TryGetProperty("appApi", out var appApi));
        Assert.Contains(
            "App API (notepad): save[hotkey]",
            appApi.GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_AppActionUiaTypeWithoutText_ReturnsCleanToolErrorWithoutExecuting()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_action", """{"action":"type_note"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Gave up cleanly."}""")])
            ],
            executor: executor,
            appApiCatalog: new FakeAppApiCatalog(FakeAppApiCatalog.NotepadSpec()));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("type a note");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(executor.Intents);
        var responseJson = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("\"ok\":false", responseJson, StringComparison.Ordinal);
        Assert.Contains("uia_type action requires text", responseJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_AppAgent_ExecutesMultiStepSequenceInOneTurn_IncludingRepeatedKey()
    {
        var executor = new FakeCanvasExecutor();
        var planner = new FakeAppAgentPlanner(new AppAgentPlan(
            true,
            "Compute 11.",
            [
                new AppAgentStep("press_1", ""),
                new AppAgentStep("press_1", ""),
                new AppAgentStep("equals", "")
            ]));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_agent", """{"task":"compute 11 then equals"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Computed 11."}""")])
            ],
            executor: executor,
            appApiCatalog: new FakeAppApiCatalog(FakeAppApiCatalog.CalculatorSpec()),
            appAgentPlanner: planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("compute 11 then equals");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(["compute 11 then equals"], planner.Tasks);
        var spec = Assert.Single(planner.Specs);
        Assert.Equal("calculator", spec.App);
        Assert.Equal(3, executor.Intents.Count);
        Assert.All(executor.Intents, intent => Assert.Equal("key_combo", intent.ActionType));
        Assert.Equal(
            ["1", "1", "enter"],
            executor.Intents.Select(intent => intent.Parameters["keys"]).ToArray());
        Assert.Equal(3, harness.Safety.Evaluated.Count);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[app-agent] app=notepad ok=True steps=3/3", StringComparison.Ordinal));
        Assert.Contains("Computed 11.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_AppAgent_UnknownStep_StopsSequenceAndLogsPartialProgress()
    {
        var executor = new FakeCanvasExecutor();
        var planner = new FakeAppAgentPlanner(new AppAgentPlan(
            true,
            "Partial.",
            [
                new AppAgentStep("press_1", ""),
                new AppAgentStep("square", ""),
                new AppAgentStep("equals", "")
            ]));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_agent", """{"task":"square it"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Tried."}""")])
            ],
            executor: executor,
            appApiCatalog: new FakeAppApiCatalog(FakeAppApiCatalog.CalculatorSpec()),
            appAgentPlanner: planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("square it");
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("1", intent.Parameters["keys"]);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[app-agent] app=notepad ok=False steps=1/3", StringComparison.Ordinal));
        Assert.Single(harness.Live.ToolResponses);
    }

    [Fact]
    public async Task LiveGoal_AppAgent_MissingUiaTarget_InvalidatesCacheAndStopsSequence()
    {
        var executor = new FakeCanvasExecutor();
        var catalog = new FakeAppApiCatalog(FakeAppApiCatalog.NotepadSpec());
        var planner = new FakeAppAgentPlanner(new AppAgentPlan(
            true,
            "Click ghost then save.",
            [
                new AppAgentStep("ghost_click", ""),
                new AppAgentStep("save", "")
            ]));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_agent", """{"task":"click ghost then save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Gave up cleanly."}""")])
            ],
            executor: executor,
            appApiCatalog: catalog,
            appAgentPlanner: planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click ghost then save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(executor.Intents);
        Assert.Contains("notepad.exe", catalog.Invalidated);
        using var responseDoc = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.False(responseDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains(
            "Action target 'Ghost' not visible on current screen",
            responseDoc.RootElement.GetProperty("error").GetString(),
            StringComparison.Ordinal);
        Assert.Equal(0, responseDoc.RootElement.GetProperty("executedSteps").GetInt32());
        Assert.Equal(2, responseDoc.RootElement.GetProperty("totalSteps").GetInt32());
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[app-agent] app=notepad ok=False steps=0/2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_AppAgent_EmptyPlan_ReturnsCleanToolErrorWithoutExecuting()
    {
        var executor = new FakeCanvasExecutor();
        var planner = new FakeAppAgentPlanner(new AppAgentPlan(
            false,
            "No square action available.",
            []));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_agent", """{"task":"square the number"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Gave up cleanly."}""")])
            ],
            executor: executor,
            appApiCatalog: new FakeAppApiCatalog(FakeAppApiCatalog.CalculatorSpec()),
            appAgentPlanner: planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("square the number");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(["square the number"], planner.Tasks);
        Assert.Empty(executor.Intents);
        using var responseDoc = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.False(responseDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains(
            "No square action available.",
            responseDoc.RootElement.GetProperty("error").GetString(),
            StringComparison.Ordinal);
        Assert.Equal(0, responseDoc.RootElement.GetProperty("executedSteps").GetInt32());
        Assert.Equal(0, responseDoc.RootElement.GetProperty("totalSteps").GetInt32());
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[app-agent] app=notepad ok=False steps=0/0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_AppAgent_UnavailableCatalog_ReturnsCleanToolError()
    {
        var executor = new FakeCanvasExecutor();
        var planner = new FakeAppAgentPlanner(new AppAgentPlan(
            true,
            "Never used.",
            [new AppAgentStep("save", "")]));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_agent", """{"task":"save it"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Gave up cleanly."}""")])
            ],
            executor: executor,
            appAgentPlanner: planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save it");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(planner.Tasks);
        Assert.Empty(executor.Intents);
        using var responseDoc = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.False(responseDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains(
            "App actions are unavailable",
            responseDoc.RootElement.GetProperty("error").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_AppAgent_NoPlanner_ReturnsCleanToolError()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_agent", """{"task":"save it"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Gave up cleanly."}""")])
            ],
            executor: executor,
            appApiCatalog: new FakeAppApiCatalog(FakeAppApiCatalog.NotepadSpec()));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("save it");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(executor.Intents);
        using var responseDoc = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.False(responseDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(
            "app_agent is not available.",
            responseDoc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task LiveGoal_AppAgent_BatchGuard_SkipsFollowingMutatingCall()
    {
        var executor = new FakeCanvasExecutor();
        var planner = new FakeAppAgentPlanner(new AppAgentPlan(
            true,
            "Compute 11.",
            [
                new AppAgentStep("press_1", ""),
                new AppAgentStep("press_1", ""),
                new AppAgentStep("equals", "")
            ]));
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                [
                    Tool("app_agent", """{"task":"compute 11"}"""),
                    Tool("app_action", """{"action":"add"}""")
                ]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            executor: executor,
            appApiCatalog: new FakeAppApiCatalog(FakeAppApiCatalog.CalculatorSpec()),
            appAgentPlanner: planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("compute 11");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(3, executor.Intents.Count);
        Assert.Equal(2, harness.Live.ToolResponses.Count);
        var skipped = JsonSerializer.Serialize(harness.Live.ToolResponses[1][0].Response);
        Assert.Contains("\"skipped\":true", skipped, StringComparison.Ordinal);
        Assert.Contains(
            "Paused batch after first screen-changing action",
            skipped,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_AccidentalWindowCloseDuringNonCloseGoal_DoesNotCompleteAsWindowClosed()
    {
        var provider = new FakeWindowProvider(
            [TestData.Window()],
            [TestData.Frame([1, 2, 3]), null]);
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (intent.ActionType == "key_combo")
                {
                    provider.Windows.Clear();
                }
            });
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            headIntent: CloseShortcutIntent("alt+f4"),
            isLivePreferred: false,
            executor: executor,
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("edit and save sd_t1_result.txt");
        await done;
        await harness.Orchestrator.StopAsync();

        // alt+f4 during a non-close goal should NOT complete as window-closed success.
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("reason=window-closed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_CloseNotepad_CompletesAsWindowClosed()
    {
        var provider = new FakeWindowProvider(
            [TestData.Window()],
            [TestData.Frame([1, 2, 3]), null]);
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (intent.ActionType == "key_combo")
                {
                    provider.Windows.Clear();
                }
            });
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            headIntent: CloseShortcutIntent("alt+f4"),
            isLivePreferred: false,
            executor: executor,
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("close notepad");
        await done;
        await harness.Orchestrator.StopAsync();

        // "close notepad" goal should complete as window-closed success.
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("reason=window-closed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_TextCompletionAfterFailedAction_NeverReportsSuccessOrDone()
    {
        var executor = new FakeCanvasExecutor(
            receipts:
            [
                new ActionReceipt { Status = ActionStatus.Failed, Message = "Mechanism=Test; boom" }
            ]);
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveServerContentEvent(
                    OutputTranscript: "Done.",
                    Text: null,
                    HasAudioChunk: false,
                    TurnComplete: true,
                    Interrupted: false,
                    InteractionStatus: null),
                new LiveServerContentEvent(
                    OutputTranscript: "Done.",
                    Text: null,
                    HasAudioChunk: false,
                    TurnComplete: true,
                    Interrupted: false,
                    InteractionStatus: null)
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] escalate=doer reason=done-unverified", StringComparison.Ordinal));
        Assert.DoesNotContain("Done.", harness.Hud.Results);
        Assert.Contains(harness.Live.SentTexts, text => text.Contains("Do not claim success", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_PureQuestionAnswer_StillCompletesWithAnswer()
    {
        var executor = new FakeCanvasExecutor();
        var content = new LiveServerContentEvent(
            OutputTranscript: "The answer is 42.",
            Text: null,
            HasAudioChunk: false,
            TurnComplete: true,
            Interrupted: false,
            InteractionStatus: null);
        var harness = new Harness(
            [content, content],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("what is the answer?");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains("The answer is 42.", harness.Hud.Results);
        Assert.Empty(executor.Intents);
        Assert.Empty(harness.Safety.Evaluated);
        Assert.Equal(0, harness.Planner.Calls);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "status=live-completed reason=pure-answer actions=0",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_ActionableZeroActionCompletion_NudgesOnceAndSurfacesClarification()
    {
        const string clarification = "I need the person's name to find the right chat.";
        var harness = new Harness(
        [
            TextTurn("Done."),
            TextTurn("Done."),
            TextTurn(clarification)
        ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open the archived chat with the person who sent the dosage");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.Live.SentTexts,
            text => text.Contains(
                "No action was executed yet. Inspect the screen, call find_ui, or scroll to start the task",
                StringComparison.Ordinal));
        Assert.Single(harness.Live.SentTexts.Where(text => text.Contains(
            "No action was executed yet.",
            StringComparison.Ordinal)));
        Assert.Contains(clarification, harness.Hud.Results);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "status=live-completed reason=explicit-explanation actions=0",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_StopsAtThirtyFiveActionCap()
    {
        var executor = new FakeCanvasExecutor();
        var batch = Enumerable.Range(0, 35)
            .Select(index => (LiveServerEvent)new LiveToolCallEvent(
                [Tool("click_element", $$"""{"target":"btn-save-{{index}}"}""")]))
            .Concat([new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")])])
            .ToArray();
        var harness = new Harness(batch, executor: executor);
        var limit = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.StepLimit));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("keep clicking");
        await limit;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(35, executor.Intents.Count);
        Assert.Contains(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.StepLimit));
    }

    [Fact]
    public async Task LiveGoal_PlainTextTurnCompleteAfterVerifiedAction_JudgeAgrees_CompletesWithoutNudge()
    {
        var judge = new FakeGoalJudge();
        var harness = new Harness(
        [
            new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
            new LiveServerContentEvent(
                OutputTranscript: "Done.",
                Text: null,
                HasAudioChunk: false,
                TurnComplete: true,
                Interrupted: false,
                InteractionStatus: null),
            new LiveToolCallEvent([Tool("done", """{"summary":"Unused."}""")])
        ],
        judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, judge.CallsCount);
        Assert.Contains("Done.", harness.Hud.Results);
        Assert.DoesNotContain(
            harness.Live.SentTexts,
            text => text.Contains("Tool step completed", StringComparison.Ordinal) ||
                    text.Contains("visual Judge checked", StringComparison.Ordinal));
        Assert.Single(harness.Live.ToolResponses);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("status=live-speech-completed", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("status=live-done", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_PlainTextAfterVerifiedAction_JudgeRejects_NudgesWithFeedbackAndFreshFrameThenCompletes()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.2d, 0.85d, "Paragraph is cut off.", WasEvaluated: true),
            new GoalJudgment(true, 0.93d, 0.9d, "Paragraph complete.", WasEvaluated: true));
        var harness = new Harness(
        [
            new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
            new LiveServerContentEvent(
                OutputTranscript: "Done.",
                Text: null,
                HasAudioChunk: false,
                TurnComplete: true,
                Interrupted: false,
                InteractionStatus: null),
            new LiveServerContentEvent(
                OutputTranscript: "Done.",
                Text: null,
                HasAudioChunk: false,
                TurnComplete: true,
                Interrupted: false,
                InteractionStatus: null)
        ],
        judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, judge.CallsCount);
        Assert.Contains(
            harness.Live.SentTexts,
            text => text.Contains(
                "The visual Judge checked the screen and the goal is not yet achieved (probability: 0.2).",
                StringComparison.Ordinal));
        Assert.True(harness.Live.SentFrames.Count >= 3);
        Assert.Contains("Done.", harness.Hud.Results);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("escalate=doer reason=judge-rejected-speech", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_PlainTextAfterVerifiedAction_AcceptsCalibrated045JudgeGate()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.45d, 0.8d, "Borderline but verified.", WasEvaluated: true));
        var harness = new Harness(
        [
            new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
            new LiveServerContentEvent(
                OutputTranscript: "Done.",
                Text: null,
                HasAudioChunk: false,
                TurnComplete: true,
                Interrupted: false,
                InteractionStatus: null)
        ],
        judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, judge.CallsCount);
        Assert.Contains("Done.", harness.Hud.Results);
        Assert.DoesNotContain(
            harness.Live.SentTexts,
            text => text.Contains("visual Judge checked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_PlainTextAfterVerifiedAction_JudgeThrows_TreatsAsUnevaluatedAndCompletes()
    {
        var judge = new FakeGoalJudge(
            (_, _, _) => throw new InvalidOperationException("judge exploded"));
        var harness = new Harness(
        [
            new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
            new LiveServerContentEvent(
                OutputTranscript: "Done.",
                Text: null,
                HasAudioChunk: false,
                TurnComplete: true,
                Interrupted: false,
                InteractionStatus: null)
        ],
        judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.True(judge.CallsCount >= 1);
        Assert.Contains("Done.", harness.Hud.Results);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("phase=live-speech-verify-goal", StringComparison.Ordinal) &&
                    line.Contains("exception", StringComparison.Ordinal));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("evaluated=false reason=judge-unavailable action-verified=true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_PlainTextRejectedSpeechAfterAction_EscalatesAtNudgeCap()
    {
        var events = new List<LiveServerEvent?>
        {
            new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")])
        };
        for (var index = 0; index < 5; index++)
        {
            events.Add(new LiveServerContentEvent(
                OutputTranscript: "Done.",
                Text: null,
                HasAudioChunk: false,
                TurnComplete: true,
                Interrupted: false,
                InteractionStatus: null));
        }

        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.2d, 0.85d, "Goal not visible yet.", WasEvaluated: true),
            new GoalJudgment(false, 0.2d, 0.85d, "Goal not visible yet.", WasEvaluated: true),
            new GoalJudgment(false, 0.2d, 0.85d, "Goal not visible yet.", WasEvaluated: true),
            new GoalJudgment(false, 0.2d, 0.85d, "Goal not visible yet.", WasEvaluated: true),
            new GoalJudgment(false, 0.2d, 0.85d, "Goal not visible yet.", WasEvaluated: true),
            new GoalJudgment(true, 0.93d, 0.9d, "Goal visible.", WasEvaluated: true));
        var harness = new Harness(events, judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(
            4,
            harness.Live.SentTexts.Count(text =>
                text.Contains("visual Judge checked the screen", StringComparison.Ordinal)));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] escalate=doer reason=judge-rejected-speech", StringComparison.Ordinal));
        Assert.DoesNotContain("Done.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_JudgeRejectsDoneOnce_RefreshesFrameAndRetriesThenSucceeds()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.2d, 0.85d, "Goal not visible yet.", WasEvaluated: true),
            new GoalJudgment(true, 0.93d, 0.9d, "Goal visible.", WasEvaluated: true));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"First claim."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All done."}""")])
            ],
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, judge.CallsCount);
        Assert.Contains("All done.", harness.Hud.Results);
        Assert.DoesNotContain("First claim.", harness.Hud.Results);
        Assert.Equal(2, harness.Live.ToolResponses.Count);
        var rejectionJson = JsonSerializer.Serialize(harness.Live.ToolResponses[1][0].Response);
        Assert.Contains("\"ok\":false", rejectionJson, StringComparison.Ordinal);
        Assert.Contains("\"achieved\":false", rejectionJson, StringComparison.Ordinal);
        Assert.Contains(
            "Visual Judge confirmed the goal is NOT visibly achieved on screen yet.",
            rejectionJson,
            StringComparison.Ordinal);
        Assert.DoesNotContain("cannot_do", rejectionJson, StringComparison.Ordinal);
        Assert.Contains("message thread", rejectionJson, StringComparison.Ordinal);
        Assert.Contains("done(summary)", rejectionJson, StringComparison.Ordinal);
        Assert.True(harness.Live.SentFrames.Count >= 3);
        Assert.True(harness.Grounding.Calls >= 3);
    }

    [Fact]
    public async Task LiveGoal_JudgeRejectsDoneThreeTimes_EscalatesToDoerAndNeverReportsDone()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.1d, 0.95d, "Still not visible.", WasEvaluated: true));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"First claim."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Second claim."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Third claim."}""")])
            ],
            judge: judge);
        var verifyFailed = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.VerifyFailed));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await verifyFailed;
        await harness.Orchestrator.StopAsync();

        Assert.True(judge.CallsCount >= 3);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] escalate=doer reason=judge-rejections", StringComparison.Ordinal));
        Assert.DoesNotContain(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Success));
        Assert.DoesNotContain("First claim.", harness.Hud.Results);
        Assert.DoesNotContain("Second claim.", harness.Hud.Results);
        Assert.DoesNotContain("Third claim.", harness.Hud.Results);
        Assert.DoesNotContain("Done.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_TiebreakerOverridesDecision2Rejection_CompletesSuccessWithoutFallback()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.22d, 0.85d, "Reply not shown yet.", WasEvaluated: true));
        var tiebreakerCalls = new List<(string Goal, CapturedFrame Frame, IReadOnlyList<string> Steps, string? Answer)>();
        Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>> tiebreaker =
            (goal, frame, steps, answer, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                tiebreakerCalls.Add((goal, frame, steps.ToArray(), answer));
                return Task.FromResult<(bool Achieved, string? MissingReason)>((true, null));
            };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All set. Reply is visible."}""")])
            ],
            judge: judge,
            judgeTiebreaker: tiebreaker);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("send the message and show the reply");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, judge.CallsCount);
        var tie = Assert.Single(tiebreakerCalls);
        Assert.Equal("send the message and show the reply", tie.Goal);
        Assert.Equal("All set. Reply is visible.", tie.Answer);
        Assert.Contains(tie.Steps, step => step.Contains("click_element", StringComparison.Ordinal));
        Assert.NotNull(tie.Frame);
        Assert.NotNull(tie.Frame.PngBytes);
        Assert.NotEmpty(tie.Frame.PngBytes!);
        Assert.Contains("All set. Reply is visible.", harness.Hud.Results);
        Assert.Equal(0, harness.Planner.Calls);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[live] fallback=rest", StringComparison.Ordinal));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("phase=live-tiebreaker evaluated=true achieved=true", StringComparison.Ordinal));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("phase=live-verify-goal", StringComparison.Ordinal) &&
                    line.Contains("tiebreaker=override", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_TiebreakerFalseForwardsMissingReasonWithoutCannotDo_AndRunsOnce()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.22d, 0.85d, "Reply not shown yet.", WasEvaluated: true),
            new GoalJudgment(false, 0.22d, 0.85d, "Reply not shown yet.", WasEvaluated: true),
            new GoalJudgment(true, 0.93d, 0.9d, "Goal visible.", WasEvaluated: true));
        var tiebreakerCalls = 0;
        Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>> tiebreaker =
            (_, _, _, _, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                tiebreakerCalls++;
                return Task.FromResult<(bool Achieved, string? MissingReason)>(
                    (false, "Press Send to submit the message"));
            };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"First claim."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Second claim."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All sent."}""")])
            ],
            judge: judge,
            judgeTiebreaker: tiebreaker);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("send the message");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, tiebreakerCalls);
        Assert.Equal(3, judge.CallsCount);
        Assert.Contains("All sent.", harness.Hud.Results);
        Assert.DoesNotContain("First claim.", harness.Hud.Results);
        Assert.DoesNotContain("Second claim.", harness.Hud.Results);
        Assert.Equal(3, harness.Live.ToolResponses.Count);
        var firstRejection = JsonSerializer.Serialize(harness.Live.ToolResponses[1][0].Response);
        Assert.Contains("\"ok\":false", firstRejection, StringComparison.Ordinal);
        Assert.Contains("\"achieved\":false", firstRejection, StringComparison.Ordinal);
        Assert.Contains(
            "Tiebreaker missing: Press Send to submit the message",
            firstRejection,
            StringComparison.Ordinal);
        Assert.DoesNotContain("cannot_do", firstRejection, StringComparison.Ordinal);
        var secondRejection = JsonSerializer.Serialize(harness.Live.ToolResponses[2][0].Response);
        Assert.Contains("\"ok\":false", secondRejection, StringComparison.Ordinal);
        Assert.DoesNotContain("Tiebreaker missing", secondRejection, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_TiebreakerException503_FallsBackToDecision2Rejection()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.22d, 0.85d, "Reply not shown yet.", WasEvaluated: true),
            new GoalJudgment(true, 0.93d, 0.9d, "Goal visible.", WasEvaluated: true));
        var tiebreakerCalls = 0;
        Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>> tiebreaker =
            (_, _, _, _, _) =>
            {
                tiebreakerCalls++;
                throw new CloudPlannerHttpException(503, "Tiebreaker service unavailable.");
            };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"First claim."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All sent."}""")])
            ],
            judge: judge,
            judgeTiebreaker: tiebreaker);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("send the message");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, tiebreakerCalls);
        Assert.Equal(2, judge.CallsCount);
        Assert.Contains("All sent.", harness.Hud.Results);
        Assert.DoesNotContain("First claim.", harness.Hud.Results);
        Assert.Equal(2, harness.Live.ToolResponses.Count);
        var rejection = JsonSerializer.Serialize(harness.Live.ToolResponses[1][0].Response);
        Assert.Contains(
            "Visual Judge confirmed the goal is NOT visibly achieved on screen yet.",
            rejection,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Tiebreaker missing", rejection, StringComparison.Ordinal);
        Assert.DoesNotContain("cannot_do", rejection, StringComparison.Ordinal);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("phase=live-tiebreaker", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[live] fallback=rest", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_Decision2Achieved_DoesNotCallTiebreaker()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(true, 0.93d, 0.9d, "Goal visible.", WasEvaluated: true));
        var tiebreakerCalls = 0;
        Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>> tiebreaker =
            (_, _, _, _, _) =>
            {
                tiebreakerCalls++;
                return Task.FromResult<(bool Achieved, string? MissingReason)>((true, null));
            };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All done."}""")])
            ],
            judge: judge,
            judgeTiebreaker: tiebreaker);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(0, tiebreakerCalls);
        Assert.Equal(1, judge.CallsCount);
        Assert.Contains("All done.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_SpeechTiebreakerOverridesDecision2Rejection()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.22d, 0.85d, "Reply not shown yet.", WasEvaluated: true));
        var tiebreakerCalls = 0;
        Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>> tiebreaker =
            (_, _, _, answer, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Assert.Contains("Done", answer ?? string.Empty, StringComparison.Ordinal);
                tiebreakerCalls++;
                return Task.FromResult<(bool Achieved, string? MissingReason)>((true, null));
            };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                TextTurn("Done.")
            ],
            judge: judge,
            judgeTiebreaker: tiebreaker);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("send the message and confirm aloud");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, tiebreakerCalls);
        Assert.Equal(1, judge.CallsCount);
        Assert.Contains("Done.", harness.Hud.Results);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[live] fallback=rest", StringComparison.Ordinal));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("tiebreaker=override", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_AfterAction_RegroundsAndReturnsUpdatedTagsForNewlyOpenedControl()
    {
        var grounding = new FakeGrounding(
            [
                new UIElement
                {
                    Id = "btn-play",
                    Name = "Play",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box(20, 30, 100, 30)
                }
            ]);
        var executor = new FakeCanvasExecutor(
            onExecute: _ => grounding.Elements.Add(
                new UIElement
                {
                    Id = "btn-close",
                    Name = "Close",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box(200, 30, 60, 30)
                }));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-play"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Closed it."}""")])
            ],
            groundingService: grounding,
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("play and close");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.True(grounding.Calls >= 2);
        Assert.DoesNotContain("btn-close", harness.Live.SentTexts[0], StringComparison.Ordinal);
        var responseJson = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("\"tags\":", responseJson, StringComparison.Ordinal);
        Assert.DoesNotContain("updatedTags", responseJson, StringComparison.Ordinal);
        Assert.Contains("btn-close|Close", responseJson, StringComparison.Ordinal);
        Assert.Contains("btn-play|Play", responseJson, StringComparison.Ordinal);
        Assert.True(harness.Live.SentFrames.Count >= 2);
    }

    [Fact]
    public async Task LiveGoal_JudgeUnavailableWithoutAnyAction_EscalatesInsteadOfReportingDone()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0d, 0d, "judge down", WasEvaluated: false));
        var harness = new Harness(
            [new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])],
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] escalate=doer reason=judge-unavailable", StringComparison.Ordinal));
        Assert.DoesNotContain("Done.", harness.Hud.Results);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("status=live-done", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VoicePrompt_SendsPcmChunks_CapturesInputTranscript_PlaysAudioReply_AndPassesTranscriptToJudge()
    {
        var judge = new FakeGoalJudge();
        var player = new FakeAudioPlayer();
        var harness = new Harness(
            [
                new LiveServerContentEvent(
                    null,
                    null,
                    false,
                    false,
                    false,
                    null,
                    InputTranscript: "open notepad",
                    AudioPcmBytes: new byte[] { 9, 8, 7 }),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened."}""")])
            ],
            judge: judge,
            audioPlayer: player);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Orchestrator.SubmitVoiceAudio(new byte[70000]);
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(3, harness.Live.SentAudioChunks.Count);
        Assert.Equal(70000, harness.Live.SentAudioChunks.Sum(chunk => chunk.Length));
        Assert.Equal(1, harness.Live.AudioStreamEnds);
        var judgmentCall = Assert.Single(judge.Calls);
        Assert.Equal("open notepad", judgmentCall.Goal);
        Assert.Single(player.Enqueued);
        Assert.Equal(new byte[] { 9, 8, 7 }, player.Enqueued[0]);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("voice-transcript=\"open notepad\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TypedPrompt_WithSpeakModeWhenSpokenTo_DoesNotCallAudioPlayer()
    {
        var player = new FakeAudioPlayer();
        var harness = new Harness(
            [
                new LiveServerContentEvent(
                    null,
                    null,
                    false,
                    false,
                    false,
                    null,
                    AudioPcmBytes: new byte[] { 1, 2 }),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ],
            audioPlayer: player);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(player.Enqueued);
    }

    [Fact]
    public async Task TypedPrompt_WithSpeakModeAlways_PlaysAudioPlayer()
    {
        var player = new FakeAudioPlayer();
        var harness = new Harness(
            [
                new LiveServerContentEvent(
                    null,
                    null,
                    false,
                    false,
                    false,
                    null,
                    AudioPcmBytes: new byte[] { 1, 2 }),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ],
            audioPlayer: player,
            speakReplies: SpeakRepliesMode.Always);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Single(player.Enqueued);
    }

    [Fact]
    public async Task VoicePrompt_WithSpeakModeOff_DoesNotCallAudioPlayer()
    {
        var player = new FakeAudioPlayer();
        var harness = new Harness(
            [
                new LiveServerContentEvent(
                    null,
                    null,
                    false,
                    false,
                    false,
                    null,
                    InputTranscript: "open notepad",
                    AudioPcmBytes: new byte[] { 1, 2 }),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened."}""")])
            ],
            audioPlayer: player,
            speakReplies: SpeakRepliesMode.Off);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Orchestrator.SubmitVoiceAudio(new byte[100]);
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(player.Enqueued);
    }

    [Fact]
    public async Task LiveGoal_LaunchApp_RetargetsToNewlyOpenedWindow_ForCaptureAndJudge()
    {
        var provider = new RetargetWindowProvider();
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (intent.ActionType == "launch_app")
                {
                    provider.Foreground = new IntPtr(RetargetWindowProvider.NotepadHwnd);
                }
            });
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("launch_app", """{"app":"notepad.exe"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened."}""")])
            ],
            executor: executor,
            judge: judge,
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("write a note in notepad");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.Live.SentFrames,
            frame => frame.SequenceEqual(RetargetWindowProvider.NotepadMarker));
        var judgment = Assert.Single(judge.Calls);
        Assert.True(judgment.After.SequenceEqual(RetargetWindowProvider.NotepadMarker));
    }

    [Fact]
    public async Task RestGoal_LaunchApp_RetargetsToNewlyOpenedWindow_ForNextStepAndJudge()
    {
        var provider = new RetargetWindowProvider();
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (intent.ActionType == "launch_app")
                {
                    provider.Foreground = new IntPtr(RetargetWindowProvider.NotepadHwnd);
                }
            });
        var judge = new FakeGoalJudge();
        var launch = new ActionIntent
        {
            ActionType = "launch_app",
            Target = "notepad.exe",
            Parameters = new Dictionary<string, string>()
        };
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            headIntent: launch,
            isLivePreferred: false,
            executor: executor,
            judge: judge,
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("write a note in notepad");
        await done;
        await harness.Orchestrator.StopAsync();

        var judgment = Assert.Single(judge.Calls);
        Assert.True(judgment.After.SequenceEqual(RetargetWindowProvider.NotepadMarker));
    }

    private sealed class FocusableWindowProvider : IWindowProvider, IForegroundWindowSource, IWindowFocuser
    {
        public const int MainHwndValue = 0x200;
        public const int StopwatchHwndValue = 0x300;
        public const int TerminalHwndValue = 0x400;

        public static readonly IntPtr MainHwnd = new(MainHwndValue);
        public static readonly IntPtr StopwatchHwnd = new(StopwatchHwndValue);
        public static readonly IntPtr TerminalHwnd = new(TerminalHwndValue);

        public List<CapturedWindow> Windows { get; } =
        [
            new(MainHwnd, "notepad.exe", "Notes", 0, 0, 640, 480),
            new(StopwatchHwnd, "msedge.exe", "Stopwatch - Edge", 0, 0, 640, 480),
            new(TerminalHwnd, "WindowsTerminal.exe", "Terminal", 0, 0, 640, 480)
        ];

        public IntPtr Foreground { get; set; } = MainHwnd;

        public List<IntPtr> Focused { get; } = [];
        public List<IntPtr> Captured { get; } = [];

        public IReadOnlyList<CapturedWindow> Enumerate() => Windows;

        public IntPtr GetForegroundHwnd() => Foreground;

        public bool EnsureForeground(IntPtr hwnd)
        {
            Focused.Add(hwnd);
            Foreground = hwnd;
            return true;
        }

        public static byte MarkerFor(IntPtr hwnd) => (byte)((hwnd.ToInt64() % 200) + 1);

        public CapturedFrame? CaptureTarget(Func<CapturedWindow, bool> filter)
        {
            var window = Windows.FirstOrDefault(item => filter(item) && item.Hwnd == Foreground) ??
                         Windows.FirstOrDefault(filter);
            if (window is null)
            {
                return null;
            }

            Captured.Add(window.Hwnd);
            return TestData.Frame(
                Enumerable.Repeat(MarkerFor(window.Hwnd), 16).ToArray(),
                window.ProcessName);
        }
    }

    [Fact]
    public async Task RestLaunchClock_FocusesAlreadyOpenTimeWindowInsteadOfLaunching()
    {
        var provider = new FocusableWindowProvider();
        var clockHwnd = new IntPtr(0x600);
        provider.Windows.Add(new CapturedWindow(clockHwnd, "Time.exe", "Clock", 0, 0, 640, 480));
        var executor = new FakeCanvasExecutor();
        var judge = new FakeGoalJudge();
        var launch = new ActionIntent
        {
            ActionType = "launch_app",
            Target = "clock",
            Parameters = new Dictionary<string, string>()
        };
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            headIntent: launch,
            isLivePreferred: false,
            executor: executor,
            judge: judge,
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open clock");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(clockHwnd, provider.Focused);
        Assert.Empty(executor.Intents);
        Assert.Contains(clockHwnd, provider.Captured);
    }

    [Fact]
    public async Task RestFocusWindow_WinwordSucceedsAndPinsTheFocusedWindow()
    {
        var provider = new FocusableWindowProvider();
        var wordHwnd = new IntPtr(0x610);
        provider.Windows.Add(new CapturedWindow(wordHwnd, "WINWORD.EXE", "Report - Microsoft Word", 0, 0, 640, 480));
        var executor = new FakeCanvasExecutor();
        var judge = new FakeGoalJudge();
        var focus = new ActionIntent
        {
            ActionType = "focus_window",
            Target = "winword",
            Parameters = new Dictionary<string, string>()
        };
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            headIntent: focus,
            isLivePreferred: false,
            executor: executor,
            judge: judge,
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("focus the open Word document");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(wordHwnd, provider.Focused);
        Assert.Empty(executor.Intents);
        Assert.Contains(wordHwnd, provider.Captured);
        Assert.DoesNotContain(harness.RunLog.Lines, line => line.Contains("unknown or unsafe intent 'focus_window'", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildLiveContext_DesktopStartsWithCompactFilteredOpenWindowsSummary()
    {
        var context = Orchestrator.BuildLiveContext(
            "open clock",
            new CapturedFrame(Array.Empty<byte>(), 0, 0, 0, 0, string.Empty),
            Array.Empty<UIElement>(),
            Array.Empty<TaggedElement>(),
            [
                "Time.exe: Clock",
                "WINWORD.EXE: Report - Microsoft Word",
                "WindowsTerminal.exe: Terminal",
                "SplashDown: HUD"
            ]);

        Assert.Contains("Open windows: Time.exe: Clock | WINWORD.EXE: Report - Microsoft Word", context, StringComparison.Ordinal);
        Assert.DoesNotContain("WindowsTerminal", context, StringComparison.Ordinal);
        Assert.DoesNotContain("SplashDown", context, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_ToggleLabelTransition_IsPassedToJudgeHistory()
    {
        var grounding = new FakeGrounding(
        [
            new GroundedElement
            {
                Id = "StopwatchPlayPauseButton",
                Name = "Pause",
                ControlType = "ControlType.Button",
                StateSummary = "On",
                BoundingBox = TestData.Box(20, 30, 100, 30)
            }
        ]);
        var executor = new FakeCanvasExecutor(onExecute: intent =>
        {
            if (string.Equals(intent.Target, "StopwatchPlayPauseButton", StringComparison.Ordinal))
            {
                grounding.Elements[0] = new GroundedElement
                {
                    Id = "StopwatchPlayPauseButton",
                    Name = "Start",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box(20, 30, 100, 30),
                    StateSummary = "Off"
                };
            }
        });
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"StopwatchPlayPauseButton"}""")]),
                TextTurn("The stopwatch is stopped.")
            ],
            groundingService: grounding,
            executor: executor,
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("stop the stopwatch");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            Assert.Single(judge.Calls).History,
            line => line.Contains("\"Pause\" [On] -> \"Start\" [Off]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveActionResponse_EchoesFocusedControlForClickAndType()
    {
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.3,"y":0.4}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("type_text", """{"text":"quick search"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            grounding: [new UIElement
            {
                Id = "btn-save",
                Name = "Save",
                ControlType = "ControlType.Button",
                BoundingBox = TestData.Box()
            }],
            focusedControlReader: () => ("Search", "ControlType.Edit"));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("search quickly");
        await done;
        await harness.Orchestrator.StopAsync();

        var clickResponse = harness.Live.ToolResponses
            .SelectMany(results => results)
            .Single(result => result.Name == "click_coords");
        using var clickDocument = ResponseDocument(clickResponse);
        Assert.Equal("Search [Edit]", clickDocument.RootElement.GetProperty("focusedControl").GetString());

        var elementClickResponse = harness.Live.ToolResponses
            .SelectMany(results => results)
            .Single(result => result.Name == "click_element");
        using var elementClickDocument = ResponseDocument(elementClickResponse);
        Assert.Equal("Search [Edit]", elementClickDocument.RootElement.GetProperty("focusedControl").GetString());

        var typeResponse = harness.Live.ToolResponses
            .SelectMany(results => results)
            .Single(result => result.Name == "type_text");
        using var typeDocument = ResponseDocument(typeResponse);
        Assert.Equal("Search [Edit]", typeDocument.RootElement.GetProperty("focusedControl").GetString());
    }

    [Fact]
    public async Task LiveActionResponse_OmitsFocusedControlWhenReaderReturnsNullOrEmpty()
    {
        foreach (var focusedControl in new (string Name, string ControlType)?[]
                 {
                     null,
                     (string.Empty, string.Empty)
                 })
        {
            var harness = new Harness(
                [
                    new LiveToolCallEvent([Tool("click_coords", """{"x":0.3,"y":0.4}""")]),
                    new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
                ],
                focusedControlReader: () => focusedControl);
            var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

            await harness.Orchestrator.StartAsync(CancellationToken.None);
            harness.Hud.RaisePrompt("click the control");
            await done;
            await harness.Orchestrator.StopAsync();

            var clickResponse = harness.Live.ToolResponses
                .SelectMany(results => results)
                .Single(result => result.Name == "click_coords");
            using var document = ResponseDocument(clickResponse);
            Assert.False(document.RootElement.TryGetProperty("focusedControl", out _));
        }
    }

    [Theory]
    [InlineData("Search", "ControlType.Edit", 55, true)]
    [InlineData("Search", "ControlType.Edit", 40, false)]
    [InlineData("Document", "ControlType.Edit", 55, false)]
    public async Task LiveTypeText_SearchBoxWarning_IsNonBlockingAndOnlyForLongSearchInput(
        string focusedName,
        string focusedType,
        int textLength,
        bool expectWarning)
    {
        var text = new string('x', textLength);
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.32,"y":0.4}""")]),
                new LiveToolCallEvent([Tool("type_text", JsonSerializer.Serialize(new { text }))]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            focusedControlReader: () => (focusedName, focusedType));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("type this text");
        await done;
        await harness.Orchestrator.StopAsync();

        var typeResponse = harness.Live.ToolResponses
            .SelectMany(results => results)
            .Single(result => result.Name == "type_text");
        using var document = ResponseDocument(typeResponse);
        var response = document.RootElement;
        Assert.Equal("Success", response.GetProperty("status").GetString());
        Assert.Equal(expectWarning, response.GetProperty("note").GetString()!.Contains(
            "Warning: text landed in a Search/Find box", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_TypeOnlyRequestDoesNotSubmitOrNavigateAfterVerifiedTyping()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("type_text", """{"text":"hi"}""")]),
                new LiveToolCallEvent([Tool("key_combo", """{"keys":"enter"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-send"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://example.com"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Text entered."}""")])
            ],
            executor: executor,
            judge: new FakeGoalJudge());
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("type hi in slido");
        await done;
        await harness.Orchestrator.StopAsync();

        var executed = Assert.Single(executor.Intents);
        Assert.Equal("type_text", executed.ActionType);
        Assert.Equal(3, harness.RunLog.Lines.Count(line =>
            line.Contains("type-only-", StringComparison.Ordinal) &&
            line.Contains("blocked", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task LiveGoal_LateForegroundSwitch_SyncsCaptureTargetToForegroundWindow()
    {
        var provider = new RetargetWindowProvider();
        var executor = new FakeCanvasExecutor(
            onExecute: _ => provider.Foreground = new IntPtr(RetargetWindowProvider.NotepadHwnd));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All set."}""")])
            ],
            executor: executor,
            judge: new FakeGoalJudge(),
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.Live.SentFrames,
            frame => frame.SequenceEqual(RetargetWindowProvider.NotepadMarker));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("sync-foreground", StringComparison.Ordinal) &&
                    line.Contains("to=0x200", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_SameProcessForegroundSwitch_UpdatesPinnedWindowWithoutDrift()
    {
        var provider = new RetargetWindowProvider
        {
            Foreground = new IntPtr(RetargetWindowProvider.EdgeHwnd)
        };
        provider.Windows[0] = provider.Windows[0] with { ProcessName = "WINWORD.EXE" };
        provider.Windows[1] = provider.Windows[1] with { ProcessName = "WINWORD.EXE" };
        var executor = new FakeCanvasExecutor(
            onExecute: _ => provider.Foreground = new IntPtr(RetargetWindowProvider.NotepadHwnd));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"open-document"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ],
            executor: executor,
            judge: new FakeGoalJudge(),
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open the document");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(harness.RunLog.Lines, line =>
            line.Contains("sync-foreground", StringComparison.Ordinal) &&
            line.Contains("to=0x200", StringComparison.Ordinal));
        Assert.DoesNotContain(harness.RunLog.Lines, line =>
            line.Contains("window-drift", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_MinimizedPinnedWindow_FollowsNewForegroundWindow()
    {
        var provider = new RetargetWindowProvider();
        var executor = new FakeCanvasExecutor(onExecute: _ =>
        {
            provider.Windows.RemoveAll(window => window.Hwnd == new IntPtr(RetargetWindowProvider.EdgeHwnd));
            provider.Foreground = new IntPtr(RetargetWindowProvider.NotepadHwnd);
        });
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"minimize"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ],
            executor: executor,
            judge: new FakeGoalJudge(),
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("minimize this window");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(harness.RunLog.Lines, line =>
            line.Contains("sync-foreground", StringComparison.Ordinal) &&
            line.Contains("to=0x200", StringComparison.Ordinal));
        Assert.DoesNotContain(harness.RunLog.Lines, line =>
            line.Contains("window-drift", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_ValidPinnedWindowBlocksUnexpectedCrossProcessForegroundDrift()
    {
        var provider = new RetargetWindowProvider();
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ],
            executor: executor,
            judge: new FakeGoalJudge(),
            windowProvider: provider);
        var receives = 0;
        harness.Live.BeforeReceive = () =>
        {
            if (++receives == 2)
            {
                provider.Foreground = new IntPtr(RetargetWindowProvider.NotepadHwnd);
            }
        };
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(harness.RunLog.Lines, line =>
            line.Contains("window-drift", StringComparison.Ordinal) &&
            line.Contains("pinned=0x100", StringComparison.Ordinal) &&
            line.Contains("actual=0x200", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_ContextAndToolReplies_IncludeOpenWindowsAndCompletedSteps()
    {
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All set."}""")])
            ],
            judge: new FakeGoalJudge());
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains("Open windows", harness.Live.SentTexts[0], StringComparison.Ordinal);
        Assert.Contains("notepad.exe: Notes", harness.Live.SentTexts[0], StringComparison.Ordinal);

        var reply = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("openWindows", reply, StringComparison.Ordinal);
        Assert.Contains("notepad.exe: Notes", reply, StringComparison.Ordinal);
        Assert.Contains("completedSteps", reply, StringComparison.Ordinal);
        Assert.Contains("click_element btn-save", reply, StringComparison.Ordinal);
        Assert.Contains("never repeat a worked action", reply, StringComparison.Ordinal);
        Assert.DoesNotContain("updatedTags", reply, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_FocusWindow_SwitchesTargetToModelChosenWindow_IgnoringExcludedWindows()
    {
        var provider = new FocusableWindowProvider();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("focus_window", """{"app":"Terminal"}""")]),
                new LiveToolCallEvent([Tool("focus_window", """{"app":"Stopwatch"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Focused."}""")])
            ],
            judge: new FakeGoalJudge(),
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("switch to the stopwatch");
        await done;
        await harness.Orchestrator.StopAsync();

        // The excluded terminal window is never focused.
        Assert.Equal(new[] { FocusableWindowProvider.StopwatchHwnd }, provider.Focused);

        var terminalReply = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("Window not found", terminalReply, StringComparison.Ordinal);
        Assert.Contains("openWindows", terminalReply, StringComparison.Ordinal);
        Assert.DoesNotContain("WindowsTerminal", terminalReply, StringComparison.Ordinal);

        var stopwatchReply = JsonSerializer.Serialize(harness.Live.ToolResponses[1][0].Response);
        Assert.Contains("Stopwatch - Edge", stopwatchReply, StringComparison.Ordinal);
        Assert.Contains("openWindows", stopwatchReply, StringComparison.Ordinal);
        Assert.Contains("completedSteps", stopwatchReply, StringComparison.Ordinal);

        // The capture target followed the model's choice.
        Assert.Contains(
            harness.Live.SentFrames,
            frame => frame[0] == FocusableWindowProvider.MarkerFor(FocusableWindowProvider.StopwatchHwnd));
    }

    [Fact]
    public async Task LiveGoal_LaunchApp_AlreadyOpen_FocusesExistingWindowInsteadOfSpawning()
    {
        var provider = new FocusableWindowProvider();
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("launch_app", """{"app":"notepad.exe"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Focused."}""")])
            ],
            executor: executor,
            judge: new FakeGoalJudge(),
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("write a note in notepad");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(executor.Intents);
        Assert.Contains(FocusableWindowProvider.MainHwnd, provider.Focused);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("focus-existing app=notepad.exe", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_ShellHotkeyWinX_NextActionPinsBackToOriginalTargetAfterUnexpectedDrift()
    {
        var provider = new FocusableWindowProvider();
        var shellHwnd = new IntPtr(0x500);
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (string.Equals(intent.ActionType, "key_combo", StringComparison.OrdinalIgnoreCase))
                {
                    // The Win+X shell menu took foreground away from the old target.
                    provider.Foreground = shellHwnd;
                }
            });
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("key_combo", """{"keys":"win+x"}""")]),
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.5,"y":0.5}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ],
            executor: executor,
            judge: new FakeGoalJudge(),
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open the quick link menu and click shutdown");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, executor.Intents.Count);
        Assert.Contains(FocusableWindowProvider.MainHwnd, provider.Focused);
    }

    private static LiveServerContentEvent Narration(string text)
    {
        return new LiveServerContentEvent(
            OutputTranscript: text,
            Text: null,
            HasAudioChunk: false,
            TurnComplete: true,
            Interrupted: false,
            InteractionStatus: null);
    }

    [Fact]
    public async Task LiveGoal_MidTaskNarration_DoesNotEscalateAtTwoNudges()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.2d, 0.85d, "Task still running.", WasEvaluated: true),
            new GoalJudgment(true, 0.93d, 0.9d, "Complete.", WasEvaluated: true));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                Narration("I am checking the page"),
                Narration("Looking at the results"),
                Narration("Reading the next section"),
                new LiveToolCallEvent([Tool("done", """{"summary":"All done."}""")])
            ],
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("research the topic");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, judge.CallsCount);
        Assert.Contains("All done.", harness.Hud.Results);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[live] escalate=doer reason=judge-rejected-speech", StringComparison.Ordinal));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("plain-text narration judge=skipped nudge=1", StringComparison.Ordinal) &&
                    line.Contains("text=\"I am checking the page\"", StringComparison.Ordinal));
        Assert.Contains(
            harness.Live.SentTexts,
            text => text.Contains("visual Judge checked the screen", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_EmptyTurnCompleteAfterAction_DoesNotSendNudgeOrCountAsFailure()
    {
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveServerContentEvent(
                    OutputTranscript: "",
                    Text: null,
                    HasAudioChunk: false,
                    TurnComplete: true,
                    Interrupted: false,
                    InteractionStatus: null),
                new LiveToolCallEvent([Tool("done", """{"summary":"Completed."}""")])
            ],
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, judge.CallsCount);
        Assert.Contains("Completed.", harness.Hud.Results);
        Assert.DoesNotContain(
            harness.Live.SentTexts,
            text => text.Contains("If any part of the user's goal is still unfinished", StringComparison.Ordinal) ||
                    text.Contains("Continue with the next tool action now", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("plain-text narration", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_TiebreakerMissing_SendsOneHintAndForwardsMissingToRest()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.22d, 0.85d, "Stopwatch still running.", WasEvaluated: true));
        var tiebreakerCalls = 0;
        Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>> tiebreaker =
            (_, _, _, _, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                tiebreakerCalls++;
                return Task.FromResult<(bool Achieved, string? MissingReason)>(
                    (false, "stop the stopwatch"));
            };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"First claim."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Second claim."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Third claim."}""")])
            ],
            judge: judge,
            judgeTiebreaker: tiebreaker);
        var verifyFailed = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.VerifyFailed));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("stop the stopwatch");
        await verifyFailed;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, tiebreakerCalls);
        var hint = Assert.Single(
            harness.Live.SentTexts,
            text => text.Contains("still missing", StringComparison.Ordinal));
        Assert.Equal(
            "Not finished yet — still missing: stop the stopwatch. Call the needed tool (use focus_window if another open app is needed) now.",
            hint);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] escalate=doer reason=judge-rejections", StringComparison.Ordinal));
        Assert.Contains(
            harness.Planner.Commands,
            command => command.Contains("stop the stopwatch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_SpeechTiebreakerMissing_SendsOneHintBeforeEscalation()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.2d, 0.85d, "Stopwatch still running.", WasEvaluated: true));
        var tiebreakerCalls = 0;
        Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>> tiebreaker =
            (_, _, _, _, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                tiebreakerCalls++;
                return Task.FromResult<(bool Achieved, string? MissingReason)>(
                    (false, "stop the stopwatch"));
            };
        var events = new List<LiveServerEvent?>
        {
            new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")])
        };
        for (var index = 0; index < 5; index++)
        {
            events.Add(TextTurn("Done."));
        }

        var harness = new Harness(events, judge: judge, judgeTiebreaker: tiebreaker);
        var verifyFailed = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.VerifyFailed));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("stop the stopwatch");
        await verifyFailed;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, tiebreakerCalls);
        var hint = Assert.Single(
            harness.Live.SentTexts,
            text => text.Contains("still missing", StringComparison.Ordinal));
        Assert.Contains("stop the stopwatch", hint, StringComparison.Ordinal);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] escalate=doer reason=judge-rejected-speech", StringComparison.Ordinal));
        Assert.Contains(
            harness.Planner.Commands,
            command => command.Contains("stop the stopwatch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_RepeatedMidTaskNarration_IncrementsNudgeCounter_AndTriggersJudgeOnSecond()
    {
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                Narration("I am checking the page"),
                Narration("Looking at the results"),
                Narration("Reading the next section")
            ],
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("research the topic");
        await done;
        await harness.Orchestrator.StopAsync();

        // Two narration nudges (1 then 2), then the Judge is consulted instead
        // of looping at nudge=1 until the turn limit.
        Assert.Equal(
            2,
            harness.Live.SentTexts.Count(text =>
                text.Contains("If any part of the user's goal is still unfinished", StringComparison.Ordinal)));
        Assert.Equal(1, judge.CallsCount);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("plain-text narration judge=skipped nudge=1", StringComparison.Ordinal));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("plain-text narration judge=skipped nudge=2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_NonExecutingToolBetweenNarrations_DoesNotResetNudgeCounter()
    {
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                Narration("I am checking the page"),
                new LiveToolCallEvent([Tool("not_a_real_tool", "{}")]),
                Narration("Looking at the results"),
                Narration("Reading the next section")
            ],
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("research the topic");
        await done;
        await harness.Orchestrator.StopAsync();

        // The invalid tool never executed an action, so it must not reset the
        // narration budget back to zero.
        Assert.Equal(
            2,
            harness.Live.SentTexts.Count(text =>
                text.Contains("If any part of the user's goal is still unfinished", StringComparison.Ordinal)));
        Assert.Equal(1, judge.CallsCount);
    }

    private sealed class MilestoneWindowProvider : IWindowProvider, IForegroundWindowSource
    {
        public const int EdgeHwndValue = 0x100;
        public const int WordHwndValue = 0x300;
        public const int ClockHwndValue = 0x400;

        public static readonly IntPtr EdgeHwnd = new(EdgeHwndValue);
        public static readonly IntPtr WordHwnd = new(WordHwndValue);
        public static readonly IntPtr ClockHwnd = new(ClockHwndValue);

        public List<CapturedWindow> Windows { get; } =
        [
            new(EdgeHwnd, "msedge.exe", "Search - Edge", 0, 0, 640, 480),
            new(WordHwnd, "WINWORD.EXE", "Document1 - Word", 0, 0, 640, 480),
            new(ClockHwnd, "Clock", "Clock", 0, 0, 640, 480)
        ];

        public IntPtr Foreground { get; set; } = EdgeHwnd;

        public IReadOnlyList<CapturedWindow> Enumerate() => Windows;

        public IntPtr GetForegroundHwnd() => Foreground;

        public static byte MarkerFor(IntPtr hwnd) => (byte)((hwnd.ToInt64() % 200) + 1);

        public CapturedFrame? CaptureTarget(Func<CapturedWindow, bool> filter)
        {
            var window = Windows.FirstOrDefault(item => filter(item) && item.Hwnd == Foreground) ??
                         Windows.FirstOrDefault(filter);
            if (window is null)
            {
                return null;
            }

            return TestData.Frame(
                Enumerable.Repeat(MarkerFor(window.Hwnd), 16).ToArray(),
                window.ProcessName);
        }
    }

    [Fact]
    public async Task LiveGoal_MultiAppRun_PassesEarlierWordWindowToJudgeOnClock()
    {
        var provider = new MilestoneWindowProvider();
        var executed = 0;
        var executor = new FakeCanvasExecutor(
            onExecute: _ =>
            {
                executed++;
                provider.Foreground = executed == 1
                    ? MilestoneWindowProvider.WordHwnd
                    : MilestoneWindowProvider.ClockHwnd;
            });
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished everywhere."}""")])
            ],
            executor: executor,
            judge: judge,
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("finish the task across apps");
        await done;
        await harness.Orchestrator.StopAsync();

        // Completion is judged on Clock, but the Word window the model worked
        // in earlier is still provided as evidence.
        var milestones = Assert.Single(judge.MilestoneCalls);
        Assert.Contains(milestones, frame => frame.Label == "WINWORD.EXE");
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("sync-foreground", StringComparison.Ordinal) &&
                    line.Contains("to=0x400", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_NarrationWithContinuationCue_SkipsJudge()
    {
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveServerContentEvent(
                    OutputTranscript: "I finished my search, now let me open Word",
                    Text: null,
                    HasAudioChunk: false,
                    TurnComplete: true,
                    Interrupted: false,
                    InteractionStatus: null),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("research and write");
        await done;
        await harness.Orchestrator.StopAsync();

        // Only the done tool consults the Judge; the narration turn did not.
        Assert.Equal(1, judge.CallsCount);
        Assert.Contains(
            harness.Live.SentTexts,
            text => text.Contains(
                "If any part of the user's goal is still unfinished",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_CompletionSpeech_CallsJudge()
    {
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveServerContentEvent(
                    OutputTranscript: "All done, I typed it",
                    Text: null,
                    HasAudioChunk: false,
                    TurnComplete: true,
                    Interrupted: false,
                    InteractionStatus: null)
            ],
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("type the sentence");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(1, judge.CallsCount);
        var call = Assert.Single(judge.Calls);
        Assert.Equal("All done, I typed it", call.AssistantAnswer);
        Assert.Contains("All done, I typed it", harness.Hud.Results);
        Assert.DoesNotContain(
            harness.Live.SentTexts,
            text => text.Contains("If any part of the user's goal is still unfinished", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VoicePrompt_FallbackToRest_OnTurnLimitOrSocketError_PassesTranscriptOrFallbackGoal_NeverEmpty()
    {
        var harness = new Harness(
            [
                new LiveServerContentEvent(
                    null,
                    null,
                    false,
                    false,
                    false,
                    null,
                    InputTranscript: "open notepad")
            ]);
        harness.Live.ReceiveExceptionAfterEvents = new CloudPlannerException("live transport down");
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Orchestrator.SubmitVoiceAudio(new byte[100]);
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.NotEmpty(harness.Planner.Commands);
        Assert.Equal("open notepad", harness.Planner.Commands[0]);
        Assert.All(
            harness.Planner.Commands,
            command => Assert.False(string.IsNullOrWhiteSpace(command)));
    }

    [Fact]
    public async Task VoicePrompt_FallbackToRest_WhenTranscriptEmpty_UsesNonEmptyFallbackGoal_DoesNotThrowArgumentException()
    {
        var harness = new Harness(Array.Empty<LiveServerEvent?>());
        harness.Live.ReceiveExceptionAfterEvents = new CloudPlannerException("socket down");
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Orchestrator.SubmitVoiceAudio(new byte[100]);
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.NotEmpty(harness.Planner.Commands);
        Assert.False(string.IsNullOrWhiteSpace(harness.Planner.Commands[0]));
        Assert.DoesNotContain(
            harness.RunLog.ExceptionLines,
            line => line.Contains("User command must not be empty", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestGoal_RepeatedActionRejectedByJudge_TriggersHydrogenRescueAfterTwoRepeats()
    {
        var judgeCalls = 0;
        var judge = new FakeGoalJudge((_, _, _) =>
        {
            judgeCalls++;
            return judgeCalls <= 3
                ? new GoalJudgment(false, 0.1d, 0.9d, "Not done.", WasEvaluated: true)
                : new GoalJudgment(true, 0.95d, 0.9d, "Done.", WasEvaluated: true);
        });
        var rescue = new FakeRescuePlanner();
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            isLivePreferred: false,
            judge: judge,
            rescuePlanner: rescue);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Single(rescue.Requests);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "[rescue] invoking gemini-4-hydrogen after failures=2",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestGoal_RepeatedActionAfterRescue_TerminatesWithVerifyFailed()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.1d, 0.9d, "Not done.", WasEvaluated: true));
        var rescue = new FakeRescuePlanner();
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            isLivePreferred: false,
            judge: judge,
            rescuePlanner: rescue);
        var verifyFailed = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.VerifyFailed));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await verifyFailed;
        await harness.Orchestrator.StopAsync();

        Assert.Single(rescue.Requests);
        Assert.DoesNotContain(harness.Hud.IdleStatuses, status => status == StatusNarrator.For(StatusPhase.Success));
    }

    private static LiveServerContentEvent TextTurn(string text)
    {
        return new LiveServerContentEvent(
            OutputTranscript: text,
            Text: null,
            HasAudioChunk: false,
            TurnComplete: true,
            Interrupted: false,
            InteractionStatus: null);
    }

    [Fact]
    public async Task LiveGoal_ResetsNudgeCounter_AfterToolCalls_SoLaterTextTurnsAreNudgedAgain()
    {
        var events = new List<LiveServerEvent?>
        {
            new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
            TextTurn("Done."),
            TextTurn("Done."),
            new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
            TextTurn("Done."),
            new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
        };

        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.2d, 0.85d, "Paragraph is cut off.", WasEvaluated: true),
            new GoalJudgment(false, 0.2d, 0.85d, "Paragraph is cut off.", WasEvaluated: true),
            new GoalJudgment(false, 0.2d, 0.85d, "Paragraph is cut off.", WasEvaluated: true),
            new GoalJudgment(true, 0.93d, 0.9d, "Paragraph complete.", WasEvaluated: true));
        var harness = new Harness(events, judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save twice");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(
            3,
            harness.Live.SentTexts.Count(text =>
                text.Contains("visual Judge checked the screen", StringComparison.Ordinal)));
        Assert.Equal(4, judge.CallsCount);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("escalate=doer reason=judge-rejected-speech", StringComparison.Ordinal));
        Assert.Contains("Finished.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_CannotDo_EscalatesToRestDoer_InsteadOfAborting()
    {
        var harness = new Harness(
            [new LiveToolCallEvent([Tool("cannot_do", """{"reason":"stuck"}""")])]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("do something hard");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] escalate=doer reason=cannot_do", StringComparison.Ordinal));
        Assert.Contains(harness.Hud.Results, result => result.Contains("stuck", StringComparison.Ordinal));
        Assert.Equal(1, harness.Planner.Calls);
    }

    [Fact]
    public async Task HardLookingGoal_SkipsUpfrontClassification_AndUsesNormalFailThreshold()
    {
        var judge = new FakeGoalJudge { Difficulty = TaskDifficulty.Hard };
        var executor = new FakeCanvasExecutor(
            receipts:
            [
                new ActionReceipt { Status = ActionStatus.Failed, Message = "Mechanism=Test; boom" },
                new ActionReceipt { Status = ActionStatus.Failed, Message = "Mechanism=Test; boom" },
                new ActionReceipt { Status = ActionStatus.Failed, Message = "Mechanism=Test; boom" }
            ]);
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save-1"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save-2"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save-3"}""")])
            ],
            executor: executor,
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("finish the multi-step workflow");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(judge.ClassifiedGoals);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[judge] difficulty=Hard", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[judge] difficulty=", StringComparison.Ordinal));
        Assert.DoesNotContain(
            "[Planner Strategy: complex multi-step goal",
            harness.Live.SentTexts[0],
            StringComparison.Ordinal);
        // Normal (Simple) threshold is 3 consecutive failures; two failures
        // must not escalate early, the third does.
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] escalate=doer reason=consecutive-failures", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GreetingHi_SkipsDifficultyClassification_AndHardStrategy()
    {
        var judge = new FakeGoalJudge { Difficulty = TaskDifficulty.Hard };
        var harness = new Harness(
            [new LiveToolCallEvent([Tool("done", """{"summary":"Hi!"}""")])],
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("hi");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(judge.ClassifiedGoals);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[judge] difficulty=", StringComparison.Ordinal));
        Assert.DoesNotContain(
            "[Planner Strategy: complex multi-step goal",
            harness.Live.SentTexts[0],
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task KnowledgeQuestion_SkipsDifficultyClassification()
    {
        var judge = new FakeGoalJudge { Difficulty = TaskDifficulty.Hard };
        var content = new LiveServerContentEvent(
            OutputTranscript: "A blackbody absorbs all incident radiation.",
            Text: null,
            HasAudioChunk: false,
            TurnComplete: true,
            Interrupted: false,
            InteractionStatus: null);
        var harness = new Harness([content, content], judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("what is a blackbody");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(judge.ClassifiedGoals);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[judge] difficulty=", StringComparison.Ordinal));
        Assert.DoesNotContain(
            "[Planner Strategy: complex multi-step goal",
            harness.Live.SentTexts[0],
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_FullscreenToggleResize_ConsultsJudgeBeforeAnotherToggle()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.3d, 0.8d, "Not fullscreen yet.", WasEvaluated: true),
            new GoalJudgment(true, 0.95d, 0.9d, "Fullscreen confirmed.", WasEvaluated: true));
        var frames = Enumerable.Range(0, 20)
            .Select(index => (CapturedFrame?)TestData.Frame(
                [(byte)index, 1],
                width: index == 0 ? 640 : 1280,
                height: index == 0 ? 480 : 720))
            .ToList();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("key_combo", """{"keys":"f11"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All set."}""")])
            ],
            judge: judge,
            frames: frames);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("make the video fullscreen");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, judge.CallsCount);
        Assert.Contains(
            harness.Live.SentTexts,
            text => text.Contains("do NOT rapidly alternate toggles", StringComparison.Ordinal));
        Assert.Contains("All set.", harness.Hud.Results);
    }

    [Fact]
    public async Task RestGoal_TwoFailures_EscalatesOnceToHydrogenRescue_AndExecutesThroughSafetyPolicy()
    {
        var calls = 0;
        var executor = new FakeExecutor(
            handler: (_, _) =>
            {
                calls++;
                return Task.FromResult(new ActionReceipt
                {
                    Status = calls <= 2 ? ActionStatus.Failed : ActionStatus.Success,
                    Message = calls <= 2 ? "Mechanism=Test; boom" : "Mechanism=Test; ok"
                });
            });
        var rescue = new FakeRescuePlanner(
            new PlannerResponse(
                new[]
                {
                    new ActionIntent
                    {
                        ActionType = "click_coords",
                        Target = string.Empty,
                        Parameters = new Dictionary<string, string>
                        {
                            ["x"] = "0.5",
                            ["y"] = "0.5"
                        }
                    }
                },
                false,
                null));
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            isLivePreferred: false,
            executor: executor,
            rescuePlanner: rescue);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Single(rescue.Requests);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "[rescue] invoking gemini-4-hydrogen after failures=2",
                StringComparison.Ordinal));
        Assert.Contains(
            harness.Safety.Evaluated,
            intent => intent.ActionType == "click_coords");
    }

    [Fact]
    public async Task LiveGoal_SecondPrompt_GetsFreshSession_AndPreviousSessionIsClosed()
    {
        var audio = new FakeAudioPlayer();
        var harness = new Harness(
            [new LiveToolCallEvent([Tool("done", """{"summary":"First."}""")])],
            audioPlayer: audio);
        var first = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("first goal");
        await first;

        Assert.Equal(1, harness.Factory.Created);
        Assert.Equal(1, harness.Live.ConnectCount);
        Assert.True(harness.Live.Closed);
        Assert.True(audio.Stops >= 1);

        var replacement = new FakeLiveSession();
        replacement.Enqueue(new LiveToolCallEvent([Tool("done", """{"summary":"Second."}""")]));
        harness.Factory.EnqueueNext(replacement);

        var second = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));
        harness.Hud.RaisePrompt("second goal");
        await second;

        Assert.Equal(2, harness.Factory.Created);
        Assert.Equal(1, replacement.ConnectCount);
        Assert.True(replacement.Closed);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("session=reused", StringComparison.Ordinal));

        await harness.Orchestrator.StopAsync();
    }

    [Fact]
    public async Task LiveGoal_GoAway_SetsCooldown_AndNextPromptUsesRest()
    {
        var harness = new Harness(
            [new LiveGoAwayEvent("60s")]);
        var first = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await first;

        Assert.Equal(1, harness.Factory.Created);
        Assert.True(harness.Live.Closed);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] goAway", StringComparison.Ordinal));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] fallback=rest", StringComparison.Ordinal) &&
                    line.Contains("cooldown=5m", StringComparison.Ordinal));

        var second = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));
        harness.Hud.RaisePrompt("click save again");
        await second;

        Assert.Equal(1, harness.Factory.Created);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "cooldown active; using REST planner",
                StringComparison.Ordinal));

        await harness.Orchestrator.StopAsync();
    }

    [Fact]
    public async Task ResetLiveSession_IsSafeNoOp_AndNextPromptUsesFreshSession()
    {
        var harness = new Harness(
            [new LiveToolCallEvent([Tool("done", """{"summary":"First."}""")])]);
        var first = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("first goal");
        await first;
        Assert.True(harness.Live.Closed);

        var replacement = new FakeLiveSession();
        replacement.Enqueue(new LiveToolCallEvent([Tool("done", """{"summary":"Second."}""")]));
        harness.Factory.EnqueueNext(replacement);

        // Kept for API compatibility with the bootstrapper; no warm session exists.
        harness.Orchestrator.ResetLiveSession();

        var second = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));
        harness.Hud.RaisePrompt("second goal");
        await second;

        Assert.Equal(2, harness.Factory.Created);
        Assert.Equal(1, replacement.ConnectCount);
        Assert.Contains(
            replacement.SentTexts,
            text => text.Contains("second goal", StringComparison.Ordinal));
        Assert.True(replacement.Closed);

        await harness.Orchestrator.StopAsync();
    }

    [Fact]
    public async Task LiveGoal_TransportFailure_DoesNotReconnect_AndFallsBackToRest()
    {
        var harness = new Harness(
            [new LiveToolCallEvent([Tool("done", """{"summary":"First."}""")])]);
        var first = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("first goal");
        await first;
        Assert.True(harness.Live.Closed);

        var replacement = new FakeLiveSession
        {
            ReceiveException = new CloudPlannerException("live transport down")
        };
        harness.Factory.EnqueueNext(replacement);

        var second = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));
        harness.Hud.RaisePrompt("second goal");
        await second;

        Assert.Equal(2, harness.Factory.Created);
        Assert.Equal(1, replacement.ConnectCount);
        Assert.True(replacement.Closed);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] fallback=rest", StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[live] reconnect reason=", StringComparison.Ordinal));

        await harness.Orchestrator.StopAsync();
    }

    [Fact]
    public async Task LiveGoal_Startup_OverlapsGroundingAndSessionConnect_WithoutUpfrontClassification()
    {
        var groundingStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGrounding = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var classifyStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var classifyCalls = 0;
        var judge = new FakeGoalJudge
        {
            ClassifyHandler = async (_, _, _) =>
            {
                Interlocked.Increment(ref classifyCalls);
                classifyStarted.TrySetResult(true);
                await Task.Yield();
                return TaskDifficulty.Hard;
            }
        };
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
        grounding.BeforeGroundAsync = async ct =>
        {
            groundingStarted.TrySetResult(true);
            await releaseGrounding.Task.WaitAsync(ct);
        };
        var harness = new Harness(
            [new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])],
            judge: judge,
            groundingService: grounding);
        harness.Live.ConnectStarted = connectStarted;
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        try
        {
            harness.Hud.RaisePrompt("click save");
            await groundingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await connectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseGrounding.TrySetResult(true);
        }

        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(0, Volatile.Read(ref classifyCalls));
        Assert.Empty(judge.ClassifiedGoals);
        Assert.False(classifyStarted.Task.IsCompleted);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[judge] difficulty=", StringComparison.Ordinal));
        Assert.DoesNotContain(
            "[Planner Strategy: complex multi-step goal",
            harness.Live.SentTexts[0],
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_LaunchApp_AdaptiveSettlePollsAndStopsWhenNewWindowAppears()
    {
        var provider = new RetargetWindowProvider();
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (intent.ActionType == "launch_app")
                {
                    provider.Foreground = new IntPtr(RetargetWindowProvider.NotepadHwnd);
                }
            });
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("launch_app", """{"app":"notepad.exe"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened."}""")])
            ],
            executor: executor,
            windowProvider: provider,
            minPostActionSettle: TimeSpan.FromMilliseconds(700));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open notepad");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "[settle] launch-window detected hwnd=0x200 waited=150ms action=launch_app",
                StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[settle] launch-window timeout", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_OpenUrl_ExistingBrowserFrameChange_DetectsNewTabWithoutTimeout()
    {
        var provider = new RetargetWindowProvider();
        var changedBytes = new byte[4096];
        Array.Fill(changedBytes, (byte)0x5A);
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (intent.ActionType == "open_url")
                {
                    provider.EdgeBytes = changedBytes;
                }
            });
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://example.com"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened browser tab."}""")])
            ],
            executor: executor,
            windowProvider: provider,
            minPostActionSettle: TimeSpan.FromMilliseconds(400));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open example.com");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "launch-window tab-change detected",
                StringComparison.Ordinal));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("launch-window timeout", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_KeyComboWinR_AdaptiveSettleStopsAfter100ms()
    {
        var provider = new RetargetWindowProvider();
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (intent.ActionType == "key_combo")
                {
                    provider.Foreground = new IntPtr(RetargetWindowProvider.NotepadHwnd);
                }
            });
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("key_combo", """{"keys":"win+r"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened."}""")])
            ],
            executor: executor,
            windowProvider: provider,
            minPostActionSettle: TimeSpan.FromMilliseconds(350));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open the run dialog");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "[settle] post-action wait=100ms cap=350ms action=key_combo",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestGoal_ZeroDelaySettle_SkipsPostActionPolling()
    {
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            isLivePreferred: false);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[settle] post-action wait=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestGoal_SettleElapsedAtLeast150ms_SkipsPostActionPolling()
    {
        var settle = new FakeSettleWatcher(new ScreenObservation
        {
            Status = ScreenStatus.Settled,
            ElapsedMs = 200,
            Note = "Settled."
        });
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            isLivePreferred: false,
            settleWatcher: settle,
            minPostActionSettle: TimeSpan.FromMilliseconds(400));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("[settle] post-action wait=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_DoneAfterAction_PassesAssistantAnswerToJudge()
    {
        const string answer = "The heading says: Welcome to SplashDown.";
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", $$"""{"summary":"{{answer}}"}""")])
            ],
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("read the page heading and tell me what it says");
        await done;
        await harness.Orchestrator.StopAsync();

        var call = Assert.Single(judge.Calls);
        Assert.Equal(answer, call.AssistantAnswer);
        Assert.Contains(answer, harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_ConfirmedClose_TargetGone_CompletesSuccessWithoutJudge()
    {
        var provider = new FakeWindowProvider(
            [TestData.Window()],
            [TestData.Frame([1, 2, 3]), null]);
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (intent.ActionType == "key_combo")
                {
                    provider.Windows.Clear();
                }
            });
        var settle = new FakeSettleWatcher();
        var judge = new FakeGoalJudge();
        var policy = new PolicyResult
        {
            Decision = PolicyDecision.NeedsConfirmation,
            Reason = "Requires confirmation before closing a window or tab."
        };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("key_combo", """{"keys":"alt+f4"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Should not run."}""")])
            ],
            policy: policy,
            executor: executor,
            judge: judge,
            windowProvider: provider,
            settleWatcher: settle);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("close this window");

        var description = await harness.Hud.ConfirmationShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(policy.Reason, description);
        Assert.Empty(executor.Intents);

        harness.Hud.RaiseConfirmation(true);
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Single(executor.Intents);
        Assert.Equal(0, judge.CallsCount);
        Assert.Equal(0, settle.Calls);
        Assert.Empty(harness.Verification.Calls);
        Assert.Contains("Done.", harness.Hud.Results);
        Assert.DoesNotContain("Should not run.", harness.Hud.Results);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("reason=window-closed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RestGoal_ConfirmedClose_TargetGone_CompletesSuccessWithoutJudge()
    {
        var provider = new FakeWindowProvider(
            [TestData.Window()],
            [TestData.Frame([1, 2, 3]), null]);
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (intent.ActionType == "key_combo")
                {
                    provider.Windows.Clear();
                }
            });
        var settle = new FakeSettleWatcher();
        var judge = new FakeGoalJudge();
        var policy = new PolicyResult
        {
            Decision = PolicyDecision.NeedsConfirmation,
            Reason = "Requires confirmation before closing a window or tab."
        };
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            headIntent: CloseShortcutIntent("alt+f4"),
            policy: policy,
            isLivePreferred: false,
            executor: executor,
            judge: judge,
            windowProvider: provider,
            settleWatcher: settle);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("close this window");

        var description = await harness.Hud.ConfirmationShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(policy.Reason, description);
        Assert.Empty(executor.Intents);

        harness.Hud.RaiseConfirmation(true);
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Single(executor.Intents);
        Assert.Equal(0, judge.CallsCount);
        Assert.Equal(0, settle.Calls);
        Assert.Empty(harness.Verification.Calls);
        Assert.Contains("Done.", harness.Hud.Results);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("reason=window-closed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_EmptyDesktop_OpenWord_StartsWithoutCannotSeeWindow()
    {
        var provider = new FakeWindowProvider(
            Array.Empty<CapturedWindow>(),
            Array.Empty<CapturedFrame?>());
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [new LiveToolCallEvent([Tool("done", """{"summary":"Opened Word."}""")])],
            judge: judge,
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open word");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.DoesNotContain(
            harness.Hud.IdleStatuses,
            status => status == StatusNarrator.For(StatusPhase.CannotSeeWindow));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("cannot-see-window", StringComparison.Ordinal));
        Assert.Contains(
            harness.Live.SentTexts,
            text => text.Contains("Desktop state", StringComparison.Ordinal));
        Assert.Empty(harness.Live.SentFrames);
        Assert.Contains("Opened Word.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_EmptyDesktop_KnowledgeQuestion_StartsWithoutCannotSeeWindow()
    {
        const string answer = "A blackbody absorbs all incoming radiation.";
        var provider = new FakeWindowProvider(
            Array.Empty<CapturedWindow>(),
            Array.Empty<CapturedFrame?>());
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [new LiveToolCallEvent([Tool("done", $$"""{"summary":"{{answer}}"}""")])],
            judge: judge,
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("what is a blackbody");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.DoesNotContain(
            harness.Hud.IdleStatuses,
            status => status == StatusNarrator.For(StatusPhase.CannotSeeWindow));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("cannot-see-window", StringComparison.Ordinal));
        Assert.Contains(
            harness.Live.SentTexts,
            text => text.Contains("Desktop state", StringComparison.Ordinal));
        Assert.Empty(harness.Live.SentFrames);
        Assert.Empty(judge.ClassifiedGoals);
        Assert.Empty(judge.Calls);
        Assert.Contains(answer, harness.Hud.Results);
    }

    [Fact]
    public async Task RestGoal_ClickSave_WithNoWindow_StillReportsCannotSeeWindow()
    {
        var provider = new FakeWindowProvider(
            Array.Empty<CapturedWindow>(),
            Array.Empty<CapturedFrame?>());
        var executor = new FakeExecutor();
        var harness = new Harness(
            Array.Empty<LiveServerEvent?>(),
            isLivePreferred: false,
            executor: executor,
            windowProvider: provider);
        var cannotSee = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.CannotSeeWindow));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click Save");
        await cannotSee;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(0, harness.Planner.Calls);
        Assert.Empty(executor.Executed);
        Assert.DoesNotContain("Done.", harness.Hud.Results);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("status=cannot-see-window", StringComparison.Ordinal));
    }

    [Fact]
    public void CloseWindowIntent_MatchesShortcutsLabelsAndReasons()
    {
        Assert.True(Orchestrator.IsCloseWindowIntent(CloseShortcutIntent("alt+f4"), null, null));
        Assert.True(Orchestrator.IsCloseWindowIntent(CloseShortcutIntent("ctrl+w"), null, null));
        Assert.True(Orchestrator.IsCloseWindowIntent(CloseShortcutIntent("ctrl+shift+w"), null, null));
        Assert.True(Orchestrator.IsCloseWindowIntent(CloseShortcutIntent("control+w"), null, null));
        Assert.True(
            Orchestrator.IsCloseWindowIntent(
                new ActionIntent { ActionType = "click", Target = "uia-12" },
                "Close window",
                null));
        Assert.True(
            Orchestrator.IsCloseWindowIntent(
                new ActionIntent { ActionType = "click", Target = "btn-quit" },
                "Quit",
                null));
        Assert.True(
            Orchestrator.IsCloseWindowIntent(
                new ActionIntent { ActionType = "click_coords", Target = string.Empty },
                null,
                new PolicyResult
                {
                    Decision = PolicyDecision.NeedsConfirmation,
                    Reason = "This click targets the window Close (×) button. Confirm before proceeding."
                }));
        Assert.False(
            Orchestrator.IsCloseWindowIntent(TestData.ClickIntent(), "Save", null));
    }

    [Fact]
    public void CanStartWithoutWindow_AllowsDesktopStartsAndRejectsExistingScreenClicks()
    {
        Assert.True(Orchestrator.CanStartWithoutWindow("open word"));
        Assert.True(Orchestrator.CanStartWithoutWindow("launch notepad"));
        Assert.True(Orchestrator.CanStartWithoutWindow("shut down the computer"));
        Assert.True(Orchestrator.CanStartWithoutWindow("what is a blackbody"));
        Assert.True(Orchestrator.CanStartWithoutWindow("hi"));
        Assert.False(Orchestrator.CanStartWithoutWindow("click Save"));
        Assert.False(Orchestrator.CanStartWithoutWindow("click the save button"));
        Assert.False(Orchestrator.CanStartWithoutWindow("type hello"));
        Assert.False(Orchestrator.CanStartWithoutWindow(null));
    }

    [Theory]
    [InlineData("write a report.docx")]
    [InlineData("read the report.pdf")]
    [InlineData("describe screen.png")]
    [InlineData("convert photo.png to jpg")]
    [InlineData("resize banner.jpg")]
    public void CanStartWithoutWindow_AllowsFileAgentMediaGoals(string goal)
    {
        Assert.True(Orchestrator.CanStartWithoutWindow(goal));
    }

    [Fact]
    public async Task LiveGoal_FindFiles_ReturnsInjectedLocalMatchesToModel()
    {
        var modified = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var lookup = new FakeFileLookup
        {
            Results =
            [
                new FileLookupEntry(
                    "quarterly-report.pdf",
                    @"C:\Users\Test\Documents\quarterly-report.pdf",
                    24.5,
                    modified)
            ]
        };
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                    [Tool("find_files", """{"folder":"documents","query":"quarterly report"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Found it."}""")])
            ],
            executor: executor,
            fileLookup: lookup);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("find the quarterly report");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(("documents", "quarterly report"), Assert.Single(lookup.Calls));
        Assert.Empty(executor.Intents);
        var result = Assert.Single(Assert.Single(harness.Live.ToolResponses));
        Assert.Equal("find_files", result.Name);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result.Response));
        var root = document.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("documents", root.GetProperty("folder").GetString());
        Assert.Equal("quarterly report", root.GetProperty("query").GetString());
        var item = Assert.Single(root.GetProperty("results").EnumerateArray());
        Assert.Equal("quarterly-report.pdf", item.GetProperty("name").GetString());
        Assert.Equal(
            @"C:\Users\Test\Documents\quarterly-report.pdf",
            item.GetProperty("path").GetString());
        Assert.Equal(24.5, item.GetProperty("sizeKb").GetDouble(), 3);
        Assert.Equal(modified, item.GetProperty("modifiedUtc").GetDateTime().ToUniversalTime());
    }

    [Fact]
    public async Task LiveGoal_FindFiles_RejectsDisallowedFolder_WithoutCallingLookup()
    {
        var lookup = new FakeFileLookup();
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                    [Tool("find_files", """{"folder":"secrets","query":"tax"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"No."}""")])
            ],
            fileLookup: lookup);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("search secrets");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(lookup.Calls);
        var result = Assert.Single(Assert.Single(harness.Live.ToolResponses));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result.Response));
        Assert.False(document.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains(
            "folder must be one of",
            document.RootElement.GetProperty("error").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_DoubleClickTag_PassesCountTwoToExecutor()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("double_click_tag", """{"tag":1}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened."}""")])
            ],
            grounding:
            [
                new UIElement
                {
                    Id = "item-report",
                    Name = "Report",
                    ControlType = "ControlType.ListItem",
                    BoundingBox = TestData.Box(170, 140, 80, 40)
                }
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open the report");
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal("item-report", intent.Target);
        Assert.Equal("2", intent.Parameters["count"]);
        Assert.Contains(harness.Safety.Evaluated, evaluated => evaluated.ActionType == "click_element");
    }

    [Fact]
    public async Task LiveGoal_DoubleClickCoords_PassesCountTwoToExecutor()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("double_click_coords", """{"x":0.5,"y":0.25}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open the folder");
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("click_coords", intent.ActionType);
        Assert.Equal("2", intent.Parameters["count"]);
        Assert.Equal("0.5", intent.Parameters["x"]);
        Assert.Equal("0.25", intent.Parameters["y"]);
    }

    [Theory]
    [InlineData("ControlType.Button")]
    [InlineData("ControlType.Hyperlink")]
    [InlineData("ControlType.Link")]
    public async Task LiveGoal_ClickCoords_TenPixelsOutsideControl_SnapsToControlCenter(
        string controlType)
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                    [
                        Tool(
                            "click_coords",
                            JsonSerializer.Serialize(new
                            {
                                x = 130d / 640d,
                                y = 70d / 480d
                            }))
                    ]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Clicked."}""")])
            ],
            grounding:
            [
                new UIElement
                {
                    Id = "target-control",
                    Name = "Details",
                    ControlType = controlType,
                    // Frame origin is (10, 20): screen box is local
                    // x=90..170, y=80..110 (center 130,95).
                    BoundingBox = TestData.Box(100, 100, 80, 30)
                }
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click details");
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("click_coords", intent.ActionType);
        Assert.Equal(
            130d / 640d,
            double.Parse(intent.Parameters["x"], CultureInfo.InvariantCulture),
            10);
        Assert.Equal(
            95d / 480d,
            double.Parse(intent.Parameters["y"], CultureInfo.InvariantCulture),
            10);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("click-snap", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ControlType.Document")]
    [InlineData("ControlType.Edit")]
    public async Task LiveGoal_ClickCoords_InsideDocumentOrEdit_DoesNotSnapAway(
        string controlType)
    {
        var clickX = 130d / 640d;
        var clickY = 70d / 480d;
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                    [
                        Tool(
                            "click_coords",
                            JsonSerializer.Serialize(new { x = clickX, y = clickY }))
                    ]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Clicked."}""")])
            ],
            grounding:
            [
                new UIElement
                {
                    Id = "editor",
                    Name = "Editor",
                    ControlType = controlType,
                    BoundingBox = TestData.Box(0, 0, 640, 480)
                },
                new UIElement
                {
                    Id = "nearby-button",
                    Name = "Details",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box(100, 100, 80, 30)
                }
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click in the editor");
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("click_coords", intent.ActionType);
        Assert.Equal(
            clickX,
            double.Parse(intent.Parameters["x"], CultureInfo.InvariantCulture),
            10);
        Assert.Equal(
            clickY,
            double.Parse(intent.Parameters["y"], CultureInfo.InvariantCulture),
            10);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("click-snap", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_OpenFile_ExecutesAndRetargetsToOpenedWindow()
    {
        var provider = new RetargetWindowProvider();
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "report.pdf");
        var args = JsonSerializer.Serialize(new { path });
        var executor = new FakeCanvasExecutor(
            onExecute: intent =>
            {
                if (intent.ActionType == "open_file")
                {
                    provider.Foreground = new IntPtr(RetargetWindowProvider.NotepadHwnd);
                }
            });
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([new LiveToolCall("call-open", "open_file", Args(args))]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened."}""")])
            ],
            executor: executor,
            judge: judge,
            windowProvider: provider);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open my report");
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("open_file", intent.ActionType);
        Assert.Equal(path, intent.Target);
        Assert.Equal(path, intent.Parameters["path"]);
        Assert.Contains(harness.Safety.Evaluated, evaluated => evaluated.ActionType == "open_file");
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("retarget action=open_file", StringComparison.Ordinal));
        Assert.Contains(
            harness.Live.SentFrames,
            frame => frame.SequenceEqual(RetargetWindowProvider.NotepadMarker));
        var judgment = Assert.Single(judge.Calls);
        Assert.True(judgment.After.SequenceEqual(RetargetWindowProvider.NotepadMarker));
    }

    [Fact]
    public async Task LiveGoal_TurnStallWatchdog_Default25s_FallsBackToRest()
    {
        var harness = new Harness(
            [
                new LiveServerContentEvent("Hel", null, true, false, false, null),
                new LiveServerContentEvent("lo", null, true, false, false, null)
            ]);
        var receiveCount = 0;
        harness.Live.BeforeReceive = () =>
        {
            receiveCount++;
            if (receiveCount == 2)
            {
                harness.Now = harness.Now.AddSeconds(25);
            }
        };
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "[live] turn stall watchdog elapsed=25s timeout=25s",
                StringComparison.Ordinal));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "fallback=rest reason=turn stall watchdog",
                StringComparison.Ordinal));
        Assert.True(harness.Live.Closed);
        Assert.Equal(1, harness.Planner.Calls);
    }

    [Fact]
    public async Task LiveGoal_CustomTurnStallTimeout_ProgressResetsWatchdogThenFallsBack()
    {
        var harness = new Harness(
            [
                new LiveServerContentEvent("Hel", null, true, false, false, null),
                new LiveServerContentEvent(
                    OutputTranscript: "Hello.",
                    Text: null,
                    HasAudioChunk: false,
                    TurnComplete: true,
                    Interrupted: false,
                    InteractionStatus: null),
                new LiveServerContentEvent("lo", null, true, false, false, null),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveServerContentEvent("lo", null, true, false, false, null),
                new LiveServerContentEvent(null, null, true, false, false, null)
            ],
            turnStallTimeout: TimeSpan.FromSeconds(10));
        var receiveCount = 0;
        harness.Live.BeforeReceive = () =>
        {
            receiveCount++;
            harness.Now = harness.Now.AddSeconds(receiveCount == 6 ? 3 : 8);
        };
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "[live] turn stall watchdog elapsed=11s timeout=10s",
                StringComparison.Ordinal));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "fallback=rest reason=turn stall watchdog",
                StringComparison.Ordinal));
        Assert.Equal(1, harness.Planner.Calls);
    }

    private sealed class FakeUiElementFinder : IUiElementFinder
    {
        public List<string> Queries { get; } = [];
        public IReadOnlyList<UiElementMatch> Results { get; init; } = Array.Empty<UiElementMatch>();

        public IReadOnlyList<UiElementMatch> FindElements(
            IntPtr targetHwnd,
            string query,
            IReadOnlyList<UIElement>? fallbackOcrOrExisting,
            CapturedFrame frame,
            int maxResults = 12)
        {
            Queries.Add(query);
            return Results;
        }
    }

    [Fact]
    public async Task LiveGoal_FindUiTool_ReturnsMatchingControlsWithNormalizedCoords_AndInjectsIntoGrounding()
    {
        var foundElement = new GroundedElement
        {
            Id = "btn-deep-download",
            Name = "Download Report",
            HelpText = "Save PDF",
            ControlType = "ControlType.Button",
            BoundingBox = TestData.Box(200, 300, 100, 40),
            Confidence = 1d,
            Source = "uia"
        };
        var finder = new FakeUiElementFinder
        {
            Results =
            [
                new UiElementMatch(
                    foundElement,
                    foundElement.Id,
                    foundElement.Name,
                    foundElement.HelpText,
                    foundElement.ControlType,
                    "Enabled",
                    0.5,
                    0.75)
            ]
        };
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("find_ui", """{"query":"Download"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-deep-download"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Downloaded."}""")])
            ],
            executor: executor,
            uiElementFinder: finder);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("download the report");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(new[] { "Download" }, finder.Queries);
        var result = Assert.Single(harness.Live.ToolResponses[0]);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result.Response));
        Assert.True(document.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(document.RootElement.GetProperty("found").GetBoolean());
        var match = Assert.Single(document.RootElement.GetProperty("matches").EnumerateArray().ToArray());
        Assert.Equal("btn-deep-download", match.GetProperty("id").GetString());
        Assert.Equal("Download Report", match.GetProperty("name").GetString());
        Assert.Equal("Save PDF", match.GetProperty("helpText").GetString());
        Assert.Equal("Enabled", match.GetProperty("state").GetString());
        Assert.Equal("uia", match.GetProperty("source").GetString());
        Assert.Equal("main", match.GetProperty("region").GetString());
        Assert.Contains("Download", match.GetProperty("matchedQueries").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(0.5, match.GetProperty("x").GetDouble());
        Assert.Equal(0.75, match.GetProperty("y").GetDouble());
        Assert.Equal(0, match.GetProperty("width").GetDouble());
        Assert.Equal(0, match.GetProperty("height").GetDouble());
        // Verify injected element was clickable by id
        var clicked = Assert.Single(executor.Intents);
        Assert.Equal("btn-deep-download", clicked.Target);
    }

    [Fact]
    public async Task LiveGoal_BrowserCapture_DisablesUiaForActions()
    {
        var executor = new FakeCanvasExecutor();
        var browserFrame = TestData.Frame([1, 2], processName: "msedge.exe");
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Clicked."}""")])
            ],
            executor: executor,
            window: TestData.Window(processName: "msedge.exe"),
            frames: Enumerable.Repeat<CapturedFrame?>(browserFrame, 20).ToList());
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Single(executor.Intents);
        Assert.False(Assert.Single(executor.AllowUiaValues));
    }

    [Fact]
    public async Task LiveGoal_NativeCapture_KeepsUiaEnabledForActions()
    {
        var executor = new FakeCanvasExecutor();
        var nativeFrame = TestData.Frame([1, 2], processName: "notepad.exe");
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Clicked."}""")])
            ],
            executor: executor,
            frames: Enumerable.Repeat<CapturedFrame?>(nativeFrame, 20).ToList());
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Single(executor.Intents);
        Assert.True(Assert.Single(executor.AllowUiaValues));
    }

    [Fact]
    public async Task LiveGoal_ViewPrefixedTarget_DisablesUiaForActions()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"view_123"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Clicked."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click the view button");
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("view_123", intent.Target);
        Assert.False(Assert.Single(executor.AllowUiaValues));
    }

    [Fact]
    public async Task LiveGoal_SearchThrottle_BlocksThirdSearchInEightSeconds()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.bing.com/search?q=one"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.bing.com/search?q=two"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.bing.com/search?q=three"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Searched."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("search for greenwashing");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, executor.Intents.Count);
        Assert.Equal(3, harness.Live.ToolResponses.Count);
        var blockedJson = JsonSerializer.Serialize(harness.Live.ToolResponses[2][0].Response);
        Assert.Contains("\"throttled\":true", blockedJson, StringComparison.Ordinal);
        Assert.Contains("\"ok\":false", blockedJson, StringComparison.Ordinal);
        Assert.Contains(
            "Search URL limit reached (max 2 searches in 8s).",
            blockedJson,
            StringComparison.Ordinal);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "[guard] search-throttle blocked count=2 window=8s url=\"https://www.bing.com/search?q=three\"",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_SearchThrottle_AllowsAgainAfterEightSeconds()
    {
        Harness? harness = null;
        var executions = 0;
        var executor = new FakeCanvasExecutor(
            onExecute: _ =>
            {
                executions++;
                if (executions == 2)
                {
                    harness!.Now = harness.Now.AddSeconds(8);
                }
            });
        harness = new Harness(
            [
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.bing.com/search?q=one"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.bing.com/search?q=two"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.bing.com/search?q=three"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Searched."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("search for greenwashing");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(3, executor.Intents.Count);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("search-throttle blocked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_SearchQueryDedup_NormalizesCaseAndEncoding()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.google.com/search?q=blue+whale"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://google.com/search?q=BLUE%20WHALE"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Searched."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("search for blue whale");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Single(executor.Intents);
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("search-duplicate blocked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_SearchQueryCap_AllowsThreeDistinctQueriesPerGoal()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.bing.com/search?q=alpha"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.bing.com/search?q=bravo"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.bing.com/search?q=charlie"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.bing.com/search?q=delta"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Searched."}""")])
            ],
            executor: executor);
        var received = 0;
        harness.Live.BeforeReceive = () =>
        {
            received++;
            if (received > 1)
            {
                harness.Now = harness.Now.AddSeconds(9);
            }
        };
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("search alpha, then bravo, then charlie, then delta");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(3, executor.Intents.Count);
        Assert.Contains(harness.RunLog.Lines, line => line.Contains("search-goal-cap blocked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_NonSearchUrls_DifferentHostsAreNotSearchThrottled()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://example.com/one"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://example.org/two"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://example.net/three"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open those pages");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(3, executor.Intents.Count);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("search-throttle blocked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_SameHostThrottle_AllowsFirstOpen_BlocksSecondWithin60s_AllowsAfter60s()
    {
        var start = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var executedUrls = new List<string>();
        var executor = new FakeCanvasExecutor(
            onExecute: intent => executedUrls.Add(intent.Target));
        Harness? harness = null;
        var receiveCount = 0;
        harness = new Harness(
            [
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.mail.google.com/mail/u/0/#inbox"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://mail.google.com/mail/u/0/#inbox?compose=new"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://mail.google.com/mail/u/0/#sent"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened Gmail."}""")])
            ],
            executor: executor);
        harness.Live.BeforeReceive = () =>
        {
            receiveCount++;
            if (receiveCount == 2)
            {
                harness.Now = start.AddSeconds(59);
            }
            else if (receiveCount == 3)
            {
                harness.Now = start.AddSeconds(61);
            }
        };
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open gmail");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(
            [
                "https://www.mail.google.com/mail/u/0/#inbox",
                "https://mail.google.com/mail/u/0/#sent"
            ],
            executedUrls);
        Assert.Equal(3, harness.Live.ToolResponses.Count);
        var blockedJson = JsonSerializer.Serialize(harness.Live.ToolResponses[1][0].Response);
        using var blockedDocument = JsonDocument.Parse(blockedJson);
        Assert.False(blockedDocument.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(blockedDocument.RootElement.GetProperty("throttled").GetBoolean());
        var blockedError = blockedDocument.RootElement.GetProperty("error").GetString()!;
        Assert.Contains(
            "'mail.google.com' was already opened moments ago.",
            blockedError,
            StringComparison.Ordinal);
        Assert.Contains("call wait(2)", blockedError, StringComparison.Ordinal);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "[guard] same-host-throttle blocked host=mail.google.com window=60s url=\"https://mail.google.com/mail/u/0/#inbox?compose=new\"",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_SameHostThrottle_AllowsDifferentHostImmediately()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://mail.google.com/mail/u/0/#inbox"}""")]),
                new LiveToolCallEvent([Tool("open_url", """{"url":"https://www.nasa.gov/missions"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Opened both."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("open gmail and nasa");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, executor.Intents.Count);
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("same-host-throttle blocked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_WaitTool_RecapturesAndReturnsUpdatedFrame()
    {
        var delayCalls = new List<TimeSpan>();
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("wait", """{"seconds":2}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Loaded."}""")])
            ],
            executor: executor,
            delayAsync: (delay, _) =>
            {
                delayCalls.Add(delay);
                return Task.CompletedTask;
            });
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("wait for the page to load");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(delayCalls));
        Assert.Empty(executor.Intents);
        Assert.Single(harness.Live.ToolResponses);
        var responseJson = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        Assert.Contains("\"ok\":true", responseJson, StringComparison.Ordinal);
        Assert.Contains("\"waitedSeconds\":2", responseJson, StringComparison.Ordinal);
        Assert.Contains("\"tags\":", responseJson, StringComparison.Ordinal);
        Assert.Contains("\"openWindows\":", responseJson, StringComparison.Ordinal);
        Assert.Contains("\"completedSteps\":", responseJson, StringComparison.Ordinal);
        Assert.True(harness.Grounding.Calls >= 2);
        Assert.True(harness.Live.SentFrames.Count >= 2);
    }

    [Theory]
    [InlineData("https://www.mail.google.com/inbox", "mail.google.com")]
    [InlineData("https://MAIL.GOOGLE.COM/inbox", "mail.google.com")]
    [InlineData("https://example.com/a", "example.com")]
    [InlineData("http://www.example.org/b", "example.org")]
    [InlineData("not a url", null)]
    [InlineData("ftp://example.com/file", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizeSiteHost_LowercasesAndStripsLeadingWww(string? url, string? expected)
    {
        Assert.Equal(expected, Orchestrator.NormalizeSiteHost(url));
    }

    [Theory]
    [InlineData("https://www.google.com/search?q=test", true)]
    [InlineData("https://google.co.uk/search?q=test", true)]
    [InlineData("https://www.bing.com/search?q=test", true)]
    [InlineData("https://duckduckgo.com/?q=test", true)]
    [InlineData("https://html.duckduckgo.com/html/?q=test", true)]
    [InlineData("https://search.yahoo.com/search?p=test", true)]
    [InlineData("https://search.brave.com/search?q=test", true)]
    [InlineData("https://www.google.com/maps", false)]
    [InlineData("https://www.bing.com/", false)]
    [InlineData("https://duckduckgo.com/", false)]
    [InlineData("https://example.com/search?q=test", false)]
    [InlineData("https://www.bing.com.evil.example/search?q=test", false)]
    [InlineData("not a url", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsSearchEngineUrl_MatchesOnlySearchResultPages(string? url, bool expected)
    {
        Assert.Equal(expected, Orchestrator.IsSearchEngineUrl(url));
    }

    [Theory]
    [InlineData("Message DeepSeek", "book a flight", true)]
    [InlineData("Chat with ChatGPT", "summarize this document", true)]
    [InlineData("Ask Claude", "write an email", true)]
    [InlineData("Chat with duck.ai", "find a recipe", true)]
    [InlineData("Message DeepSeek", "message DeepSeek saying hello", false)]
    [InlineData("Chat with ChatGPT", "ask ChatGPT to summarize", false)]
    [InlineData("Ask Claude", "use Claude for this", false)]
    [InlineData("Chat with duck.ai", "ask duck.ai a question", false)]
    [InlineData("Chat with duck.ai", "use AI chat for this", false)]
    [InlineData("Message the AI", "book a flight", true)]
    [InlineData("Message DeepSeek", "ask the ai for a summary", false)]
    [InlineData("Message DeepSeek", "ask ai what 2+2 is", false)]
    [InlineData("Message DeepSeek", "send ai this message", false)]
    [InlineData("Message DeepSeek", "send to ai: hello", false)]
    [InlineData("Message DeepSeek", "send the ai a note", false)]
    [InlineData("Message DeepSeek", "why is the ans for this question b", true)]
    [InlineData("Save", "book a flight", false)]
    [InlineData("Message Box", "book a flight", false)]
    [InlineData(null, "book a flight", false)]
    public void IsUnrequestedAiChatTarget_RequiresAnUnrequestedAiChatTarget(
        string? target,
        string? goal,
        bool expected)
    {
        Assert.Equal(expected, Orchestrator.IsUnrequestedAiChatTarget(goal, target));
    }

    [Fact]
    public async Task LiveGoal_UnrequestedAiChatTarget_RequiresConfirmation()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"ai-input"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Clicked."}""")])
            ],
            executor: executor,
            grounding:
            [
                new UIElement
                {
                    Id = "ai-input",
                    Name = "Message DeepSeek",
                    ControlType = "ControlType.Edit",
                    BoundingBox = TestData.Box(10, 20, 200, 30)
                }
            ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("book a flight");
        var description = await harness.Hud.ConfirmationShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(
            "This targets an AI chat box you didn't ask to use. Confirm before proceeding.",
            description);
        Assert.Empty(executor.Intents);

        harness.Hud.RaiseConfirmation(true);
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("ai-input", intent.Target);
    }

    [Fact]
    public async Task LiveGoal_RequestedAiChatTarget_DoesNotRequireConfirmation()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"ai-input"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Clicked."}""")])
            ],
            executor: executor,
            grounding:
            [
                new UIElement
                {
                    Id = "ai-input",
                    Name = "Message DeepSeek",
                    ControlType = "ControlType.Edit",
                    BoundingBox = TestData.Box(10, 20, 200, 30)
                }
            ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("message DeepSeek saying hello");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(harness.Hud.Confirmations);
        var intent = Assert.Single(executor.Intents);
        Assert.Equal("ai-input", intent.Target);
    }

    [Fact]
    public async Task LiveGoal_AskTheAi_DoesNotRequireConfirmation()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"ai-input"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Clicked."}""")])
            ],
            executor: executor,
            grounding:
            [
                new UIElement
                {
                    Id = "ai-input",
                    Name = "Message DeepSeek",
                    ControlType = "ControlType.Edit",
                    BoundingBox = TestData.Box(10, 20, 200, 30)
                }
            ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("ask the ai what 2+2 is");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(harness.Hud.Confirmations);
        var intent = Assert.Single(executor.Intents);
        Assert.Equal("ai-input", intent.Target);
    }

    [Fact]
    public async Task LiveGoal_SaveNote_ReturnsWorkingNotesAndNeverFeedsJudge()
    {
        var judge = new FakeGoalJudge();
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("save_note", """{"note":"first note"}""")]),
                new LiveToolCallEvent([Tool("save_note", """{"note":"first note"}""")]),
                new LiveToolCallEvent([Tool("save_note", """{"note":"second note"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Final answer."}""")])
            ],
            executor: executor,
            judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("remember two notes");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(executor.Intents);
        Assert.Equal(3, harness.Live.ToolResponses.Count);
        Assert.Equal(new[] { "first note" }, NotesOf(harness.Live.ToolResponses[0][0]));
        Assert.Equal(new[] { "first note" }, NotesOf(harness.Live.ToolResponses[1][0]));
        Assert.Equal(new[] { "first note", "second note" }, NotesOf(harness.Live.ToolResponses[2][0]));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] note saved count=1", StringComparison.Ordinal));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] note saved count=2", StringComparison.Ordinal));
        Assert.Equal(
            2,
            harness.RunLog.Lines.Count(line =>
                line.Contains("[live] note saved count=", StringComparison.Ordinal)));

        var call = Assert.Single(judge.Calls);
        Assert.Equal("Final answer.", call.AssistantAnswer);
        Assert.DoesNotContain("first note", call.AssistantAnswer ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(
            call.History,
            entry => entry.Contains("first note", StringComparison.Ordinal) ||
                     entry.Contains("second note", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_SaveNote_TruncatesTo500CharsAndCapsAt8PerGoal()
    {
        var longNote = new string('x', 650);
        var events = new List<LiveServerEvent?>
        {
            new LiveToolCallEvent([Tool("save_note", JsonSerializer.Serialize(new { note = longNote }))])
        };
        for (var index = 2; index <= 8; index++)
        {
            events.Add(new LiveToolCallEvent([Tool("save_note", $$"""{"note":"note-{{index}}"}""")]));
        }

        events.Add(new LiveToolCallEvent([Tool("save_note", """{"note":"note-9"}""")]));
        events.Add(new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")]));

        var judge = new FakeGoalJudge();
        var harness = new Harness(events, judge: judge);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("remember many notes");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(9, harness.Live.ToolResponses.Count);
        var notes = NotesOf(harness.Live.ToolResponses[0][0]);
        var first = Assert.Single(notes);
        Assert.Equal(500, first.Length);
        Assert.Equal(new string('x', 500), first);
        Assert.Equal(8, NotesOf(harness.Live.ToolResponses[7][0]).Count);
        var afterLimit = NotesOf(harness.Live.ToolResponses[8][0]);
        Assert.Equal(8, afterLimit.Count);
        Assert.DoesNotContain("note-9", afterLimit);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[live] note limit reached count=8", StringComparison.Ordinal));
        Assert.Single(judge.Calls);
    }

    [Fact]
    public async Task LiveGoal_SaveNote_IsClearedForNextGoal()
    {
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("save_note", """{"note":"goal one note"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"First done."}""")])
            ],
            judge: judge);
        var secondSession = new FakeLiveSession();
        secondSession.Enqueue(
            new LiveToolCallEvent([Tool("save_note", """{"note":"goal two note"}""")]),
            new LiveToolCallEvent([Tool("done", """{"summary":"Second done."}""")]));
        harness.Factory.EnqueueNext(secondSession);

        var first = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));
        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("first goal");
        await first;

        var second = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));
        harness.Hud.RaisePrompt("second goal");
        await second;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, harness.Factory.Created);
        Assert.Single(harness.Live.ToolResponses);
        Assert.Equal(new[] { "goal one note" }, NotesOf(harness.Live.ToolResponses[0][0]));
        Assert.Single(secondSession.ToolResponses);
        Assert.Equal(new[] { "goal two note" }, NotesOf(secondSession.ToolResponses[0][0]));
        Assert.Equal(2, judge.Calls.Count);
    }

    [Fact]
    public async Task LiveGoal_BrowserTabItemClick_WithLargeScreenChange_SnapshotsPreviousTab()
    {
        var provider = new RetargetWindowProvider();
        var originalEdge = provider.EdgeBytes.ToArray();
        var changedBytes = new byte[2048];
        Array.Fill(changedBytes, (byte)0x5A);
        var executor = new FakeCanvasExecutor(
            onExecute: _ => provider.EdgeBytes = changedBytes);
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"tab-2"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Switched tabs."}""")])
            ],
            executor: executor,
            judge: judge,
            windowProvider: provider,
            grounding:
            [
                new UIElement
                {
                    Id = "tab-2",
                    Name = "Example tab",
                    ControlType = "ControlType.TabItem",
                    BoundingBox = TestData.Box(10, 0, 120, 28)
                }
            ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("switch to the second tab");
        await done;
        await harness.Orchestrator.StopAsync();

        var milestone = Assert.Single(judge.MilestoneCalls);
        var frame = Assert.Single(milestone);
        Assert.Equal("msedge.exe (previous tab)", frame.Label);
        Assert.Equal(originalEdge, frame.PngBytes);
    }

    [Fact]
    public async Task LiveGoal_BrowserTopBarCoordClick_WithLargeScreenChange_SnapshotsPreviousTab()
    {
        var provider = new RetargetWindowProvider();
        var originalEdge = provider.EdgeBytes.ToArray();
        var changedBytes = new byte[2048];
        Array.Fill(changedBytes, (byte)0x33);
        var executor = new FakeCanvasExecutor(
            onExecute: _ => provider.EdgeBytes = changedBytes);
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.5,"y":0.05}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Switched tabs."}""")])
            ],
            executor: executor,
            judge: judge,
            windowProvider: provider,
            grounding: Array.Empty<UIElement>());
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("switch browser tabs");
        await done;
        await harness.Orchestrator.StopAsync();

        var milestone = Assert.Single(judge.MilestoneCalls);
        var frame = Assert.Single(milestone);
        Assert.Equal("msedge.exe (previous tab)", frame.Label);
        Assert.Equal(originalEdge, frame.PngBytes);
    }

    [Fact]
    public async Task LiveGoal_BrowserMidPageClick_WithLargeScreenChange_DoesNotSnapshotTab()
    {
        var provider = new RetargetWindowProvider();
        var changedBytes = new byte[2048];
        Array.Fill(changedBytes, (byte)0x33);
        var executor = new FakeCanvasExecutor(
            onExecute: _ => provider.EdgeBytes = changedBytes);
        var judge = new FakeGoalJudge();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.5,"y":0.5}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Clicked page."}""")])
            ],
            executor: executor,
            judge: judge,
            windowProvider: provider,
            grounding: Array.Empty<UIElement>());
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click in the page");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(Assert.Single(judge.MilestoneCalls));
    }

    [Fact]
    public async Task LiveGoal_ClickElement_SelectedTabItem_SkipsExecutionAndReturnsAlreadySelected()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"tab-active"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Tab already active."}""")])
            ],
            executor: executor,
            grounding:
            [
                new GroundedElement
                {
                    Id = "tab-active",
                    Name = "Active tab",
                    ControlType = "ControlType.TabItem",
                    BoundingBox = TestData.Box(20, 0, 120, 28),
                    Confidence = 1d,
                    Source = "uia",
                    StateSummary = "Selected"
                }
            ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("use the active tab");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(executor.Intents);
        var result = Assert.Single(harness.Live.ToolResponses);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result[0].Response));
        Assert.True(document.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(document.RootElement.GetProperty("alreadySelected").GetBoolean());
        Assert.Contains(
            "already active",
            document.RootElement.GetProperty("note").GetString(),
            StringComparison.Ordinal);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[guard] tab-already-selected target=tab-active", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_ClickTag_SelectedTabItem_SkipsExecutionAndReturnsAlreadySelected()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_tag", """{"tag":1}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Tab already active."}""")])
            ],
            executor: executor,
            grounding:
            [
                new GroundedElement
                {
                    Id = "tab-active",
                    Name = "Active tab",
                    ControlType = "ControlType.TabItem",
                    BoundingBox = TestData.Box(20, 0, 120, 28),
                    Confidence = 1d,
                    Source = "uia",
                    StateSummary = "Selected"
                }
            ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("use the active tab");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Empty(executor.Intents);
        var result = Assert.Single(harness.Live.ToolResponses);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(result[0].Response));
        Assert.True(document.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(document.RootElement.GetProperty("alreadySelected").GetBoolean());
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[guard] tab-already-selected target=tab-active", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_RepeatedClickElement_ThirdIdenticalClickBlocked()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, executor.Intents.Count);
        Assert.All(executor.Intents, intent => Assert.Equal("btn-save", intent.Target));
        Assert.Equal(3, harness.Live.ToolResponses.Count);
        var blocked = JsonSerializer.Serialize(harness.Live.ToolResponses[2][0].Response);
        Assert.Contains("\"ok\":false", blocked, StringComparison.Ordinal);
        Assert.Contains("\"repeated\":true", blocked, StringComparison.Ordinal);
        Assert.Contains(
            "already clicked that exact control twice",
            blocked,
            StringComparison.Ordinal);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[guard] repeat-click blocked count=3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_RepeatedClickCoordsWithin15Pixels_ThirdIdenticalClickBlocked()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.5,"y":0.5}""")]),
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.515625,"y":0.5}""")]),
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.53125,"y":0.5}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            executor: executor,
            grounding: Array.Empty<UIElement>());
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click that spot");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, executor.Intents.Count);
        Assert.All(executor.Intents, intent => Assert.Equal("click_coords", intent.ActionType));
        Assert.Equal(3, harness.Live.ToolResponses.Count);
        var blocked = JsonSerializer.Serialize(harness.Live.ToolResponses[2][0].Response);
        Assert.Contains("\"repeated\":true", blocked, StringComparison.Ordinal);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[guard] repeat-click blocked count=3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_RepeatedElementAndCoordinateClicksShareResolvedPixelGuard()
    {
        var executor = new FakeCanvasExecutor();
        var target = new GroundedElement
        {
            Id = "uia-212",
            Name = "Continue",
            ControlType = "ControlType.Button",
            BoundingBox = TestData.Box(244, 408, 80, 30),
            Source = "uia"
        };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"uia-212"}""")]),
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.4265625,"y":0.8395833333}""")]),
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.428125,"y":0.8375}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            executor: executor,
            grounding: [target]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click continue");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, executor.Intents.Count);
        var blocked = JsonSerializer.Serialize(harness.Live.ToolResponses[2][0].Response);
        Assert.Contains("\"repeated\":true", blocked, StringComparison.Ordinal);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[guard] repeat-click blocked count=3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_PingPongAlternatingClicks_FourthBlocked()
    {
        var executor = new FakeCanvasExecutor();
        var targetA = new GroundedElement
        {
            Id = "btn-a",
            Name = "Button A",
            ControlType = "ControlType.Button",
            BoundingBox = TestData.Box(100, 100, 80, 30),
            Source = "uia"
        };
        var targetB = new GroundedElement
        {
            Id = "btn-b",
            Name = "Button B",
            ControlType = "ControlType.Button",
            BoundingBox = TestData.Box(200, 100, 80, 30),
            Source = "uia"
        };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-a"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-b"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-a"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-b"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            executor: executor,
            grounding: [targetA, targetB]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("toggle between buttons");
        await done;
        await harness.Orchestrator.StopAsync();

        // First 3 alternating clicks executed; 4th blocked by ping-pong guard.
        Assert.Equal(3, executor.Intents.Count);
        Assert.Equal(4, harness.Live.ToolResponses.Count);
        var blocked = JsonSerializer.Serialize(harness.Live.ToolResponses[3][0].Response);
        Assert.Contains("\"ok\":false", blocked, StringComparison.Ordinal);
        Assert.Contains("\"repeated\":true", blocked, StringComparison.Ordinal);
        Assert.Contains(
            "alternating between the same two actions without progress",
            blocked,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_ThreeNoVisibleChangeActions_InjectsUnblockNote()
    {
        var executor = new FakeCanvasExecutor();
        var targetA = new GroundedElement
        {
            Id = "btn-a",
            Name = "Button A",
            ControlType = "ControlType.Button",
            BoundingBox = TestData.Box(100, 100, 80, 30),
            Source = "uia"
        };
        var targetB = new GroundedElement
        {
            Id = "btn-b",
            Name = "Button B",
            ControlType = "ControlType.Button",
            BoundingBox = TestData.Box(200, 100, 80, 30),
            Source = "uia"
        };
        var targetC = new GroundedElement
        {
            Id = "btn-c",
            Name = "Button C",
            ControlType = "ControlType.Button",
            BoundingBox = TestData.Box(300, 100, 80, 30),
            Source = "uia"
        };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-a"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-b"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-c"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            executor: executor,
            grounding: [targetA, targetB, targetC],
            verification: new VerificationResult(
                false,
                "No visible change (0.00% <= floor 0.05%) and no UIA post-condition matched."));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click three different buttons");
        await done;
        await harness.Orchestrator.StopAsync();

        // All 3 actions attempted; 3rd response carries the no-visible-change note.
        Assert.Equal(3, executor.Intents.Count);
        Assert.Equal(3, harness.Live.ToolResponses.Count);
        var third = JsonSerializer.Serialize(harness.Live.ToolResponses[2][0].Response);
        Assert.Contains(
            "Three actions in a row produced no visible screen change",
            third,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_PureTypeDoesNotPressEnterButClicksStillRefreshGrounding()
    {
        static async Task<int> RunAsync(string tool, string args)
        {
            var harness = new Harness(
                [
                    new LiveToolCallEvent([Tool(tool, args)]),
                    new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
                ],
                executor: new FakeCanvasExecutor());
            var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));
            await harness.Orchestrator.StartAsync(CancellationToken.None);
            harness.Hud.RaisePrompt("type into the field");
            await done;
            await harness.Orchestrator.StopAsync();
            return harness.Grounding.Calls;
        }

        Assert.Equal(1, await RunAsync("type", """{"text":"hello"}"""));
        Assert.Equal(1, await RunAsync("type", """{"text":"hello","press_enter":true}"""));
        Assert.Equal(2, await RunAsync("click_coords", """{"x":0.5,"y":0.5}"""));
    }

    [Fact]
    public async Task LiveGoal_TimingLogsArePerStepRatherThanCumulative()
    {
        var grounding = new FakeGrounding();
        grounding.BeforeGroundAsync = _ => Task.Delay(120);
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.3,"y":0.5}""")]),
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.7,"y":0.5}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            executor: new FakeCanvasExecutor(),
            groundingService: grounding);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click two controls");
        await done;
        await harness.Orchestrator.StopAsync();

        var steps = harness.RunLog.Lines
            .Where(line => line.Contains("[timing]", StringComparison.Ordinal))
            .Select(line => Regex.Match(line, @"ground=(\d+)ms"))
            .Where(match => match.Success)
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
            .TakeLast(2)
            .ToArray();
        Assert.Equal(2, steps.Length);
        Assert.InRange(Math.Abs(steps[1] - steps[0]), 0, 100);
    }

    [Fact]
    public async Task LiveGoal_MajorScreenChangeAddsInspectBeforeReclickHint()
    {
        var before = TestData.Frame(new byte[2048]);
        var changed = TestData.Frame(Enumerable.Repeat((byte)255, 2048).ToArray());
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_coords", """{"x":0.5,"y":0.5}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            executor: new FakeCanvasExecutor(),
            frames: [before, changed, changed]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click once");
        await done;
        await harness.Orchestrator.StopAsync();

        var response = JsonSerializer.Serialize(harness.Live.ToolResponses[0][0].Response);
        using var document = JsonDocument.Parse(response);
        Assert.True(
            document.RootElement.GetProperty("note").GetString()!.Contains(
                "Screen changed significantly — inspect the new state before clicking the same spot again.",
                StringComparison.Ordinal),
            response + Environment.NewLine + string.Join(Environment.NewLine, harness.RunLog.Lines));
    }

    [Fact]
    public async Task LiveGoal_TypeTextBetweenRepeatedClicks_ResetsRepeatClickCount()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("type_text", """{"text":"hello"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(4, executor.Intents.Count);
        Assert.Equal(3, executor.Intents.Count(intent => intent.ActionType == "click_element"));
        Assert.DoesNotContain(
            harness.RunLog.Lines,
            line => line.Contains("repeat-click blocked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveGoal_CyclicStopwatchGoal_ClickingStartCompletesOnlyFirstStep()
    {
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"Start StopwatchPlayPauseButton"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All steps done."}""")])
            ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt(
            "start the stopwatch then search greenwashing then write in word then stop the stopwatch");
        await done;
        await harness.Orchestrator.StopAsync();

        using var response = ResponseDocument(harness.Live.ToolResponses[0][0]);
        var goalSteps = response.RootElement.GetProperty("goalSteps").GetString();
        Assert.NotNull(goalSteps);
        Assert.Contains("[x] start the stopwatch", goalSteps, StringComparison.Ordinal);
        Assert.Contains("[ ] stop the stopwatch", goalSteps, StringComparison.Ordinal);
        var progress = response.RootElement.GetProperty("progressChecklist").GetString();
        Assert.NotNull(progress);
        Assert.Contains("[✓] 1. start the stopwatch", progress, StringComparison.Ordinal);
        Assert.Contains("[→ CURRENT] 2. search greenwashing", progress, StringComparison.Ordinal);
        Assert.DoesNotContain("[✓] 4. stop the stopwatch", progress, StringComparison.Ordinal);
        Assert.Contains("All steps done.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_UnverifiedTypeText_DoesNotCompleteStep_AndDoneNudgesToVerify()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(true, 0.93d, 0.9d, "Goal visible.", WasEvaluated: true));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("type", """{"text":"hello"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"First claim."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All done."}""")])
            ],
            judge: judge,
            verification: new VerificationResult(false, "Pixel diff below floor."),
            window: TestData.Window(processName: "winword.exe", title: "Document1 - Word"));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("type hello in word then save the note");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, harness.Live.ToolResponses.Count);
        using var actionResponse = ResponseDocument(harness.Live.ToolResponses[0][0]);
        var actionJson = JsonSerializer.Serialize(actionResponse.RootElement);
        Assert.Contains("\"deterministicVerified\":false", actionJson, StringComparison.Ordinal);
        var goalSteps = actionResponse.RootElement.GetProperty("goalSteps").GetString();
        Assert.NotNull(goalSteps);
        Assert.Contains("[ ] type hello in word", goalSteps, StringComparison.Ordinal);
        Assert.DoesNotContain("[x] type hello in word", goalSteps, StringComparison.Ordinal);

        using var nudge = ResponseDocument(harness.Live.ToolResponses[1][0]);
        Assert.False(nudge.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(nudge.RootElement.GetProperty("incomplete").GetBoolean());
        Assert.Equal("type hello in word", nudge.RootElement.GetProperty("pendingStep").GetString());
        var nudgeProgress = nudge.RootElement.GetProperty("progressChecklist").GetString();
        Assert.NotNull(nudgeProgress);
        Assert.Contains("[→ CURRENT] 1. type hello in word", nudgeProgress, StringComparison.Ordinal);
        var nudgeNote = nudge.RootElement.GetProperty("note").GetString();
        Assert.NotNull(nudgeNote);
        Assert.Contains("Complete and verify it before calling done", nudgeNote, StringComparison.Ordinal);
        Assert.Equal(1, judge.CallsCount);
        Assert.Contains("All done.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_FileAgentFailure_MarksNoChecklistStepComplete()
    {
        var fileAgent = new FakeFileAgent(new FileAgentResult(
            false,
            "All operations failed.",
            ["FAILED write_file: created notes.txt on desktop and email the report"],
            [],
            "all-operations-failed"));
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                    [Tool("file_agent", """{"task":"create notes.txt on desktop and email the report"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ],
            fileAgent: fileAgent);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("create notes.txt on desktop and email the report");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Single(fileAgent.Tasks);
        using var response = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.False(response.RootElement.GetProperty("ok").GetBoolean());
        var progress = response.RootElement.GetProperty("progressChecklist").GetString();
        Assert.NotNull(progress);
        Assert.Contains("[→ CURRENT] 1. create notes.txt on desktop", progress, StringComparison.Ordinal);
        Assert.Contains("[ ] 2. email the report", progress, StringComparison.Ordinal);
        Assert.DoesNotContain("[✓]", progress, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_FileAgentWithoutOpenedPaths_CompletesCreateButNotOpenStep()
    {
        var fileAgent = new FakeFileAgent(new FileAgentResult(
            true,
            "Created notes.txt on the desktop.",
            ["write_file: Created notes.txt"],
            [],
            null));
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                    [Tool("file_agent", """{"task":"create notes.txt on desktop and open it"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Saved."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All done."}""")])
            ],
            fileAgent: fileAgent);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("create notes.txt on desktop and open it");
        await done;
        await harness.Orchestrator.StopAsync();

        using var response = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.True(response.RootElement.GetProperty("ok").GetBoolean());
        var progress = response.RootElement.GetProperty("progressChecklist").GetString();
        Assert.NotNull(progress);
        Assert.Contains("[✓] 1. create notes.txt on desktop", progress, StringComparison.Ordinal);
        Assert.Contains("[→ CURRENT] 2. open it", progress, StringComparison.Ordinal);
        Assert.DoesNotContain("[✓] 2. open it", progress, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_FileAgentWithOpenedPaths_CompletesCreateAndOpenSteps()
    {
        var fileAgent = new FakeFileAgent(new FileAgentResult(
            true,
            "Created and opened notes.txt.",
            ["write_file: Created notes.txt", "open_file: Opened notes.txt"],
            [@"C:\Users\test\Desktop\notes.txt"],
            null));
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                    [Tool("file_agent", """{"task":"create notes.txt on desktop and open it"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All done."}""")])
            ],
            fileAgent: fileAgent);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("create notes.txt on desktop and open it");
        await done;
        await harness.Orchestrator.StopAsync();

        using var response = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.True(response.RootElement.GetProperty("ok").GetBoolean());
        var progress = response.RootElement.GetProperty("progressChecklist").GetString();
        Assert.NotNull(progress);
        Assert.Contains("[✓] 1. create notes.txt on desktop", progress, StringComparison.Ordinal);
        Assert.Contains("[✓] 2. open it", progress, StringComparison.Ordinal);
        Assert.DoesNotContain("[→ CURRENT]", progress, StringComparison.Ordinal);
        Assert.Contains("All done.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_OutOfOrderJump_AppendsEarlierStepWarningToNote()
    {
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"greenwashing"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("start the stopwatch then search greenwashing");
        await done;
        await harness.Orchestrator.StopAsync();

        using var response = ResponseDocument(harness.Live.ToolResponses[0][0]);
        var note = response.RootElement.GetProperty("note").GetString();
        Assert.NotNull(note);
        Assert.Contains(
            "Warning: Earlier step 'start the stopwatch' is still incomplete or unverified",
            note,
            StringComparison.Ordinal);
        var goalSteps = response.RootElement.GetProperty("goalSteps").GetString();
        Assert.NotNull(goalSteps);
        Assert.Contains("[ ] start the stopwatch", goalSteps, StringComparison.Ordinal);
        Assert.Contains("[x] search greenwashing", goalSteps, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveGoal_LowProbabilityDecision2_SkipsTiebreakerWhileChecklistPending()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.016d, 0.85d, "Not visibly achieved yet.", WasEvaluated: true),
            new GoalJudgment(true, 0.93d, 0.9d, "Goal visible.", WasEvaluated: true));
        var tiebreakerCalls = 0;
        Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>> tiebreaker =
            (_, _, _, _, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                tiebreakerCalls++;
                return Task.FromResult<(bool Achieved, string? MissingReason)>((true, null));
            };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"First claim."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All sent."}""")])
            ],
            judge: judge,
            judgeTiebreaker: tiebreaker);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("send the message and show the reply");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(0, tiebreakerCalls);
        Assert.Equal(2, judge.CallsCount);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "phase=live-tiebreaker skipped=true reason=pending-checklist probability=0.016",
                StringComparison.Ordinal));
        var rejectionJson = JsonSerializer.Serialize(harness.Live.ToolResponses[1][0].Response);
        Assert.Contains("Tiebreaker missing: Unfinished checklist step(s):", rejectionJson, StringComparison.Ordinal);
        Assert.Contains("All sent.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_FailedOrUnverifiedStep_SkipsTiebreakerAtModerateProbability()
    {
        var judge = new FakeGoalJudge(
            new GoalJudgment(false, 0.22d, 0.85d, "Reply not shown yet.", WasEvaluated: true),
            new GoalJudgment(true, 0.93d, 0.9d, "Goal visible.", WasEvaluated: true));
        var tiebreakerCalls = 0;
        Func<string, CapturedFrame, IReadOnlyList<string>, string?, CancellationToken, Task<(bool Achieved, string? MissingReason)>> tiebreaker =
            (_, _, _, _, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                tiebreakerCalls++;
                return Task.FromResult<(bool Achieved, string? MissingReason)>((true, null));
            };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("type", """{"text":"hello"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"First claim."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Second claim."}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All saved."}""")])
            ],
            judge: judge,
            judgeTiebreaker: tiebreaker,
            verification: new VerificationResult(false, "Pixel diff below floor."),
            window: TestData.Window(processName: "winword.exe", title: "Document1 - Word"));
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("type hello in word then save the note");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(0, tiebreakerCalls);
        Assert.Equal(2, judge.CallsCount);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "phase=live-tiebreaker skipped=true reason=pending-checklist probability=0.22",
                StringComparison.Ordinal));
        var rejectionJson = JsonSerializer.Serialize(harness.Live.ToolResponses[2][0].Response);
        Assert.Contains("Tiebreaker missing: Unfinished checklist step(s):", rejectionJson, StringComparison.Ordinal);
        Assert.Contains("All saved.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_SetChecklistAndActionInOpeningTurn_TracksModelAuthoredSteps()
    {
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                [
                    Tool("set_checklist", """{"steps":["Start stopwatch","Write in Word","Stop stopwatch"]}"""),
                    Tool("click_element", """{"target":"btn-start"}""")
                ]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-write"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-stop"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All done."}""")])
            ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("start the stopwatch, write in word, and stop the stopwatch");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(4, harness.Live.ToolResponses.Count);
        using var setChecklist = ResponseDocument(harness.Live.ToolResponses[0][0]);
        Assert.True(setChecklist.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(3, setChecklist.RootElement.GetProperty("steps").GetInt32());
        Assert.Contains(
            "[→ CURRENT] 1. Start stopwatch",
            setChecklist.RootElement.GetProperty("progressChecklist").GetString(),
            StringComparison.Ordinal);

        using var clickResponse = ResponseDocument(harness.Live.ToolResponses[1][0]);
        Assert.True(clickResponse.RootElement.GetProperty("executed").GetBoolean());
        var progress = clickResponse.RootElement.GetProperty("progressChecklist").GetString();
        Assert.NotNull(progress);
        Assert.Contains("[✓] 1. Start stopwatch", progress, StringComparison.Ordinal);
        Assert.Contains("[→ CURRENT] 2. Write in Word", progress, StringComparison.Ordinal);
        Assert.Contains("[ ] 3. Stop stopwatch", progress, StringComparison.Ordinal);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains("[checklist] source=live count=3", StringComparison.Ordinal));
        Assert.Contains("All done.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_ModelAuthoredChecklist_MissingStepRejectsDoneOnceUntilCompleted()
    {
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                [
                    Tool("set_checklist", """{"steps":["Start stopwatch","Write in Word","Stop stopwatch"]}"""),
                    Tool("click_element", """{"target":"btn-start"}""")
                ]),
                new LiveToolCallEvent([Tool("done", """{"summary":"First claim."}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-write"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-stop"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"All done."}""")])
            ]);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("start the stopwatch, write in word, and stop the stopwatch");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(5, harness.Live.ToolResponses.Count);
        using var rejected = ResponseDocument(harness.Live.ToolResponses[2][0]);
        Assert.False(rejected.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(rejected.RootElement.GetProperty("incomplete").GetBoolean());
        Assert.Equal("Write in Word", rejected.RootElement.GetProperty("pendingStep").GetString());
        var rejectedProgress = rejected.RootElement.GetProperty("progressChecklist").GetString();
        Assert.NotNull(rejectedProgress);
        Assert.Contains("[✓] 1. Start stopwatch", rejectedProgress, StringComparison.Ordinal);
        Assert.Contains("[→ CURRENT] 2. Write in Word", rejectedProgress, StringComparison.Ordinal);
        Assert.Contains(
            "Checklist step still incomplete ('Write in Word'). Finish and verify all pending checklist steps before calling done.",
            rejected.RootElement.GetProperty("note").GetString(),
            StringComparison.Ordinal);

        using var writeResponse = ResponseDocument(harness.Live.ToolResponses[3][0]);
        Assert.Contains(
            "[✓] 2. Write in Word",
            writeResponse.RootElement.GetProperty("progressChecklist").GetString(),
            StringComparison.Ordinal);
        using var stopResponse = ResponseDocument(harness.Live.ToolResponses[4][0]);
        Assert.Contains(
            "[✓] 3. Stop stopwatch",
            stopResponse.RootElement.GetProperty("progressChecklist").GetString(),
            StringComparison.Ordinal);
        Assert.Contains("All done.", harness.Hud.Results);
        Assert.DoesNotContain("First claim.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_ClickTag_SameWindowDriftRegrounding_UsesLiveSeenTagsNotRenumberedTags()
    {
        var provider = new RetargetWindowProvider();
        var executor = new FakeCanvasExecutor();
        var initialElements = new List<UIElement>
        {
            new()
            {
                Id = "num1Button",
                Name = "1",
                ControlType = "ControlType.Button",
                BoundingBox = TestData.Box(100, 100, 40, 30)
            },
            new()
            {
                Id = "Minimize",
                Name = "Minimize",
                ControlType = "ControlType.Button",
                BoundingBox = TestData.Box(400, 20, 80, 80)
            }
        };
        var grounding = new FakeGrounding(initialElements);
        grounding.BeforeGroundAsync = _ =>
        {
            if (grounding.Calls >= 2)
            {
                grounding.Elements.Clear();
                grounding.Elements.Add(new UIElement
                {
                    Id = "Minimize",
                    Name = "Minimize",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box(400, 20, 40, 30)
                });
                grounding.Elements.Add(new UIElement
                {
                    Id = "Plus",
                    Name = "Plus",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box(300, 20, 50, 30)
                });
                grounding.Elements.Add(new UIElement
                {
                    Id = "num1Button",
                    Name = "1",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestData.Box(100, 100, 80, 80)
                });
            }

            return Task.CompletedTask;
        };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_tag", """{"tag":1}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done."}""")])
            ],
            executor: executor,
            judge: new FakeGoalJudge(),
            windowProvider: provider,
            groundingService: grounding);
        var receives = 0;
        harness.Live.BeforeReceive = () =>
        {
            if (++receives == 1)
            {
                provider.Foreground = new IntPtr(RetargetWindowProvider.NotepadHwnd);
            }
        };
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click one");
        await done;
        await harness.Orchestrator.StopAsync();

        var intent = Assert.Single(executor.Intents);
        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal("num1Button", intent.Target);
        Assert.NotEqual("Minimize", intent.Target);
        Assert.Contains(harness.RunLog.Lines, line =>
            line.Contains("window-drift", StringComparison.Ordinal) &&
            line.Contains("pinned=0x100", StringComparison.Ordinal) &&
            line.Contains("actual=0x200", StringComparison.Ordinal));
        Assert.Contains(harness.RunLog.Lines, line =>
            line.Contains("drift-refresh", StringComparison.Ordinal) &&
            line.Contains("tagsBefore=2", StringComparison.Ordinal) &&
            line.Contains("tagsAfter=3", StringComparison.Ordinal));
        Assert.Contains("Done.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_StreamedToolCallsWithinMinTurnLatency_SkipsStaleBatchUntilFreshTurn()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done after fresh turn."}""")])
            ],
            executor: executor,
            minTurnLatencyForStreamedGuard: TimeSpan.FromMilliseconds(50));
        var receives = 0;
        harness.Live.BeforeReceive = () =>
        {
            if (++receives == 3)
            {
                harness.Now = harness.Now.AddMilliseconds(100);
            }
        };
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save after fresh turn");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, executor.Intents.Count);
        Assert.All(executor.Intents, intent => Assert.Equal("click_element", intent.ActionType));
        Assert.Equal(3, harness.Live.ToolResponses.Count);
        using var skipped = ResponseDocument(harness.Live.ToolResponses[1][0]);
        Assert.False(skipped.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(skipped.RootElement.GetProperty("skipped").GetBoolean());
        Assert.Contains(
            "Paused streamed batch after screen-changing action",
            skipped.RootElement.GetProperty("note").GetString(),
            StringComparison.Ordinal);
        using var fresh = ResponseDocument(harness.Live.ToolResponses[2][0]);
        Assert.True(fresh.RootElement.GetProperty("executed").GetBoolean());
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "live-streamed-batch-stopped elapsedMs=0 skipped=click_element",
                StringComparison.Ordinal));
        Assert.Contains("Done after fresh turn.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_SingleBatchThreeMutatingCalls_ExecutesFirstAndSkipsBothRemaining()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent(
                [
                    Tool("click_element", """{"target":"btn-save"}"""),
                    Tool("key_combo", """{"keys":"enter"}"""),
                    Tool("click_element", """{"target":"btn-save"}""")
                ]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Finished batch."}""")])
            ],
            executor: executor);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save, press enter, and click again");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Single(executor.Intents);
        Assert.Equal("click_element", executor.Intents[0].ActionType);
        Assert.Equal(3, harness.Live.ToolResponses.Count);
        foreach (var index in new[] { 1, 2 })
        {
            using var skipped = ResponseDocument(harness.Live.ToolResponses[index][0]);
            Assert.False(skipped.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(skipped.RootElement.GetProperty("skipped").GetBoolean());
            Assert.Contains(
                "Paused batch after first screen-changing action",
                skipped.RootElement.GetProperty("note").GetString(),
                StringComparison.Ordinal);
        }

        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "live-batch-stopped after=previous-mutating-action skipped=key_combo",
                StringComparison.Ordinal));
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "live-batch-stopped after=previous-mutating-action skipped=click_element",
                StringComparison.Ordinal));
        Assert.Contains("Finished batch.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_EmptyTurnCompleteWithinGuardLatency_DoesNotClearAwaitingFreshTurn()
    {
        var executor = new FakeCanvasExecutor();
        var grounding = new List<UIElement>
        {
            new()
            {
                Id = "btn-1",
                Name = "One",
                ControlType = "ControlType.Button",
                BoundingBox = TestData.Box(10, 10, 40, 30)
            },
            new()
            {
                Id = "btn-clear",
                Name = "Clear",
                ControlType = "ControlType.Button",
                BoundingBox = TestData.Box(60, 10, 40, 30)
            },
            new()
            {
                Id = "btn-2",
                Name = "Two",
                ControlType = "ControlType.Button",
                BoundingBox = TestData.Box(110, 10, 40, 30)
            }
        };
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-1"}""")]),
                new LiveServerContentEvent(
                    OutputTranscript: "",
                    Text: null,
                    HasAudioChunk: false,
                    TurnComplete: true,
                    Interrupted: false,
                    InteractionStatus: null),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-clear"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-2"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done after guard."}""")])
            ],
            grounding: grounding,
            executor: executor,
            minTurnLatencyForStreamedGuard: TimeSpan.FromMilliseconds(50));
        var receives = 0;
        harness.Live.BeforeReceive = () =>
        {
            receives++;
            if (receives == 2 || receives == 3)
            {
                harness.Now = harness.Now.AddMilliseconds(1);
            }
            else if (receives == 4)
            {
                harness.Now = harness.Now.AddMilliseconds(100);
            }
        };
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click one after empty turn complete");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, executor.Intents.Count);
        Assert.Equal(
            new[] { "btn-1", "btn-2" },
            executor.Intents.Select(intent => intent.Target).ToArray());
        Assert.DoesNotContain(
            executor.Intents,
            intent => string.Equals(intent.Target, "btn-clear", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3, harness.Live.ToolResponses.Count);
        using var skipped = ResponseDocument(harness.Live.ToolResponses[1][0]);
        Assert.False(skipped.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(skipped.RootElement.GetProperty("skipped").GetBoolean());
        Assert.Contains(
            "Paused streamed batch after screen-changing action",
            skipped.RootElement.GetProperty("note").GetString(),
            StringComparison.Ordinal);
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "live-streamed-batch-stopped elapsedMs=2 skipped=click_element",
                StringComparison.Ordinal));
        Assert.Contains("Done after guard.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_AppAgent_AfterSetChecklist_CompletesStepAndAllowsDone()
    {
        var executor = new FakeCanvasExecutor();
        var planner = new FakeAppAgentPlanner(new AppAgentPlan(
            true,
            "Compute 11.",
            [
                new AppAgentStep("press_1", ""),
                new AppAgentStep("press_1", ""),
                new AppAgentStep("equals", "")
            ]));
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("app_agent", """{"task":"compute 11 then equals"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Computed 11."}""")])
            ],
            executor: executor,
            appApiCatalog: new FakeAppApiCatalog(FakeAppApiCatalog.CalculatorSpec()),
            appAgentPlanner: planner);
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("compute 11 then equals");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(["compute 11 then equals"], planner.Tasks);
        Assert.Equal(3, executor.Intents.Count);
        Assert.All(executor.Intents, intent => Assert.Equal("key_combo", intent.ActionType));
        Assert.Equal(
            ["1", "1", "enter"],
            executor.Intents.Select(intent => intent.Parameters["keys"]).ToArray());
        Assert.Contains("Computed 11.", harness.Hud.Results);
    }

    [Fact]
    public async Task LiveGoal_StreamedGuard120ms_Skips65msBurstAndAllows150msTurn()
    {
        var executor = new FakeCanvasExecutor();
        var harness = new Harness(
            [
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save-2"}""")]),
                new LiveToolCallEvent([Tool("click_element", """{"target":"btn-save-2"}""")]),
                new LiveToolCallEvent([Tool("done", """{"summary":"Done after fresh turn."}""")])
            ],
            executor: executor,
            minTurnLatencyForStreamedGuard: TimeSpan.FromMilliseconds(120));
        var receives = 0;
        harness.Live.BeforeReceive = () =>
        {
            receives++;
            if (receives == 2)
            {
                harness.Now = harness.Now.AddMilliseconds(65);
            }
            else if (receives == 3)
            {
                harness.Now = harness.Now.AddMilliseconds(150);
            }
        };
        var done = NextTerminalAsync(harness.Hud, StatusNarrator.For(StatusPhase.Success));

        await harness.Orchestrator.StartAsync(CancellationToken.None);
        harness.Hud.RaisePrompt("click save after fresh turn");
        await done;
        await harness.Orchestrator.StopAsync();

        Assert.Equal(2, executor.Intents.Count);
        Assert.All(executor.Intents, intent => Assert.Equal("click_element", intent.ActionType));
        Assert.Equal(3, harness.Live.ToolResponses.Count);
        using var skipped = ResponseDocument(harness.Live.ToolResponses[1][0]);
        Assert.False(skipped.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(skipped.RootElement.GetProperty("skipped").GetBoolean());
        Assert.Contains(
            "Paused streamed batch after screen-changing action",
            skipped.RootElement.GetProperty("note").GetString(),
            StringComparison.Ordinal);
        using var fresh = ResponseDocument(harness.Live.ToolResponses[2][0]);
        Assert.True(fresh.RootElement.GetProperty("executed").GetBoolean());
        Assert.Contains(
            harness.RunLog.Lines,
            line => line.Contains(
                "live-streamed-batch-stopped elapsedMs=65 skipped=click_element",
                StringComparison.Ordinal));
        Assert.Contains("Done after fresh turn.", harness.Hud.Results);
    }

    [Fact]
    public void FormatAppApiLine_DisplaysUpTo24Actions()
    {
        var actions = Enumerable.Range(1, 30)
            .Select(index => new AppApiAction(
                $"action_{index}",
                "hotkey",
                "ctrl+s",
                "",
                "",
                "",
                $"Action {index}"))
            .ToList();
        var spec = new AppApiSpec("notepad", actions, DateTimeOffset.UtcNow);

        var line = Orchestrator.FormatAppApiLine("notepad.exe", spec);

        Assert.NotNull(line);
        Assert.StartsWith("App API (notepad): action_1[hotkey],", line!, StringComparison.Ordinal);
        Assert.Contains("action_24[hotkey]", line!, StringComparison.Ordinal);
        Assert.DoesNotContain("action_25[hotkey]", line!, StringComparison.Ordinal);
        Assert.Equal(24, Regex.Matches(line!, @"action_\d+\[hotkey\]").Count);
    }
}
